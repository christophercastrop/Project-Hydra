using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants;

/// <summary>
/// Lo que la pantalla necesita saber de un acceso delegado (legacy <c>DelegacionTenant</c>)
/// para decidir si pinta «Revocar acceso» o «Reactivar»: las dos consultas
/// (<c>PuedeRevocarQuery</c> y <c>PuedeReactivarQuery</c>) leen la misma proyección, así que
/// las dos ven la fila igual. La lectura va con el Tenant activo de la sesión, como el resto de
/// la pantalla; no abre ningún ámbito ni concede nada: la autoridad la deciden después
/// <see cref="EquipoDelOperadorCaeExterno"/> para revocar y
/// <see cref="AdministradorQueReactiva"/> para reactivar.
/// </summary>
/// <param name="Id">El Id del acceso delegado.</param>
/// <param name="OperadorTenantId">El Tenant del Operador CAE externo (legacy <c>TenantConsultoraId</c>).</param>
/// <param name="TenantPropietarioId">El Tenant propietario de los datos (legacy <c>TenantClienteId</c>).</param>
/// <param name="EsDeOperadorExterno">Si es la Asignación de Operación de un Operador CAE externo y no un acceso de Soporte TALVEG.</param>
/// <param name="Activa">Si sigue vigente.</param>
/// <param name="EsTenantPlataforma">Si el Tenant propietario es el Tenant de plataforma, leído en el
/// Tenant activo y bajo RLS como en <c>PuedeReactivarAsync</c>, en la misma sentencia SQL que el acceso.</param>
/// <param name="OperadorElegible">Si quien recibe el acceso sigue siendo un Operador CAE externo
/// elegible (<see cref="OperadorCaeExternoElegible"/>), leído igual, en la misma sentencia.</param>
internal sealed record EstadoDeAccesoDelegado(
    Guid Id, Guid OperadorTenantId, Guid TenantPropietarioId, bool EsDeOperadorExterno, bool Activa, bool EsTenantPlataforma,
    bool OperadorElegible)
{
    internal static bool PermiteReactivar(bool esDeOperadorExterno, bool esTenantPlataforma, bool operadorElegible) =>
        esDeOperadorExterno && !esTenantPlataforma && operadorElegible;

    /// <param name="puedeRevocar">La autoridad de revocar: el equipo del Operador CAE externo.</param>
    /// <param name="puedeReactivar">La autoridad de reactivar: el Administrador del Tenant propietario.</param>
    internal PermisosAccesoDelegadoDto Permisos(bool puedeRevocar, bool puedeReactivar) => new(
        puedeRevocar && EsDeOperadorExterno && Activa,
        puedeReactivar && !Activa && PermiteReactivar(EsDeOperadorExterno, EsTenantPlataforma, OperadorElegible));

    public static async Task<EstadoDeAccesoDelegado?> LeerAsync(
        ITenantsQueryContext tenantsContext, Guid id, CancellationToken cancellationToken) =>
        (await LeerEnLoteAsync(tenantsContext, [id], cancellationToken)).SingleOrDefault();

    internal sealed class Vinculo
    {
        public Guid Id { get; init; }
        public Guid OperadorTenantId { get; init; }
        public Guid TenantPropietarioId { get; init; }
        public bool EsDeOperadorExterno { get; init; }
        public bool Activa { get; init; }
        public int Revocaciones { get; init; }
    }

    internal static IQueryable<Vinculo> Vinculos(ITenantsQueryContext tenantsContext) =>
        tenantsContext.DelegacionesTenant
            .Select(d => new Vinculo
            {
                Id = d.Id,
                OperadorTenantId = d.TenantConsultoraId,
                TenantPropietarioId = d.TenantClienteId,
                EsDeOperadorExterno = d.Proposito == PropositoDelegacion.OperadorExterno,
                Activa = d.Activa,
                Revocaciones = d.Revocaciones,
            });

    internal static Task<List<EstadoDeAccesoDelegado>> LeerEnLoteAsync(
        ITenantsQueryContext tenantsContext, Guid[] ids, CancellationToken cancellationToken) =>
        Vinculos(tenantsContext)
            .Where(d => ids.Contains(d.Id))
            .Select(a => new EstadoDeAccesoDelegado(
                a.Id, a.OperadorTenantId, a.TenantPropietarioId, a.EsDeOperadorExterno, a.Activa,
                tenantsContext.Tenants.Any(t => t.Id == a.TenantPropietarioId && t.EsPlataforma),
                tenantsContext.Tenants.Where(OperadorCaeExternoElegible.Predicado).Any(t => t.Id == a.OperadorTenantId)))
            .ToListAsync(cancellationToken);
}
