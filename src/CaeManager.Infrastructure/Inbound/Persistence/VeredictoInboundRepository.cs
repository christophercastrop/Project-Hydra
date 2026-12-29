using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: el rol de runtime solo tiene INSERT y el UPDATE de las columnas de la transición sobre
/// <c>VeredictosInbound</c> (<c>ConcedeEscrituraVeredictosInbound</c>). RLS deja ver solo los del Tenant del contexto.
/// </summary>
public class VeredictoInboundRepository(CaeManagerDbContext dbContext) : IVeredictoInboundRepository
{
    public Task<VeredictoInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.VeredictosInbound.FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

    // SQL crudo por necesidad, como DelegacionTenantRepository.BloquearAsync: EF no expresa FOR UPDATE, y la sentencia va
    // sin componer para que el bloqueo quede en la exterior. Bajo cae_app_runtime la RLS sigue aplicando; sin la fila
    // bloqueada se responde como si no existiera y quien llama falla cerrado.
    public async Task<VeredictoInbound?> ObtenerBloqueadoAsync(Guid id, CancellationToken cancellationToken)
    {
        var bloqueadas = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "VeredictosInbound"
            WHERE "Id" = {id}
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (bloqueadas.Count != 1)
            return null;

        // Relee la versión bloqueada aunque el contexto ya rastreara el veredicto antes del cerrojo.
        return await ReleerAsync(id, cancellationToken);
    }

    public Task<VeredictoInbound?> ReleerAsync(Guid id, CancellationToken cancellationToken)
    {
        var anterior = dbContext.VeredictosInbound.Local.FirstOrDefault(v => v.Id == id);
        if (anterior is not null)
            dbContext.Entry(anterior).State = EntityState.Detached;
        return ObtenerPorIdAsync(id, cancellationToken);
    }

    public Task AgregarAsync(VeredictoInbound veredicto, CancellationToken cancellationToken)
    {
        dbContext.VeredictosInbound.Add(veredicto);
        return Task.CompletedTask;
    }
}
