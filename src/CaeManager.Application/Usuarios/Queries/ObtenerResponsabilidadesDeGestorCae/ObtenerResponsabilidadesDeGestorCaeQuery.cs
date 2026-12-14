using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using MediatR;

namespace CaeManager.Application.Usuarios.Queries.ObtenerResponsabilidadesDeGestorCae;

public record ResponsabilidadDeGestorCae(Guid TenantId, string Nombre, bool EsResponsable);

[AreaDelEncargo("Usuarios")]
public record ObtenerResponsabilidadesDeGestorCaeQuery(Guid GestorUsuarioId) : IRequest<IReadOnlyList<ResponsabilidadDeGestorCae>>;

public class ObtenerResponsabilidadesDeGestorCaeQueryHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    IDirectorioDestinosCartera directorioDestinos,
    IResponsabilidadInbound responsabilidad)
    : IRequestHandler<ObtenerResponsabilidadesDeGestorCaeQuery, IReadOnlyList<ResponsabilidadDeGestorCae>>
{
    public async Task<IReadOnlyList<ResponsabilidadDeGestorCae>> Handle(
        ObtenerResponsabilidadesDeGestorCaeQuery request, CancellationToken cancellationToken)
    {
        var contexto = await AutoridadSobreCarteraDeGestorCae.ResolverAsync(
            request.GestorUsuarioId, currentUserService, directorioUsuarios, directorioDestinos, cancellationToken);
        if (contexto.EsFallido)
            return [];

        var ctx = contexto.Valor;
        // La retirada sigue disponible aunque haya caducado la operación o se haya desactivado la cuenta.
        var actuales = await responsabilidad.ObtenerDelGestorAsync(ctx.OperadorTenantId, ctx.GestorUsuarioId, cancellationToken);
        IReadOnlyList<TenantEnCarteraDeGestor> asignables = ctx.GestorActivo
            ? await responsabilidad.ObtenerAsignablesAsync(ctx.OperadorTenantId, cancellationToken)
            : [];
        return actuales.Select(t => new ResponsabilidadDeGestorCae(t.PropietarioTenantId, t.Nombre, true))
            .Concat(asignables.Select(t => new ResponsabilidadDeGestorCae(t.PropietarioTenantId, t.Nombre, false)))
            .DistinctBy(t => t.TenantId)
            .OrderBy(t => t.Nombre)
            .ToList();
    }
}
