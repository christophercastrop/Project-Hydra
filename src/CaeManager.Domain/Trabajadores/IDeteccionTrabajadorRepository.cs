namespace CaeManager.Domain.Trabajadores;

public interface IDeteccionTrabajadorRepository
{
    /// <summary>Null también si su Documento ya no está en uso: esa detección no se puede resolver.</summary>
    Task<DeteccionTrabajador?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(DeteccionTrabajador deteccion);
}
