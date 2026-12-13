using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class CorreccionPerfilTrabajadorRepository(CaeManagerDbContext dbContext) : ICorreccionPerfilTrabajadorRepository
{
    private IQueryable<CorreccionPerfilTrabajador> Revisiones(Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId) =>
        dbContext.CorreccionesPerfilTrabajador.AsNoTracking()
            .Where(c => c.ContratoAccesoId == contratoAccesoId && c.TenantOrigenId == tenantOrigenId
                && c.TrabajadorOrigenId == trabajadorOrigenId);

    public Task<CorreccionPerfilTrabajador?> ObtenerUltimaAsync(
        Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken) =>
        Revisiones(contratoAccesoId, tenantOrigenId, trabajadorOrigenId)
            .OrderByDescending(c => c.Revision).FirstOrDefaultAsync(cancellationToken);

    public Task<CorreccionPerfilTrabajador?> ObtenerVigenteAsync(
        Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId, DateOnly dia, CancellationToken cancellationToken) =>
        Revisiones(contratoAccesoId, tenantOrigenId, trabajadorOrigenId)
            .Where(c => c.VigenteDesde <= dia).OrderByDescending(c => c.Revision).FirstOrDefaultAsync(cancellationToken);

    public void Agregar(CorreccionPerfilTrabajador correccion) => dbContext.CorreccionesPerfilTrabajador.Add(correccion);
}
