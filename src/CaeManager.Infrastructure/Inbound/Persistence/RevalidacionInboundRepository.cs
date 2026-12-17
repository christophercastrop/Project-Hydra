using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class RevalidacionInboundRepository(CaeManagerDbContext db) : IRevalidacionInboundRepository
{
    public async Task<RevalidacionRequisitoInbound?> ParaDecisionAsync(Guid contratoId, Guid solicitudId, CancellationToken ct)
    {
        // La migración de lectura no concede la escritura. Evitar incluso abrir un archivo en esa fase.
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT has_table_privilege(current_user, 'public."DecisionesRevalidacionInbound"', 'INSERT')
                AND has_column_privilege(current_user, 'public."DecisionesRevalidacionInbound"', 'Estado', 'UPDATE') AS "Value"
            """).SingleAsync(ct))
            return null;

        return await db.Set<RevalidacionRequisitoInbound>().Include(s => s.Decisiones)
            .SingleOrDefaultAsync(s => s.Id == solicitudId && s.ContratoAccesoId == contratoId, ct);
    }
}
