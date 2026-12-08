using CaeManager.Domain.Inbound.Cumplimiento;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public interface IEstadoCumplimientoInboundQueryContext
{
    IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound { get; }
    IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound { get; }
}

public interface IEstadoCumplimientoInboundContext
{
    Task SerializarRecalculoAsync(Guid contratoId);
    /// <summary>Avisos de veredicto conservados para reconstruir los cambios de una misma evidencia, incluidos los ya despachados.</summary>
    Task<List<string>> LeerVeredictosAsync(Guid contratoId, CancellationToken cancellationToken);
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}
