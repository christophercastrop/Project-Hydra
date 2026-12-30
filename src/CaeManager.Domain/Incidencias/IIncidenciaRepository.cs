namespace CaeManager.Domain.Incidencias;

public interface IIncidenciaRepository
{
    /// <summary>Comparte con la baja de Centros de Trabajo y el cierre mensual el candado de Asignaciones
    /// del Tenant propietario hasta el final de la transacción. Devuelve false al agotar la espera.</summary>
    Task<bool> BloquearAltaAsync(CancellationToken cancellationToken);

    Task<Incidencia?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(Incidencia incidencia);
}
