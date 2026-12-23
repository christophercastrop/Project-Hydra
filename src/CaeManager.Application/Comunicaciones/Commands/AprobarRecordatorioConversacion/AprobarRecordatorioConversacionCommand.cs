using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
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
/// vigencia justo antes de llamar a Graph, o mientras se decidía. Que la espera terminó se dice antes que «ha cambiado», y
/// nunca antes de comprobar el acceso: todo descarte pasa por <see cref="DescartarSiTerminoLaEsperaAsync"/>.
/// </para>
///
/// <para>
/// <b>Solo sobre la versión que se veía.</b> La conversación se relee, así que una copia antigua del circuito no es un conflicto,
/// pero lo guardado tiene que seguir en <see cref="AprobarRecordatorioConversacionCommand.VersionVista"/>: si no, no se aprueba ni
/// sale nada. La respuesta la vuelve a leer, y la compara otra vez con esa misma versión antes de elegir a quién responde.
/// El guardado previo al envío compara además su versión (<see cref="IConversacionRepository.ExigirMismaVersionAlGuardar"/>):
/// si otra persona la guarda mientras se decide, hay conflicto y no sale nada. Compararla no la renueva, para no hacer chocar
/// el registro de un mensaje que otra persona ya haya enviado. El guardado que descarta la propuesta también la compara; el que la
/// libera, no: tiene que poder hacerse siempre, y solo deshace la reserva de este mismo comando.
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
        "Recordatorio.YaNoAplica", "La conversación ya no está esperando respuesta: el recordatorio se ha descartado.");

    private const int IntentosDeDescarte = 3;

    public async Task<Result> Handle(AprobarRecordatorioConversacionCommand request, CancellationToken cancellationToken)
    {
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversaciones, conexiones, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(EsCambio(puerta.Error) ? await DescartarSiTerminoLaEsperaAsync(request) : puerta.Error);
        var conversacion = puerta.Valor;

        var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, cancellationToken);
        if (propuesta is null || propuesta.ConversacionId != conversacion.Id)
            return Result.Fallo(Error.Crear("Recordatorio.NoEncontrado", "No encontramos este recordatorio."));

        if (propuesta.Estado == EstadoPropuestaRecordatorio.Pendiente && !propuesta.SigueVigentePara(conversacion))
            return Result.Fallo(await DescartarSiTerminoLaEsperaAsync(request));

        // Después de la vigencia: si la espera terminó, el motivo es ese. Una propuesta ya resuelta la rechaza Aprobar con el suyo.
        if (propuesta.Estado == EstadoPropuestaRecordatorio.Pendiente && conversacion.Version != request.VersionVista)
            return Result.Fallo(PuertaEnvioConversacion.CambioAntesDeEnviar);

        var aprobacion = propuesta.Aprobar(DateTime.UtcNow);
        if (aprobacion.EsFallido)
            return aprobacion;
        conversaciones.ExigirMismaVersionAlGuardar(conversacion);
        try
        {
            await GuardarAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (await ChocoPorqueTerminoLaEsperaAsync(request))
                return Result.Fallo(ErrorYaNoAplica);
            throw;
        }

        Result envio;
        try
        {
            envio = await responder.Handle(
                new ResponderConversacionCommand(conversacion.Id, request.CuerpoHtml, request.VersionVista) { Recordatorio = propuesta },
                cancellationToken);
        }
        catch (Exception ex)
        {
            await LiberarAsync(propuesta.Id);
            // El remitente simulado guarda el mensaje sin repetir la puerta: si choca, puede ser que la espera terminara.
            if (ex is DbUpdateConcurrencyException && await ChocoPorqueTerminoLaEsperaAsync(request))
                return Result.Fallo(ErrorYaNoAplica);
            throw;
        }

        if (envio.EsExitoso)
            return envio;

        await LiberarAsync(propuesta.Id);
        return EsCambio(envio.Error) || envio.Error.Codigo == ErrorYaNoAplica.Codigo
            ? Result.Fallo(await DescartarSiTerminoLaEsperaAsync(request))
            : envio;
    }

    private static bool EsCambio(Error error) => error.Codigo == PuertaEnvioConversacion.CambioAntesDeEnviar.Codigo;

    /// <summary>
    /// La conversación cambió mientras se decidía, o su espera ya terminó. Vuelve a abrir la puerta con la autorización recalculada
    /// y, si la espera terminó, deja la propuesta Descartada comparando la versión que se acaba de autorizar. Si algo cambia otra
    /// vez entre medias, se decide desde el principio, un número fijo de veces; agotadas, queda el conflicto de siempre.
    /// Devuelve por qué no sale nada: lo que diga la puerta, que la espera terminó o, si sigue, que la conversación ha cambiado.
    /// Una propuesta que otra persona tiene Aprobada no se toca: su envío está en curso. Como <see cref="LiberarAsync"/>, no se
    /// cancela con el comando: aunque el Gestor CAE cierre la pantalla, la propuesta no se queda Pendiente sin espera.
    /// </summary>
    private async Task<Error> DescartarSiTerminoLaEsperaAsync(AprobarRecordatorioConversacionCommand request)
    {
        for (var intento = 1; intento <= IntentosDeDescarte; intento++)
        {
            var puerta = await PuertaEnvioConversacion.ReabrirAsync(
                conversaciones, conexiones, alcanceDatos, memorias, request.ConversacionId, ViaEnvioConversacion.Correo, CancellationToken.None);
            if (puerta.EsFallido)
            {
                if (EsCambio(puerta.Error))
                    continue;
                return puerta.Error;
            }

            var propuesta = await propuestas.ObtenerPorIdAsync(request.PropuestaId, CancellationToken.None);
            if (propuesta is null || propuesta.ConversacionId != request.ConversacionId
                || propuesta.Estado == EstadoPropuestaRecordatorio.Aprobada || propuesta.SigueVigentePara(puerta.Valor))
                break;
            if (propuesta.Estado == EstadoPropuestaRecordatorio.Descartada)
                return ErrorYaNoAplica;

            propuesta.Descartar(DateTime.UtcNow);
            conversaciones.ExigirMismaVersionAlGuardar(puerta.Valor);
            try
            {
                await GuardarAsync(CancellationToken.None);
                return ErrorYaNoAplica;
            }
            catch (DbUpdateConcurrencyException) when (intento < IntentosDeDescarte)
            {
                // Lo pendiente ya está suelto: se vuelve a decidir con lo que haya guardado la otra persona.
            }
        }

        return PuertaEnvioConversacion.CambioAntesDeEnviar;
    }

    /// <summary>
    /// Tras un conflicto al guardar: si fue porque la espera terminó, la propuesta queda Descartada. En cualquier otro caso
    /// sigue el conflicto original, también si averiguarlo falla: ese segundo fallo solo se traza, sin su mensaje ni datos.
    /// </summary>
    private async Task<bool> ChocoPorqueTerminoLaEsperaAsync(AprobarRecordatorioConversacionCommand request)
    {
        try
        {
            return (await DescartarSiTerminoLaEsperaAsync(request)).Codigo == ErrorYaNoAplica.Codigo;
        }
        catch (Exception ex)
        {
            descarteCambios.DescartarCambiosPendientes();
            logger.LogError(
                "No se pudo comprobar si la espera de la conversación {ConversacionId} terminó tras un conflicto al aprobar su recordatorio. {Diagnostico}",
                request.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            return false;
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
    /// El envío no salió: se sueltan los cambios a medias del envío y la propuesta vuelve a Pendiente. Si la espera terminó mientras
    /// se enviaba, la descarta después <see cref="DescartarSiTerminoLaEsperaAsync"/>. Sin el token del
    /// comando a propósito: si el Gestor CAE cerró la pantalla, la propuesta no puede quedarse Aprobada sin correo enviado.
    /// Son dos guardados: si el proceso cae entre liberar y descartar, la propuesta queda Pendiente sin espera; no se puede
    /// aprobar, y la descarta el proceso de fondo que propone los recordatorios.
    /// </summary>
    private async Task LiberarAsync(Guid propuestaId)
    {
        descarteCambios.DescartarCambiosPendientes();
        var recargada = await propuestas.ObtenerPorIdAsync(propuestaId, CancellationToken.None);
        if (recargada is null) return;
        recargada.LiberarTrasEnvioFallido();
        await GuardarAsync(CancellationToken.None);
    }
}
