using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    /// <summary>
    /// Purga de Retención (IN-43a2): borra por conjunto los perfiles de los Trabajadores del lote ya anonimizado, con todas
    /// sus versiones (IN-43b: filtra por Trabajador, no por día), después
    /// del guardado que anonimiza y en la misma transacción, para que caiga también un perfil confirmado durante la purga.
    /// Vive en el contexto, que compone los módulos, para que Retención no dependa del módulo Inbound. El perfil no es
    /// entrada del cálculo del estado materializado.
    /// </summary>
    internal Task BorrarPerfilesTrabajadorAsync(
        Guid tenantId, IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken) =>
        PerfilesTrabajador
            .Where(p => p.TenantId == tenantId && trabajadorIds.Contains(p.TrabajadorId))
            .ExecuteDeleteAsync(cancellationToken);
}