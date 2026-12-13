namespace CaeManager.Application.Plataforma;

public sealed record ObjetivoDeConcesion
{
    public required Guid ConcesionId { get; init; }
    public required Guid TenantObjetivoId { get; init; }
    public required string Nombre { get; init; }
}

public interface IConcesionesAprovisionamientoQueryContext : IPlataformaQueryContext
{
    IQueryable<ObjetivoDeConcesion> ObjetivosDeConcesion { get; }
}
