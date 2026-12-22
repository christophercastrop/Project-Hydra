namespace CaeManager.Domain.Comunicaciones;

public interface IPropuestaRecordatorioConversacionRepository
{
    /// <summary>
    /// La propuesta con el estado que tiene ahora en la base, aunque el circuito ya la tuviera cargada: otra persona puede
    /// haberla resuelto desde entonces. Lo que tenga sin guardar en este contexto se conserva.
    /// </summary>
    Task<PropuestaRecordatorioConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
}
