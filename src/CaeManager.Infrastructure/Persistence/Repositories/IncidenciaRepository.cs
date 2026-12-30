using CaeManager.Domain.Incidencias;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class IncidenciaRepository(CaeManagerDbContext dbContext) : IIncidenciaRepository
{
    public Task<bool> BloquearAltaAsync(CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted
            || dbContext.TenantPropietarioId is not { } tenantId)
            throw new InvalidOperationException("El alta de Incidencias exige READ COMMITTED y un Tenant propietario.");

        return CandadoDeTenantConTope.TomarAsignacionesAsync(dbContext, tenantId, cancellationToken);
    }

    public Task<Incidencia?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.Incidencias.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

    public void Agregar(Incidencia incidencia) => dbContext.Incidencias.Add(incidencia);
}
