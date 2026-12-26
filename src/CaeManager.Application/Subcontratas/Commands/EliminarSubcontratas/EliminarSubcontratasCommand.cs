using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Subcontratas.Commands.EliminarSubcontratas;

/// <summary>Borrado en lote — ver EliminarClientesCommand para el criterio de éxito parcial.</summary>
[AreaDelEncargo("Subcontratas")]
public record EliminarSubcontratasCommand(IReadOnlyList<Guid> Ids) : ICommand<ResultadoEliminacionLoteDto>;

public class EliminarSubcontratasCommandValidator : AbstractValidator<EliminarSubcontratasCommand>
{
    public EliminarSubcontratasCommandValidator() => RuleFor(c => c.Ids).NotEmpty();
}

public class EliminarSubcontratasCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EliminarSubcontratasCommand, Result<ResultadoEliminacionLoteDto>>
{
    public Task<Result<ResultadoEliminacionLoteDto>> Handle(EliminarSubcontratasCommand request, CancellationToken cancellationToken) =>
        BajaDeEmpresa.EjecutarLoteAsync(
            empresaPropia, invalidadorAlcance, ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result<ResultadoEliminacionLoteDto>> EliminarAsync(
        EliminarSubcontratasCommand request, CancellationToken cancellationToken)
    {
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<ResultadoEliminacionLoteDto>(Error.Crear("Subcontrata.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        var eliminados = new List<Guid>();
        var errores = new List<string>();

        foreach (var id in request.Ids)
        {
            var subcontrata = await repositorio.ObtenerPorIdAsync(id, cancellationToken);
            if (subcontrata is null || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            {
                errores.Add("Una subcontrata ya no existía.");
                continue;
            }

            if (await repositorio.TieneTrabajadoresComoSubcontrataAsync(id, cancellationToken))
            {
                errores.Add($"{subcontrata.RazonSocial}: tiene trabajadores.");
                continue;
            }

            if (await BajaDeEmpresa.TieneCentrosAsync(subcontrata, repositorio, cancellationToken))
            {
                errores.Add($"{subcontrata.RazonSocial}: tiene centros activos.");
                continue;
            }

            if (await repositorio.TieneVehiculosAsync(id, cancellationToken))
            {
                errores.Add($"{subcontrata.RazonSocial}: {BajaDeEmpresa.MotivoVehiculosEnLote}");
                continue;
            }

            subcontrata.MarcarComoEliminado(usuarioId.Value);
            eliminados.Add(id);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(new ResultadoEliminacionLoteDto(eliminados.Count, errores, eliminados));
    }
}
