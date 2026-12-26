using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class DeteccionTrabajadorRepository(CaeManagerDbContext dbContext) : IDeteccionTrabajadorRepository
{
    public Task<DeteccionTrabajador?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.DeteccionesDeDocumentosOperativos.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

    // SQL directo porque EF no expresa el bloqueo, y sin componer para que quede en la sentencia exterior. Bajo cae_app_runtime la
    // RLS sigue acotando las dos filas. FOR SHARE en el Documento: basta con que nadie lo cambie hasta confirmar, sin que se esperen
    // entre sí quienes resuelven detecciones distintas del mismo Documento.
    public async Task<DeteccionTrabajador?> ObtenerParaResolverAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La detección se bloquea dentro de una transacción abierta: sin ella el bloqueo no duraría.");

        // EF devolvería una instancia ya seguida tal como se leyó antes del bloqueo: se suelta para volver a leerla.
        var seguida = dbContext.ChangeTracker.Entries<DeteccionTrabajador>().FirstOrDefault(e => e.Entity.Id == id);
        if (seguida is not null)
        {
            if (seguida.State != EntityState.Unchanged)
                throw new InvalidOperationException("La detección tiene cambios sin guardar y no se puede releer bloqueada.");
            seguida.State = EntityState.Detached;
        }

        var bloqueadas = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT deteccion."Id" AS "Value"
            FROM "DeteccionesTrabajador" AS deteccion
            JOIN "Documentos" AS documento
              ON documento."Id" = deteccion."DocumentoId" AND documento."TenantId" = deteccion."TenantId"
            WHERE deteccion."Id" = {id}
            FOR SHARE OF documento
            FOR UPDATE OF deteccion
            """).ToListAsync(cancellationToken);
        return bloqueadas.Count == 1 ? await ObtenerPorIdAsync(id, cancellationToken) : null;
    }

    public void Agregar(DeteccionTrabajador deteccion) => dbContext.DeteccionesTrabajador.Add(deteccion);
}
