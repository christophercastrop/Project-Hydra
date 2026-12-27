namespace CaeManager.Domain.DocumentosIa;

public interface IAuditoriaExtraccionIaRepository
{
    void Agregar(AuditoriaExtraccionIa auditoria);

    Task<AuditoriaExtraccionIa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
}
