namespace CaeManager.Domain.Proyectos;

public interface IProyectoTecnicoRepository
{
    Task<ProyectoTecnico?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> ExisteActivoAsync(Guid proyectoId, Guid trabajadorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los técnicos sin fecha de baja del Proyecto, también los de un Trabajador eliminado: cerrar el Proyecto no deja a
    /// ninguno activo.
    /// </summary>
    Task<IReadOnlyList<ProyectoTecnico>> ObtenerActivosDeProyectoAsync(Guid proyectoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los que dio de baja el cierre a mano del Proyecto (<see cref="MotivoBajaProyectoTecnico.CierreDelProyecto"/>), para
    /// deshacer esa baja al reabrirlo. Sin los de un Trabajador eliminado mientras estuvo cerrado ni los que ya tienen otra
    /// fila activa en el Proyecto.
    /// </summary>
    Task<IReadOnlyList<ProyectoTecnico>> ObtenerDadosDeBajaPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default);

    void Agregar(ProyectoTecnico proyectoTecnico);
}
