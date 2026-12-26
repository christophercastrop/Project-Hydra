using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Centros.Commands.EliminarCentros;

/// <summary>Borrado en lote — ver EliminarClientesCommand para el criterio de éxito parcial.</summary>
[AreaDelEncargo("Centros")]
public record EliminarCentrosCommand(IReadOnlyList<Guid> Ids) : ICommand<ResultadoEliminacionLoteDto>;

public class EliminarCentrosCommandValidator : AbstractValidator<EliminarCentrosCommand>
{
    public EliminarCentrosCommandValidator() => RuleFor(c => c.Ids).NotEmpty();
}

public class EliminarCentrosCommandHandler(
    ICentroRepository repositorio,
    IAsignacionRepository asignaciones,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    IInvalidadorAlcance invalidadorAlcance,
    ITenantActual tenantActual)
    : IRequestHandler<EliminarCentrosCommand, Result<ResultadoEliminacionLoteDto>>
{
    /// <summary>El lote entero va bajo un solo candado, el mismo que en EliminarCentroCommand.</summary>
    public async Task<Result<ResultadoEliminacionLoteDto>> Handle(EliminarCentrosCommand request, CancellationToken cancellationToken)
    {
        Result<ResultadoEliminacionLoteDto>? detalle = null;
        // Los que mandó dar de baja el último intento que llegó a guardar.
        IReadOnlyCollection<Guid> enviados = [];
        var resultado = await serializacionAltas.EjecutarAsync(async ct =>
        {
            invalidadorAlcance.Invalidar();
            detalle = await EliminarAsync(request, enviados, ids => enviados = ids, ct);
            return detalle;
        }, cancellationToken);
        return resultado.EsExitoso ? detalle! : Result.Fallo<ResultadoEliminacionLoteDto>(resultado.Error);
    }

    private async Task<Result<ResultadoEliminacionLoteDto>> EliminarAsync(
        EliminarCentrosCommand request, IReadOnlyCollection<Guid> enviadosAntes, Action<IReadOnlyCollection<Guid>> antesDeGuardar,
        CancellationToken cancellationToken)
    {
        // Auditoría Módulo 5, hallazgo crítico 7/9 — ver EliminarCentroCommand.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<ResultadoEliminacionLoteDto>(Error.Crear("Centro.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        var eliminados = 0;
        var idsEliminados = new List<Guid>();
        var porGuardar = new List<Guid>();
        var errores = new List<string>();

        foreach (var id in request.Ids)
        {
            // Reintento tras un COMMIT confirmado que se comunicó como error transitorio — ver EliminarCentroCommand.
            if (enviadosAntes.Contains(id) && !idsEliminados.Contains(id)
                && await repositorio.ObtenerIncluidoEliminadoActualizadoAsync(id, tenantActual.TenantId, cancellationToken)
                    is { EstaEliminado: true })
            {
                eliminados++;
                idsEliminados.Add(id);
                continue;
            }

            var centro = await repositorio.ObtenerPorIdAsync(id, cancellationToken);
            // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
            if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
            {
                errores.Add("Un centro ya no existía.");
                continue;
            }

            centro.MarcarComoEliminado(usuarioId.Value);
            await CierreDeAsignaciones.PorCentroEliminadoAsync(asignaciones, centro.Id, cancellationToken);
            eliminados++;
            idsEliminados.Add(centro.Id);
            porGuardar.Add(centro.Id);
        }

        antesDeGuardar(idsEliminados);
        await repositorio.GuardarBajasAsync(porGuardar, ct => unitOfWork.SaveChangesAsync(ct), cancellationToken);

        return Result.Exito(new ResultadoEliminacionLoteDto(eliminados, errores, idsEliminados));
    }
}
