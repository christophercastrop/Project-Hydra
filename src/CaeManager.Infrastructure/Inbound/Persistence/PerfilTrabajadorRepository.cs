using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PerfilTrabajadorRepository(CaeManagerDbContext dbContext) : IPerfilTrabajadorRepository
{
    public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
        dbContext.Trabajadores.AnyAsync(t => t.Id == trabajadorId && t.AnonimizadoEnUtc == null, cancellationToken);

    public async Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken)
    {
        if (codigosActividades.Count == 0)
            return true;
        var solicitados = codigosActividades.ToArray();
        var activos = await dbContext.CatalogoActividades
            .Where(a => a.Activa && solicitados.Contains(a.Codigo))
            .Select(a => a.Codigo)
            .ToListAsync(cancellationToken);
        return activos.ToHashSet(StringComparer.Ordinal).IsSupersetOf(codigosActividades);
    }

    public async Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken)
    {
        if (codigosRiesgos.Count == 0)
            return true;

        var solicitados = codigosRiesgos.ToArray();
        var activos = await dbContext.CatalogoRiesgos
            .Where(r => r.Activo && solicitados.Contains(r.Codigo))
            .Select(r => r.Codigo)
            .ToListAsync(cancellationToken);
        return activos.ToHashSet(StringComparer.Ordinal).IsSupersetOf(codigosRiesgos);
    }

    public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
        dbContext.ObtenerActualAsync(
            dbContext.PerfilesTrabajador.Where(p => p.TrabajadorId == trabajadorId).OrderByDescending(p => p.VigenteDesde),
            cancellationToken);

    public void Agregar(PerfilTrabajador perfil) => dbContext.PerfilesTrabajador.Add(perfil);
}
