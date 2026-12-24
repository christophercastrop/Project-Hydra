using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class AsignacionOperadorDelegadoRepository(CaeManagerDbContext dbContext) : IAsignacionOperadorDelegadoRepository
{
    public Task<AsignacionOperadorDelegado?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AsignacionesOperadorDelegado.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

    public Task<bool> ExisteAsync(Guid delegacionTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
        dbContext.AsignacionesOperadorDelegado.AnyAsync(
            a => a.DelegacionTenantId == delegacionTenantId && a.UsuarioId == usuarioId, cancellationToken);

    public Task<AsignacionOperadorDelegado?> ObtenerPorDelegacionYUsuarioAsync(
        Guid delegacionTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
        dbContext.AsignacionesOperadorDelegado.FirstOrDefaultAsync(
            a => a.DelegacionTenantId == delegacionTenantId && a.UsuarioId == usuarioId, cancellationToken);

    public async Task<IReadOnlyList<AsignacionOperadorDelegado>> ObtenerVivasPorDelegacionAsync(
        Guid delegacionTenantId, CancellationToken cancellationToken = default) =>
        await dbContext.AsignacionesOperadorDelegado
            .Where(a => a.DelegacionTenantId == delegacionTenantId)
            .ToListAsync(cancellationToken);

    public void Agregar(AsignacionOperadorDelegado asignacion) => dbContext.AsignacionesOperadorDelegadoConRevocadas.Add(asignacion);

    public void Eliminar(AsignacionOperadorDelegado asignacion) => dbContext.AsignacionesOperadorDelegadoConRevocadas.Remove(asignacion);
}
