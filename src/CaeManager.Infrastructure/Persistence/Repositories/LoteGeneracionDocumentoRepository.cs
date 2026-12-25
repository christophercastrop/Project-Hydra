using CaeManager.Domain.Plantillas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class LoteGeneracionDocumentoRepository(CaeManagerDbContext dbContext) : ILoteGeneracionDocumentoRepository
{
    public void Agregar(LoteGeneracionDocumento lote) => dbContext.LotesGeneracionDocumento.Add(lote);

    public Task<LoteGeneracionDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.LotesGeneracionDocumento.FirstOrDefaultAsync(l => l.Id == id, cancellationToken);

    // SQL crudo por necesidad, como DelegacionTenantRepository.BloquearYReleerAsync: EF no expresa FOR UPDATE. La sentencia
    // no lleva el filtro de Tenant de EF: bajo cae_app_runtime la acota RLS, y lo que se devuelve sale siempre de la lectura
    // de después, que sí lo lleva.
    public async Task<LoteGeneracionDocumento?> BloquearYObtenerActualAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "El bloqueo del lote necesita una transacción abierta: fuera de ella se soltaría en la misma sentencia.");

        var bloqueados = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "LotesGeneracionDocumento"
            WHERE "Id" = {id}
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (bloqueados.Count != 1)
            return null;

        return (await dbContext.ListarActualesAsync(dbContext.LotesGeneracionDocumento, l => l.Id == id, cancellationToken)).FirstOrDefault();
    }
}
