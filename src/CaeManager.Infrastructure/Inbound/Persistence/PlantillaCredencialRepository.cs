using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>La del Tenant activo: el filtro de Tenant y la RLS dejan como mucho una fila (índice único en TenantId).</summary>
public class PlantillaCredencialRepository(CaeManagerDbContext dbContext) : IPlantillaCredencialRepository
{
    public Task<PlantillaCredencial?> ObtenerAsync(CancellationToken cancellationToken = default) =>
        dbContext.PlantillasCredencial.SingleOrDefaultAsync(cancellationToken);

    public void Agregar(PlantillaCredencial plantilla) => dbContext.PlantillasCredencial.Add(plantilla);
}
