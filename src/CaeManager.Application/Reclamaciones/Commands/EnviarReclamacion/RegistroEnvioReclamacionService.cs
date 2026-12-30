using CaeManager.Application.Documentos;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Reclamaciones.Eventos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Reclamaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;

/// <summary>
/// A quién se le reclama: una Empresa contraparte, más la posición que ocupa
/// (ADR-011 — "Cliente" y titular de documentación de empresa son posiciones,
/// no tipos de entidad distintos). <see cref="Ambito"/> decide qué ancla de
/// <see cref="ReclamacionDocumental"/> se rellena.
/// </summary>
/// <param name="Ambito">Solo <c>Cliente</c> o <c>Empresa</c>: son los dos únicos titulares que el modelo admite hoy.</param>
/// <param name="DocumentosDeTrabajadores">
/// Solo con <c>Ambito = Empresa</c>: la Empresa es la que emplea a los Trabajadores cuyos documentos se reclaman
/// (<see cref="ReclamacionDocumental.ParaEmpresaEmpleadora"/>), no la propietaria de documentos de empresa.
/// </param>
public sealed record TitularReclamacion(Guid Id, string RazonSocial, AmbitoAplicacion Ambito, bool DocumentosDeTrabajadores = false);

/// <summary>La parte entregada está registrada. Solo los destinos fallidos admiten un nuevo envío.</summary>
public sealed class EntregaParcialReclamacion(Error error, IReadOnlyList<string> entregados, IReadOnlyList<string> fallidos)
    : Result<EnvioReclamacionResultado>(null, false, error)
{
    public IReadOnlyList<string> Entregados { get; } = entregados;
    public IReadOnlyList<string> Fallidos { get; } = fallidos;
}

/// <summary>
/// Cola común de todo envío de reclamación, sea cual sea el ámbito del
/// titular: elegir buzón, mandar el correo (por buzón conectado o por
/// <see cref="IEmailService"/>), registrar la <see cref="ReclamacionDocumental"/>
/// y publicar el evento.
///
/// Existe como servicio, y no duplicada en cada comando, porque es la parte
/// que NO puede divergir entre ámbitos: el registro append-only del historial,
/// el anclaje de la conversación y el evento del timeline tienen que
/// significar lo mismo se reclame a un Cliente o a una Empresa. Lo que sí
/// difiere de verdad —qué documentos son reclamables y cómo se resuelven sus
/// destinatarios— se queda en cada comando, porque el join es genuinamente
/// distinto (Trabajador→Asignación→Centro frente a Documento.EmpresaId
/// directo).
///
/// <para>
/// El envío es idempotente (<see cref="EnvioReclamacion"/>): antes del primer correo queda guardado un registro previo,
/// cada entrega se guarda en cuanto sale y la reclamación se registra al final. Si falla un guardado posterior a un
/// correo, el resultado es <see cref="RegistroEnvioReclamacionService.CodigoRegistroFallido"/> y reenviar la misma
/// reclamación no vuelve a mandarla a quien ya consta que la recibió. Un fallo del correo nunca la registra.
/// </para>
/// </summary>
public interface IRegistroEnvioReclamacionService
{
    /// <param name="documentosQueFaltan">
    /// Documentos que nunca se subieron y se piden en el mismo correo: no hay Documento al que apuntar, así que el registro
    /// guarda su Tipo y a quién le faltan. Cuentan exactamente igual que los demás: misma reclamación, misma «última».
    /// </param>
    /// <param name="destinatarios">A quién se pide: los contactos de la agenda y los que el gestor añadió a mano (el servicio no distingue).</param>
    /// <param name="enCopia">
    /// Direcciones en copia (CC). Por buzón conectado van en el campo CC del mismo mensaje; por SMTP, donde cada destinatario recibe su
    /// propio correo, cada dirección en copia recibe una copia suelta DESPUÉS de los destinatarios, y solo si a alguno de ellos le llegó.
    /// La copia suelta lleva arriba una nota que dice que es una copia y a quién se envió (<see cref="CuerpoDeCopia"/>), porque por SMTP
    /// no existe la cabecera CC compartida. El registro las guarda marcadas «(CC)» (<see cref="DestinatariosExtraDeReclamacion.FormatoDeRegistro"/>).
    /// </param>
    /// <param name="plazos">Fechas efectivas y Centros de las renovaciones incluidas en el correo.</param>
    Task<Result> EnviarYRegistrarAsync(
        TitularReclamacion titular,
        IReadOnlyList<Guid> documentoIds,
        IReadOnlyList<string> destinatarios,
        string asunto,
        string cuerpoHtml,
        CancellationToken cancellationToken,
        IReadOnlyList<DocumentoQueFaltaPedido>? documentosQueFaltan = null,
        IReadOnlyList<string>? enCopia = null,
        IReadOnlyList<PlazoReclamado>? plazos = null,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol);
}

public class RegistroEnvioReclamacionService(
    IIntegracionesQueryContext integracionesContext,
    IEmailService emailService,
    IReclamacionDocumentalRepository repositorio,
    ICurrentUserService currentUserService,
    ICorreoDelActorReal correoDelActorReal,
    IMediator mediator,
    ILogger<RegistroEnvioReclamacionService> logger,
    IUnitOfWork unitOfWork,
    IEnvioReclamacionRepository envios,
    IDescarteCambiosPendientes descarteCambios,
    RegistroSalidaAceptada salidas) : IRegistroEnvioReclamacionService
{
    /// <summary>
    /// Fallo con efecto: la reclamación llegó a una parte de los
    /// destinatarios y esa parte SÍ quedó registrada. Público para que la UI
    /// sepa que, aun siendo un fallo, el historial cambió y hay que recargarlo.
    /// </summary>
    public const string CodigoEnvioParcial = "Reclamacion.EnvioParcial";

    /// <summary>
    /// Fallo con efecto: el correo salió (a todos o a parte) y la reclamación no quedó registrada. Si lo que salió consta
    /// apuntado en el registro previo (<see cref="EnvioReclamacion"/>) y a <see cref="VentanaDeReintento"/> le queda
    /// <see cref="MargenParaInvitar"/>, el reintento de la misma reclamación no lo vuelve a mandar y el mensaje invita a
    /// repetirla en el plazo que dice; si no, la mandaría otra vez, y el mensaje pide que no se repita. Si no se pudo comprobar
    /// si la reclamación quedó guardada, lo dice y manda al historial actualizado, sin invitar a repetirla. Público para que
    /// la UI recargue el historial: la reclamación puede constar aunque sea un fallo.
    /// </summary>
    public const string CodigoRegistroFallido = "Reclamacion.RegistroFallido";

    /// <summary>Veces que se intenta apuntar en el registro previo un correo que ya ha salido.</summary>
    internal const int IntentosDeApunte = 3;

    /// <summary>Entre un intento y el siguiente, multiplicada por los ya hechos: quien envió está esperando en la pantalla.</summary>
    private static readonly TimeSpan EsperaEntreApuntes = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Cuánto tiempo un envío pendiente se considera reintentable. Pasado este plazo, enviar la misma reclamación es
    /// una reclamación nueva y el registro antiguo queda como rastro de lo que salió sin registrarse.
    /// </summary>
    public static readonly TimeSpan VentanaDeReintento = TimeSpan.FromHours(24);

    /// <summary>
    /// Lo que tiene que quedar de <see cref="VentanaDeReintento"/> para invitar a repetir el envío. El mensaje pide que sea antes
    /// de una hora; la otra es para quien lo lee o lo hace tarde: pasada la ventana, repetirlo manda el correo otra vez.
    /// </summary>
    public static readonly TimeSpan MargenParaInvitar = TimeSpan.FromHours(2);

    public async Task<Result> EnviarYRegistrarAsync(
        TitularReclamacion titular,
        IReadOnlyList<Guid> documentoIds,
        IReadOnlyList<string> destinatarios,
        string asunto,
        string cuerpoHtml,
        CancellationToken cancellationToken,
        IReadOnlyList<DocumentoQueFaltaPedido>? documentosQueFaltan = null,
        IReadOnlyList<string>? enCopia = null,
        IReadOnlyList<PlazoReclamado>? plazos = null,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol)
    {
        enCopia ??= [];
        documentosQueFaltan ??= [];
        var destinatarioUnico = DestinatariosExtraDeReclamacion.FormatoDeRegistro(destinatarios, enCopia);
        IReadOnlyList<string> destinatariosFallidos = [];

        // Antes de que salga nada: sin usuario no hay a quién atribuir la reclamación, y comprobarlo después del
        // correo dejaba el correo salido y sin registrar.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Reclamacion.SinUsuario", "No pudimos identificar tu usuario."));

        // Por lo mismo. Los comandos ya lo comprueban al preparar el envío; aquí vale para cualquiera que llame al servicio.
        if (!DestinatariosExtraDeReclamacion.CabeEnElRegistro(destinatarios, enCopia))
            return Result.Fallo(DestinatariosExtraDeReclamacion.NoCabenEnElRegistro);

        // Registro previo del envío (Z5-4, revisión de seguridad 2026-10-23). El correo a un tercero no se deshace,
        // así que el orden es: registro «en envío» guardado → correo → entrega guardada → reclamación registrada.
        // Si lo que falla es un guardado posterior al correo, el reintento de la misma reclamación (misma huella)
        // reanuda este registro y no vuelve a mandar el correo a quien ya lo recibió.
        var huella = EnvioReclamacion.CalcularHuella(
            titular.Id, titular.Ambito, titular.DocumentosDeTrabajadores, documentoIds, documentosQueFaltan, destinatarios, enCopia,
            plazos?.Select(p => (p.DocumentoId, p.Fecha, p.CentroId)));
        var envioPrevio = await envios.ObtenerPendienteAsync(
            usuarioId.Value, huella, DateTime.UtcNow - VentanaDeReintento, cancellationToken);

        // Un envío a medias de la versión anterior no guardó los plazos: esa versión solo reclamaba por la fecha propia, así que se
        // reconoce si ningún Centro fija el plazo. Deja de hacer falta pasada VentanaDeReintento desde el despliegue.
        if (envioPrevio is null && (plazos is null || plazos.All(p => p.CentroId is null)))
        {
            envioPrevio = await envios.ObtenerPendienteAsync(
                usuarioId.Value,
                EnvioReclamacion.CalcularHuellaSinPlazos(
                    titular.Id, titular.Ambito, titular.DocumentosDeTrabajadores, documentoIds, documentosQueFaltan, destinatarios, enCopia),
                DateTime.UtcNow - VentanaDeReintento, cancellationToken);
        }

        if (envioPrevio is null)
        {
            envioPrevio = EnvioReclamacion.Iniciar(usuarioId.Value, huella, DateTime.UtcNow);
            envioPrevio.FijarContenidoInicial(new ContenidoReclamacion(asunto, cuerpoHtml, idioma));
            envios.Agregar(envioPrevio);
            try
            {
                // Con el token de la pantalla: todavía no ha salido nada, cancelar aquí no deja nada a medias.
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                // Circuito de Blazor Server: el registro añadido no puede quedarse para el siguiente comando.
                descarteCambios.DescartarCambiosPendientes();
                throw;
            }
        }

        var envio = envioPrevio;
        // La huella identifica el intento aunque la agenda cambie de idioma.
        if (envio.ContenidoInicial is { } inicial)
            (asunto, cuerpoHtml, idioma) = (inicial.Asunto, inicial.CuerpoHtml, inicial.Idioma);

        // Desde aquí puede salir un correo. Ni el envío ni su registro se cortan porque la pantalla se retire: un
        // correo entregado y sin registrar es justo el hueco que esto cierra, y el reintento no puede depender de
        // que el Gestor CAE siga en la página.
        var sinCorte = CancellationToken.None;
        cancellationToken.ThrowIfCancellationRequested();

        // GestorPropietarioId != null excluido a propósito: un buzón personal
        // de un gestor (ConexionIntegracion.GestorPropietarioId) también tiene
        // ClienteId null, igual que el buzón genérico del tenant — sin este
        // filtro, una reclamación de negocio podía salir desde el buzón
        // personal de un gestor cualquiera, sin que él lo supiera ni lo
        // consintiera. Mismo hueco en PedirPrioridadValidacionCommand,
        // ObtenerBorradorPedirPrioridadQuery y MigrarConversacionACorreoCommand
        // (corregido en el mismo cambio).
        //
        // Con titular Empresa solo entra el buzón genérico del tenant: un buzón
        // dedicado lo está a un Cliente Delegante (ConexionIntegracion.ClienteId),
        // y no existe hoy la noción de buzón dedicado a una Empresa contraparte.
        var clienteIdDelBuzon = titular.Ambito == AmbitoAplicacion.Cliente ? (Guid?)titular.Id : null;

        // Un reintento sigue por el carril del intento anterior: si el buzón ya mandó el correo (hay hilo) no se
        // vuelve a mandar, y si el SMTP ya entregó a alguien no se cambia al buzón, que lo mandaría a todos otra vez.
        Guid? conversacionId = envio.ConversacionId;
        var reanudaSmtp = envio.Entregados.Count > 0 || envio.EntregadosEnCopia.Count > 0;

        var conexionId = conversacionId is not null || reanudaSmtp
            ? null
            : await integracionesContext.ConexionesIntegracion
                .Where(c => c.Proveedor == ProveedorIntegracion.Microsoft365 && c.Estado == EstadoConexionIntegracion.Habilitada)
                .Where(c => c.GestorPropietarioId == null)
                .Where(c => c.ClienteId == null || c.ClienteId == clienteIdDelBuzon)
                .OrderByDescending(c => c.ClienteId != null)
                // Dentro de cada grupo, una verificada antes que una sin verificar: un buzón general antiguo que ha perdido la verificación no tapa a otro verificado.
                .ThenByDescending(CaeManager.Application.Integraciones.ConsultasConexionIntegracion.VerificadaVigente(DateTime.UtcNow))
                // Varios buzones generales (los compartidos del Tenant): el conectado primero, para que la elección no dependa del orden de la base de datos.
                .ThenBy(c => c.FechaConectadaUtc)
                .ThenBy(c => c.Id)
                .Select(c => (Guid?)c.Id)
                .FirstOrDefaultAsync(sinCorte);

        // Con hilo de un intento anterior, el buzón conectado ya lo mandó: no entra en ninguna rama, solo falta registrarlo.
        if (conversacionId is null && conexionId is not null)
        {
            // El hilo se ancla al titular real. Para una Empresa contraparte va
            // por EmpresaId y no por ClienteId: son planos distintos, y dejarlo
            // sin ancla lo mandaría a la cola de triaje, que no tiene cartera
            // que la acote (D-6 b, R-3a): la vería quien alcanza el Tenant
            // entero aunque no tenga a ese titular en cartera, y no la vería
            // quien lo tiene en una cartera acotada.
            var mensaje = titular.Ambito == AmbitoAplicacion.Cliente
                ? new EnviarMensajeNuevoCommand(conexionId.Value, destinatarios, asunto, cuerpoHtml, ClienteId: titular.Id, Copia: enCopia, Origen: Comunicaciones.OrigenSalidaComunicacion.Reclamacion)
                : new EnviarMensajeNuevoCommand(conexionId.Value, destinatarios, asunto, cuerpoHtml, EmpresaId: titular.Id, Copia: enCopia, Origen: Comunicaciones.OrigenSalidaComunicacion.Reclamacion);

            // Un fallo del comando del buzón quiere decir que no consta que el correo saliera: con el correo aceptado siempre
            // da éxito, aunque no haya conversación que enlazar. Si el resultado es incierto (EnvioIncierto) pudo salir: el
            // error se lo dice a quien reclama y aquí no se registra. Lo que dejara rastreado se descarta para que no viaje en el guardado de
            // otra operación del mismo circuito.
            Result<Guid> envioResultado;
            try
            {
                envioResultado = await mediator.Send(mensaje with { EnvioReclamacionId = envio.Id }, sinCorte);
            }
            catch
            {
                descarteCambios.DescartarTrasEnviar(logger);
                throw;
            }

            if (envioResultado.EsFallido)
            {
                descarteCambios.DescartarTrasEnviar(logger);
                return Result.Fallo(envioResultado.Error);
            }

            conversacionId = envioResultado.Valor;

            // El hilo se apunta en el registro previo antes de registrar la reclamación: si ese segundo guardado
            // falla, el reintento ve que el buzón ya lo mandó y no lo vuelve a mandar. También sin conversación que enlazar.
            if (await ApuntarAsync(envio.Id, e => e.ConversacionId is not null, e => e.RegistrarConversacion(envioResultado.Valor)) is not { } apuntado)
                return SalioSinRegistrar();
            envio = apuntado;
        }
        else if (conversacionId is null)
        {
            // Decisión D3 (2026-09-19): la respuesta la recibe el Gestor CAE
            // que emite la reclamación. Por aquí el correo sale del buzón de
            // TALVEG —el From no se toca, ver IEmailService—, así que sin
            // Reply-To la respuesta de la Empresa contraparte moría en ese
            // buzón; era el hueco que dejó #698 al quitar del pie la
            // invitación a responder.
            //
            // El correo sale del actor REAL, nunca de un usuario simulado: es
            // lo que garantiza ICorreoDelActorReal por el carril de auditoría.
            // Hoy, además, ninguna Sesión Privilegiada de soporte llega hasta
            // aquí — AutorizacionEscrituraBehavior deniega toda escritura que
            // no sea de aprovisionamiento antes del handler.
            var autorizadoPor = await salidas.ActorAntesDeEnviarAsync();
            var responderA = await correoDelActorReal.ObtenerAsync(sinCorte);

            if (responderA is null)
            {
                // Se envía igual: la reclamación es la acción de negocio y no
                // puede depender de que la cuenta tenga correo. Pero queda
                // escrito, porque el destinatario recibirá un correo al que no
                // puede responder — y el pie, sin Reply-To, deja de invitarle
                // a hacerlo.
                logger.LogWarning(
                    "Reclamación enviada por SMTP sin Reply-To: no pudimos resolver el correo de quien la emite. " +
                    "La respuesta del destinatario no llegará a nadie.");
            }

            // Aquí el correo NO es un aviso "best effort" (ver IEmailService):
            // es la acción de negocio misma. Un fallo de SMTP no puede acabar
            // registrado ni anunciado como reclamación enviada — mismo
            // contrato que la rama de buzón conectado, que devuelve el fallo
            // de EnviarMensajeNuevoCommand sin crear la reclamación. Una salida
            // sin confirmar queda aparte en auditoría.
            //
            // Con varios destinatarios, un correo ya entregado no se puede
            // deshacer: el historial registra solo a quienes sí lo recibieron
            // (es append-only y cuenta lo que pasó), y el resultado sigue
            // siendo un fallo que nombra a quienes no, para que la UI nunca
            // lo pinte como enviado del todo.
            //
            // Un reintento parte de lo que el registro previo ya apunta como entregado: a esos no se les vuelve a mandar.
            var enviados = new List<string>(envio.Entregados);
            var enviadosEnCopia = new List<string>(envio.EntregadosEnCopia);
            var fallidos = new List<string>();

            // Los de copia van después y solo si a algún destinatario le llegó: una copia de un correo que no salió a nadie no informa de nada.
            foreach (var (destinatario, esCopia) in destinatarios.Select(d => (d, false))
                         .Concat(enCopia.Select(c => (c, true))))
            {
                if (esCopia && enviados.Count == 0)
                    break;

                if (envio.YaEntregadoA(destinatario, esCopia))
                    continue;

                // Una excepción del transporte (una dirección mal formada en la agenda, un servicio SMTP caído de un modo que
                // el adaptador no contempla) es un destinatario fallido, no un fallo de todo el envío: dejarla subir tras haber
                // entregado ya a un destinatario anterior dejaba ese correo salido y sin registrar. La cancelación sí sube.
                Result resultadoCorreo;
                var salidaUtc = DateTime.UtcNow;
                try
                {
                    resultadoCorreo = await emailService.EnviarAsync(
                        destinatario, asunto, esCopia ? CuerpoDeCopia(cuerpoHtml, enviados, idioma) : cuerpoHtml,
                        TipoAvisoCorreo.Requerimiento, responderA, sinCorte);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    resultadoCorreo = Result.Fallo(Error.Crear("Email.Excepcion", "No pudimos enviar el correo."));
                    // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción; su mensaje (o el de su causa) puede citar la dirección.
                    logger.LogError("Reclamación por SMTP: excepción no contemplada al enviar a un destinatario ({TipoExcepcion}).",
                        ex.GetType().Name);
                }

                if (resultadoCorreo.EsExitoso)
                {
                    (esCopia ? enviadosEnCopia : enviados).Add(destinatario);

                    // Cada entrega se guarda en el acto, antes del siguiente correo: si algo corta el envío a medias,
                    // el reintento sabe exactamente a quién ya le llegó.
                    if (await ApuntarAsync(
                            envio.Id, e => e.YaEntregadoA(destinatario, esCopia), e => e.RegistrarEntrega(destinatario, esCopia)) is not { } apuntado)
                    {
                        return SalioSinRegistrar(
                            [.. enviados, .. enviadosEnCopia],
                            [.. destinatarios.Except(enviados, StringComparer.OrdinalIgnoreCase), .. enCopia.Except(enviadosEnCopia, StringComparer.OrdinalIgnoreCase)]);
                    }

                    envio = apuntado;
                }
                else
                {
                    // Un fallo durante la transmisión puede ocultar una entrega. No marcarla como
                    // entregada ni basarse solo en la creación, que puede pertenecer a otro intento.
                    if (!FalloCorreoSinEnvio.Acreditado(resultadoCorreo.Error.Codigo))
                        await salidas.RegistrarAsync(autorizadoPor, envio.TenantId, null, envio.Id, salidaUtc, confirmada: false, logger);

                    fallidos.Add(destinatario);
                    // ASVS 4.0.3 V7.1.1: ni la dirección ni el mensaje del error (que un IEmailService puede componer
                    // con ella) van al registro; el código basta para clasificar el fallo.
                    logger.LogWarning(
                        "Reclamación por SMTP: el envío a un destinatario falló ({Codigo}).",
                        resultadoCorreo.Error.Codigo);
                }
            }

            if (enviados.Count == 0)
            {
                return Result.Fallo(Error.Crear(
                    "Reclamacion.EnvioFallido",
                    "No pudimos enviar el correo de la reclamación, así que no queda registrada. Inténtalo de nuevo en unos minutos."));
            }

            destinatarioUnico = DestinatariosExtraDeReclamacion.FormatoDeRegistro(enviados, enviadosEnCopia);
            destinatariosFallidos = fallidos;
        }

        // El correo salió por el buzón, pero su conversación no consta: la reclamación se registra sin enlazarla.
        if (conversacionId == EnviarMensajeNuevoCommand.SinConversacion)
            conversacionId = null;

        var reclamacion = titular.Ambito == AmbitoAplicacion.Cliente
            ? ReclamacionDocumental.ParaCliente(titular.Id, usuarioId.Value, destinatarioUnico, DateTime.UtcNow, documentoIds, conversacionId, documentosQueFaltan)
            : titular.DocumentosDeTrabajadores
                ? ReclamacionDocumental.ParaEmpresaEmpleadora(titular.Id, usuarioId.Value, destinatarioUnico, DateTime.UtcNow, documentoIds, conversacionId, documentosQueFaltan)
                : ReclamacionDocumental.ParaEmpresa(titular.Id, usuarioId.Value, destinatarioUnico, DateTime.UtcNow, documentoIds, conversacionId, documentosQueFaltan);

        var reclamacionGuardada = await RegistrarReclamacionAsync(envio, reclamacion, destinatariosFallidos);
        if (reclamacionGuardada.EsFallido)
            return reclamacionGuardada;

        // Después del commit, no antes: el timeline es un reflejo del hecho, no
        // parte de él. Sin conversación (rama sin buzón conectado) no hay hilo
        // al que avisar.
        if (conversacionId is not null)
            await AvisarALaConversacionAsync(conversacionId.Value, reclamacion.Id);

        if (destinatariosFallidos.Count > 0)
        {
            return new EntregaParcialReclamacion(Error.Crear(
                CodigoEnvioParcial,
                $"La reclamación solo llegó a {destinatarioUnico}, y así queda registrada. " +
                $"No pudimos enviarla a {string.Join(", ", destinatariosFallidos)}: " +
                "revisa esas direcciones y vuelve a enviarla solo a ellas."),
                [.. envio.Entregados, .. envio.EntregadosEnCopia], destinatariosFallidos);
        }

        return Result.Exito();
    }

    /// <summary>
    /// Apunta en el registro previo un correo que ya ha salido y lo guarda en el acto: es lo único que impide que el reintento lo
    /// vuelva a mandar. Lo relee siempre por su identificador, porque el registro del correo por el buzón y cada guardado fallido
    /// sueltan lo que el circuito tenía cargado, y apuntar en una instancia suelta no guardaría nada. Sin el token de la pantalla.
    /// </summary>
    /// <param name="consta">Un intento anterior, o la misma reclamación desde otro circuito, ya lo dejó apuntado.</param>
    /// <returns>
    /// El registro previo, rastreado y con el apunte guardado. Null si no se confirma que quedara apuntado, o si otro circuito ya
    /// lo cerró con su propia reclamación: este correo es otro y no tiene dónde constar.
    /// </returns>
    private async Task<EnvioReclamacion?> ApuntarAsync(Guid envioId, Func<EnvioReclamacion, bool> consta, Action<EnvioReclamacion> apuntar)
    {
        for (var intento = 1; intento <= IntentosDeApunte; intento++)
        {
            try
            {
                var envio = await envios.ObtenerPorIdAsync(envioId, CancellationToken.None);
                if (envio is { EstaRegistrado: true })
                {
                    logger.LogError(
                        "Reclamación: el correo salió, pero su registro previo {EnvioReclamacionId} ya se había cerrado con otra reclamación. Requiere reconciliación manual.",
                        envioId);
                    return null;
                }

                if (envio is not null)
                {
                    if (!consta(envio))
                    {
                        apuntar(envio);
                        await unitOfWork.SaveChangesAsync(CancellationToken.None);
                    }

                    return envio;
                }

                logger.LogError(
                    "Reclamación: el correo salió, pero su registro previo {EnvioReclamacionId} no aparece (intento {Intento} de {Intentos}).",
                    envioId, intento, IntentosDeApunte);
            }
            catch (Exception ex)
            {
                // ASVS 4.0.3 V7.1.1: solo el tipo; el guardado lleva el destinatario y una excepción de la base de datos
                // puede citar el valor que violó una restricción.
                logger.LogError(
                    "Reclamación: el correo salió, pero no pudimos apuntarlo en su registro previo {EnvioReclamacionId} (intento {Intento} de {Intentos}, {TipoExcepcion}).",
                    envioId, intento, IntentosDeApunte, ex.GetType().Name);
            }

            // En Blazor Server el contexto vive lo que el circuito: lo que quedó a medias no puede viajar en otro guardado, y el
            // intento siguiente parte de lo que hay en la base. Sin contexto limpio, leería como guardado lo que no lo está.
            if (!descarteCambios.DescartarTrasEnviar(logger))
                return null;
            await Task.Delay(EsperaEntreApuntes * intento);
        }

        return await ComprobarElApunteAsync(envioId, consta);
    }

    /// <summary>
    /// Fallaron todos los intentos de apuntarlo, pero el último pudo confirmarse y perderse su respuesta. Solo lee: null si no se
    /// confirma que quedara apuntado en un registro previo que siga abierto.
    /// </summary>
    private async Task<EnvioReclamacion?> ComprobarElApunteAsync(Guid envioId, Func<EnvioReclamacion, bool> consta)
    {
        try
        {
            var envio = await envios.ObtenerPorIdAsync(envioId, CancellationToken.None);
            if (envio is { EstaRegistrado: false } && consta(envio))
                return envio;

            logger.LogError(
                "Reclamación: el correo salió y la comprobación final no lo confirma: su registro previo {EnvioReclamacionId} {Motivo}. Requiere reconciliación manual.",
                envioId, envio is null ? "no aparece" : envio.EstaRegistrado ? "ya se había cerrado con otra reclamación" : "no lo tiene apuntado");
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: solo el tipo, por lo mismo que en el apunte.
            logger.LogError(
                "Reclamación: el correo salió y la comprobación final de su registro previo {EnvioReclamacionId} falló ({TipoExcepcion}). Requiere reconciliación manual.",
                envioId, ex.GetType().Name);
            descarteCambios.DescartarTrasEnviar(logger);
        }

        return null;
    }

    /// <summary>
    /// La reclamación y el cierre del registro previo, en el mismo guardado: o quedan las dos cosas o ninguna. Si falla, decide
    /// qué se le dice a quien envió lo que haya quedado en la base, no lo que se intentó guardar.
    /// </summary>
    /// <param name="sinEntregar">Por SMTP, a quién no le ha llegado: el registro que lo diría no se confirma.</param>
    private async Task<Result> RegistrarReclamacionAsync(
        EnvioReclamacion envio, ReclamacionDocumental reclamacion, IReadOnlyList<string> sinEntregar)
    {
        try
        {
            repositorio.Agregar(reclamacion);
            envio.MarcarRegistrado(reclamacion.Id);
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
            return Result.Exito();
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: solo el tipo, por lo mismo que en el apunte.
            logger.LogError(
                "Reclamación: el correo salió, pero no pudimos guardar la reclamación de su registro previo {EnvioReclamacionId} ({TipoExcepcion}).",
                envio.Id, ex.GetType().Name);
            if (!descarteCambios.DescartarTrasEnviar(logger))
                return SalioSinPoderComprobar(envio, sinEntregar);
        }

        EnvioReclamacion? guardado;
        try
        {
            guardado = await envios.ObtenerPorIdAsync(envio.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Reclamación: no pudimos comprobar qué quedó guardado en el registro previo {EnvioReclamacionId} ({TipoExcepcion}).",
                envio.Id, ex.GetType().Name);
            descarteCambios.DescartarTrasEnviar(logger);
            return SalioSinPoderComprobar(envio, sinEntregar);
        }

        // El guardado se confirmó y lo que falló fue su respuesta.
        if (guardado?.ReclamacionDocumentalId == reclamacion.Id)
            return Result.Exito();

        // Solo si consta lo que ya salió y queda ventana, el reintento lo reanuda sin volver a mandarlo.
        if (guardado is { EstaRegistrado: false } && (guardado.ConversacionId is not null || guardado.Entregados.Count > 0)
            && QuedaMargenParaRepetir(guardado))
        {
            return Result.Fallo(Error.Crear(
                CodigoRegistroFallido,
                "El correo de la reclamación ya ha salido, al menos a una parte de los destinatarios, pero no pudimos guardarla. " +
                "Vuelve a enviarla en unos minutos, antes de que pase una hora, para que quede registrada; puede que a alguno le llegue dos veces." +
                NoEnviadaA(sinEntregar)));
        }

        return SalioSinRegistrar(sinEntregar: sinEntregar);
    }

    private static bool QuedaMargenParaRepetir(EnvioReclamacion envio) =>
        envio.IniciadoEnUtc + VentanaDeReintento - DateTime.UtcNow >= MargenParaInvitar;

    /// <summary>
    /// El correo salió y consta apuntado, pero no se pudo leer si la reclamación llegó a guardarse. Si se guardó, repetirla es
    /// otra reclamación y otro correo: no se invita a hacerlo, y se pide actualizar la página porque el historial que ya
    /// estaba en pantalla es anterior al envío y no la enseña.
    /// </summary>
    /// <param name="sinEntregar">Por SMTP, a quién no le ha llegado. Va antes de pedir que se actualice la página: con ella se pierde el aviso.</param>
    private static Result SalioSinPoderComprobar(EnvioReclamacion envio, IReadOnlyList<string> sinEntregar) =>
        Result.Fallo(Error.Crear(
            CodigoRegistroFallido,
            "El correo de la reclamación ya ha salido, pero no hemos podido comprobar si quedó registrada." +
            NoEnviadaA(sinEntregar) +
            (QuedaMargenParaRepetir(envio)
                ? " Actualiza la página y búscala en el historial de reclamaciones; mientras no lo hayas comprobado, no la repitas, porque podría llegar dos veces."
                : " Actualiza la página y búscala en el historial de reclamaciones, pero no la repitas aunque no aparezca, porque podría llegar dos veces.")));

    private static string NoEnviadaA(IReadOnlyList<string>? sinEntregar) =>
        sinEntregar is { Count: > 0 } ? $" No la hemos enviado a {string.Join(", ", sinEntregar)}." : string.Empty;

    /// <summary>El correo salió y no se ha confirmado nada que evite repetirlo: quien envió no debe volver a hacerlo.</summary>
    /// <param name="entregados">Por SMTP, a quién le llegó: va uno a uno y puede quedar a medias. Null si salió para todos a la vez.</param>
    /// <param name="sinEntregar">Por SMTP, a quién no le ha llegado.</param>
    private static Result SalioSinRegistrar(IReadOnlyList<string>? entregados = null, IReadOnlyList<string>? sinEntregar = null)
    {
        var aQuien = entregados is { Count: > 0 } ? $" a {string.Join(", ", entregados)}" : string.Empty;
        return Result.Fallo(Error.Crear(
            CodigoRegistroFallido,
            $"El correo de la reclamación ya ha salido{aQuien}, pero no hemos podido confirmar que quedara registrado. " +
            $"No vuelvas a enviarla, porque podría llegar dos veces.{NoEnviadaA(sinEntregar)}"));
    }

    /// <summary>La reclamación ya está registrada: que falle su reflejo en la conversación no puede salir como un fallo del envío.</summary>
    private async Task AvisarALaConversacionAsync(Guid conversacionId, Guid reclamacionId)
    {
        try
        {
            await mediator.Publish(new ReclamacionEnviadaEvent(conversacionId, reclamacionId), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Reclamación: quedó registrada, pero falló su aviso a la conversación {ConversacionId} ({TipoExcepcion}).",
                conversacionId, ex.GetType().Name);
            descarteCambios.DescartarTrasEnviar(logger);
        }
    }
    /// <summary>
    /// El cuerpo que recibe una dirección en copia por SMTP: el mismo correo, con una nota arriba que dice que es una copia y a quién se
    /// envió. Sin ella, quien está en copia leería una petición de documentos dirigida a otra persona sin saber por qué le llega.
    /// </summary>
    internal static string CuerpoDeCopia(string cuerpoHtml, IEnumerable<string> destinatarios,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol) =>
        "<p><em>" + IdiomaReclamacion.Texto(idioma, "Copia") + " " +
        System.Net.WebUtility.HtmlEncode(string.Join(", ", destinatarios)) + ".</em></p>" + cuerpoHtml;
}
