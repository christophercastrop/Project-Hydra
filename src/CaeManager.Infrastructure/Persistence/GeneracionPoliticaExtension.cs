using CaeManager.Application.Common;
using CaeManager.Domain.Configuracion;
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
    public async Task<PoliticaExtensionVigente?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default)
    {
        if (tenantPropietarioId == Guid.Empty)
            return null;

        try
        {
            using var enTenantPropietario = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
            var politicas = await dbContext.ParametrosSistema
                .AsNoTracking()
                .Where(p => p.TenantId == tenantPropietarioId)
                .Select(p => new PoliticaExtensionVigente(p.GeneracionPoliticaExtension, p.MinutosInactividadSesion))
                .Take(2)
                .ToListAsync(cancellationToken);

            // Fila única por Tenant (índice único) y creada en toda alta de Tenant. Ninguna visible o más de una: no se
            // elige nada. Ninguna no vale por la generación 0: podría ser una fila invisible, no inexistente.
            if (politicas.Count == 1)
                return politicas[0] with
                {
                    MinutosInactividadSesion = ParametroSistema.MinutosInactividadSesionVigentes(politicas[0].MinutosInactividadSesion),
                };

            registro.LogWarning(
                "El Tenant propietario {TenantId} tiene {Filas} filas de ajustes visibles: se rechaza la credencial de la extensión.",
                tenantPropietarioId, politicas.Count);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            registro.LogWarning(
                "No se pudo leer la generación de la política de la extensión del Tenant propietario {TenantId}: se rechaza la credencial. {Diagnostico}",
                tenantPropietarioId, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }
}
