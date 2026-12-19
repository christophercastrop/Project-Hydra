using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class RiesgosContrato(CaeManagerDbContext db) : IRiesgosContrato
{
    public void Agregar(RiesgoContrato riesgo) => db.RiesgosContrato.Add(riesgo);

    public Task<RiesgoContrato?> ReleerAsync(Guid contratoId, Guid id, CancellationToken ct)
    {
        var previa = db.ChangeTracker.Entries<RiesgoContrato>()
            .SingleOrDefault(e => e.Entity.Id == id && e.Entity.ContratoAccesoId == contratoId);
        if (previa is not null)
        {
            if (previa.State != EntityState.Unchanged)
                throw new InvalidOperationException("El riesgo tiene cambios sin guardar.");
            previa.State = EntityState.Detached;
        }
        return db.RiesgosContrato.SingleOrDefaultAsync(r => r.Id == id && r.ContratoAccesoId == contratoId, ct);
    }
}
