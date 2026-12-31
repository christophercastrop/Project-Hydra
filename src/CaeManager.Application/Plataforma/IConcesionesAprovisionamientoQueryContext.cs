using CaeManager.Application.Common;
using CaeManager.Domain.Plataforma;

namespace CaeManager.Application.Plataforma;

public sealed record ObjetivoDeConcesion
{
    public required Guid ConcesionId { get; init; }
    public required Guid TenantObjetivoId { get; init; }
    public required string Nombre { get; init; }
}

public sealed record CuentaDePlataforma
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public string? SelloDeConcurrencia { get; init; }
    public required bool Activada { get; init; }
    public required string? Rol { get; init; }
    public required string Nombre { get; init; }
}

public sealed record OrganizacionObjetivo
{
    public required Guid Id { get; init; }
    public required string Nombre { get; init; }
}

public interface IConcesionesAprovisionamientoQueryContext : IPlataformaQueryContext
{
    IQueryable<ObjetivoDeConcesion> ObjetivosDeConcesion { get; }
    IQueryable<CuentaDePlataforma> CuentasActivas { get; }
    Task<Dictionary<Guid, string>> NombresDeBeneficiariosAsync(
        Guid tenantOrigenId, Guid[] beneficiarios, CancellationToken cancellationToken);
    IQueryable<OrganizacionObjetivo> OrganizacionesObjetivo { get; }
}

internal static class ConcesionesEnPantalla
{
    internal static bool Admiten(CapacidadPrivilegio capacidad) =>
        capacidad is CapacidadPrivilegio.Aprovisionamiento or CapacidadPrivilegio.ConcesionAdministrador
            or CapacidadPrivilegio.RevocacionOperadorCaeExterno;
}

internal static class CuentasDeAprovisionamiento
{
    // El selector y el comando comprueban la misma cuenta en origen. El rol efectivo
    // se vuelve a comprobar al abrir la Sesión Privilegiada.
    internal static IQueryable<CuentaDePlataforma> BeneficiariasDeAprovisionamiento(
        this IConcesionesAprovisionamientoQueryContext contexto, Guid origen)
    {
        var roles = AutorizacionEscrituraBehavior<object, object>.RolesConEscritura;
        return contexto.CuentasActivas.Where(c => c.TenantId == origen && c.Activada
            && c.Rol != null && roles.Contains(c.Rol));
    }
}
