namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Escritura de las Actividades de un contrato de acceso (B15b-5). Sin <c>Eliminar</c>: una Actividad se quita cerrándola o
/// anulándola, no se borra (retirar con fecha, sin borrado).
/// </summary>
public interface IActividadContratoRepository
{
    /// <summary>La Actividad del contrato, del Tenant actual, con tracking.</summary>
    Task<ActividadContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Recupera la versión persistida tras la espera sin descartar cambios locales.</summary>
    Task<ActividadContrato?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(ActividadContrato actividad);
}
