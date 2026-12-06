namespace CaeManager.Domain.Inbound.EvidenciasInbound;

public interface IEvidenciaInboundRepository
{
    Task<EvidenciaInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(EvidenciaInbound evidencia);
}
