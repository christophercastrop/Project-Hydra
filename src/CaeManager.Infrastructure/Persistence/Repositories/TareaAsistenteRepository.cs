using CaeManager.Domain.AsistenteIa;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class TareaAsistenteRepository(CaeManagerDbContext dbContext) : ITareaAsistenteRepository
{
    public void Agregar(TareaAsistente tarea) => dbContext.TareasAsistente.Add(tarea);

    private IQueryable<TareaAsistente> DePersona(Guid tareaId, Guid actorRealUsuarioId) =>
        dbContext.TareasAsistente.Where(t => t.Id == tareaId && t.ActorRealUsuarioId == actorRealUsuarioId);

    public Task<TareaAsistente?> ObtenerDePersonaAsync(Guid tareaId, Guid actorRealUsuarioId, CancellationToken cancellationToken = default) =>
        DePersona(tareaId, actorRealUsuarioId)
            .Include(t => t.Turnos)
            .Include(t => t.Pasos)
            .AsSplitQuery()
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<TareaAsistente?> ObtenerActualDePersonaAsync(Guid tareaId, Guid actorRealUsuarioId, CancellationToken cancellationToken = default)
    {
        var tarea = await dbContext.ObtenerActualAsync(DePersona(tareaId, actorRealUsuarioId), cancellationToken);
        if (tarea is null) return null;

        // La relectura de la raíz solo actualiza los escalares, incluida la versión.
        await dbContext.RecargarColeccionAsync(tarea, t => t.Turnos, cancellationToken);
        await dbContext.RecargarColeccionAsync(tarea, t => t.Pasos, cancellationToken);
        return tarea;
    }
}
