using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Clientes.Commands.EliminarClientes;

/// <summary>
/// Borrado en lote (P3-31) — misma regla de negocio que
/// <see cref="EliminarCliente.EliminarClienteCommand"/> aplicada fila a fila,
/// una única transacción. Éxito parcial no es fallo del Command: se reporta
/// en <see cref="ResultadoEliminacionLoteDto"/> para que la UI lo resuma.
/// </summary>
[AreaDelEncargo("Clientes")]
public record EliminarClientesCommand(IReadOnlyList<Guid> Ids) : ICommand<ResultadoEliminacionLoteDto>;

/// <param name="IdsEliminados">
/// Los ids que el lote sí eliminó, para que la UI ofrezca «Deshacer» con el
/// Restaurar{Tipo}Command correspondiente y retire solo las fichas muertas
/// (FS-09). Lo rellenan los lotes de tipos restaurables (Empresa, Centro,
/// Trabajador); el resto lo deja en <c>null</c>.
/// </param>
public record ResultadoEliminacionLoteDto(int Eliminados, IReadOnlyList<string> Errores, IReadOnlyList<Guid>? IdsEliminados = null);

public class EliminarClientesCommandValidator : AbstractValidator<EliminarClientesCommand>
{
    public EliminarClientesCommandValidator() => RuleFor(c => c.Ids).NotEmpty();
}

public class EliminarClientesCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<EliminarClientesCommand, Result<ResultadoEliminacionLoteDto>>
{
    public Task<Result<ResultadoEliminacionLoteDto>> Handle(EliminarClientesCommand request, CancellationToken cancellationToken) =>
        BajaDeEmpresa.EjecutarLoteAsync(
            empresaPropia, invalidadorAlcance, ct => EliminarAsync(request, ct), cancellationToken);

    private async Task<Result<ResultadoEliminacionLoteDto>> EliminarAsync(
        EliminarClientesCommand request, CancellationToken cancellationToken)
    {
        // Auditoría Módulo 5, hallazgo crítico 7/9 — ver EliminarCentroCommand.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<ResultadoEliminacionLoteDto>(Error.Crear("Cliente.SinIdentidad", "No se pudo confirmar tu identidad. Vuelve a iniciar sesión e inténtalo de nuevo."));

        var eliminados = new List<Guid>();
        var errores = new List<string>();

        foreach (var id in request.Ids)
        {
            var empresa = await repositorio.ObtenerPorIdAsync(id, cancellationToken);
            if (empresa is null || !await alcanceDatos.ClienteVisibleAsync(empresa.Id, cancellationToken))
            {
                errores.Add("Un Cliente ya no existía.");
                continue;
            }

            if (await repositorio.TieneCentrosComoTitularAsync(id, cancellationToken))
            {
                errores.Add($"{empresa.RazonSocial}: tiene centros activos.");
                continue;
            }

            if (await repositorio.TieneVehiculosAsync(id, cancellationToken))
            {
                errores.Add($"{empresa.RazonSocial}: {BajaDeEmpresa.MotivoVehiculosEnLote}");
                continue;
            }

            empresa.MarcarComoEliminado(usuarioId.Value);
            eliminados.Add(id);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(new ResultadoEliminacionLoteDto(eliminados.Count, errores, eliminados));
    }
}
