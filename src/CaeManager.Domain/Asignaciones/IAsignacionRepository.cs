namespace CaeManager.Domain.Asignaciones;

public interface IAsignacionRepository
{
    Task<Asignacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="ObtenerPorIdAsync"/>, pero con lo confirmado en la base aunque el contexto ya rastreara la
    /// Asignación (no tiene token de concurrencia): para leer bajo el candado de las altas con acreditación.
    /// </summary>
    Task<Asignacion?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> ExisteActivaAsync(Guid trabajadorId, Guid centroId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si alguna asignación —activa o ya cerrada— del mismo trío (Tenant,
    /// Trabajador, Centro) se solapa con el rango dado. DEC-19: a diferencia
    /// de <see cref="ExisteActivaAsync"/>, esto SÍ mira las cerradas — el
    /// hueco que <c>IX_Asignaciones_TenantId_TrabajadorId_CentroId_Activa</c>
    /// nunca cubrió. Ver <see cref="Asignacion.SeSolapaCon"/> para el límite
    /// exacto del rango.
    /// </summary>
    Task<bool> ExisteSolapeAsync(
        Guid trabajadorId, Guid centroId, DateOnly fechaAlta, DateOnly? fechaBaja, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="ExisteSolapeAsync"/>, pero sin contar la propia
    /// <paramref name="asignacionId"/>: al reabrir una asignación cerrada, su
    /// fila ya ocupa el rango que se comprueba y se solaparía consigo misma.
    /// </summary>
    Task<bool> ExisteSolapeConOtraAsync(
        Guid asignacionId, Guid trabajadorId, Guid centroId, DateOnly fechaAlta, DateOnly? fechaBaja,
        CancellationToken cancellationToken = default);

    /// <summary>Asignaciones activas de un centro.</summary>
    Task<IReadOnlyList<Asignacion>> ObtenerActivasPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asignaciones de un centro sin baja, o con una posterior a <paramref name="fecha"/>, para cerrarlas cuando el centro se
    /// elimina. Devuelve entidades rastreadas a propósito: el cierre pasa por
    /// el dominio y por el interceptor de auditoría, no por un
    /// <c>ExecuteUpdate</c> que los saltaría a los dos.
    /// </summary>
    Task<IReadOnlyList<Asignacion>> ObtenerSinBajaCumplidaPorCentroAsync(
        Guid centroId, DateOnly fecha, CancellationToken cancellationToken = default);

    /// <summary>Las de un trabajador. Ver <see cref="ObtenerSinBajaCumplidaPorCentroAsync"/>.</summary>
    Task<IReadOnlyList<Asignacion>> ObtenerSinBajaCumplidaPorTrabajadorAsync(
        Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default);

    void Agregar(Asignacion asignacion);
}
