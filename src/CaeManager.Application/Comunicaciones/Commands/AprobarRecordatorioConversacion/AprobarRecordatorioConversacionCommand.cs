using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;

/// <param name="CuerpoHtml">El borrador tal como lo dejó el Gestor CAE: es lo que se envía.</param>
/// <param name="VersionVista">
/// La <c>VersionConversacion</c> de la propuesta que mostraba la pantalla. El envío responde al último entrante, y uno atrasado de
/// otro interlocutor lo cambia sin terminar la espera: si la conversación ya no está en esta versión, no sale nada. No es
/// autoridad (el acceso se comprueba igual, y antes) y no hay valor que se salte la comparación.
/// </param>
/// <param name="OtraDireccionVista">
/// Se ha avisado de que el correo pide la respuesta en otra dirección. El recordatorio va siempre a quien lo escribió, que es el «Para»
/// que se enseña; sin el aviso no sale. Para usar la otra se responde desde la conversación.
/// </param>
[AreaDelEncargo("Comunicaciones")]
public record AprobarRecordatorioConversacionCommand(Guid ConversacionId, Guid PropuestaId, string CuerpoHtml, Guid VersionVista, bool OtraDireccionVista = false) : ICommand;

public class AprobarRecordatorioConversacionCommandValidator : AbstractValidator<AprobarRecordatorioConversacionCommand>
{
    public AprobarRecordatorioConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("El recordatorio debe pertenecer a una conversación.");
        RuleFor(c => c.PropuestaId).NotEmpty().WithMessage("Falta el recordatorio que se aprueba.");
        RuleFor(c => c.CuerpoHtml).NotEmpty().WithMessage("El recordatorio no puede estar vacío.");
        RuleFor(c => c.VersionVista).NotEmpty().WithMessage("Falta la versión de la conversación del recordatorio.");
        // Mismas reglas que ResponderConversacionCommandValidator: el envío no pasa por su pipeline (ver el handler).
        RuleFor(c => c.CuerpoHtml)
            .Must(texto => texto is null || VariablesPlantillaRespuesta.Pendientes(texto).Count == 0)
            .WithMessage("Completa las variables de la plantilla antes de enviar.");
    }
}

/// <summary>
/// El Gestor CAE aprueba el recordatorio que TALVEG propuso y se envía (decisión del 2026-10-17: se propone, se aprueba,
/// nada se envía solo). Quién puede lo decide <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/>; aquí va el
/// escalón de <b>alcance</b>, el mismo que responder el hilo: <see cref="PuertaEnvioConversacion"/>, con lo guardado y antes
/// de Aprobar o Descartar, que guardan. El handler de la respuesta la vuelve a pasar antes de enviar.
///
/// <para>
/// <b>El envío es el de la respuesta normal</b>: se llama al handler de <see cref="ResponderConversacionCommand"/>
/// directamente, no por MediatR. Volver a entrar en el pipeline desde un handler bloquearía la puerta de acceso a datos
/// (<c>SerializacionAccesoDatosBehavior</c>) y repetiría comprobaciones que este comando ya pasó; por eso este validador
/// copia las reglas del de la respuesta.
/// </para>
///
/// <para>
/// <b>Como mucho un envío.</b> Con Graph se guarda primero la reserva y solo en la última puerta se pasa a Aprobada. Si otra persona la
/// aprueba a la vez, su guardado choca con el token de concurrencia y no envía nada. Si consta que el correo no salió, la
/// propuesta vuelve a Pendiente para poder reintentarlo; si no se sabe (<see cref="EnvioIncierto"/>), se queda Aprobada para
/// que no salga dos veces. Si la conversación ya salió de la espera (llegó la respuesta, cambió el estado),
/// la propuesta se descarta y no se envía: también si salió después de aprobarla, porque el envío vuelve a comprobar la
/// vigencia justo antes de llamar a Graph.
/// </para>
///
/// <para>
/// <b>Si la conversación cambia mientras se decide</b>, no se escribe ningún descarte: solo se averigua el motivo, con el acceso
/// comprobado otra vez (<see cref="AveriguarMotivoAsync"/>), para decir que la espera terminó y no solo que algo ha cambiado. La
/// propuesta que queda Pendiente sin espera no se puede aprobar, no se ofrece (<see cref="RecordatoriosPropuestosPendientes"/>) y
/// la descarta el proceso de fondo que propone los recordatorios.
/// </para>
///
/// <para>
/// <b>Solo sobre la versión que se veía.</b> La conversación se relee, así que una copia antigua del circuito no es un conflicto,
/// pero lo guardado tiene que seguir en <see cref="AprobarRecordatorioConversacionCommand.VersionVista"/>: si no, no se aprueba ni
/// sale nada. La respuesta la vuelve a leer, y la compara otra vez con esa misma versión antes de elegir a quién responde.
/// Los dos guardados previos al envío comparan además su versión (<see cref="IConversacionRepository.ExigirMismaVersionAlGuardar"/>):
/// si otra persona la guarda mientras se decide, hay conflicto y no sale nada. Compararla no la renueva, para no hacer chocar
/// el registro de un mensaje que otra persona ya haya enviado. El guardado que libera la propuesta no la compara: tiene que
/// poder hacerse siempre.
/// </para>
/// </summary>
public class AprobarRecordatorioConversacionCommandHandler(
    IConversacionRepository conversaciones,
    IConexionIntegracionRepository conexiones,
    IPropuestaRecordatorioConversacionRepository propuestas,
    IAlcanceDatosService alcanceDatos,
    IRequestHandler<ResponderConversacionCommand, Result> responder,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    MemoriasDeAutorizacion memorias,
    ILogger<AprobarRecordatorioConversacionCommandHandler> logger)
    : IRequestHandler<AprobarRecordatorioConversacionCommand, Result>
{
    public static readonly Error ErrorYaNoAplica = Error.Crear(
        "Recordatorio.YaNoAplica", "La conversación ya no está esperando respuesta: este recordatorio ya no hace falta.");

    public async Task<Result> Handle(AprobarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversaciones, conexiones, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(EsCambio(puerta.Error) ? await AveriguarMotivoAsync(request, cancellationToken) : puerta.Error);
        var conversacion = puerta.Valor;

        var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, cancellationToken);
        if (propuesta is null || propuesta.ConversacionId != conversacion.Id)
            return Result.Fallo(Error.Crear("Recordatorio.NoEncontrado", "No encontramos este recordatorio."));

        var ahora = DateTime.UtcNow;
        if (YaNoAplica(propuesta, conversacion))
        {
            if (propuesta.Descartar(ahora).EsExitoso)
            {
                conversaciones.ExigirMismaVersionAlGuardar(conversacion);
                await GuardarSiSigueLaEsperaAsync(request, cancellationToken);
            }

            return Result.Fallo(ErrorYaNoAplica);
        }

        // Después de la vigencia: si la espera terminó, el motivo es ese. Una propuesta ya resuelta la rechaza Aprobar con el suyo.
        if (propuesta.Estado == EstadoPropuestaRecordatorio.Pendiente && conversacion.Version != request.VersionVista)
            return Result.Fallo(PuertaEnvioConversacion.CambioAntesDeEnviar);

        // El remitente simulado no hace una entrega externa. Su aprobación mantiene el camino local.
        var usaGraph = conversacion.ConexionIntegracionId.HasValue;
        var aprobacion = usaGraph ? propuesta.ReservarParaGraph(ahora) : propuesta.Aprobar(ahora);
        if (aprobacion.EsFallido)
            return aprobacion;
        conversaciones.ExigirMismaVersionAlGuardar(conversacion);
        if (!await GuardarSiSigueLaEsperaAsync(request, cancellationToken))
            return Result.Fallo(ErrorYaNoAplica);

        // La versión identifica al dueño de la reserva incluso si el proceso de fondo la liberó y alguien
        // volvió a aprobar la misma propuesta. La comparación de EF cubre la carrera entre leer y guardar.
        var versionPropia = propuesta.Version;
        async Task<Result> IniciarEnvioAsync(CancellationToken ct)
        {
            var actual = await propuestas.ObtenerPorIdAsync(propuesta.Id, ct);
            if (actual is null || actual.Version != versionPropia)
                return Result.Fallo(PropuestaRecordatorioConversacion.ErrorYaResuelta);

            var inicio = actual.IniciarEnvioReservado();
            if (inicio.EsFallido) return inicio;

            await GuardarAsync(ct);
            versionPropia = actual.Version;
            return Result.Exito();
        }

        Result envio;
        try
        {
            envio = await responder.Handle(
                new ResponderConversacionCommand(
                    conversacion.Id, request.CuerpoHtml, request.VersionVista, OtraDireccionVista: request.OtraDireccionVista)
                {
                    Recordatorio = propuesta,
                    IniciarEnvioReservado = usaGraph ? IniciarEnvioAsync : null
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            await LiberarAsync(propuesta.Id, versionPropia, yaNoAplica: false);
            // El remitente simulado guarda el mensaje sin repetir la puerta: si choca, puede ser que la espera terminara.
            if (ex is DbUpdateConcurrencyException && await ChocoPorqueTerminoLaEsperaAsync(request))
                return Result.Fallo(ErrorYaNoAplica);
            throw;
        }

        if (envio.EsFallido && EnvioIncierto.Es(envio.Error))
        {
            // Pudo salir: se queda Aprobada, porque ofrecerla otra vez permitiría enviar dos veces el mismo recordatorio.
            descarteCambios.DescartarCambiosPendientes();
            logger.LogWarning(
                "No consta si el recordatorio {PropuestaId} de la conversación {ConversacionId} salió: la propuesta se queda Aprobada.",
                request.PropuestaId, request.ConversacionId);
            return envio;
        }

        if (envio.EsFallido)
            await LiberarAsync(propuesta.Id, versionPropia, yaNoAplica: envio.Error.Codigo == ErrorYaNoAplica.Codigo);

        return envio.EsFallido && EsCambio(envio.Error)
            ? Result.Fallo(await AveriguarMotivoAsync(request, cancellationToken))
            : envio;
    }

    private static bool EsCambio(Error error) => error.Codigo == PuertaEnvioConversacion.CambioAntesDeEnviar.Codigo;

    /// <summary>La espera terminó y nadie tiene la propuesta Aprobada: si la tiene otra persona, su envío está en curso.</summary>
    private static bool YaNoAplica(PropuestaRecordatorioConversacion propuesta, Conversacion conversacion) =>
        propuesta.Estado != EstadoPropuestaRecordatorio.Aprobada && !propuesta.SigueVigentePara(conversacion);

    /// <summary>
    /// La conversación cambió mientras se decidía. Solo lee: vuelve a abrir la puerta con la autorización recalculada y dice por
    /// qué no sale nada, que es lo que diga la puerta, que la espera terminó o, si sigue, que la conversación ha cambiado.
    /// </summary>
    private async Task<Error> AveriguarMotivoAsync(AprobarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        var puerta = await PuertaEnvioConversacion.ReabrirAsync(
            conversaciones, conexiones, alcanceDatos, memorias, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return puerta.Error;

        var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, cancellationToken);
        return propuesta is not null && propuesta.ConversacionId == request.ConversacionId && YaNoAplica(propuesta, puerta.Valor)
            ? ErrorYaNoAplica
            : PuertaEnvioConversacion.CambioAntesDeEnviar;
    }

    /// <summary>
    /// Tras un conflicto al guardar, si fue porque la espera terminó. En cualquier otro caso sigue el conflicto original, también
    /// si averiguarlo falla: ese segundo fallo solo se traza, sin su mensaje ni datos. Sin el token del comando, para que
    /// cancelarlo no se confunda con un fallo de la lectura.
    /// </summary>
    private async Task<bool> ChocoPorqueTerminoLaEsperaAsync(AprobarRecordatorioConversacionCommand request)
    {
        try
        {
            return (await AveriguarMotivoAsync(request, CancellationToken.None)).Codigo == ErrorYaNoAplica.Codigo;
        }
        catch (Exception ex)
        {
            logger.LogError(
                "No se pudo comprobar si la espera de la conversación {ConversacionId} terminó tras un conflicto al aprobar su recordatorio. {Diagnostico}",
                request.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    /// <summary>False si no se guardó porque la espera terminó mientras tanto. Cualquier otro conflicto se propaga.</summary>
    private async Task<bool> GuardarSiSigueLaEsperaAsync(AprobarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        try
        {
            await GuardarAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            if (await ChocoPorqueTerminoLaEsperaAsync(request))
                return false;
            throw;
        }
    }

    /// <summary>
    /// Un guardado fallido no puede dejar la propuesta modificada en el contexto: en Blazor Server vive lo que el circuito y
    /// el siguiente comando la guardaría (ver <see cref="IDescarteCambiosPendientes"/>).
    /// </summary>
    private async Task GuardarAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }
    }

    /// <summary>
    /// El envío no salió: se sueltan los cambios a medias del envío y la propuesta vuelve a Pendiente, o queda Descartada si
    /// la espera terminó mientras se enviaba (volver a ofrecerla no tendría sentido). Sin el token del
    /// comando a propósito: si el Gestor CAE cerró la pantalla, la propuesta no puede quedarse Aprobada sin correo enviado.
    /// </summary>
    private async Task LiberarAsync(Guid propuestaId, Guid versionPropia, bool yaNoAplica)
    {
        descarteCambios.DescartarCambiosPendientes();
        var recargada = await propuestas.ObtenerPorIdAsync(propuestaId, CancellationToken.None);
        if (recargada is null || recargada.Version != versionPropia) return;
        recargada.LiberarTrasEnvioFallido();
        if (yaNoAplica)
            recargada.Descartar(DateTime.UtcNow);
        await GuardarAsync(CancellationToken.None);
    }
}
