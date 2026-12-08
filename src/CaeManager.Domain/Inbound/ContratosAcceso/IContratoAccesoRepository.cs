namespace CaeManager.Domain.Inbound.ContratosAcceso;

public interface IContratoAccesoRepository
{
    Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ContratoAcceso?> ObtenerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(ContratoAcceso contrato);
}
