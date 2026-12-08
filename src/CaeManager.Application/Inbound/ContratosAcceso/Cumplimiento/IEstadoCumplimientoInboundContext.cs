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
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}
