using CaeManager.Application.Inbound.ContratosAcceso.Excepciones;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SolicitudesExcepcionAcceso(CaeManagerDbContext db) : ISolicitudesExcepcionAcceso
{
    public void Agregar(SolicitudExcepcionAcceso solicitud) => db.Add(solicitud);

    public async Task<IReadOnlyList<SolicitudExcepcionAcceso>> ListarAsync(Guid contratoId, CancellationToken ct) =>
        await db.Set<SolicitudExcepcionAcceso>().AsNoTracking().Where(s => s.ContratoAccesoId == contratoId)
            .OrderByDescending(s => s.DesdeUtc).ThenBy(s => s.Id).ToListAsync(ct);

    public Task<SolicitudExcepcionAcceso?> ReleerAsync(Guid contratoId, Guid solicitudId, CancellationToken ct)
    {
        var previa = db.ChangeTracker.Entries<SolicitudExcepcionAcceso>()
            .SingleOrDefault(e => e.Entity.Id == solicitudId && e.Entity.ContratoAccesoId == contratoId);
        if (previa is not null)
        {
            if (previa.State != EntityState.Unchanged)
                throw new InvalidOperationException("La solicitud de excepción tiene cambios sin guardar.");
            previa.State = EntityState.Detached;
        }
        return db.Set<SolicitudExcepcionAcceso>().SingleOrDefaultAsync(s =>
            s.Id == solicitudId && s.ContratoAccesoId == contratoId, ct);
    }
}
