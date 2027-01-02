using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// Consume la cola de <see cref="EventoWebhook"/> — invocado desde
/// <c>IngestaWebhookHostedService</c> (Infrastructure), nunca desde el
/// propio endpoint HTTP del webhook (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md §
/// 6.4: nunca procesar Graph de forma síncrona dentro del request
/// entrante). No es un Command de MediatR a propósito: el hosted service ya
/// carga el <see cref="EventoWebhook"/> pendiente dentro de su propio scope
/// (mismo patrón que <c>ProcesadorAnalisisDocumentoHostedService</c>), así
/// que un Command que solo recibiera el Id obligaría a recargarlo dos veces
/// en la misma operación.
/// </summary>
public class IngestaWebhookService(
    IConexionIntegracionRepository conexionRepositorio,
    IConversacionRepository conversacionRepositorio,
    IMicrosoft365GraphClient graphClient,
    AccesoGraphService accesoGraph,
    IFileStorageService almacenamiento,
    ISugerenciaVisitaCorreoService sugerenciaVisita,
    ISugerenciaGestionCorreoService sugerenciaGestion,
    IResolucionParticipanteConversacionService resolucionParticipante,
    IResolucionProveedorPlataformaCaeService resolucionPlataforma,
    IClasificacionRuidoMensajeRepository clasificacionRuidoRepositorio,
    IClasificacionRuidoMensajeService clasificacionRuidoMensaje,
    IRelevanciaCaeService relevanciaCae,
    IAlertaCriticaService alertaCritica,
    ILogger<IngestaWebhookService> logger,
    IIntencionConversacionService intenciones,
    ResponsableBuzonElegible elegibilidadResponsable)
{
    private readonly List<string> _archivosGuardados = [];

    /// <summary>
    /// Claves de <see cref="IFileStorageService"/> escritas durante ESTE
    /// <see cref="ProcesarAsync"/> (auditoría módulo 6, retención/orfandad de
    /// blobs): el registro que las referenciaría se guarda en una única
    /// transacción, DESPUÉS de que este método vuelve — si ese guardado
    /// falla, el llamador (<c>IngestaWebhookHostedService</c>) necesita esta
    /// lista para poder compensar y no dejar el archivo huérfano en el
    /// almacenamiento. Instancia nueva por evento (esta clase se resuelve
    /// dentro de un <c>IServiceScope</c> por evento), así que no hace falta
    /// limpiarla entre llamadas.
    /// </summary>
    public IReadOnlyList<string> ArchivosGuardados => _archivosGuardados;

    private readonly List<AcusePendiente> _acusesPendientes = [];

    /// <summary>
    /// Acuses de los mensajes ingeridos en ESTE <see cref="ProcesarAsync"/>, para enviarlos cuando la ingesta esté
    /// confirmada (<see cref="AcuseAutomaticoBuzonService"/>), no antes: un envío no se deshace, y un guardado que
    /// fallase después devolvería el evento a la cola y repetiría el acuse. Un mensaje que entra sin
    /// terminar de procesarse lleva el suyo; el reintento que lo completa no añade otro.
    /// </summary>
    public IReadOnlyList<AcusePendiente> AcusesPendientes => _acusesPendientes;

    /// <summary>Solo se recupera una intención creada por Procede. La dirección se relee del mismo entrante.</summary>
    public async Task<AcusePendiente?> RecuperarAcuseAsync(Guid conexionId, Guid conversacionId, Guid mensajeId)
    {
        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(conexionId, CancellationToken.None);
        if (conexion is not { Proveedor: ProveedorIntegracion.Microsoft365 } || !ReglaAcuseBuzon.LoEnviaElBuzon(conexion))
            return null;

        var hilo = await conversacionRepositorio.ObtenerActualPorIdAsync(conversacionId, CancellationToken.None);
        if (hilo is null || hilo.TenantId != conexion.TenantId || hilo.ConexionIntegracionId != conexionId
            || hilo.Canal != CanalConversacion.Correo || hilo.Mensajes.Any(m => m.Direccion == DireccionMensaje.Saliente))
            return null;

        var mensaje = hilo.Mensajes.SingleOrDefault(m => m.Id == mensajeId && m.Direccion == DireccionMensaje.Entrante);
        return mensaje?.MensajeExternoId is { } externo && DateTime.UtcNow - mensaje.FechaUtc <= ReglaAcuseBuzon.AntiguedadMaxima
            ? new AcusePendiente(conexion, hilo, externo, mensaje.Remitente) { MensajeId = mensaje.Id }
            : null;
    }

    /// <summary>
    /// Conversaciones creadas en ESTE <see cref="ProcesarAsync"/>, por conexión e hilo. El repositorio busca en la base, que
    /// no las conoce hasta el guardado único del evento: sin esto, otro correo del mismo hilo abriría una segunda.
    /// </summary>
    private readonly Dictionary<(Guid ConexionId, string HiloExternoId), Conversacion> _conversacionesCreadas = [];

    /// <summary>Correos ya incorporados en ESTE <see cref="ProcesarAsync"/>: por lo mismo, la base tampoco los conoce todavía.</summary>
    private readonly HashSet<string> _mensajesIncorporados = new(StringComparer.Ordinal);

    /// <summary>
    /// El evento falló solo porque algún correo ya incorporado está sin completar. Si el guardado choca con otro cambio, se puede
    /// repetir enseguida: lo que espera al siguiente intento es completarlo, no que entren los correos.
    /// </summary>
    public bool SoloFaltaCompletar { get; private set; }

    /// <summary>El almacén ya ha fallado en ESTE <see cref="ProcesarAsync"/>.</summary>
    private bool _almacenFallo;

    /// <summary>Lo que admite la columna de una dirección de correo (Mensaje.Remitente y ParticipanteConversacion.Email).</summary>
    private const int LongitudMaximaDireccion = 320;

    /// <summary>Motivo que queda en el evento mientras espera a que su conexión se verifique.</summary>
    public const string MotivoEsperaVerificacion =
        "En espera: la identidad del buzón de esta conexión no está verificada; se ingerirá cuando se verifique.";

    /// <summary>
    /// Motivo que queda en el evento cuando Graph responde 200 con un mensaje al que le falta un campo obligatorio
    /// (remitente, fecha de recepción, conversación, cuerpo o adjuntos legibles). No se procesa ni se gasta un intento:
    /// el evento espera y se vuelve a leer; pasadas 72 h queda Retenido.
    /// </summary>
    public const string MotivoEsperaMensajeIncompleto =
        "En espera: Microsoft 365 devolvió el mensaje incompleto; se volverá a leer.";

    /// <summary>
    /// Motivo que queda en el evento cuando Graph responde 404 sin decir que lo que falta es el mensaje: puede ser el
    /// buzón el que ya no existe. No se da por resuelto ni se gasta un intento; la verificación de la identidad decide.
    /// </summary>
    public const string MotivoEsperaBuzonNoEncontrado =
        "En espera: Microsoft 365 no encuentra el buzón de esta conexión; se ingerirá cuando se compruebe de nuevo.";

    public const string MotivoEsperaLecturaPendiente =
        "En espera: no se pudo leer el correo completo de Microsoft 365. Se volverá a intentar.";

    public async Task ProcesarAsync(EventoWebhook evento, CancellationToken cancellationToken)
    {
        try
        {
            if (await IngerirNotificacionAsync(evento, cancellationToken) is { } motivoEspera)
                evento.EsperarVerificacion(motivoEspera, DateTime.UtcNow);
            else
                evento.MarcarProcesado();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Apagado cooperativo de la aplicación, no un fallo de ingesta:
            // debe propagarse tal cual para que el hosted service devuelva
            // el evento a Pendiente sin gastar un intento — ver
            // IngestaWebhookHostedService.ProcesarPendientesDelTenantAsync.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Fallo procesando el evento de webhook {EventoId} (intento {Intento}). {Diagnostico}",
                evento.Id, evento.Intentos + 1, DiagnosticoExcepcion.Describir(ex));
            evento.RegistrarFallo("No se pudo procesar el evento de webhook de Microsoft 365.");

            // Si con este fallo agotó sus intentos, su correo no se leerá: es una pérdida real y se marca. Se guarda con
            // el evento; si la conexión no se puede leer ahora, la excepción sale y el evento no se guarda descartado.
            await RegistrarHuecoSiDescartadoAsync(evento, conexionRepositorio, cancellationToken);
        }
    }

    /// <summary>
    /// Disparador (a) de <see cref="ConexionIntegracion.HuecoPendienteDesdeUtc"/> para un evento que acaba de pasar a
    /// <see cref="EstadoEventoWebhook.DescartadoDefinitivo"/>, aquí o al recuperarlo estancado: la marca retrocede a su
    /// recepción − <see cref="ConexionIntegracion.RetrasoMaximoNotificacion"/> (o a <see cref="EventoWebhook.CubreDesdeUtc"/>
    /// si es anterior, en un evento de recuperación), sea cual sea el estado de la conexión.
    /// </summary>
    public static async Task RegistrarHuecoSiDescartadoAsync(
        EventoWebhook evento, IConexionIntegracionRepository conexiones, CancellationToken cancellationToken)
    {
        if (evento.Estado != EstadoEventoWebhook.DescartadoDefinitivo)
            return;

        var conexion = await conexiones.ObtenerPorIdAsync(evento.ConexionIntegracionId, cancellationToken);
        conexion?.RegistrarNotificacionDescartada(evento.FechaRecepcionUtc, evento.CubreDesdeUtc);
    }

    /// <returns>El motivo si el evento debe esperar (sin gastar intentos); null si quedó resuelto.</returns>
    private async Task<string?> IngerirNotificacionAsync(EventoWebhook evento, CancellationToken cancellationToken)
    {
        var conexion = await conexionRepositorio.ObtenerPorIdAsync(evento.ConexionIntegracionId, cancellationToken);
        if (conexion is null)
            return null; // se borró entre medias — se descarta sin reintentar, no es un fallo transitorio.

        if (conexion.Estado != EstadoConexionIntegracion.Habilitada)
        {
            // Hasta que N4 cablee MarcarConError desde la renovación de
            // suscripción de Graph, ConError era inalcanzable en producción
            // (solo lo ponía el seeder de demo) y este descarte silencioso
            // no importaba. Con esa llamada real, una notificación de Graph
            // sí puede llegar mientras la conexión está ConError o
            // Deshabilitada — sin este log, el síntoma es "no llegan
            // mensajes" descubierto semanas después, sin ningún rastro de
            // por qué. RegistrarFallo no encaja aquí: no es un fallo
            // transitorio que deba reintentarse, es un descarte de negocio
            // deliberado que se resuelve reactivando la conexión.
            // ConError solo lo ponen ya resultados definitivos (CompletarIdentidadBuzonService) o un fallo de la
            // renovación. Descartar el evento es una pérdida real, en ConError y en Deshabilitada (también el que
            // esperaba verificación cuando se desconectó la conexión): disparador (a) de HuecoPendienteDesdeUtc, y
            // Conexiones avisa de posible correo no recuperado desde esa fecha, y la recuperación del hueco lo lee
            // después (RecuperacionHuecoCorreoService, issue #2124). Graph reintenta la entrega hasta cuatro horas, así
            // que el correo de una notificación descartada pudo llegar hasta cuatro horas antes de su recepción: la marca
            // retrocede a recepción − 4 h (o a la fecha que cubre un evento de recuperación, si es anterior), nunca se
            // adelanta, y se guarda con el evento.
            conexion.RegistrarNotificacionDescartada(evento.FechaRecepcionUtc, evento.CubreDesdeUtc);
            logger.LogWarning(
                "Notificación de webhook {EventoId} descartada: la conexión {ConexionId} está en estado {Estado}.",
                evento.Id, conexion.Id, conexion.Estado);
            return null;
        }

        // Habilitada pero sin la identidad del buzón verificada hace menos de VentanaVerificacionIdentidad: no se lee
        // un buzón que quizá ya no es el conectado, pero tampoco se descarta lo que llegó. El evento espera, sin
        // gastar intentos, hasta que la conexión se verifique o pase su tope y quede Retenido.
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
        {
            logger.LogWarning(
                "Notificación de webhook {EventoId} en espera: la identidad del buzón de la conexión {ConexionId} no está verificada.",
                evento.Id, conexion.Id);
            return MotivoEsperaVerificacion;
        }

        var mensajeIds = graphClient.ExtraerMensajeIdsDeNotificacion(evento.PayloadCrudo);

        // Un mensaje que no se puede leer, o que no es válido, no bloquea a los siguientes del mismo evento: se ingieren todos los
        // que se pueda y, si alguno falló, el evento falla al final y se reintenta. Los ya ingeridos se
        // descartan entonces por duplicado (ExisteMensajeExternoAsync), o se completan si tienen un aviso. Un Id repetido se
        // atiende una vez: la base no conoce lo que la primera acaba de completar.
        var hayFallosDeLectura = false;
        var buzonNoEncontrado = false;
        var mensajeIncompleto = false;
        var faltaCompletar = false;
        var lecturaPendiente = false;
        foreach (var mensajeId in mensajeIds.Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(mensajeId))
            {
                // Repetir el mismo payload nunca aportará el Id. La recuperación puede localizarlo por fecha.
                conexion.RegistrarNotificacionDescartada(evento.FechaRecepcionUtc, evento.CubreDesdeUtc);
                continue;
            }

            var accessTokenResultado = await accesoGraph.ObtenerAccessTokenVigenteAsync(conexion, cancellationToken);
            if (accessTokenResultado.EsFallido)
            {
                logger.LogWarning(
                    "No se pudo obtener el token de Graph para leer el mensaje {MensajeId} de la conexión {ConexionId} ({CodigoError}).",
                    mensajeId, conexion.Id, accessTokenResultado.Error.Codigo);
                throw new InvalidOperationException("No se pudo obtener el token de Graph.");
            }

            // Puerta justo antes de cada lectura: la conexión se cargó al empezar el evento, y otro proceso puede
            // haberla pasado a ConError o desconectado entre medias. Se relee de la base; si ya no está operativa, el
            // evento vuelve a esperar sin gastar intentos (lo ya ingerido se descarta luego por duplicado) y el
            // siguiente intento decide con el estado real.
            if (!await conexionRepositorio.SigueOperativaVerificadaAsync(conexion.Id, DateTime.UtcNow, cancellationToken))
            {
                logger.LogWarning(
                    "Notificación de webhook {EventoId} en espera: la conexión {ConexionId} dejó de estar operativa durante la ingesta.",
                    evento.Id, conexion.Id);
                return MotivoEsperaVerificacion;
            }

            string? lectura;
            try
            {
                lectura = await IngerirMensajeAsync(conexion, accessTokenResultado.Valor, mensajeId, evento.EsUltimoIntento, cancellationToken);
            }
            // Solo si el correo no llegó a incorporarse: es él el que no vale. Lo que falla después lo
            // recoge cada paso; los archivos y TratarAsync dejan su aviso para completarlo.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !_mensajesIncorporados.Contains(mensajeId))
            {
                logger.LogWarning(
                    "No se pudo ingerir el mensaje {MensajeId} de la conexión {ConexionId}; se sigue con los demás del evento {EventoId}. {Diagnostico}",
                    mensajeId, conexion.Id, evento.Id, DiagnosticoExcepcion.Describir(ex));
                hayFallosDeLectura = true;
                continue;
            }

            if (lectura == ResultadoBuzonNoEncontrado)
                buzonNoEncontrado = true;
            else if (lectura == ResultadoMensajeIncompleto)
                mensajeIncompleto = true;
            else if (lectura == ResultadoLecturaPendiente)
                lecturaPendiente = true;
            else if (lectura == ResultadoPorCompletar)
                faltaCompletar = true;
            else if (lectura is not null)
                hayFallosDeLectura = true;
        }

        // Un 404 que puede ser del buzón y no del mensaje no da el evento por resuelto ni gasta intentos: espera a que la
        // verificación de la identidad decida (si el buzón ya no existe, la conexión pasa a ConError y el descarte
        // posterior lo marca). Va antes que los demás fallos: gastar intentos aquí acabaría en un descarte prematuro.
        if (buzonNoEncontrado)
        {
            logger.LogWarning(
                "Notificación de webhook {EventoId} en espera: Graph no encuentra el buzón de la conexión {ConexionId}.",
                evento.Id, conexion.Id);
            return MotivoEsperaBuzonNoEncontrado;
        }

        // Tampoco se da por resuelto ni gasta intentos un mensaje que Graph devolvió incompleto
        // (CodigosErrorMicrosoft365.MensajeIncompleto): espera y se vuelve a leer.
        if (mensajeIncompleto)
        {
            logger.LogWarning(
                "Notificación de webhook {EventoId} en espera: Graph devolvió un mensaje incompleto de la conexión {ConexionId}.",
                evento.Id, conexion.Id);
            return MotivoEsperaMensajeIncompleto;
        }

        if (lecturaPendiente)
            return MotivoEsperaLecturaPendiente;

        if (hayFallosDeLectura)
            throw new InvalidOperationException("No se pudieron ingerir todos los mensajes del evento de webhook.");

        if (faltaCompletar)
        {
            SoloFaltaCompletar = true;
            throw new InvalidOperationException("Falta completar algún mensaje del evento de webhook.");
        }

        return null;
    }

    /// <summary>Lo que devuelve <see cref="IngerirMensajeAsync"/> cuando Graph no encuentra el buzón (o no dice qué falta).</summary>
    private const string ResultadoBuzonNoEncontrado = CodigosErrorMicrosoft365.BuzonNoEncontrado;

    /// <summary>Lo que devuelve <see cref="IngerirMensajeAsync"/> cuando Graph devuelve el mensaje sin un campo obligatorio.</summary>
    private const string ResultadoMensajeIncompleto = CodigosErrorMicrosoft365.MensajeIncompleto;

    /// <summary>La lectura sigue pendiente tras agotar los intentos del grupo.</summary>
    private const string ResultadoLecturaPendiente = "Integraciones.Microsoft365.LecturaPendiente";

    /// <summary>Lo que devuelve <see cref="IngerirMensajeAsync"/> cuando el correo ya entró y lo que le falta espera al siguiente intento.</summary>
    private const string ResultadoPorCompletar = "Integraciones.Microsoft365.PorCompletar";

    /// <returns>
    /// El código de error si la lectura queda pendiente por espera o reintento.
    /// Devuelve <see langword="null"/> si el mensaje quedó resuelto, incluido un 404 que identifica al mensaje como ausente.
    /// </returns>
    private async Task<string?> IngerirMensajeAsync(
        ConexionIntegracion conexion, string accessToken, string mensajeId, bool esUltimoIntento, CancellationToken cancellationToken)
    {
        // Idempotencia antes de pedir el mensaje: el MensajeExternoId de lo ingerido es el Id pedido a Graph, así que un
        // Id ya ingerido (una notificación repetida, o el mismo mensaje en una notificación y en un evento de recuperación) no
        // gasta una llamada a Graph. La comprobación de después se queda.
        if (_mensajesIncorporados.Contains(mensajeId))
            return null;
        if (await conversacionRepositorio.ExisteMensajeExternoAsync(conexion.Id, mensajeId, cancellationToken))
            return await CompletarAsync(conexion, accessToken, mensajeId, esUltimoIntento, cancellationToken);

        var mensajeResultado = await graphClient.ObtenerMensajeAsync(accessToken, BuzonGraph.De(conexion), mensajeId, cancellationToken);
        if (mensajeResultado.EsFallido)
        {
            // Solo un mensaje que Graph ya no tiene (404 con ErrorItemNotFound: borrado entre la notificación y la
            // ingesta) se descarta sin reintento. Un 404 del buzón, o uno que no dice qué falta, no lo resuelve: espera.
            // Un 403, un 429, un 5xx o un timeout dejan pendiente la lectura: se registran el Id del mensaje y el código.
            // El código indica al llamador que debe reintentar el evento tras procesar el resto del lote.
            var codigoError = mensajeResultado.Error.Codigo;
            if (codigoError == CodigosErrorMicrosoft365.BuzonNoEncontrado)
                return ResultadoBuzonNoEncontrado;

            // Un 200 sin un campo obligatorio no se ingiere con datos inventados ni gasta intento: espera.
            if (codigoError == CodigosErrorMicrosoft365.MensajeIncompleto)
                return ResultadoMensajeIncompleto;

            logger.LogWarning(
                "No se pudo obtener el mensaje {MensajeId} de Graph para la conexión {ConexionId} ({CodigoError}).",
                mensajeId, conexion.Id, codigoError);
            return codigoError == CodigosErrorMicrosoft365.MensajeNoEncontrado ? null : codigoError;
        }

        var mensaje = GuardableEnLaBase(mensajeResultado.Valor);

        if (await conversacionRepositorio.ExisteMensajeExternoAsync(conexion.Id, mensaje.MensajeExternoId, cancellationToken))
            return null; // idempotencia: Graph puede reenviar la misma notificación más de una vez.

        var candidatos = await resolucionPlataforma.ResolverPorDominioCorreoAsync(mensaje.Remitente, cancellationToken);
        var esPlataformaAutenticada = candidatos.Count > 0 && AutenticacionCorreoPlataforma.EsValida(mensaje);
        if (candidatos.Count > 0 && !esPlataformaAutenticada)
            logger.LogInformation(
                "Correo {MensajeExternoId} con dominio de Plataforma CAE sin autenticación SPF/DKIM/DMARC válida: se trata como correo externo.",
                mensaje.MensajeExternoId);
        // Un remitente que suplanta una Plataforma CAE tampoco puede eludir la continuación
        // de un hilo cerrado mediante noreply o cabeceras de respuesta automática.
        var esCorreoAutomatico = esPlataformaAutenticada
            || (candidatos.Count == 0 && DeteccionCorreoAutomatico.EsAutomatico(mensaje));

        // Primero las de este evento, que la base aún no conoce. La clave, sin espacios: así la guarda la conversación.
        var conversacion = _conversacionesCreadas.GetValueOrDefault((conexion.Id, mensaje.HiloExternoId.Trim()))
            ?? await conversacionRepositorio.ObtenerPorHiloExternoAsync(conexion.Id, mensaje.HiloExternoId, cancellationToken);
        var conversacionNueva = false;
        var primerCorreoDelHilo = false;
        if (conversacion is null)
        {
            var anterior = await conversacionRepositorio.ObtenerUltimaCerradaPorHiloExternoAsync(conexion.Id, mensaje.HiloExternoId, cancellationToken);
            // Un automático (autorrespondedor, aviso de plataforma) sobre un hilo Cerrado se anexa a la Cerrada sin
            // reabrirla: abrir una continuación solo con ruido llenaría el triage.
            if (anterior is not null && esCorreoAutomatico)
                conversacion = anterior;
            else
            {
                conversacion = anterior is not null
                    ? Conversacion.ContinuarCorreo(anterior, mensaje.Asunto)
                    : new Conversacion(mensaje.Asunto, conexion.ClienteId);
                if (anterior is null)
                {
                    conversacion.AsociarConexion(conexion.Id, mensaje.HiloExternoId);
                    await AsignarAlResponsableDelBuzonAsync(conversacion, conexion, cancellationToken);
                    // La continuación de un hilo cerrado también lleva número nuevo, pero el remitente ya está en
                    // ese hilo con una persona: no es el primer correo de una conversación, y no lleva acuse.
                    primerCorreoDelHilo = true;
                }
                conversacionNueva = true;
            }
        }
        var mensajeCreado = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, conversacion.Canal, mensaje.Remitente, mensaje.CuerpoHtml, mensaje.FechaUtc, mensaje.MensajeExternoId,
            esAutomatico: esCorreoAutomatico);
        _mensajesIncorporados.Add(mensaje.MensajeExternoId);
        // Una conversación nueva se da de alta ya con su mensaje: si el correo no es válido, no queda una vacía.
        if (conversacionNueva)
        {
            conversacionRepositorio.Agregar(conversacion);
            _conversacionesCreadas.Add((conexion.Id, conversacion.HiloExternoId!), conversacion);
        }
        // Un correo que llega con retraso trae la fecha de su envío, anterior a la creación del hilo: la lista debe
        // enseñar la del mensaje, no la de la ingesta.
        if (conversacionNueva)
            conversacion.AlinearFechaConLosMensajes();

        await intenciones.ProcesarAsync(conversacion, cancellationToken);

        await alertaCritica.ProcesarAsync(mensajeCreado, cancellationToken);

        var (archivos, guardados) = await GuardarArchivosAsync(
            mensajeCreado, mensaje.Adjuntos, mensaje, accessToken, BuzonGraph.De(conexion), esUltimoIntento, cancellationToken);
        conversacionRepositorio.AvisarDeArchivosSinGuardar(mensajeCreado, mensaje.Adjuntos.Count - guardados);

        // Antes de tratarlo: si eso falla, el correo consta ya con su clasificación.
        // Gate compartido por todos los patrones de ruido de esta ronda — solo Correo tiene
        // dominio en el remitente (WhatsApp es un teléfono). Se calcula una vez aquí y queda
        // estable aunque el catálogo de plataformas cambie después, igual que las sugerencias de IA.
        ClasificacionRuidoMensaje? clasificacionMensaje = null;
        if (conversacion.Canal == CanalConversacion.Correo)
        {
            var esNotificacionAutomatica = esPlataformaAutenticada;
            Guid? proveedorPlataformaCaeId = esNotificacionAutomatica ? candidatos[0].Id : null;
            clasificacionMensaje = new ClasificacionRuidoMensaje(mensajeCreado.Id, esNotificacionAutomatica, proveedorPlataformaCaeId);
            clasificacionRuidoRepositorio.Agregar(clasificacionMensaje);

            // En el buzón personal del Gestor CAE, solo una Plataforma CAE autenticada evita
            // la clasificación como correo interno o posible phishing. En un buzón del
            // Cliente empresarial se conserva el tratamiento habitual del correo externo.
            if (conexion.GestorPropietarioId is not null && !esNotificacionAutomatica)
                clasificacionMensaje.CambiarMotivo(ClasificarCorreoBuzonPersonal(mensaje.Remitente, conexion.BuzonEmail));
        }

        if (primerCorreoDelHilo
            && ReglaAcuseBuzon.Procede(conexion, mensaje, dominioDePlataformaCae: candidatos.Count > 0))
            _acusesPendientes.Add(new AcusePendiente(conexion, conversacion, mensaje.MensajeExternoId, mensaje.Remitente)
            {
                MensajeId = mensajeCreado.Id,
            });

        var tratado = await TratarAsync(conversacion, mensajeCreado, clasificacionMensaje, mensaje.Participantes, cancellationToken);
        if (!tratado)
            conversacionRepositorio.AvisarDeCorreoSinCompletar(mensajeCreado);

        return ResultadoDeCompletar(archivos, tratado, esUltimoIntento);
    }

    /// <summary>
    /// Lo que se hace con un correo ya incorporado: sus participantes y las propuestas que salen de él. Si algo falla, el correo
    /// entra igual y quien llama deja el aviso. Se puede repetir si no terminó: los pasos que sí lo hicieron conservan lo suyo.
    /// </summary>
    /// <returns>Si se completó.</returns>
    private async Task<bool> TratarAsync(
        Conversacion conversacion, Mensaje mensaje, ClasificacionRuidoMensaje? clasificacion,
        IEnumerable<ParticipanteGraphDto> participantes, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var participante in participantes.Where(p => CabeComoDireccion(p.Email)))
            {
                var (tipoOrigen, entidadRelacionadaId) = await resolucionParticipante.ResolverAsync(
                    participante.Email, conversacion.ClienteId, cancellationToken);
                conversacion.AgregarParticipante(participante.Email, participante.Rol, tipoOrigen, entidadRelacionadaId);
            }

            // Sin Cliente asignado no hay Centros candidatos a los que asociar
            // una sugerencia — la conversación sigue en la cola de triage.
            if (conversacion.ClienteId is not { } clienteId)
                return true;

            await relevanciaCae.ProcesarAsync(conversacion, cancellationToken);
            await sugerenciaVisita.ProcesarAsync(mensaje, clienteId, cancellationToken);
            var resultadoGestion = await sugerenciaGestion.ProcesarAsync(mensaje, clienteId, cancellationToken);

            if (resultadoGestion.Sugerencia is { } sugerenciaGestionCreada)
            {
                await clasificacionRuidoMensaje.ProcesarAsync(
                    sugerenciaGestionCreada, clienteId, clasificacion?.EsNotificacionAutomatica == true, cancellationToken);
            }
            else if (clasificacion is { EsNotificacionAutomatica: true, ProveedorPlataformaCaeId: { } plataformaId }
                && resultadoGestion.ResumenAgregado is { } resumenAgregado)
            {
                var sinCambios = await clasificacionRuidoMensaje.ProcesarResumenAsync(
                    clienteId, plataformaId, resumenAgregado, cancellationToken);
                if (sinCambios && !clasificacion.ConfirmadaManualmente)
                    clasificacion.CambiarMotivo(MotivoRuidoMensaje.ResumenSinCambios);
            }

            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "No se terminó de procesar el mensaje {MensajeId}, que entra igual. {Diagnostico}",
                mensaje.MensajeExternoId, DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    /// <summary>
    /// El correo con lo que la base admite. Todos los del evento se guardan juntos, así que un valor que ella rechace dejaría
    /// sin guardar a los demás. PostgreSQL no admite el carácter nulo: en el asunto y en el cuerpo se sustituye, como en
    /// WhatsApp. Un remitente que no cabe no se recorta, porque sería otra dirección: ese correo falla él solo.
    /// </summary>
    private static MensajeGraphDto GuardableEnLaBase(MensajeGraphDto mensaje) =>
        CabeComoDireccion(mensaje.Remitente)
            ? mensaje with
            {
                Asunto = mensaje.Asunto.Replace('\0', '\uFFFD'),
                CuerpoHtml = mensaje.CuerpoHtml.Replace('\0', '\uFFFD')
            }
            : throw new ArgumentException("El remitente del correo no es una dirección que se pueda guardar.", nameof(mensaje));

    private static bool CabeComoDireccion(string? direccion) =>
        !string.IsNullOrWhiteSpace(direccion) && direccion.Trim().Length <= LongitudMaximaDireccion && !direccion.Contains('\0');

    /// <summary>
    /// Una conversación nueva nace asignada al responsable de su buzón, si lo hay y puede atenderla. La continuación de un hilo cerrado conserva
    /// a quien ya la llevaba. Quien ya no puede atenderla (<see cref="ResponsableBuzonElegible"/>: rol, cuenta y
    /// cartera pueden haber cambiado desde que se le nombró, y un Id sin cuenta es lo mismo que no alcanzable) no
    /// se asigna: una conversación en manos de alguien sin acceso quedaría oculta para el resto, y sin asignar
    /// sigue visible en la bandeja.
    /// </summary>
    private async Task AsignarAlResponsableDelBuzonAsync(
        Conversacion conversacion, ConexionIntegracion conexion, CancellationToken cancellationToken)
    {
        if (conexion.ResponsableEfectivoId is not { } responsableId)
            return;

        var motivo = await elegibilidadResponsable.EvaluarAsync(responsableId, conexion, cancellationToken);
        if (motivo is null)
            conversacion.Asignar(responsableId);
        else
            logger.LogWarning(
                "La conversación nueva de la conexión {ConexionId} queda sin asignar: su responsable {UsuarioId} no puede atenderla ({Motivo}).",
                conexion.Id, responsableId, motivo);
    }

    /// <summary>
    /// Correo interno cuando el remitente comparte dominio (o subdominio) con el propio buzón
    /// personal conectado — determinista, sin IA, mismo mecanismo de comparación de host que
    /// <see cref="ResolucionProveedorPlataformaCaeService.CoincideHost"/>. Cualquier otra cosa se
    /// marca como posible phishing: heurística deliberadamente simple (§ "Preguntas de menor
    /// impacto" del plan) — nunca se oculta ni se bloquea el correo, solo es una advertencia visual,
    /// la decisión de qué hacer siempre es del gestor.
    /// </summary>
    public static MotivoRuidoMensaje ClasificarCorreoBuzonPersonal(string? remitente, string? buzonPropio)
    {
        var dominioRemitente = ResolucionProveedorPlataformaCaeService.ExtraerDominioCorreo(remitente);
        var dominioPropio = ResolucionProveedorPlataformaCaeService.ExtraerDominioCorreo(buzonPropio);

        return dominioRemitente is not null && dominioPropio is not null
            && ResolucionProveedorPlataformaCaeService.CoincideHost(dominioRemitente, dominioPropio)
                ? MotivoRuidoMensaje.CorreoInterno
                : MotivoRuidoMensaje.PosiblePhishing;
    }

    /// <summary>Cómo quedaron los archivos de un correo.</summary>
    private enum Archivos
    {
        YaGuardado,
        Todos,
        /// <summary>Falta alguno y repetirlo no serviría, o ya no quedan intentos.</summary>
        Faltan,
        /// <summary>Falta alguno por algo que puede pasarse: el siguiente intento lo completa.</summary>
        SeRepiten,
        LecturaPendiente,
        BuzonNoEncontrado
    }

    private static string? ResultadoDeCompletar(Archivos archivos, bool tratado, bool esUltimoIntento) => archivos switch
    {
        Archivos.BuzonNoEncontrado => ResultadoBuzonNoEncontrado,
        Archivos.LecturaPendiente => ResultadoLecturaPendiente,
        Archivos.SeRepiten => ResultadoPorCompletar,
        _ => !tratado && !esUltimoIntento ? ResultadoPorCompletar : null
    };

    /// <summary>
    /// Un correo que ya entró y tiene algún aviso: se guardan los archivos que faltan, se termina de procesar y se retira el aviso de
    /// lo que quede hecho. Si Microsoft 365 ya no lo tiene (se borró), se queda como entró, con sus avisos. La conversación no cambia
    /// de estado: como con un correo atrasado, no se deshace lo que el Gestor CAE resolvió con el aviso a la vista.
    /// Agotados los intentos, un fallo local deja el aviso y cierra el evento. Una lectura pendiente de Graph espera.
    /// </summary>
    private async Task<string?> CompletarAsync(
        ConexionIntegracion conexion, string accessToken, string mensajeId, bool esUltimoIntento, CancellationToken cancellationToken)
    {
        try
        {
            return await CompletarCorreoAsync(conexion, accessToken, mensajeId, esUltimoIntento, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "No se pudo completar el mensaje {MensajeId} de la conexión {ConexionId}. {Diagnostico}",
                mensajeId, conexion.Id, DiagnosticoExcepcion.Describir(ex));
            return esUltimoIntento ? null : ResultadoPorCompletar;
        }
    }

    private async Task<string?> CompletarCorreoAsync(
        ConexionIntegracion conexion, string accessToken, string mensajeId, bool esUltimoIntento, CancellationToken cancellationToken)
    {
        var sinArchivos = await conversacionRepositorio.ObtenerConArchivosSinGuardarAsync(mensajeId, cancellationToken);
        var sinTratar = await conversacionRepositorio.ObtenerConCorreoSinCompletarAsync(mensajeId, cancellationToken);
        if (sinArchivos is null && sinTratar is null)
            return null;

        Result<MensajeGraphDto> lectura;
        try
        {
            lectura = await graphClient.ObtenerMensajeAsync(accessToken, BuzonGraph.De(conexion), mensajeId, cancellationToken);
        }
        catch (Exception ex) when (esUltimoIntento && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "No se pudo volver a leer el mensaje {MensajeId} de la conexión {ConexionId}. {Diagnostico}",
                mensajeId, conexion.Id, DiagnosticoExcepcion.Describir(ex));
            return ResultadoLecturaPendiente;
        }

        if (lectura.EsFallido)
        {
            logger.LogWarning(
                "No se pudo volver a leer el mensaje {MensajeId} de la conexión {ConexionId} para completarlo ({CodigoError}).",
                mensajeId, conexion.Id, lectura.Error.Codigo);
            return lectura.Error.Codigo switch
            {
                CodigosErrorMicrosoft365.MensajeNoEncontrado => null,
                CodigosErrorMicrosoft365.BuzonNoEncontrado => ResultadoBuzonNoEncontrado,
                CodigosErrorMicrosoft365.MensajeIncompleto => ResultadoMensajeIncompleto,
                _ => esUltimoIntento ? ResultadoLecturaPendiente : ResultadoPorCompletar
            };
        }

        var archivos = sinArchivos is null
            ? Archivos.Todos
            : await CompletarArchivosAsync(sinArchivos.Value, lectura.Valor, accessToken, BuzonGraph.De(conexion), esUltimoIntento, cancellationToken);
        var tratado = sinTratar is null || await TerminarDeTratarAsync(sinTratar.Value, lectura.Valor, cancellationToken);
        return ResultadoDeCompletar(archivos, tratado, esUltimoIntento);
    }

    /// <summary>
    /// Se retira un aviso por cada archivo que se guarda sin retirar los de los archivos pendientes.
    /// La conversación renueva su versión si recibe alguno. Comparar una copia ya guardada no retira avisos.
    /// </summary>
    private async Task<Archivos> CompletarArchivosAsync(
        (Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos) porCompletar,
        MensajeGraphDto correo, string accessToken, BuzonGraph buzon, bool esUltimoIntento, CancellationToken cancellationToken)
    {
        var imagenesAntiguas = new Dictionary<GrupoAdjunto, int>();
        var (candidatos, copias, sinLeer) = await PorComprobarAsync(porCompletar.Mensaje, correo, imagenesAntiguas, cancellationToken);
        var (archivos, guardados) = await GuardarArchivosAsync(
            porCompletar.Mensaje, candidatos, correo, accessToken, buzon, esUltimoIntento, cancellationToken, copias, imagenesAntiguas);
        if (guardados > 0)
        {
            // No todo lo guardado faltaba al entrar: si alguien añadió un archivo al correo, el que sigue sin guardarse conserva su aviso.
            var pendientes = SinConstar(porCompletar.Mensaje, correo, imagenesAntiguas);
            conversacionRepositorio.RetirarAvisos(porCompletar.Avisos.Take(Math.Min(guardados, porCompletar.Avisos.Count - pendientes)));
            porCompletar.Conversacion.RegistrarArchivosCompletados();
        }

        if (sinLeer && archivos < Archivos.SeRepiten)
            return esUltimoIntento ? Archivos.Faltan : Archivos.SeRepiten;
        return archivos;
    }

    private async Task<bool> TerminarDeTratarAsync(
        (Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos) porCompletar,
        MensajeGraphDto correo, CancellationToken cancellationToken)
    {
        var (conversacion, mensaje, avisos) = porCompletar;
        var clasificacion = await clasificacionRuidoRepositorio.ObtenerPorMensajeIdAsync(mensaje.Id, cancellationToken);
        // Los que ya constan con ese papel, de este correo o de otro del hilo, no se repiten.
        var participantes = correo.Participantes
            .Where(p => !conversacion.Participantes.Any(c =>
                c.Rol == p.Rol && string.Equals(c.Email, p.Email?.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (!await TratarAsync(conversacion, mensaje, clasificacion, participantes, cancellationToken))
            return false;

        // Sin otra consulta: si fallara, lo hecho se guardaría con el aviso puesto y se repetiría.
        conversacionRepositorio.RetirarAvisos(avisos);
        return true;
    }

    // Una imagen citada por el cuerpo y la misma imagen adjunta tienen destinos distintos.
    private readonly record struct GrupoAdjunto(string Nombre, string Tipo, bool EnLinea);

    private static GrupoAdjunto GrupoDe(AdjuntoGraphDto archivo, string? cuerpoHtml)
    {
        var tipo = AdjuntoMensaje.NormalizarTipoContenidoRecibido(archivo.TipoContenido);
        return new(AdjuntoMensaje.NormalizarNombreArchivoRecibido(archivo.NombreArchivo).Trim(), tipo,
            tipo != AdjuntoMensaje.TipoContenidoPorDefecto && EsImagenEnLinea(archivo, cuerpoHtml));
    }

    private static GrupoAdjunto GrupoGuardado(AdjuntoMensaje archivo) =>
        new(archivo.NombreArchivo, archivo.TipoContenido, archivo.IsInline);

    /// <summary>
    /// Si solo consta parte de los homónimos, el tamaño no identifica la copia. Cada archivo
    /// guardado descuenta exactamente una aparición del mismo contenido, aunque cambie el orden
    /// de Graph. Se lee un flujo cada vez y solo se conservan las huellas durante este intento.
    /// </summary>
    private async Task<(List<AdjuntoGraphDto> Candidatos, Dictionary<(GrupoAdjunto Grupo, string Huella), int> Copias, bool SinLeer)>
        PorComprobarAsync(Mensaje guardado, MensajeGraphDto correo, Dictionary<GrupoAdjunto, int> imagenesAntiguas, CancellationToken ct)
    {
        var candidatos = new List<AdjuntoGraphDto>();
        var copias = new Dictionary<(GrupoAdjunto Grupo, string Huella), int>();
        var sinLeer = false;
        var guardados = guardado.Adjuntos.ToLookup(GrupoGuardado);
        var recibidos = correo.Adjuntos.ToLookup(a => GrupoDe(a, correo.CuerpoHtml));
        foreach (var grupo in recibidos)
        {
            var constan = guardados[grupo.Key];
            if (constan.Count() >= grupo.Count()) continue;

            // Una imagen antigua pudo guardarse sin la marca en línea. Solo comparar si no
            // hay un adjunto homónimo al que pertenezca la copia. Nunca cambiar su clasificación.
            var sinMarca = grupo.Key with { EnLinea = false };
            if (grupo.Key.EnLinea && !recibidos.Contains(sinMarca) && guardados.Contains(sinMarca))
            {
                // Un intento intermedio pudo guardar ya otra imagen en línea del mismo nombre.
                constan = constan.Concat(guardados[sinMarca]);
                imagenesAntiguas[grupo.Key] = 0;
            }

            try
            {
                foreach (var adjunto in constan)
                {
                    var huella = await LecturaAlmacenadaParaAnalisis.HuellaSha256Async(
                        almacenamiento, adjunto.ArchivoUrl, LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes, ct);
                    var clave = (GrupoGuardado(adjunto), huella);
                    copias[clave] = copias.GetValueOrDefault(clave) + 1;
                }
                candidatos.AddRange(grupo);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Sin todas las huellas no sabemos qué copia falta. Los otros grupos sí se pueden guardar.
                sinLeer = true;
                logger.LogWarning("No se pudieron comparar adjuntos del mensaje {MensajeId}. {Diagnostico}",
                    guardado.Id, DiagnosticoExcepcion.Describir(ex));
            }
        }

        return (candidatos, copias, sinLeer);
    }

    /// <summary>Cuántos archivos del correo no constan, también cuando no se sabe cuál de varios con el mismo nombre es.</summary>
    private static int SinConstar(Mensaje guardado, MensajeGraphDto correo, IReadOnlyDictionary<GrupoAdjunto, int> imagenesAntiguas)
    {
        var guardados = guardado.Adjuntos.ToLookup(GrupoGuardado);
        return correo.Adjuntos.GroupBy(a => GrupoDe(a, correo.CuerpoHtml))
            .Sum(grupo => Math.Max(0, grupo.Count() - guardados[grupo.Key].Count() - imagenesAntiguas.GetValueOrDefault(grupo.Key)));
    }

    /// <summary>
    /// Descarga y guarda archivos de un correo ya incorporado. Uno que falla no detiene a los demás ni impide que entre el mensaje:
    /// quien llama deja o conserva un aviso por cada uno que falta.
    /// </summary>
    private async Task<(Archivos Resultado, int Guardados)> GuardarArchivosAsync(
        Mensaje mensaje, IReadOnlyList<AdjuntoGraphDto> archivos, MensajeGraphDto correo, string accessToken, BuzonGraph buzon,
        bool esUltimoIntento, CancellationToken cancellationToken,
        Dictionary<(GrupoAdjunto Grupo, string Huella), int>? copias = null, Dictionary<GrupoAdjunto, int>? imagenesAntiguas = null)
    {
        var resultado = Archivos.Todos;
        var guardados = 0;
        foreach (var archivo in archivos)
        {
            var uno = await DescargarYGuardarAdjuntoAsync(
                mensaje, accessToken, buzon, correo, archivo, esUltimoIntento, copias, imagenesAntiguas, cancellationToken);
            if (uno == Archivos.Todos)
                guardados++;
            else if (uno > resultado)
                resultado = uno;
        }

        return (resultado == Archivos.SeRepiten && esUltimoIntento ? Archivos.Faltan : resultado, guardados);
    }

    private async Task<Archivos> DescargarYGuardarAdjuntoAsync(
        Mensaje mensaje, string accessToken, BuzonGraph buzon, MensajeGraphDto correo, AdjuntoGraphDto adjunto, bool esUltimoIntento,
        Dictionary<(GrupoAdjunto Grupo, string Huella), int>? copias, Dictionary<GrupoAdjunto, int>? imagenesAntiguas,
        CancellationToken cancellationToken)
    {
        if (adjunto.TamanoBytes > LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes)
        {
            logger.LogWarning(
                "Adjunto {AdjuntoId} del mensaje {MensajeId} omitido: {TamanoBytes} bytes supera el máximo de {Maximo}.",
                adjunto.AdjuntoExternoId, correo.MensajeExternoId, adjunto.TamanoBytes, LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes);
            return Archivos.Faltan;
        }

        // El almacén no es cosa de un archivo: si acaba de fallar, los demás esperan al siguiente intento sin descargarlos.
        if (_almacenFallo && !esUltimoIntento)
            return Archivos.SeRepiten;

        var leyendoDelBuzon = true;
        try
        {
            var contenidoResultado = await graphClient.ObtenerContenidoAdjuntoAsync(
                accessToken, buzon, correo.MensajeExternoId, adjunto.AdjuntoExternoId, cancellationToken);
            leyendoDelBuzon = false;
            if (contenidoResultado.EsFallido)
            {
                var codigoError = contenidoResultado.Error.Codigo;
                logger.LogWarning(
                    "No se pudo descargar el adjunto {AdjuntoId} del mensaje {MensajeId} ({CodigoError}).",
                    adjunto.AdjuntoExternoId, correo.MensajeExternoId, codigoError);
                return codigoError switch
                {
                    CodigosErrorMicrosoft365.AdjuntoNoDescargable or CodigosErrorMicrosoft365.AdjuntoDemasiadoGrande => Archivos.Faltan,
                    CodigosErrorMicrosoft365.BuzonNoEncontrado => Archivos.BuzonNoEncontrado,
                    _ => esUltimoIntento ? Archivos.LecturaPendiente : Archivos.SeRepiten
                };
            }

            var grupo = GrupoDe(adjunto, correo.CuerpoHtml);
            if (copias is { Count: > 0 })
            {
                var huella = Convert.ToHexString(SHA256.HashData(contenidoResultado.Valor));
                if (Descontar(grupo)) return Archivos.YaGuardado;

                // Las copias marcadas ya cuentan en SinConstar. Solo se añade una histórica
                // si se ha comprobado su contenido y no hay otro destino posible en el correo.
                if (imagenesAntiguas is not null && imagenesAntiguas.TryGetValue(grupo, out var cantidad)
                    && Descontar(grupo with { EnLinea = false }))
                {
                    imagenesAntiguas[grupo] = cantidad + 1;
                    return Archivos.YaGuardado;
                }

                bool Descontar(GrupoAdjunto origen)
                {
                    var clave = (origen, huella);
                    if (!copias.TryGetValue(clave, out var restantes)) return false;
                    if (restantes == 1) copias.Remove(clave);
                    else copias[clave] = restantes - 1;
                    return true;
                }
            }

            // El nombre y el tipo los pone quien envía: se normalizan, porque rechazarlos aquí perdería el archivo. Si es la imagen
            // del cuerpo se decide con el tipo tal como llegó: normalizarlo antes podría esconder un documento mal declarado.
            var nombreArchivo = AdjuntoMensaje.NormalizarNombreArchivoRecibido(adjunto.NombreArchivo);
            var tamano = adjunto.TamanoBytes >= 0 ? adjunto.TamanoBytes : contenidoResultado.Valor.LongLength;
            string archivoUrl;
            try
            {
                using var flujo = new MemoryStream(contenidoResultado.Valor);
                archivoUrl = await almacenamiento.GuardarAsync(flujo, nombreArchivo, cancellationToken);
            }
            catch
            {
                _almacenFallo = true;
                throw;
            }

            _archivosGuardados.Add(archivoUrl);
            // La hora de ingesta mide la ventana de la lectura por Vega (DN-K), no la fecha de envío del correo: un archivo que llega en
            // un reintento se lee igual que los primeros. Una imagen en línea se guarda igual que las demás: la lista, el reparto y la
            // lectura Vega en segundo plano la dejan fuera, pero un DNI pegado se reparte desde su adjunto y Vega lo lee a demanda.
            mensaje.AgregarAdjunto(nombreArchivo, grupo.Tipo, tamano, archivoUrl, grupo.EnLinea).RegistrarIngesta(DateTime.UtcNow);
            return Archivos.Todos;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "No se pudo descargar o guardar el adjunto {AdjuntoId} del mensaje {MensajeId}. {Diagnostico}",
                adjunto.AdjuntoExternoId, correo.MensajeExternoId, DiagnosticoExcepcion.Describir(ex));
            return leyendoDelBuzon && esUltimoIntento ? Archivos.LecturaPendiente : Archivos.SeRepiten;
        }
    }

    /// <summary>
    /// Imagen del cuerpo del correo (la firma, una captura pegada). Solo lo es si se cumplen las tres a la vez: Graph la marca
    /// con <c>isInline</c>, es una imagen (<c>image/*</c>) y el HTML del cuerpo del mismo mensaje cita su <c>contentId</c> como
    /// <c>cid:</c>. Ante la duda cuenta como adjunto, porque esconder un archivo real lo dejaría fuera de la lista y del reparto:
    /// Graph marca en línea un PDF de un correo en RTF o enviado con disposición inline, y las fotos del iPhone llegan con
    /// <c>isInline</c> sin que el cuerpo las cite. Sin <c>contentId</c> o sin cuerpo, tampoco es en línea.
    /// </summary>
    internal static bool EsImagenEnLinea(AdjuntoGraphDto adjunto, string? cuerpoHtml) =>
        adjunto.IsInline
        && adjunto.TipoContenido.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        && CuerpoCitaContentId(cuerpoHtml, adjunto.ContentId);

    /// <summary>
    /// El cuerpo contiene <c>cid:&lt;contentId&gt;</c>. El <c>contentId</c> se compara sin los ángulos <c>&lt;</c> <c>&gt;</c> y sin
    /// distinguir mayúsculas. La cita acaba donde acaba el identificador: <c>cid:image001</c> no cita a <c>image0012</c>.
    /// Y empieza donde empieza una palabra: en <c>acid:logo</c> o <c>x-cid:logo</c> el <c>cid:</c> es parte de otro identificador y no cita a <c>logo</c>.
    /// </summary>
    private static bool CuerpoCitaContentId(string? cuerpoHtml, string? contentId)
    {
        if (string.IsNullOrWhiteSpace(cuerpoHtml) || contentId is null)
            return false;

        var id = contentId.Trim().Trim('<', '>').Trim();
        if (id.Length == 0)
            return false;

        var cita = "cid:" + id;
        var desde = 0;
        while (desde <= cuerpoHtml.Length - cita.Length)
        {
            var posicion = cuerpoHtml.IndexOf(cita, desde, StringComparison.OrdinalIgnoreCase);
            if (posicion < 0)
                return false;

            // «cid:» ha de empezar una palabra: en «acid:logo» o «x-cid:logo» no es el esquema cid, y se sigue buscando.
            var empiezaCita = posicion == 0 || !EsCaracterDeIdentificadorPrevio(cuerpoHtml[posicion - 1]);
            var fin = posicion + cita.Length;
            if (empiezaCita && (fin == cuerpoHtml.Length || !EsCaracterDeIdentificador(cuerpoHtml[fin])))
                return true;

            desde = posicion + 1;
        }

        return false;
    }

    // Carácter que, justo antes de «cid:», lo vuelve parte de otro identificador (acid:, x-cid:): ahí no hay cita.
    private static bool EsCaracterDeIdentificadorPrevio(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':';

    // Un Content-ID admite casi cualquier signo de RFC 5322 (image001.png@01D9..., logo=v2, a/b): la cita solo acaba en un
    // terminador explícito de HTML o CSS (comilla, espacio, paréntesis, ángulo, punto y coma, coma, & de una entidad). Cualquier
    // otro carácter sigue siendo del identificador, y en la duda el adjunto no es en línea.
    private static bool EsCaracterDeIdentificador(char c) => !(char.IsWhiteSpace(c) || c is '"' or '\'' or ')' or '<' or '>' or ';' or ',' or '&' or '\\');
}
