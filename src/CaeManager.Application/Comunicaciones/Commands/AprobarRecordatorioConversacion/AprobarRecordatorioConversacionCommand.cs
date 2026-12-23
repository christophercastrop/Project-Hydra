using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;

/// <param name="CuerpoHtml">El borrador tal como lo dejó el Gestor CAE: es lo que se envía.</param>
/// <param name="VersionVista">
/// La <c>VersionConversacion</c> de la propuesta que mostraba la pantalla. El envío responde al último entrante, y uno atrasado de
/// otro interlocutor lo cambia sin terminar la espera: si la conversación ya no está en esta versión, no sale nada. No es
/// autoridad (el acceso se comprueba igual, y antes) y no hay valor que se salte la comparación.
/// </param>
[AreaDelEncargo("Comunicaciones")]
public record AprobarRecordatorioConversacionCommand(Guid ConversacionId, Guid PropuestaId, string CuerpoHtml, Guid VersionVista) : ICommand;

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
/// <b>Como mucho un envío.</b> La propuesta se marca Aprobada y se guarda <i>antes</i> de enviar: si otra persona la
/// aprueba a la vez, su guardado choca con el token de concurrencia y no envía nada. Si el envío falla, la propuesta vuelve
/// a Pendiente para poder reintentarlo. Si la conversación ya salió de la espera (llegó la respuesta, cambió el estado),
/// la propuesta se descarta y no se envía: también si salió después de aprobarla, porque el envío vuelve a comprobar la
/// vigencia justo antes de llamar a Graph.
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
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<AprobarRecordatorioConversacionCommand, Result>
{
    public static readonly Error ErrorYaNoAplica = Error.Crear(
        "Recordatorio.YaNoAplica", "La conversación ya no está esperando respuesta: el recordatorio se ha descartado.");

    public async Task<Result> Handle(AprobarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversaciones, conexiones, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(puerta.Error);
        var conversacion = puerta.Valor;

        var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, cancellationToken);
        if (propuesta is null || propuesta.ConversacionId != conversacion.Id)
            return Result.Fallo(Error.Crear("Recordatorio.NoEncontrado", "No encontramos este recordatorio."));

        var ahora = DateTime.UtcNow;
        if (propuesta.Estado == EstadoPropuestaRecordatorio.Pendiente && !propuesta.SigueVigentePara(conversacion))
        {
            propuesta.Descartar(ahora);
            conversaciones.ExigirMismaVersionAlGuardar(conversacion);
            await GuardarAsync(cancellationToken);
            return Result.Fallo(ErrorYaNoAplica);
        }

        // Después de la vigencia: si la espera terminó, el motivo es ese. Una propuesta ya resuelta la rechaza Aprobar con el suyo.
        if (propuesta.Estado == EstadoPropuestaRecordatorio.Pendiente && conversacion.Version != request.VersionVista)
            return Result.Fallo(PuertaEnvioConversacion.CambioAntesDeEnviar);

        var aprobacion = propuesta.Aprobar(ahora);
        if (aprobacion.EsFallido)
            return aprobacion;
        conversaciones.ExigirMismaVersionAlGuardar(conversacion);
        await GuardarAsync(cancellationToken);

        Result envio;
        try
        {
            envio = await responder.Handle(
                new ResponderConversacionCommand(conversacion.Id, request.CuerpoHtml)
                {
                    Recordatorio = new RecordatorioAprobado(propuesta, request.VersionVista)
                }, cancellationToken);
        }
        catch
        {
            await LiberarAsync(propuesta.Id, yaNoAplica: false);
            throw;
        }

        if (envio.EsFallido)
            await LiberarAsync(propuesta.Id, yaNoAplica: envio.Error.Codigo == ErrorYaNoAplica.Codigo);

        return envio;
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
    private async Task LiberarAsync(Guid propuestaId, bool yaNoAplica)
    {
        descarteCambios.DescartarCambiosPendientes();
        var recargada = await propuestas.ObtenerPorIdAsync(propuestaId, CancellationToken.None);
        if (recargada is null) return;
        recargada.LiberarTrasEnvioFallido();
        if (yaNoAplica)
            recargada.Descartar(DateTime.UtcNow);
        await GuardarAsync(CancellationToken.None);
    }
}
