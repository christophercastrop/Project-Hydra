namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Escritura del veredicto previo (B-22). Sin <c>Eliminar</c>: el rol de runtime no tiene DELETE sobre <c>VeredictosInbound</c>.</summary>
public interface IVeredictoInboundRepository
{
    Task<VeredictoInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Lee la fila de nuevo aunque el contexto ya la rastreara, sin bloquearla.</summary>
    Task<VeredictoInbound?> ReleerAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Relee el veredicto con su fila bloqueada (<c>FOR UPDATE</c>) hasta el final de la transacción en curso, aunque el
    /// contexto ya lo rastreara: la materialización decide con el estado que nadie más puede cambiar hasta su COMMIT.
    /// </summary>
    Task<VeredictoInbound?> ObtenerBloqueadoAsync(Guid id, CancellationToken cancellationToken);

    Task AgregarAsync(VeredictoInbound veredicto, CancellationToken cancellationToken);
}
