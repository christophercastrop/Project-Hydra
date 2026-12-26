using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Vehiculos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoRestaurable;

/// <summary>
/// El Vehículo eliminado del Tenant propietario con esa matrícula, para ofrecer restaurarlo cuando se intenta dar de alta otra
/// vez. <c>null</c> si no hay ninguno, si quien pregunta no podría restaurarlo (su rol no escribe o el Vehículo está fuera de
/// su alcance) o si no se distingue de esos casos: no dice cuál.
/// <para>Solo informa: la autoridad vuelve a comprobarla <c>RestaurarVehiculoCommand</c>.</para>
/// </summary>
[AreaDelEncargo("Vehiculos")]
public record ObtenerVehiculoRestaurableQuery(string NumeroPlaca) : IRequest<VehiculoRestaurableDto?>;

/// <param name="EmpleadorNombre">La Empresa o Subcontrata con la que volvería, o <c>null</c> si también está eliminada: entonces no se puede restaurar todavía.</param>
public sealed record VehiculoRestaurableDto(Guid Id, Guid EmpleadorId, string Nombre, string Modelo, string? EmpleadorNombre);

public class ObtenerVehiculoRestaurableQueryHandler(
    IVehiculoRepository repositorio, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService)
    : IRequestHandler<ObtenerVehiculoRestaurableQuery, VehiculoRestaurableDto?>
{
    public async Task<VehiculoRestaurableDto?> Handle(ObtenerVehiculoRestaurableQuery request, CancellationToken cancellationToken)
    {
        // La papelera no se enseña a quien no podría restaurar: Consulta y Cliente leen, pero no escriben.
        if (await currentUserService.ObtenerRolEfectivoAsync() is not { } rol
            || !AutorizacionEscrituraBehavior<object, object>.RolesConEscritura.Contains(rol)
            || string.IsNullOrWhiteSpace(request.NumeroPlaca))
            return null;

        if (await repositorio.ObtenerEnPapeleraAsync(request.NumeroPlaca, cancellationToken) is not { } eliminado
            || (eliminado.EmpresaId ?? eliminado.SubcontrataId) is not { } empleadorId
            || !await alcanceDatos.VehiculoEliminadoVisibleAsync(eliminado.EmpresaId, eliminado.SubcontrataId, cancellationToken))
            return null;

        var empleadorNombre = await empresasContext.Empresas
            .Where(e => e.Id == empleadorId).Select(e => e.RazonSocial).FirstOrDefaultAsync(cancellationToken);

        return new VehiculoRestaurableDto(eliminado.Id, empleadorId, eliminado.Nombre, eliminado.Modelo, empleadorNombre);
    }
}
