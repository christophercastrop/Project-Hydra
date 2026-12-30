using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;

/// <summary>
/// "Redactar" — a diferencia de <c>ResponderConversacionCommand</c>, no
/// contesta un hilo existente: abre uno nuevo (borrador + envío, sin
/// <c>conversationId</c> previo que preservar) y crea la
/// <see cref="Conversacion"/> que lo representa en Hydra. Exige un
/// buzón conectado — a diferencia de responder, no tiene sentido "simular"
/// el primer envío de una conversación nueva (sí tiene sentido simular una
/// respuesta dentro de un hilo ya sembrado como dato de prueba).
///
/// El <c>conversationId</c> que devuelve Graph puede ser uno YA conocido: si se
/// redacta con el mismo asunto al mismo destinatario, Outlook puede agrupar el
/// mensaje en un hilo existente. Como <c>{TenantId, HiloExternoId}</c> es único
/// (ver ConversacionConfiguration), crear una Conversacion nueva a ciegas
/// reventaría el guardado — así que se busca antes y, si el hilo ya existe, el
/// mensaje se suma a él y se devuelve su Id. Es además lo correcto de negocio:
/// para Graph es la misma conversación, y para el gestor también.
///
/// Con el correo aceptado ya no devuelve error: invitaría a mandarlo otra vez. Lo
/// registra <see cref="RegistroEnvioAceptado"/>, que vuelve a buscar el hilo en cada
/// intento. Si no llega a constar, porque la base no lo admite o porque el hilo es de
/// otro titular, queda una traza para reconciliarlo a mano y el resultado es
/// <see cref="SinConversacion"/>, aunque el hilo ya existiera.
/// </summary>
/// <param name="EmpresaId">
/// Ancla de Empresa contraparte para el hilo que se abre, excluyente con
/// <paramref name="ClienteId"/> (ver <see cref="Conversacion.EmpresaId"/>).
/// Hoy solo la usa la reclamación de documentos de empresa
/// (<c>EnviarReclamacionEmpresaCommand</c>), que no tiene Cliente al que
/// anclar el hilo y no puede dejarlo caer en la cola de triaje, que no tiene
/// cartera que la acote. Al Tenant solo Inbound con el papel de Tenant de origen (D6=a) se le exige siempre: solo le
/// quedan los hilos anclados a una Empresa contratista.
/// </param>
/// <param name="Copia">Direcciones en copia (CC) del mensaje. Hoy solo las usa la reclamación (destinatarios añadidos en «Pedir»).</param>
/// <param name="Origen">Identifica la vía en el rastro de salida. El paquete de acreditación exige además
/// comprobar la Visita antes de crear el borrador y antes de enviarlo.</param>
[AreaDelEncargo("Comunicaciones")]
public record EnviarMensajeNuevoCommand(
    Guid ConexionIntegracionId, IReadOnlyList<string> Destinatarios, string Asunto, string CuerpoHtml,
    Guid? ClienteId = null, IReadOnlyList<AdjuntoParaEnviarDto>? Adjuntos = null, Guid? EmpresaId = null,
    IReadOnlyList<string>? Copia = null, OrigenSalidaComunicacion Origen = OrigenSalidaComunicacion.Redaccion) : ICommand<Guid>
{
    /// <summary>El correo salió, pero no hay conversación que enlazar. No es un Id: quien guarde el resultado tiene que distinguirlo.</summary>
    public static readonly Guid SinConversacion = Guid.Empty;

    internal Guid? EnvioReclamacionId { get; init; }
    internal Guid? CentroPrioridadId { get; init; }

    // Solo el comando de Visita aporta esta comprobación, nunca el redactor ni el cuerpo HTTP.
    internal Func<CancellationToken, Task<Error?>>? RevalidarVisitaAsync { get; init; }
}

public class EnviarMensajeNuevoCommandValidator : AbstractValidator<EnviarMensajeNuevoCommand>
{
    public EnviarMensajeNuevoCommandValidator()
    {
        RuleFor(c => c.ConexionIntegracionId).NotEmpty().WithMessage("Selecciona el buzón desde el que enviar.");
        RuleFor(c => c.Destinatarios).NotEmpty().WithMessage("Indica al menos un destinatario.");
        RuleForEach(c => c.Destinatarios).EmailAddress().WithMessage("Alguno de los destinatarios no es un correo válido.");
        RuleForEach(c => c.Copia).EmailAddress().WithMessage("Alguna de las direcciones en copia no es un correo válido.");
        RuleFor(c => c.Asunto).NotEmpty().WithMessage("El asunto es obligatorio.").MaximumLength(Conversacion.LongitudMaximaAsunto);
        RuleFor(c => c.CuerpoHtml).NotEmpty().WithMessage("El mensaje no puede estar vacío.");
        RuleFor(c => c.Adjuntos)
            .Must(a => a is null || a.Sum(x => x.Contenido.LongLength) <= LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)
            .WithMessage("Los adjuntos no pueden superar 3 MB en total.");
        RuleFor(c => c)
            .Must(c => c.ClienteId is null || c.EmpresaId is null)
            .WithMessage("Un hilo se ancla a un Cliente o a una Empresa, nunca a los dos.");
    }
}

/// <summary>
/// Fallos propios de «Redactar»: el buzón que cambia antes de enviar y los del Tenant solo Inbound con el papel de Tenant de
/// origen (D6=a).
/// </summary>
public static class ErroresEnviarMensajeNuevo
{
    public static readonly Error SinEmpresaContratista = Error.Crear(
        "Conversacion.SinEmpresaContratista",
        "Tu organización tiene contratado Valida y no Acredita: un mensaje nuevo va a una empresa contratista. Elige la empresa a la que escribes.");

    public static readonly Error BuzonCambioAntesDeEnviar = Error.Crear(
        "Conversacion.BuzonCambioAntesDeEnviar",
        "El buzón ha cambiado de Cliente y el mensaje no ha salido. Revisa desde qué buzón escribes y vuelve a enviarlo.");
}

public class EnviarMensajeNuevoCommandHandler(
    IConexionIntegracionRepository conexionRepositorio,
    IConversacionRepository conversacionRepositorio,
    IComunicacionesQueryContext comunicaciones,
    IAlcanceDatosService alcanceDatos,
    IInvalidadorAlcance invalidadorAlcance,
    MemoriasDeAutorizacion memorias,
    IMicrosoft365GraphClient graphClient,
    AccesoGraphService accesoGraph,
    IFileStorageService almacenamiento,
    GuardadoConApunte guardado,
    IResolucionParticipanteConversacionService resolucionParticipante,
    IUnitOfWork unitOfWork,
    IRegistroExportacionService registroSalida,
    RegistroSalidaAceptada salidasAceptadas,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    IDescarteCambiosPendientes descarteCambios,
    ITransaccionDeComando transaccion,
    ILogger<EnviarMensajeNuevoCommandHandler>? logger = null,
    RellenoMacroRespuesta? relleno = null)
    : IRequestHandler<EnviarMensajeNuevoCommand, Result<Guid>>
{
    /// <summary>
    /// Para identificar a todos los destinatarios, una vez y antes de registrar nada: es accesorio y no gasta
    /// <see cref="RegistroEnvioAceptado.Tope"/>, que es el de guardar el mensaje.
    /// </summary>
    private static readonly TimeSpan TopeDeLaIdentificacion = TimeSpan.FromSeconds(3);

    public async Task<Result<Guid>> Handle(EnviarMensajeNuevoCommand request, CancellationToken cancellationToken)
    {
        // Antes de autorizar nada: el registro del envío exige que el circuito siga con esta identidad.
        var autorizadoPor = await actorAuditoria.ObtenerAsync();

        // Con lo guardado: el Cliente empresarial del buzón decide quién escribe por él, y el circuito puede tener otro cargado.
        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(request.ConexionIntegracionId, cancellationToken);
        if (conexion is null || !await alcanceDatos.ClienteOpcionalVisibleAsync(conexion.ClienteId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("ConexionIntegracion.NoEncontrada", "No encontramos esta conexión."));

        // Un buzón personal de OTRO gestor no se resuelve por cartera de
        // Cliente (tiene ClienteId null, igual que el genérico del tenant) —
        // sin este check, cualquiera con acceso a Comunicaciones podía enviar
        // correo desde el buzón personal de un colega pasando su Id a mano.
        if (!await alcanceDatos.ConexionIntegracionVisibleAsync(conexion.Id, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("ConexionIntegracion.NoEncontrada", "No encontramos esta conexión."));

        // Como en PuertaEnvioConversacion: lo pendiente del circuito ni se pierde ni se guarda con el mensaje sin que nadie lo pida.
        if (conversacionRepositorio.HayCambiosPendientes())
            return Result.Fallo<Guid>(PuertaEnvioConversacion.CambiosSinGuardar);

        if (conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo<Guid>(Error.Crear("ConexionIntegracion.NoDisponible", "Este buzón no está disponible."));

        // Sin la identidad del buzón verificada no se sabe qué buzón responde hoy a su dirección: no sale nada. Por
        // aquí pasan también los que eligen buzón general (reclamación, prioridad de validación).
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo<Guid>(Integraciones.ErroresBuzonSinVerificar.Crear());

        // El Cliente del mensaje es el que pida quien redacta si se indica
        // (p. ej. desde una pantalla de Cliente concreta); si no, el que ya
        // tenga la propia conexión (buzón dedicado a un Cliente Delegante).
        //
        // Con ancla de Empresa NO se hereda el Cliente de la conexión: sería
        // anclar el hilo a los dos planos a la vez, que es justo lo que
        // Conversacion prohíbe.
        //
        // D6=a: al Tenant solo Inbound con el papel de Tenant de origen, Comunicaciones solo le abre los hilos anclados a
        // una Empresa contratista (AmbitoComunicacionesSoloInbound). Sin Empresa, «Redactar» abriría un hilo sin ancla
        // (triaje) o anclado al Cliente del buzón, que ese Tenant no ve: se rechaza antes de enviar nada. El marco se lee
        // aquí, se vuelve a calcular antes de enviar (solo puede estrecharse) y se usa también después del envío.
        var soloHilosConEmpresa = AmbitoComunicacionesSoloInbound.Activo;
        if (soloHilosConEmpresa && request.EmpresaId is null)
            return Result.Fallo<Guid>(ErroresEnviarMensajeNuevo.SinEmpresaContratista);

        var clienteId = ClienteEmpresarialDelHilo(request, conexion.ClienteId);
        if (await ComprobarDestinoAsync(clienteId, request.EmpresaId, cancellationToken) is { } fueraDeCartera)
            return Result.Fallo<Guid>(fueraDeCartera);

        // Antes de enviar: un adjunto que no se pudiera registrar dejaría el hilo sin lo que salió.
        var preparados = await AdjuntosParaEnviar.PrepararAsync(request.Adjuntos, almacenamiento, cancellationToken);
        if (preparados.EsFallido)
            return Result.Fallo<Guid>(preparados.Error);
        request = request with { Adjuntos = preparados.Valor };

        // Se compara con las sugerencias de los hilos de este buzón con alguno de los destinatarios (Para o CC): son los
        // únicos en los que el proveedor puede agrupar el mensaje, y la conversación con otra contraparte no lo bloquea.
        var bloqueo = await comunicaciones.ComprobarEnvioPorBuzonAsync(
            alcanceDatos, invalidadorAlcance, conexion.Id, request.Destinatarios.Concat(request.Copia ?? []), request.CuerpoHtml, cancellationToken);
        if (bloqueo.EsFallido)
            return Result.Fallo<Guid>(bloqueo.Error);

        // Antes de enviar: un texto copiado de una propuesta de Vega revisada de cualquier hilo visible del buzón lleva su
        // marca (issue #2007). Un mensaje nuevo no sale del redactor de una conversación: no hay id que validar.
        var origen = await comunicaciones.OrigenDelEnvioAsync(
            alcanceDatos, respuestaSugeridaId: null, conversacionId: null, conexion.Id, request.CuerpoHtml, cancellationToken, relleno);
        if (origen.EsFallido)
            return Result.Fallo<Guid>(origen.Error);
        var sugerencia = origen.Valor;
        await registroSalida.RegistrarSalidaAsync(
            request.Origen, conexion.Id, request.Destinatarios, request.Copia, request.Adjuntos,
            request.EnvioReclamacionId, request.CentroPrioridadId, cancellationToken);

        var tokenResultado = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (tokenResultado.EsFallido)
            return Result.Fallo<Guid>(tokenResultado.Error);

        // Puerta justo antes de enviar: lo comprobado arriba (buzón, cartera, Tenant solo Inbound y conexión operativa) otra
        // vez, con lo guardado y con la autorización recalculada. Otra persona puede haberlo cambiado entre medias.
        Error? motivo = null;
        // Una baja mientras Graph responde no debe ocultar la salida, incluso si queda sin confirmar.
        DateTime salidaUtc = default;
        async Task<bool> PuedeSalirAsync(CancellationToken ct)
        {
            memorias.Descartar();
            soloHilosConEmpresa = await memorias.VolverAAcotarComunicacionesAsync(ct) || soloHilosConEmpresa;
            using var ambito = AmbitoComunicacionesSoloInbound.Fijar(soloHilosConEmpresa);
            motivo = await ComprobarAntesDeEnviarAsync(ct);
            if (motivo is null && request.Origen == OrigenSalidaComunicacion.PaqueteAcreditacion)
                motivo = request.RevalidarVisitaAsync is { } revalidar
                    ? await revalidar(ct)
                    : Error.Crear("Visita.NoEncontrada", "No encontramos esta visita.");
            if (motivo is null)
                salidaUtc = DateTime.UtcNow;
            return motivo is null;
        }

        async Task<Error?> ComprobarAntesDeEnviarAsync(CancellationToken ct)
        {
            if (soloHilosConEmpresa && request.EmpresaId is null)
                return ErroresEnviarMensajeNuevo.SinEmpresaContratista;

            var buzon = await conexionRepositorio.ObtenerAnclaGuardadaAsync(conexion.Id, ct);
            if (buzon is null
                || !await alcanceDatos.ClienteOpcionalVisibleAsync(buzon.ClienteEmpresarialId, ct)
                || !await alcanceDatos.ConexionIntegracionVisibleAsync(conexion.Id, ct))
                return Error.Crear("ConexionIntegracion.NoEncontrada", "No encontramos esta conexión.");

            // El hilo se anclaría al Cliente empresarial que el buzón tenía antes.
            var delHilo = ClienteEmpresarialDelHilo(request, buzon.ClienteEmpresarialId);
            if (delHilo != clienteId)
                return ErroresEnviarMensajeNuevo.BuzonCambioAntesDeEnviar;
            if (await ComprobarDestinoAsync(delHilo, request.EmpresaId, ct) is { } yaFueraDeCartera)
                return yaFueraDeCartera;
            if (conversacionRepositorio.HayCambiosPendientes())
                return PuertaEnvioConversacion.CambiosSinGuardar;

            return await conexionRepositorio.SigueOperativaVerificadaAsync(conexion.Id, DateTime.UtcNow, ct)
                ? null
                : Integraciones.ErroresBuzonSinVerificar.Crear();
        }

        if (!await PuedeSalirAsync(cancellationToken))
            return Result.Fallo<Guid>(motivo!);

        // La misma puerta otra vez entre crear el borrador y enviarlo: son dos llamadas a Graph.
        var envioResultado = await graphClient.EnviarNuevoMensajeAsync(
            tokenResultado.Valor, BuzonGraph.De(conexion), request.Destinatarios, request.Asunto, request.CuerpoHtml, request.Adjuntos,
            PuedeSalirAsync, cancellationToken, request.Copia,
            contenidoIaRevisada: sugerencia?.Origen == OrigenRespuestaSugerida.Vega);
        var traza = (ILogger?)logger ?? NullLogger.Instance;
        if (envioResultado.EsFallido)
        {
            var error = motivo ?? envioResultado.Error;
            if (EnvioIncierto.Es(error))
                await RegistrarSalidaAsync(confirmada: false);
            return Result.Fallo<Guid>(error);
        }

        Task RegistrarSalidaAsync(bool confirmada) =>
            salidasAceptadas.RegistrarAsync(autorizadoPor, conexion.TenantId, request.CentroPrioridadId,
                request.EnvioReclamacionId, salidaUtc, confirmada, traza);

        // El correo ya salió: nada de lo que falle desde aquí lo deshace ni se devuelve como error.
        var (mensajeExternoId, hiloExternoId) = (envioResultado.Valor.MensajeExternoId, envioResultado.Valor.HiloExternoId);
        var aceptado = new EnvioAceptado("Graph", DateTime.UtcNow, autorizadoPor, conexion.TenantId, CanalConversacion.Correo, mensajeExternoId);
        var (conexionId, remitente) = (conexion.Id, conexion.BuzonEmail);
        OrigenContenidoEnvio.TrazarEnvioAceptado(traza, "Microsoft 365", conversacionId: null, mensajeExternoId, sugerencia);

        var registro = new RegistroEnvioAceptado(
            conversacionRepositorio, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, traza);
        await RegistrarSalidaAsync(confirmada: true);
        var adjuntos = new AdjuntosDeEnvioAceptado(registro, aceptado, conversacionId: null, almacenamiento, guardado, traza);
        await adjuntos.AlmacenarAsync(request.Adjuntos);

        var identificados = await IdentificarDestinatariosAsync(request, clienteId, registro, aceptado, traza);

        var sinDestino = "no se pudo guardar o confirmar";
        Conversacion? nueva = null;
        async Task<DestinoDelRegistro?> BuscarDestinoAsync(CancellationToken ct)
        {
            // El titular del hilo se compara con lo guardado: el circuito podía tenerlo cargado con el de antes.
            var (conversacion, anterior) = await ObtenerHiloActualAsync(conexionId, hiloExternoId, ct);

            // D6=a: con el marco del Tenant solo Inbound, el mensaje no se suma a un hilo sin Empresa (triaje o un Cliente;
            // un hilo con Cliente nunca tiene Empresa): ese Tenant no lo ve. Un hilo anterior cerrado sin Empresa no se
            // escribe: tampoco se enlaza, y el mensaje abre un hilo nuevo anclado a la Empresa.
            if (soloHilosConEmpresa)
            {
                if (conversacion is { EmpresaId: null })
                {
                    sinDestino = "el proveedor lo agrupó en una conversación sin Empresa contratista, que el Tenant no ve";
                    return null;
                }

                if (anterior is { EmpresaId: null })
                    anterior = null;
            }

            // El hilo que devuelve Graph puede existir ya y estar anclado a OTRO
            // titular (mismo asunto y destinatario agrupan en Outlook). Sumar el
            // mensaje ahí lo metería en la bandeja de quien tenga ese titular en
            // cartera y lo escondería de quien tiene el nuestro — el alcance
            // comprobado arriba se perdería justo en el último paso. Un hilo sin
            // ancla (triaje) sí puede recibirlo y no se ancla aquí; desde D-6 b
            // (R-3a) solo lo ve quien pasa TriajeVisibleAsync, así que quien envía
            // con un ámbito acotado deja de ver ese mensaje. Anclarlo es un
            // incremento propio (con el marco del Tenant solo Inbound, ni siquiera ese: ver arriba).
            if ((conversacion ?? anterior) is { } existente &&
                (existente.TenantId != aceptado.TenantPropietarioId ||
                 (existente.ClienteId is not null && existente.ClienteId != clienteId) ||
                 (existente.EmpresaId is not null && existente.EmpresaId != request.EmpresaId)))
            {
                sinDestino = "el proveedor lo agrupó en una conversación de otro titular";
                return null;
            }

            if (conversacion is not null)
                return new(conversacion, EsNueva: false);

            nueva = new Conversacion(request.Asunto, clienteId, empresaId: request.EmpresaId);
            nueva.AsociarConexion(conexionId, hiloExternoId);
            if (anterior is not null)
                nueva.EnlazarConversacionAnterior(anterior);
            conversacionRepositorio.Agregar(nueva);
            return new(nueva, EsNueva: true);
        }

        var (resultado, conversacionId) = await registro.RegistrarEnHiloAsync(BuscarDestinoAsync, aceptado, (destino, intento) =>
        {
            var mensaje = destino.AgregarMensaje(
                DireccionMensaje.Saliente, aceptado.Canal, remitente, request.CuerpoHtml, intento.AceptadoEnUtc, mensajeExternoId,
                mensajeId: intento.MensajeId);
            // La conversación nueva se crea después de aceptarse el correo: su fecha es la del mensaje, no la de su alta.
            if (ReferenceEquals(destino, nueva))
                destino.AlinearFechaConLosMensajes();
            OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
            adjuntos.AdjuntarA(mensaje);
            AgregarParticipantes(destino, request, identificados);
            return Task.CompletedTask;
        }, transaccion);
        await adjuntos.TrasRegistrarAsync(resultado);

        if (resultado != ResultadoRegistro.Consta)
            traza.LogError(
                "El correo nuevo {MensajeExternoId} salió por el buzón {ConexionIntegracionId} en el hilo {HiloExternoId} y no consta: {Motivo}. Requiere reconciliación manual.",
                mensajeExternoId, conexionId, hiloExternoId, sinDestino);
        return Result.Exito(conversacionId ?? EnviarMensajeNuevoCommand.SinConversacion);
    }

    /// <summary>
    /// De quién es cada dirección. Con el correo ya fuera, no saberlo no impide registrarlo: la que falta queda sin identificar.
    /// Depende del Cliente empresarial del mensaje, no de la conversación, así que se resuelve una vez y vale para todos los
    /// intentos. Tiene que ser antes de ellos: el último guarda en una transacción, y en PostgreSQL una consulta que falla
    /// dentro la deja abortada aunque su excepción se capture, y con ella el registro del mensaje.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, (TipoParticipanteOrigen Tipo, Guid? EntidadId)>> IdentificarDestinatariosAsync(
        EnviarMensajeNuevoCommand request, Guid? clienteEmpresarial, RegistroEnvioAceptado registro, EnvioAceptado aceptado, ILogger traza)
    {
        var identificados = new Dictionary<string, (TipoParticipanteOrigen Tipo, Guid? EntidadId)>(StringComparer.OrdinalIgnoreCase);
        using var plazo = new CancellationTokenSource(TopeDeLaIdentificacion);
        foreach (var email in request.Destinatarios.Concat(request.Copia ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // Con otra identidad no se lee más: el registro lo comprobará y dejará su traza.
                if (!await registro.SigueLaIdentidadAsync(aceptado))
                    break;
                identificados[email] = await resolucionParticipante.ResolverAsync(email, clienteEmpresarial, plazo.Token);
            }
#pragma warning disable CA1031 // El mensaje ya salió: que falle la identificación no puede dejarlo sin registrar.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                traza.LogWarning(
                    "No se pudo identificar a un destinatario del correo nuevo enviado por el buzón {ConexionIntegracionId}. {Diagnostico}",
                    request.ConexionIntegracionId, DiagnosticoExcepcion.Describir(ex));
            }
        }

        return identificados;
    }

    /// <summary>
    /// Los destinatarios (Para) y las copias (Cc) son participantes del hilo igual: cambia solo el rol. Sin consultas: puede
    /// ejecutarse dentro de la transacción del último intento.
    /// </summary>
    private static void AgregarParticipantes(
        Conversacion conversacion, EnviarMensajeNuevoCommand request,
        IReadOnlyDictionary<string, (TipoParticipanteOrigen Tipo, Guid? EntidadId)> identificados)
    {
        foreach (var (email, rol) in request.Destinatarios.Select(d => (d, RolParticipante.Para))
                     .Concat((request.Copia ?? []).Select(c => (c, RolParticipante.Cc))))
        {
            // Al sumarse a un hilo ya existente el destinatario suele estar ya
            // registrado — no se duplica la fila (no hay índice único que lo
            // impida, así que la guarda va aquí).
            if (conversacion.Participantes.Any(p => p.Rol == rol && string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase)))
                continue;

            var (tipoOrigen, entidadRelacionadaId) = identificados.GetValueOrDefault(email, (TipoParticipanteOrigen.Desconocido, null));
            conversacion.AgregarParticipante(email, rol, tipoOrigen, entidadRelacionadaId);
        }
    }

    /// <summary>
    /// El hilo del proveedor con lo guardado: la conversación activa o, si no hay, la última cerrada. Buscarla y releerla son
    /// dos lecturas, y otra persona puede cerrarla o reabrirla entre ambas: manda el estado de la segunda, para no escribir en
    /// una cerrada que ya tiene continuación.
    /// </summary>
    private async Task<(Conversacion? Activa, Conversacion? Cerrada)> ObtenerHiloActualAsync(
        Guid conexionId, string hiloExternoId, CancellationToken cancellationToken)
    {
        async Task<Conversacion?> ReleerAsync(Conversacion? hallada) =>
            hallada is null ? null : await conversacionRepositorio.ObtenerActualPorIdAsync(hallada.Id, cancellationToken);

        var activa = await ReleerAsync(await conversacionRepositorio.ObtenerPorHiloExternoAsync(conexionId, hiloExternoId, cancellationToken));
        if (activa is { Estado: EstadoConversacion.Cerrada })
            activa = await ReleerAsync(await conversacionRepositorio.ObtenerPorHiloExternoAsync(conexionId, hiloExternoId, cancellationToken));
        if (activa is { Estado: not EstadoConversacion.Cerrada })
            return (activa, null);

        var cerrada = await ReleerAsync(
            await conversacionRepositorio.ObtenerUltimaCerradaPorHiloExternoAsync(conexionId, hiloExternoId, cancellationToken));
        return cerrada is { Estado: not EstadoConversacion.Cerrada } ? (cerrada, null) : (null, cerrada);
    }

    /// <summary>El Cliente empresarial al que se ancla el hilo nuevo: ninguno con ancla de Empresa; si no, el pedido o el del buzón.</summary>
    private static Guid? ClienteEmpresarialDelHilo(EnviarMensajeNuevoCommand request, Guid? delBuzon) =>
        request.EmpresaId is null ? request.ClienteId ?? delBuzon : null;

    /// <summary>
    /// Quien redacta no puede abrir un hilo anclado a un Cliente empresarial o a una Empresa que no tiene en cartera.
    /// Null si puede.
    /// </summary>
    private async Task<Error?> ComprobarDestinoAsync(Guid? clienteEmpresarial, Guid? empresa, CancellationToken cancellationToken)
    {
        if (clienteEmpresarial is { } cliente && !await alcanceDatos.ClienteVisibleAsync(cliente, cancellationToken))
            return Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente.");
        if (empresa is { } empresaDelHilo && !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresaDelHilo, cancellationToken))
            return Error.Crear("Empresa.NoEncontrada", "No encontramos esta empresa.");
        return null;
    }
}
