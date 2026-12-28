using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;

/// <param name="EjecutivoVisto">
/// Quién la atendía en la pantalla desde la que se reasigna. Se compara esto y no la versión de la conversación, que también
/// cambia con cada mensaje.
/// </param>
[AreaDelEncargo("Comunicaciones")]
public record AsignarEjecutivoConversacionCommand(Guid ConversacionId, Guid? EjecutivoId, Guid? EjecutivoVisto) : ICommand;

public class AsignarEjecutivoConversacionCommandValidator : AbstractValidator<AsignarEjecutivoConversacionCommand>
{
    public AsignarEjecutivoConversacionCommandValidator()
    {
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La asignación debe indicar una conversación.");
    }
}

/// <summary>
/// La cuenta debe ser visible en el Tenant activo. En WhatsApp también debe poder atender al Cliente empresarial
/// de la conversación o, si todavía no se ha identificado, la cola de triaje, y lo que le da ese acceso queda retenido
/// hasta confirmar (<see cref="ElegibilidadRetenida"/>).
/// </summary>
public class AsignarEjecutivoConversacionCommandHandler(
    IConversacionRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    IDirectorioUsuariosService directorioUsuarios,
    ElegibilidadRetenida elegibilidadResponsable,
    ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork)
    : IRequestHandler<AsignarEjecutivoConversacionCommand, Result>
{
    /// <summary>Otra persona la reasignó desde que se abrió: no se guarda nada y hay que volver a leerla.</summary>
    public const string CodigoYaReasignada = "AsignarEjecutivoConversacion.YaReasignada";

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Common.Recursos.ErroresAccesoEfectivo", typeof(AsignarEjecutivoConversacionCommandHandler).Assembly);

    public async Task<Result> Handle(AsignarEjecutivoConversacionCommand request, CancellationToken cancellationToken)
    {
        // Antes de abrir: un fallo dentro vacía el contexto y perdería lo que el circuito tuviera sin guardar.
        if (repositorio.HayCambiosPendientes())
            return Result.Fallo(AlcanceDeMensajesDeConversacion.CambiosSinGuardar);

        return await transaccion.EjecutarConcesionAsync(ct => AsignarAsync(request, ct), cancellationToken);
    }

    private async Task<Result> AsignarAsync(AsignarEjecutivoConversacionCommand request, CancellationToken cancellationToken)
    {
        var carga = await alcanceDatos.CargarParaModificarAsync(
            repositorio, request.ConversacionId, PuertaEnvioConversacion.NoEncontrada, cancellationToken);
        if (carga.EsFallido)
            return Result.Fallo(carga.Error);
        var conversacion = carga.Valor;

        if (conversacion.EjecutivoAsignadoId == request.EjecutivoId)
            return Result.Exito();
        if (conversacion.EjecutivoAsignadoId != request.EjecutivoVisto)
            return Result.Fallo(Error.Crear(CodigoYaReasignada, Textos.GetString("ConversacionYaReasignada")!));

        if (request.EjecutivoId is { } ejecutivoId)
        {
            if (!await directorioUsuarios.EsVisibleEnTenantActualAsync(ejecutivoId, cancellationToken))
                return Result.Fallo(Error.Crear(
                    "AsignarEjecutivoConversacion.EjecutivoNoValido", "No encontramos a ese usuario en tu organización."));

            if (conversacion.Canal == CanalConversacion.WhatsApp)
            {
                var motivo = await elegibilidadResponsable.EvaluarParaClienteEmpresarialAsync(
                    ejecutivoId, conversacion.ClienteId, cancellationToken);
                if (motivo.EsFallido)
                    return Result.Fallo(Error.Crear(
                        "AsignarEjecutivoConversacion.CambioEnCurso", Textos.GetString("CambioEnCursoDeOtraPersona")!));
                if (motivo.Valor is not null)
                    return Result.Fallo(Error.Crear(
                        "AsignarEjecutivoConversacion.NoPuedeAtender", Textos.GetString("NoPuedeAtenderConversacion")!));
            }
        }

        conversacion.Asignar(request.EjecutivoId);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
