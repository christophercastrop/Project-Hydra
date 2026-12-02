using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>La del Tenant activo: el filtro de Tenant y la RLS dejan como mucho una fila (índice único en TenantId).</summary>
public class ConfiguracionInboundTenantRepository(CaeManagerDbContext dbContext) : IConfiguracionInboundTenantRepository
{
    public Task<ConfiguracionInboundTenant?> ObtenerAsync(CancellationToken cancellationToken = default) =>
        dbContext.ConfiguracionesInboundTenant.SingleOrDefaultAsync(cancellationToken);

    public void Agregar(ConfiguracionInboundTenant configuracion) => dbContext.ConfiguracionesInboundTenant.Add(configuracion);
}
