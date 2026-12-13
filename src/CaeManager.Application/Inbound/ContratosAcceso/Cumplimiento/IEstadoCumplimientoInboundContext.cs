using CaeManager.Domain.Inbound.Cumplimiento;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public interface IEstadoCumplimientoInboundQueryContext
{
    Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken);
    Task EsperarRecalculoAsync(Guid contratoId);
    IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound { get; }
    IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound { get; }
    IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound { get; }
}

public interface IEstadoCumplimientoInboundContext
{
    Task SerializarRecalculoAsync(Guid contratoId);
    void Agregar(VigenciaCumplimientoInbound vigencia);
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}
