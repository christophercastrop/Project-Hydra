namespace CaeManager.Domain.Inbound.EvidenciasInbound;

public interface IRevalidacionInboundRepository
{
    Task<RevalidacionRequisitoInbound?> ParaDecisionAsync(Guid contratoId, Guid solicitudId, CancellationToken ct);
    Task<bool> BloquearAjustesAsync(Guid contratoId, CancellationToken ct);
}
