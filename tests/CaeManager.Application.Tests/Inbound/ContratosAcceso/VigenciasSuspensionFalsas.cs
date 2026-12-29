using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.Cumplimiento;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

internal sealed class VigenciasSuspensionFalsas : IEstadoCumplimientoInboundContext, IEstadoCumplimientoInboundQueryContext
{
    private readonly List<VigenciaCumplimientoInbound> _historial = [];
    public IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound =>
        new TestAsyncQueryable<VigenciaCumplimientoInbound>(_historial.AsQueryable());
    public Task SerializarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
    public void Agregar(VigenciaCumplimientoInbound vigencia) => _historial.Add(vigencia);
    public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound => throw new NotSupportedException();
    public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound => throw new NotSupportedException();
    public Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) => throw new NotSupportedException();
    public Task EsperarRecalculoAsync(Guid contratoId) => throw new NotSupportedException();
    public void Agregar(EstadoCumplimientoInbound estado) => throw new NotSupportedException();
    public void Agregar(CambioCumplimientoInbound cambio) => throw new NotSupportedException();
}
