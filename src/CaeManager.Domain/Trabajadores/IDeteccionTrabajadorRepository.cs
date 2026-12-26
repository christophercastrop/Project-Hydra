namespace CaeManager.Domain.Trabajadores;

public interface IDeteccionTrabajadorRepository
{
    /// <summary>Null también si su Documento ya no está en uso: esa detección no se puede resolver.</summary>
    Task<DeteccionTrabajador?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para resolverla: como <see cref="ObtenerPorIdAsync"/>, pero con la detección y su Documento bloqueados hasta el final de la
    /// transacción en curso, que tiene que estar abierta. Quien la resuelva a la vez espera y la ve ya resuelta; quien renueve el
    /// Documento a la vez espera a que se confirme, o se le espera a él y la detección ya no se ofrece.
    /// </summary>
    Task<DeteccionTrabajador?> ObtenerParaResolverAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(DeteccionTrabajador deteccion);
}
