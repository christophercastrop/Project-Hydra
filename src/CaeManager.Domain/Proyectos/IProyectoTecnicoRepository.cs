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

    /// <summary>Las altas de un Trabajador, en cualquier Proyecto, sin baja o con una posterior a <paramref name="fecha"/>.</summary>
    Task<IReadOnlyList<ProyectoTecnico>> ObtenerSinBajaCumplidaDeTrabajadorAsync(
        Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default);

    /// <summary>Identifica a los Trabajadores que hay que bloquear antes de decidir quién puede volver.</summary>
    Task<IReadOnlyList<Guid>> ObtenerTrabajadorIdsDeBajasPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Todos los que dio de baja el cierre a mano del Proyecto (<see cref="MotivoBajaProyectoTecnico.CierreDelProyecto"/>),
    /// cada uno con si puede volver a estar activo al reabrirlo.
    /// </summary>
    Task<IReadOnlyList<BajaPorCierreDeProyecto>> ObtenerDadosDeBajaPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default);

    void Agregar(ProyectoTecnico proyectoTecnico);
}

/// <summary>
/// Un técnico que dio de baja el cierre a mano de su Proyecto. <paramref name="PuedeVolver"/> es falso si su Trabajador está
/// eliminado, si ya tiene otra fila activa en el mismo Proyecto o si hay otra baja del cierre suya con un alta más reciente.
/// </summary>
public sealed record BajaPorCierreDeProyecto(ProyectoTecnico Tecnico, bool PuedeVolver);
