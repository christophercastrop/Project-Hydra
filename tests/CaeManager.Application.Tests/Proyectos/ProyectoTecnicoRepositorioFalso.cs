using CaeManager.Domain.Proyectos;

namespace CaeManager.Application.Tests.Proyectos;

public class ProyectoTecnicoRepositorioFalso : IProyectoTecnicoRepository
{
    public List<ProyectoTecnico> ProyectosTecnicos { get; } = [];

    public HashSet<Guid> TrabajadoresEliminados { get; } = [];

    public Task<ProyectoTecnico?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(ProyectosTecnicos.FirstOrDefault(pt => pt.Id == id));

    public Task<bool> ExisteActivoAsync(Guid proyectoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
        Task.FromResult(ProyectosTecnicos.Any(pt =>
            pt.ProyectoId == proyectoId && pt.TrabajadorId == trabajadorId && pt.EstaActivo));

    public Task<IReadOnlyList<ProyectoTecnico>> ObtenerActivosDeProyectoAsync(Guid proyectoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProyectoTecnico>>(
            ProyectosTecnicos.Where(pt => pt.ProyectoId == proyectoId && pt.EstaActivo).ToList());

    public Task<IReadOnlyList<ProyectoTecnico>> ObtenerSinBajaCumplidaDeTrabajadorAsync(
        Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProyectoTecnico>>(
            ProyectosTecnicos.Where(pt => pt.TrabajadorId == trabajadorId && (pt.FechaBaja is null || pt.FechaBaja > fecha)).ToList());

    public Task<IReadOnlyList<Guid>> ObtenerTrabajadorIdsDeBajasPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(ProyectosTecnicos
            .Where(pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto)
            .Select(pt => pt.TrabajadorId).Distinct().ToList());

    public Task<IReadOnlyList<BajaPorCierreDeProyecto>> ObtenerDadosDeBajaPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BajaPorCierreDeProyecto>>(ProyectosTecnicos
            .Where(pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto)
            .Select(pt => new BajaPorCierreDeProyecto(pt, !TrabajadoresEliminados.Contains(pt.TrabajadorId)
                && !ProyectosTecnicos.Any(o => o.ProyectoId == proyectoId && o.TrabajadorId == pt.TrabajadorId && o.EstaActivo)))
            .ToList());

    public void Agregar(ProyectoTecnico proyectoTecnico) => ProyectosTecnicos.Add(proyectoTecnico);
}
