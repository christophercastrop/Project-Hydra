using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c> físico: el rol de runtime no tiene DELETE sobre <c>CredencialesAcceso</c>. Una credencial que deja
/// de valer se revoca o caduca; la fila queda como historia de quién tuvo carné y cuándo.
/// </summary>
public class CredencialAccesoRepository(CaeManagerDbContext dbContext) : ICredencialAccesoRepository
{
    // Las lecturas con seguimiento pasan por ObtenerActualAsync, como los demás repositorios de agregados versionados: el
    // contexto vive lo que el circuito y, tras emitir, conserva la credencial rastreada. Si otra sesión la regenera o la revoca,
    // una lectura normal devolvería la copia de entonces y la comparación con la versión que vio el diálogo
    // (ConcurrenciaOptimista.Verificar) daría un conflicto falso que se repetiría en cada intento.
    public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.CredencialesAcceso.Where(c => c.Id == id), cancellationToken);

    public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.CredencialesAcceso.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(
            dbContext.CredencialesAcceso.Where(c => c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId
                                                    && c.Estado == EstadoCredencialAcceso.Emitida),
            cancellationToken);

    // Con el filtro global del Tenant y la RLS: la serie de otro Tenant TCE que acredite al mismo Trabajador no cuenta ni se ve.
    public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
        dbContext.CredencialesAcceso
            .Where(c => c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId)
            .MaxAsync(c => (int?)c.Serie, cancellationToken);

    public async Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
        IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default) =>
        trabajadorOrigenIds.Count == 0
            ? []
            : await dbContext.CredencialesAcceso.AsNoTracking()
                .Where(c => trabajadorOrigenIds.Contains(c.TrabajadorOrigenId))
                .ToListAsync(cancellationToken);

    public void Agregar(CredencialAcceso credencial) => dbContext.CredencialesAcceso.Add(credencial);
}
