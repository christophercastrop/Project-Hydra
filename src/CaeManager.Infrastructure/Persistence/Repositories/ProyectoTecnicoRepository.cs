using CaeManager.Domain.Proyectos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class ProyectoTecnicoRepository(CaeManagerDbContext dbContext) : IProyectoTecnicoRepository
{
    public Task<ProyectoTecnico?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(
            from tecnico in dbContext.ProyectosTecnicos
            where tecnico.Id == id
            join trabajador in dbContext.Trabajadores on tecnico.TrabajadorId equals trabajador.Id
            select tecnico,
            cancellationToken);

    public Task<bool> ExisteActivoAsync(Guid proyectoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
        dbContext.ProyectosTecnicos.AnyAsync(
            pt => pt.ProyectoId == proyectoId && pt.TrabajadorId == trabajadorId && pt.FechaBaja == null,
            cancellationToken);

    // Releídos (ListarActualesAsync): en Blazor Server el contexto vive lo que el circuito, y quien cierra o reabre pudo
    // tener rastreado al técnico con la baja o el alta de antes de que otra persona lo cambiara.
    public async Task<IReadOnlyList<ProyectoTecnico>> ObtenerActivosDeProyectoAsync(
        Guid proyectoId, CancellationToken cancellationToken = default) =>
        await dbContext.ListarActualesAsync(
            dbContext.ProyectosTecnicos, pt => pt.ProyectoId == proyectoId && pt.FechaBaja == null, cancellationToken);

    public async Task<IReadOnlyList<ProyectoTecnico>> ObtenerSinBajaCumplidaDeTrabajadorAsync(
        Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default) =>
        await dbContext.ListarActualesAsync(
            dbContext.ProyectosTecnicos,
            pt => pt.TrabajadorId == trabajadorId && (pt.FechaBaja == null || pt.FechaBaja > fecha), cancellationToken);

    public async Task<IReadOnlyList<Guid>> ObtenerTrabajadorIdsDeBajasPorCierreAsync(
        Guid proyectoId, CancellationToken cancellationToken = default) =>
        await dbContext.ProyectosTecnicos
            .Where(pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto)
            .Select(pt => pt.TrabajadorId).Distinct().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<BajaPorCierreDeProyecto>> ObtenerDadosDeBajaPorCierreAsync(
        Guid proyectoId, CancellationToken cancellationToken = default)
    {
        var bajas = await dbContext.ListarActualesAsync(
            dbContext.ProyectosTecnicos,
            pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto,
            cancellationToken);

        var trabajadorIds = bajas.Select(b => b.TrabajadorId).ToList();
        var puedenVolver = await dbContext.Trabajadores.AsNoTracking()
            .Where(t => trabajadorIds.Contains(t.Id)
                && !dbContext.ProyectosTecnicos.Any(pt =>
                    pt.ProyectoId == proyectoId && pt.TrabajadorId == t.Id && pt.FechaBaja == null))
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        // Como mucho una fila por Trabajador, la de alta más reciente: el índice único no admite dos activas.
        return bajas
            .GroupBy(b => b.TrabajadorId)
            .SelectMany(filas => filas.OrderByDescending(b => b.FechaAlta).ThenBy(b => b.Id)
                .Select((b, orden) => new BajaPorCierreDeProyecto(b, orden == 0 && puedenVolver.Contains(b.TrabajadorId))))
            .ToList();
    }

    public void Agregar(ProyectoTecnico proyectoTecnico) => dbContext.ProyectosTecnicos.Add(proyectoTecnico);
}
