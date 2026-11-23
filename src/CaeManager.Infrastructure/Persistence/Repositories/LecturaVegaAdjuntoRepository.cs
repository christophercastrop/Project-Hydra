using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class LecturaVegaAdjuntoRepository(CaeManagerDbContext dbContext) : ILecturaVegaAdjuntoRepository
{
    public async Task<bool> GuardarSiNoExisteAsync(LecturaVegaAdjunto lectura, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lectura);

        // Lo que ya estaba rastreado antes del guardado: lo que los interceptores añadan durante él (la auditoría de la
        // lectura) no está aquí.
        var rastreadasAntes = dbContext.ChangeTracker.Entries()
            .Select(e => e.Entity)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        dbContext.LecturasVegaAdjunto.Add(lectura);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        // Solo el índice único de una lectura por adjunto, no cualquier 23505 (mismo patrón que
        // ProductoContratadoRepository): otra réplica, en una conmutación de líder, guardó antes la lectura del adjunto.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
                                           && pg.ConstraintName == LecturaVegaAdjuntoConfiguration.IndiceUnicoPorAdjunto)
        {
            // Un SaveChanges fallido no revierte el estado Added en memoria: sin retirarlos, la fila rechazada y su
            // auditoría se colarían en el guardado de la lectura siguiente y la harían fallar también. Se retira la
            // lectura, por referencia, y lo que los interceptores añadieron durante este guardado.
            foreach (var entrada in dbContext.ChangeTracker.Entries()
                         .Where(e => e.State == EntityState.Added
                                     && (ReferenceEquals(e.Entity, lectura) || !rastreadasAntes.Contains(e.Entity)))
                         .ToList())
                entrada.State = EntityState.Detached;

            return false;
        }
    }
}
