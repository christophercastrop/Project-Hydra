using CaeManager.Application.Configuracion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

public sealed class BloqueoPlazosConservacion(CaeManagerDbContext dbContext) : IBloqueoPlazosConservacion
{
    public async Task<int?> BloquearYLeerGeneralAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo de conservación exige una transacción en curso.");

        var clave = "app.plazos_conservacion:" + tenantId;
        await CandadoTransaccionalDeTenant.TomarAsync(dbContext, clave, cancellationToken);
        return await dbContext.ParametrosSistema.Where(p => p.TenantId == tenantId)
            .Select(p => (int?)p.AniosRetencionDocumentos).SingleOrDefaultAsync(cancellationToken);
    }
}
