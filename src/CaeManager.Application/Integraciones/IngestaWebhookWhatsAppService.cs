using System.Runtime.CompilerServices;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// Consume la cola de <see cref="EventoWebhook"/> del proveedor WhatsApp —
/// invocado desde <c>IngestaWebhookWhatsAppHostedService</c>, nunca desde el
/// endpoint HTTP (§ 6.4). Clase servicio y no Command por el mismo criterio
/// documentado en <see cref="IngestaWebhookService"/>.
///
/// Enrutamiento híbrido de conversaciones nuevas (decisión 2026-08-04):
/// 1) teléfono→Cliente vía <see cref="ContactoWhatsApp"/> (catálogo
///    autoalimentado) → Gestor CAE de referencia del Cliente empresarial
///    (Cliente.EjecutivoUsuarioId);
/// 2) si no, el modo de la línea: GestorFijo → su comercial dueño;
///    PoolInbound → el miembro con menos conversaciones WhatsApp
///    abiertas/pendientes asignadas (reparto equitativo por carga);
/// 3) si tras eso el Cliente sigue sin identificarse y la línea tiene
///    MensajeAutoTriage, se envía el auto-mensaje pidiendo cliente y motivo
///    (gratis: el entrante acaba de abrir la ventana de 24 h) y la
///    conversación queda en la cola de triage (ClienteId null). Decide el
///    mensaje que abre la conversación: si llega con más de 24 h, no se envía.
/// En 1) y 2) solo se asigna a quien puede atender al Cliente empresarial de
/// la conversación (<see cref="ResponsableBuzonElegible"/>, la misma regla
/// que el correo) o, si no se conoce, ver la cola de triaje: quien no puede
/// se descarta, se sigue con el siguiente y, si no queda nadie, la
/// conversación queda sin asignar. Se elige antes de descargar y analizar el
/// mensaje y se vuelve a comprobar al guardar, en la misma transacción y
/// reteniendo lo que da acceso a esa cuenta (<see cref="ElegibilidadRetenida"/>).
/// Si no se puede comprobar, el evento se reintenta. En el último intento la conversación entra sin asignar,
/// se deja constancia y se sigue procesando el mensaje completo.
///
/// Devuelve los avisos de mensaje nuevo y los anota para que el consumidor
/// los publique tras confirmar la escritura, incluso si se perdió la respuesta
/// del COMMIT. La ingesta no conoce a los suscriptores (§ 6.5).
/// </summary>
public class IngestaWebhookWhatsAppService(
    IConexionIntegracionRepository conexionRepositorio,
    ILineaWhatsAppRepository lineaRepositorio,
    IConversacionRepository conversacionRepositorio,
    IContactoWhatsAppRepository contactoRepositorio,
    IEmpresaRepository empresaRepositorio,
    IWhatsAppCloudApiClient whatsAppClient,
    IFileStorageService almacenamiento,
    IUnitOfWork unitOfWork,
    CaeManager.Application.Comunicaciones.Deteccion.IAlertaCriticaService alertaCritica,
    ILogger<IngestaWebhookWhatsAppService> logger,
    IIntencionConversacionService intenciones,
    IDescarteCambiosPendientes descarteCambios,
    IEventoWebhookRepository eventoRepositorio,
    ResponsableBuzonElegible elegibilidadResponsable,
    ElegibilidadRetenida elegibilidadRetenida,
    ITransaccionDeComando transaccion)
{
    /// <summary>Uno para registrar la respuesta automática y otro, con la conversación recién leída, por si alguien la cambió.</summary>
    private const int MaximoRegistrosDeLaRespuesta = 2;

    private const string FalloDeLaIngesta = "No se pudo procesar el evento de webhook de WhatsApp.";

    /// <summary>Cuánto se intenta de un mensaje. En el último intento se renuncia por pasos: buscar un caso crítico es lo último.</summary>
    private enum Alcance { Entero, SinAdjuntoNiRespuesta, SoloElMensaje }

    private readonly List<string> _archivosGuardados = [];
    private readonly List<MensajeWhatsAppRecibidoEvent> _avisosPorGuardar = [];
    private readonly List<MensajeWhatsAppRecibidoEvent> _avisosGuardados = [];
    private readonly List<Exception> _fallosDeGuardadosPrevios = [];
    private readonly List<AsignacionPorConfirmar> _asignacionesPorConfirmar = [];

    /// <summary>Las que abre este evento y aún no se han guardado: la base todavía no las devuelve por su teléfono.</summary>
    private readonly List<Conversacion> _nuevasPorGuardar = [];

    /// <summary>El último guardado se deshizo sin llegar a saber quién puede atender una conversación nueva.</summary>
    private bool _asignacionSinComprobar;

    /// <summary>El último guardado previo al final llegó a enviarse: si falla, puede no saberse si se confirmó.</summary>
    private bool _guardadoEnviado;

    /// <summary>
    /// Claves exclusivas de este intento, incluidas las que pudieron quedar referenciadas en un guardado
    /// previo al final. La compensación comprueba las referencias confirmadas antes de borrar
    /// y avisa cuando conserva archivos porque no puede decidir el borrado.
    /// </summary>
    public IReadOnlyList<string> ArchivosGuardados => _archivosGuardados;

    /// <summary>
    /// En ESTE <see cref="ProcesarAsync"/> se pidió a Meta enviar la respuesta automática de triaje, saliera o no. Un envío no se
    /// deshace: el llamador no repite enseguida la ingesta aunque su guardado choque.
    /// </summary>
    public bool RespuestaAutomaticaIntentada { get; private set; }

    public ISalidasWhatsApp? Salidas { private get; set; }

    /// <summary>
    /// Avisos de los mensajes que ya constan por un guardado previo al final. Se publican pase lo que pase después: al retomar
    /// el evento esos mensajes se saltan por su wamid. <see cref="ProcesarAsync"/> los incluye en lo que devuelve.
    /// </summary>
    public IReadOnlyList<MensajeWhatsAppRecibidoEvent> AvisosGuardados => _avisosGuardados;

    /// <summary>Los fallos de los guardados previos al final: de alguno puede no saberse si llegó a confirmarse.</summary>
    public IReadOnlyList<Exception> FallosDeGuardadosPrevios => _fallosDeGuardadosPrevios;

    /// <summary>Quien la llama repetirá la ingesta entera si un guardado previo al final choca con un cambio simultáneo.</summary>
    public bool SeRepiteSiChoca { get; set; }

    /// <summary>
    /// Si <paramref name="fallo"/>, que sale de <see cref="ProcesarAsync"/> sin anotarse en el evento, es de los que se repiten.
    /// Como al chocar el guardado final, no lo es si ya se intentó la respuesta automática.
    /// </summary>
    public bool EsChoqueRepetible(Exception fallo) =>
        SeRepiteSiChoca && !RespuestaAutomaticaIntentada
        && fallo is DbUpdateConcurrencyException && _fallosDeGuardadosPrevios.Contains(fallo);

    public async Task<IReadOnlyList<MensajeWhatsAppRecibidoEvent>> ProcesarAsync(
        EventoWebhook evento, CancellationToken cancellationToken)
    {
        _avisosPorGuardar.Clear();
        _avisosGuardados.Clear();
        _asignacionesPorConfirmar.Clear();
        _nuevasPorGuardar.Clear();
        try
        {
            if (await IngerirNotificacionAsync(evento, cancellationToken))
            {
                // El guardado final es de quien llama y no comprueba nada: una asignación nueva se confirma aquí.
                if (_asignacionesPorConfirmar.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await GuardarLoIngeridoAsync(evento);
                }
                evento.MarcarProcesado();
            }
            else
                evento.RegistrarFallo(FalloDeLaIngesta);
            return [.. _avisosGuardados, .. _avisosPorGuardar];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Apagado cooperativo, no un fallo de ingesta — ver
            // IngestaWebhookService.ProcesarAsync para el mismo razonamiento.
            throw;
        }
        catch (Exception ex) when (!EsChoqueRepetible(ex))
        {
            logger.LogWarning("Fallo procesando el evento de webhook de WhatsApp {EventoId} (intento {Intento}). {Diagnostico}",
                evento.Id, evento.Intentos + 1, DiagnosticoExcepcion.Describir(ex));
            // Un mensaje a medias guardado con su wamid no se completaría nunca: el reintento lo saltaría.
            SoltarLoNoGuardado(evento);
            evento.RegistrarFallo(FalloDeLaIngesta);
            return _avisosGuardados;
        }
    }

    private void SoltarLoNoGuardado(EventoWebhook evento)
    {
        descarteCambios.DescartarCambiosPendientes();
        eventoRepositorio.VolverASeguir(evento);
        _avisosPorGuardar.Clear();
        _asignacionesPorConfirmar.Clear();
        _nuevasPorGuardar.Clear();
    }

    /// <summary>Un guardado previo al final. No atiende al apagado: lo que confirma tiene que constar también aquí.</summary>
    private async Task GuardarLoIngeridoAsync(EventoWebhook evento)
    {
        _guardadoEnviado = false;
        try
        {
            if (_asignacionesPorConfirmar.Count == 0)
            {
                _guardadoEnviado = true;
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
            }
            else
                await GuardarConfirmandoLasAsignacionesAsync(evento);
        }
        catch (Exception ex)
        {
            // Lo que no llegó a enviarse no pudo confirmarse: consta como rechazo cierto, y la compensación borra sus archivos.
            _fallosDeGuardadosPrevios.Add(_guardadoEnviado || ex is DbUpdateConcurrencyException
                ? ex
                : new DbUpdateConcurrencyException("El guardado de la ingesta no llegó a enviarse.", ex));
            throw;
        }

        _avisosGuardados.AddRange(_avisosPorGuardar);
        _avisosPorGuardar.Clear();
        _asignacionesPorConfirmar.Clear();
        _nuevasPorGuardar.Clear();
    }

    /// <summary>
    /// Guarda las conversaciones nuevas con la asignación comprobada en la misma transacción. Entre elegir a alguien y guardar
    /// se descarga y se analiza el mensaje: si mientras tanto dejó de poder atenderla, se elige a otra persona de la línea o a
    /// nadie. Si alguien está cambiando ese acceso, o el guardado se deshizo por un corte, sale como un choque con un cambio
    /// simultáneo: la transacción vacía el contexto, así que hay que repetir la ingesta y no solo el guardado.
    /// </summary>
    private async Task GuardarConfirmandoLasAsignacionesAsync(EventoWebhook evento)
    {
        Result resultado;
        try
        {
            resultado = await transaccion.EjecutarConRecuperacionAsync(ConfirmarYGuardarAsync, CancellationToken.None);
        }
        catch (InvalidOperationException ex) when (!_guardadoEnviado && !conversacionRepositorio.HayCambiosPendientes())
        {
            // El corte llegó antes de empezar: la transacción vació el contexto y no vuelve a llamar. Es el mismo choque.
            throw new DbUpdateConcurrencyException("El guardado de la ingesta se deshizo y hay que repetirla.", ex);
        }

        if (resultado.EsFallido)
            throw new DbUpdateConcurrencyException("Alguien está cambiando el acceso de quien iba a atender la conversación.");

        // Si se perdió la respuesta del COMMIT y se supo después que sí se guardó, el contexto quedó vacío: sin esto, el estado
        // del evento no se guardaría.
        eventoRepositorio.VolverASeguir(evento);

        async Task<Result> ConfirmarYGuardarAsync(CancellationToken ct)
        {
            // Las conversaciones nuevas están siempre sin guardar: si no queda nada pendiente, el contexto ya se vació.
            if (!conversacionRepositorio.HayCambiosPendientes())
                throw new DbUpdateConcurrencyException("El guardado de la ingesta se deshizo y hay que repetirla.");

            _asignacionSinComprobar = true;
            foreach (var pendiente in _asignacionesPorConfirmar)
            {
                var elegido = await ElegirReteniendoAsync(pendiente, ct);
                if (elegido.EsFallido)
                    return elegido;
                pendiente.Conversacion.Asignar(elegido.Valor);
            }
            _asignacionSinComprobar = false;

            _guardadoEnviado = true;
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }
    }

    /// <summary>Empieza por quien ya se eligió; solo si ya no puede se vuelve a preguntar por los demás.</summary>
    private async Task<Result<Guid?>> ElegirReteniendoAsync(AsignacionPorConfirmar pendiente, CancellationToken cancellationToken)
    {
        var elegido = await PuedeAtenderlaAsync(pendiente.Elegido);
        if (elegido.EsFallido || elegido.Valor)
            return elegido.EsFallido ? Result.Fallo<Guid?>(elegido.Error) : pendiente.Elegido;

        await foreach (var usuarioId in CandidatosAsync(pendiente.GestorDeReferencia, pendiente.Linea, cancellationToken))
        {
            if (usuarioId == pendiente.Elegido)
                continue;

            var siguiente = await PuedeAtenderlaAsync(usuarioId);
            if (siguiente.EsFallido)
                return Result.Fallo<Guid?>(siguiente.Error);
            if (siguiente.Valor)
                return usuarioId;
        }

        return Result.Exito<Guid?>(null);

        async Task<Result<bool>> PuedeAtenderlaAsync(Guid usuarioId)
        {
            var motivo = await elegibilidadRetenida.EvaluarParaClienteEmpresarialAsync(
                usuarioId, pendiente.Conversacion.ClienteId, cancellationToken);
            if (motivo.EsFallido)
                return Result.Fallo<bool>(motivo.Error);
            if (motivo.Valor is { } noPuede)
                AvisarDescarte(pendiente.Linea, usuarioId, noPuede);
            return motivo.Valor is null;
        }
    }

    private void AvisarDescarte(LineaWhatsApp linea, Guid usuarioId, MotivoResponsableNoElegible motivo) =>
        logger.LogWarning(
            "La conversación nueva de la conexión {ConexionId} no se asigna a {UsuarioId}: no puede atenderla ({Motivo}).",
            linea.ConexionIntegracionId, usuarioId, motivo);

    /// <summary>Devuelve si se ingirieron enteros todos los mensajes.</summary>
    private async Task<bool> IngerirNotificacionAsync(
        EventoWebhook evento, CancellationToken cancellationToken)
    {
        var conexion = await conexionRepositorio.ObtenerPorIdAsync(evento.ConexionIntegracionId, cancellationToken);
        if (conexion is null || conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return true; // la línea se deshabilitó entre medias — se descarta sin reintentar.

        var linea = await lineaRepositorio.ObtenerPorConexionAsync(conexion.Id, cancellationToken);
        if (linea is null)
            return true;

        var notificacion = whatsAppClient.ExtraerNotificacion(evento.PayloadCrudo, linea.PhoneNumberId);

        var enteros = true;
        var esElUltimoIntento = evento.Intentos + 1 >= EventoWebhook.MaximoIntentos;
        foreach (var mensaje in notificacion.Mensajes)
        {
            if (evento.Intentos == 0)
            {
                await IngerirMensajeAsync(evento, conexion, linea, mensaje, Alcance.Entero, cancellationToken);
                continue;
            }

            // Este evento ya falló: cada mensaje se guarda por separado, para que uno que falle siempre no se lleve a los demás
            // cuando el evento se descarte. Y en el último intento, del que falla se guarda lo que se pueda: con su wamid ya
            // guardado nadie volverá a mirarlo, así que solo se deja de buscar en él un caso crítico si tampoco así se guarda.
            if (await GuardarAsync(mensaje, Alcance.Entero))
                continue;

            enteros = false;
            if (esElUltimoIntento && !await GuardarAsync(mensaje, Alcance.SinAdjuntoNiRespuesta))
                await GuardarAsync(mensaje, Alcance.SoloElMensaje);
        }

        foreach (var estado in notificacion.Estados)
            await AplicarEstadoAsync(conexion.Id, estado, cancellationToken);

        return enteros;

        // Si en el último intento lo que falla es saber quién puede atenderla, entra igual y sin asignar.
        async Task<bool> GuardarAsync(MensajeEntranteWhatsAppDto mensaje, Alcance alcance) =>
            await IngerirYGuardarAsync(evento, conexion, linea, mensaje, alcance, cancellationToken)
            || (esElUltimoIntento && _asignacionSinComprobar
                && await IngerirYGuardarAsync(evento, conexion, linea, mensaje, alcance, cancellationToken, sinAsignar: true));
    }

    /// <summary>Si el mensaje falla, descarta solo lo suyo y devuelve false. Un apagado y un choque que se repite salen.</summary>
    private async Task<bool> IngerirYGuardarAsync(
        EventoWebhook evento, ConexionIntegracion conexion, LineaWhatsApp linea, MensajeEntranteWhatsAppDto mensaje,
        Alcance alcance, CancellationToken cancellationToken, bool sinAsignar = false)
    {
        _asignacionSinComprobar = false;
        try
        {
            await IngerirMensajeAsync(evento, conexion, linea, mensaje, alcance, cancellationToken, sinAsignar);
            if (_avisosPorGuardar.Count > 0)
            {
                var conversacionId = _avisosPorGuardar[^1].ConversacionId;
                await GuardarLoIngeridoAsync(evento);
                AnotarLoOmitido(evento, conversacionId, mensaje, alcance);
            }
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !EsChoqueRepetible(ex))
        {
            logger.LogWarning("Fallo ingiriendo un mensaje del evento de webhook de WhatsApp {EventoId} (intento {Intento}); se sigue con los demás. {Diagnostico}",
                evento.Id, evento.Intentos + 1, DiagnosticoExcepcion.Describir(ex));
            SoltarLoNoGuardado(evento);
            return false;
        }
    }

    /// <summary>A lo que se renunció para guardar el mensaje en el último intento: nadie más lo hará ya.</summary>
    private void AnotarLoOmitido(
        EventoWebhook evento, Guid conversacionId, MensajeEntranteWhatsAppDto mensaje, Alcance alcance)
    {
        if (alcance == Alcance.Entero)
            return;

        var omitido = mensaje.MediaId is null ? "sin respuesta automática" : "sin su adjunto ni respuesta automática";
        if (alcance == Alcance.SinAdjuntoNiRespuesta)
            logger.LogWarning("Un mensaje del evento de webhook de WhatsApp {EventoId} se guardó {Omitido} en la conversación {ConversacionId}: era el último intento.",
                evento.Id, omitido, conversacionId);
        else
            logger.LogError("Un mensaje del evento de webhook de WhatsApp {EventoId} se guardó {Omitido} en la conversación {ConversacionId}: era el último intento. Tampoco se buscó en él un caso crítico: hay que leerlo.",
                evento.Id, omitido, conversacionId);
    }

    /// <summary>
    /// Un mensaje duplicado se descarta; de los demás queda su aviso. Según <paramref name="alcance"/>, no se descarga su
    /// adjunto ni se responde, o tampoco se busca nada en él.
    /// </summary>
    private async Task IngerirMensajeAsync(
        EventoWebhook evento, ConexionIntegracion conexion, LineaWhatsApp linea, MensajeEntranteWhatsAppDto mensaje,
        Alcance alcance, CancellationToken cancellationToken, bool sinAsignar = false)
    {
        // Meta reintenta webhooks agresivamente — el wamid es la clave de
        // idempotencia (índice único {TenantId, MensajeExternoId}).
        if (await conversacionRepositorio.ExisteMensajeExternoAsync(conexion.Id, mensaje.Wamid, cancellationToken))
            return;

        var conversacion = await conversacionRepositorio.ObtenerAbiertaPorTelefonoAsync(
            conexion.Id, mensaje.Telefono, cancellationToken)
            ?? _nuevasPorGuardar.FirstOrDefault(c => c.TelefonoContacto == mensaje.Telefono);

        var esNueva = conversacion is null;
        if (conversacion is null)
        {
            var destino = await ResolverAsignacionAsync(evento, conexion, linea, mensaje.Telefono, sinAsignar, cancellationToken);
            conversacion = Conversacion.CrearWhatsApp(
                mensaje.Telefono, conexion.Id, destino.ClienteEmpresarialId, destino.EjecutivoId);
            conversacionRepositorio.Agregar(conversacion);
            _nuevasPorGuardar.Add(conversacion);
            if (destino.EjecutivoId is { } elegido)
                _asignacionesPorConfirmar.Add(new AsignacionPorConfirmar(conversacion, elegido, destino.GestorDeReferencia, linea));
        }

        var mensajeCreado = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, conversacion.Canal, mensaje.Telefono, CuerpoParaPersistir(mensaje), mensaje.FechaUtc, mensaje.Wamid);

        if (alcance != Alcance.SoloElMensaje)
        {
            await alertaCritica.ProcesarAsync(mensajeCreado, cancellationToken);
            await intenciones.ProcesarAsync(conversacion, cancellationToken);
        }

        if (alcance == Alcance.Entero && mensaje.MediaId is not null)
            await DescargarYGuardarMediaAsync(evento, linea, mensajeCreado, mensaje, cancellationToken);

        Salidas?.RegistrarAviso(mensajeCreado.Id, conversacion.Id);
        _avisosPorGuardar.Add(new MensajeWhatsAppRecibidoEvent(evento.TenantId, conversacion.Id));

        if (alcance == Alcance.Entero && esNueva && AdmiteTriaje(conversacion) && linea.MensajeAutoTriage is { } autoMensaje)
        {
            // La misma regla que la respuesta de una persona: un aviso que llega con mucho retraso ya no se puede contestar.
            if (!conversacion.VentanaServicioAbierta(DateTime.UtcNow))
            {
                logger.LogInformation(
                    "No se envía la respuesta automática de la conversación {ConversacionId}: el mensaje tiene más de 24 horas.",
                    conversacion.Id);
                return;
            }

            // Persistir el entrante (con su wamid) ANTES de enviar el
            // auto-triage (auditoría módulo 6): el guardado real del evento
            // llega más tarde, en el hosted service. Si el envío externo
            // sale bien pero ese guardado final falla, el evento vuelve a
            // "Pendiente" y se reintenta desde cero — sin este punto de
            // guardado intermedio, ExisteMensajeExternoAsync no vería nada
            // persistido y el reintento dispararía el auto-mensaje real por
            // segunda vez.
            //
            // La intención se guarda con el entrante. A partir de la reserva
            // ya no se puede repetir el envío, ni siquiera tras un apagado.
            cancellationToken.ThrowIfCancellationRequested();
            var intento = Salidas?.RegistrarTriaje(mensajeCreado.Id, conversacion.Id);
            await GuardarLoIngeridoAsync(evento);
            if (intento is null || await intento.ReservarAsync())
                await EnviarAutoTriageAsync(evento, linea, conversacion, autoMensaje, intento);
        }
    }

    private sealed record DestinoAsignacion(Guid? ClienteEmpresarialId, Guid? EjecutivoId, Guid? GestorDeReferencia = null);

    /// <summary>Una conversación nueva sin guardar, con quien se eligió al empezar a ingerir su mensaje.</summary>
    private sealed record AsignacionPorConfirmar(
        Conversacion Conversacion, Guid Elegido, Guid? GestorDeReferencia, LineaWhatsApp Linea);

    private async Task<DestinoAsignacion> ResolverAsignacionAsync(
        EventoWebhook evento, ConexionIntegracion conexion, LineaWhatsApp linea, string telefono,
        bool sinAsignar, CancellationToken cancellationToken)
    {
        // Leg 2: si el contacto es desconocido, el ClienteId de la conexión
        // (línea dedicada a un cliente, § 12.2) resuelve el cliente y el modo
        // de la línea decide quién la atiende.
        var clienteEmpresarial = conexion.ClienteId;
        Guid? gestorDeReferencia = null;

        // Leg 1: el teléfono ya se resolvió alguna vez contra un Cliente →
        // directo al Gestor CAE de referencia de ese Cliente empresarial.
        var contacto = await contactoRepositorio.ObtenerPorTelefonoAsync(telefono, cancellationToken);
        if (contacto is not null)
        {
            var cliente = await empresaRepositorio.ObtenerPorIdAsync(contacto.ClienteId, cancellationToken);
            if (cliente is not null)
                (clienteEmpresarial, gestorDeReferencia) = (cliente.Id, cliente.EjecutivoUsuarioId);
        }

        if (sinAsignar)
        {
            logger.LogError(
                "No se pudo confirmar quién puede atender la conversación nueva de la conexión {ConexionId} (evento {EventoId}): entra sin asignar porque es el último intento.",
                linea.ConexionIntegracionId, evento.Id);
            return new DestinoAsignacion(clienteEmpresarial, null);
        }

        try
        {
            await foreach (var usuarioId in CandidatosAsync(gestorDeReferencia, linea, cancellationToken))
            {
                var motivo = await elegibilidadResponsable.EvaluarParaClienteEmpresarialAsync(
                    usuarioId, clienteEmpresarial, cancellationToken);
                if (motivo is null)
                    return new DestinoAsignacion(clienteEmpresarial, usuarioId, gestorDeReferencia);

                AvisarDescarte(linea, usuarioId, motivo.Value);
            }
        }
        catch (Exception ex) when (evento.Intentos + 1 >= EventoWebhook.MaximoIntentos && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "No se pudo comprobar quién puede atender la conversación nueva de la conexión {ConexionId} (evento {EventoId}): entra sin asignar porque es el último intento. {Diagnostico}",
                linea.ConexionIntegracionId, evento.Id, DiagnosticoExcepcion.Describir(ex));
        }

        return new DestinoAsignacion(clienteEmpresarial, null);
    }

    /// <summary>Solo se consulta la carga del grupo si la conversación sigue sin asignar tras evaluar la referencia.</summary>
    private async IAsyncEnumerable<Guid> CandidatosAsync(
        Guid? gestorDeReferencia, LineaWhatsApp linea, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (gestorDeReferencia is { } referencia)
            yield return referencia;

        if (linea.Modo == ModoAsignacionLinea.GestorFijo)
        {
            if (linea.ComercialAsignadoId is { } fijoId)
                yield return fijoId;
            yield break;
        }

        var miembros = linea.MiembrosPool.Select(m => m.UsuarioId).ToList();
        if (miembros.Count == 0)
        {
            logger.LogWarning("La línea {LineaId} está en modo pool sin miembros — la conversación queda sin asignar.", linea.Id);
            yield break;
        }

        // Reparto equitativo por carga: el miembro con menos conversaciones
        // WhatsApp vivas asignadas; empate → orden estable por Id. Se pregunta en ese orden y solo hasta el primero que puede.
        var cargas = await conversacionRepositorio.ContarWhatsAppVivasPorEjecutivoAsync(miembros, cancellationToken);
        // Las que este mismo evento acaba de asignar aún no están en la base.
        var sinGuardar = _asignacionesPorConfirmar.ToLookup(a => a.Conversacion.EjecutivoAsignadoId);
        foreach (var miembroId in miembros.OrderBy(m => cargas.GetValueOrDefault(m, 0) + sinGuardar[m].Count()).ThenBy(m => m))
            yield return miembroId;
    }

    /// <summary>
    /// Mensaje exige cuerpo no vacío — los tipos sin texto persisten un placeholder para no perder el hilo (ni la ventana de 24 h).
    /// El carácter nulo se sustituye: PostgreSQL no lo admite en un texto y rechazaría el mensaje entero.
    /// </summary>
    private static string CuerpoParaPersistir(MensajeEntranteWhatsAppDto mensaje) =>
        (string.IsNullOrWhiteSpace(mensaje.Texto) ? CuerpoSinTexto(mensaje) : mensaje.Texto).Replace('\0', '\uFFFD');

    private static string CuerpoSinTexto(MensajeEntranteWhatsAppDto mensaje)
    {
        return mensaje.Tipo switch
        {
            "image" => "[Imagen]",
            "document" => $"[Documento{(string.IsNullOrWhiteSpace(mensaje.NombreArchivo) ? null : $": {mensaje.NombreArchivo}")}]",
            _ => $"[Contenido no soportado: {mensaje.Tipo}]",
        };
    }

    /// <summary>Mejor esfuerzo — un media que falla no pierde el mensaje (ya persistido con su placeholder/caption).</summary>
    private async Task DescargarYGuardarMediaAsync(
        EventoWebhook evento, LineaWhatsApp linea, Mensaje mensajeCreado, MensajeEntranteWhatsAppDto mensaje,
        CancellationToken cancellationToken)
    {
        var descarga = await whatsAppClient.DescargarMediaAsync(linea.TokenAcceso, mensaje.MediaId!, cancellationToken);
        if (descarga.EsFallido)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // El Id propio lleva al mensaje guardado. Si el fallo es de los que se repiten, ese Id no llega a guardarse: queda el evento.
            logger.LogWarning("No se pudo descargar el adjunto {MediaId} del mensaje {MensajeId} del evento {EventoId} ({CodigoError}).",
                mensaje.MediaId, mensajeCreado.Id, evento.Id, descarga.Error.Codigo);
            if (CodigosErrorWhatsApp.EsDescargaReintentable(descarga.Error))
                throw new InvalidOperationException(FalloDeLaIngesta);

            return;
        }

        // El nombre y el tipo los pone quien envía: se normalizan, porque rechazarlos aquí perdería el archivo. En blanco
        // cuentan como ausentes.
        var nombreArchivo = AdjuntoMensaje.NormalizarNombreArchivoRecibido(
            string.IsNullOrWhiteSpace(mensaje.NombreArchivo)
                ? $"whatsapp-{mensaje.Tipo}-{DateTime.UtcNow:yyyyMMddHHmmss}{ExtensionPorMime(descarga.Valor.TipoContenido)}"
                : mensaje.NombreArchivo);
        // Si el tipo del mensaje falta o no se puede guardar, el de la descarga.
        var tipoContenido = AdjuntoMensaje.NormalizarTipoContenidoRecibido(mensaje.TipoContenido, descarga.Valor.TipoContenido);

        using var flujo = new MemoryStream(descarga.Valor.Contenido);
        var archivoUrl = await almacenamiento.GuardarAsync(flujo, nombreArchivo, cancellationToken);
        _archivosGuardados.Add(archivoUrl);
        // La hora de ingesta mide la ventana de la lectura por Vega (DN-K), no la fecha del mensaje de WhatsApp.
        mensajeCreado.AgregarAdjunto(
                nombreArchivo, tipoContenido, descarga.Valor.Contenido.LongLength, archivoUrl)
            .RegistrarIngesta(DateTime.UtcNow);
    }

    private static string ExtensionPorMime(string mime) => mime switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        "application/pdf" => ".pdf",
        _ => string.Empty,
    };

    private static bool AdmiteTriaje(Conversacion conversacion) => conversacion.ClienteId is null;

    /// <summary>En un ámbito nuevo. La ventana la abre el mensaje original, nunca uno posterior del mismo teléfono.</summary>
    public async Task RecuperarTriajeAsync(Guid conexionId, Guid conversacionId, Guid mensajeId, IIntentoSalidaIngesta intento)
    {
        var conexion = await conexionRepositorio.ObtenerPorIdAsync(conexionId, CancellationToken.None);
        if (conexion is not { Proveedor: ProveedorIntegracion.WhatsApp, Estado: EstadoConexionIntegracion.Habilitada })
            return;

        var linea = await lineaRepositorio.ObtenerPorConexionAsync(conexionId, CancellationToken.None);
        if (linea?.MensajeAutoTriage is not { } texto || linea.TenantId != conexion.TenantId)
            return;

        var hilo = await conversacionRepositorio.ObtenerPorIdAsync(conversacionId, CancellationToken.None);
        if (hilo is null || hilo.TenantId != conexion.TenantId || hilo.ConexionIntegracionId != conexionId
            || !AdmiteTriaje(hilo) || !hilo.PuedeRecuperarTriaje(mensajeId, DateTime.UtcNow))
            return;

        if (await intento.ReservarAsync())
            await EnviarAutoTriageAsync(null, linea, hilo, texto, intento);
    }

    private async Task EnviarAutoTriageAsync(
        EventoWebhook? evento, LineaWhatsApp linea, Conversacion conversacion, string autoMensaje, IIntentoSalidaIngesta? salida)
    {
        RespuestaAutomaticaIntentada = true;
        var envio = await whatsAppClient.EnviarTextoAsync(
            linea.TokenAcceso, linea.PhoneNumberId, conversacion.TelefonoContacto!, autoMensaje, CancellationToken.None);
        if (envio.EsFallido)
        {
            logger.LogWarning("No consta que el auto-mensaje de triage por la línea {LineaId} se enviara ({CodigoError}); no se repite.",
                linea.Id, envio.Error.Codigo);
            return;
        }

        // Lo pendiente en el contexto es solo este registro: el entrante se guardó antes de enviar. Se repite el registro,
        // nunca el envío, y lo que un intento deja sin guardar se suelta para que el guardado final no lo arrastre.
        var aceptadoEnUtc = DateTime.UtcNow;
        var registroId = IdentificadorEntidad.Nuevo();
        for (var intento = 1; ; intento++)
        {
            try
            {
                // También en el primero: el contexto puede haberse vaciado al guardar el entrante, y lo que se añada a una
                // conversación que ya no sigue no se guarda.
                var destino = await conversacionRepositorio.ObtenerPorIdAsync(conversacion.Id, CancellationToken.None)
                    ?? throw new InvalidOperationException("La conversación de la respuesta automática ya no está.");
                // Un guardado cuya confirmación se perdió ya lo dejó registrado. Por su Id: Meta puede no dar el wamid.
                if (destino.Mensajes.Any(m => m.Id == registroId))
                    break;

                destino.AgregarMensaje(
                        DireccionMensaje.Saliente, destino.Canal, linea.NumeroTelefono, autoMensaje, aceptadoEnUtc, envio.Valor,
                        esAutomatico: true, mensajeId: registroId)
                    .ActualizarEstadoEntrega(EstadoEntregaMensaje.Enviado);
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
                break;
            }
            catch (Exception ex)
            {
                if (evento is null)
                    descarteCambios.DescartarCambiosPendientes();
                else
                    SoltarLoNoGuardado(evento);
                if (intento < MaximoRegistrosDeLaRespuesta)
                    continue;

                // Mismo criterio que ResponderConversacionCommand /
                // ResponderConversacionWhatsAppCommand (auditoría módulo 6): el
                // auto-triage ya salió de verdad por WhatsApp — perder solo el
                // registro local es preferible a que el evento se reintente y
                // lo reenvíe duplicado.
                logger.LogError(
                    "El auto-mensaje de triage se envió por WhatsApp pero no se pudo registrar localmente en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                    conversacion.Id, DiagnosticoExcepcion.Describir(ex));
                return;
            }
        }

        // Fuera de los reintentos de registro. Un fallo de esta marca nunca justifica otro envío.
        if (salida is not null)
            await salida.FinalizarAsync();
    }

    private async Task AplicarEstadoAsync(Guid conexionId, EstadoMensajeWhatsAppDto estado, CancellationToken cancellationToken)
    {
        var estadoEntrega = estado.Estado switch
        {
            "sent" => EstadoEntregaMensaje.Enviado,
            "delivered" => EstadoEntregaMensaje.Entregado,
            "read" => EstadoEntregaMensaje.Leido,
            "failed" => EstadoEntregaMensaje.Fallido,
            _ => (EstadoEntregaMensaje?)null,
        };
        if (estadoEntrega is null) return;

        var mensaje = await conversacionRepositorio.ObtenerMensajePorExternoIdAsync(conexionId, estado.Wamid, cancellationToken);
        // Un status de un mensaje que no tenemos (p. ej. enviado desde otra
        // herramienta con la misma línea) no es un error — se ignora.
        mensaje?.ActualizarEstadoEntrega(estadoEntrega.Value, estado.Error);
    }
}
