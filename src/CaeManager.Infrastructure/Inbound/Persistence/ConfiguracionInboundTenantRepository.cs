using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// La del Tenant activo: el filtro de Tenant y la RLS dejan como mucho una fila (índice único en TenantId). Se lee con
/// <see cref="ConcurrenciaContexto.ObtenerActualAsync"/> porque en Blazor Server el contexto vive lo que el circuito: sin la
/// relectura, tras guardar una vez y cambiar otra persona la configuración, el comando compararía la versión de pantalla con
/// la rastreada de antes y respondería un conflicto falso permanente.
/// </summary>
public class ConfiguracionInboundTenantRepository(CaeManagerDbContext dbContext) : IConfiguracionInboundTenantRepository
{
    public Task<ConfiguracionInboundTenant?> ObtenerAsync(CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.ConfiguracionesInboundTenant, cancellationToken);

    public void Agregar(ConfiguracionInboundTenant configuracion) => dbContext.ConfiguracionesInboundTenant.Add(configuracion);
}
