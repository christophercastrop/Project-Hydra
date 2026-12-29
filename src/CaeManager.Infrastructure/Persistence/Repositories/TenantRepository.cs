using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class TenantRepository(CaeManagerDbContext dbContext) : ITenantRepository
{
    public Task<bool> ExisteConNombreAsync(string nombre, CancellationToken cancellationToken = default) =>
        dbContext.Tenants.AnyAsync(t => t.Nombre == nombre, cancellationToken);

    public Task<Tenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public async Task<bool> PodriaUsarLogoAsync(Guid id, string clave, CancellationToken cancellationToken = default)
    {
        var guardado = await dbContext.Tenants.AsNoTracking()
            .Where(t => t.Id == id)
            .Select(t => new { t.LogoArchivoClave })
            .FirstOrDefaultAsync(cancellationToken);
        return guardado is null || guardado.LogoArchivoClave == clave;
    }

    public void Agregar(Tenant tenant)
    {
        dbContext.Tenants.Add(tenant);
        foreach (var plantilla in CaeManager.Domain.Comunicaciones.PlantillasRespuestaPredefinidas.Crear(tenant.Id))
        {
            dbContext.MacrosRespuesta.Add(plantilla);
            dbContext.Entry(plantilla).Property(p => p.TenantId).CurrentValue = tenant.Id;
        }
    }
}
