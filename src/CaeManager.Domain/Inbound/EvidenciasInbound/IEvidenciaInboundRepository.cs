namespace CaeManager.Domain.Inbound.EvidenciasInbound;

public interface IEvidenciaInboundRepository
{
    Task<EvidenciaInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<EvidenciaInbound?> ObtenerVigentePorIdAsync(Guid id, CancellationToken cancellationToken);

    Task AgregarAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken);

    /// <summary>Registra la invalidación del cumplimiento en el mismo guardado que el cambio de veredicto.</summary>
    Task RegistrarCambioDeVeredictoAsync(EvidenciaInbound evidencia, CancellationToken cancellationToken);
}
