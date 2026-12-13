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
    IQueryable<OrganizacionObjetivo> OrganizacionesObjetivo { get; }
}
