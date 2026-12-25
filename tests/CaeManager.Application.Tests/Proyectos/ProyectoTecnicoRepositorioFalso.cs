using CaeManager.Domain.Proyectos;

namespace CaeManager.Application.Tests.Proyectos;

public class ProyectoTecnicoRepositorioFalso : IProyectoTecnicoRepository
{
    public List<ProyectoTecnico> ProyectosTecnicos { get; } = [];

    public Task<ProyectoTecnico?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(ProyectosTecnicos.FirstOrDefault(pt => pt.Id == id));

    public Task<bool> ExisteActivoAsync(Guid proyectoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
        Task.FromResult(ProyectosTecnicos.Any(pt =>
            pt.ProyectoId == proyectoId && pt.TrabajadorId == trabajadorId && pt.EstaActivo));

    public Task<IReadOnlyList<ProyectoTecnico>> ObtenerActivosDeProyectoAsync(Guid proyectoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProyectoTecnico>>(
            ProyectosTecnicos.Where(pt => pt.ProyectoId == proyectoId && pt.EstaActivo).ToList());

    public Task<IReadOnlyList<ProyectoTecnico>> ObtenerDadosDeBajaPorCierreAsync(Guid proyectoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProyectoTecnico>>(ProyectosTecnicos
            .Where(pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto).ToList());

    public void Agregar(ProyectoTecnico proyectoTecnico) => ProyectosTecnicos.Add(proyectoTecnico);
}
