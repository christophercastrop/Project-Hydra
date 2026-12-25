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

    public async Task<IReadOnlyList<ProyectoTecnico>> ObtenerDadosDeBajaPorCierreAsync(
        Guid proyectoId, CancellationToken cancellationToken = default) =>
        await dbContext.ListarActualesAsync(
            dbContext.ProyectosTecnicos.Where(pt =>
                dbContext.Trabajadores.Any(t => t.Id == pt.TrabajadorId)
                && !dbContext.ProyectosTecnicos.Any(otro =>
                    otro.ProyectoId == pt.ProyectoId && otro.TrabajadorId == pt.TrabajadorId && otro.FechaBaja == null)),
            pt => pt.ProyectoId == proyectoId && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto,
            cancellationToken);

    public void Agregar(ProyectoTecnico proyectoTecnico) => dbContext.ProyectosTecnicos.Add(proyectoTecnico);
}
