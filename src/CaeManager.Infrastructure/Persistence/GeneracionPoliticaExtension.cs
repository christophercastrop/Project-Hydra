using CaeManager.Application.Common;
using CaeManager.Infrastructure.Autenticacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence;

/// <inheritdoc cref="IGeneracionPoliticaExtension" />
/// <remarks>
/// Proyección y no entidad, como <see cref="EstadoOperativoTenant"/>: el contexto de un circuito conservaría la
/// generación de una fila ya seguida. Se lee en el ámbito explícito del Tenant propietario que se pasa, el mismo que abre
/// <c>TenantClaimsPrincipalFactory</c> para el plazo de inactividad, porque <c>ParametrosSistema</c> tiene RLS y aquí
/// todavía no hay principal.
/// </remarks>
public class GeneracionPoliticaExtension(CaeManagerDbContext dbContext, ILogger<GeneracionPoliticaExtension> registro)
    : IGeneracionPoliticaExtension
{
    public async Task<int?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default)
    {
        if (tenantPropietarioId == Guid.Empty)
            return null;

        try
        {
            using var enTenantPropietario = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
            var generaciones = await dbContext.ParametrosSistema
                .AsNoTracking()
                .Where(p => p.TenantId == tenantPropietarioId)
                .Select(p => p.GeneracionPoliticaExtension)
                .ToListAsync(cancellationToken);

            // Fila única por Tenant (índice único). Más de una no debería existir; si existe, no se elige ninguna.
            return generaciones.Count switch
            {
                0 => 0,
                1 => generaciones[0],
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            registro.LogWarning(ex,
                "No se pudo leer la generación de la política de la extensión del Tenant propietario {TenantId}: se rechaza la credencial.",
                tenantPropietarioId);
            return null;
        }
    }
}
