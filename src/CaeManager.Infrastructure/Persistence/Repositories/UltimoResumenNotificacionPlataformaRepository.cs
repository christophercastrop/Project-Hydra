using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class UltimoResumenNotificacionPlataformaRepository(CaeManagerDbContext dbContext) : IUltimoResumenNotificacionPlataformaRepository
{
    /// <summary>También el añadido en esta unidad de trabajo: un aviso puede traer varios resúmenes de una Plataforma CAE antes de guardar.</summary>
    public async Task<UltimoResumenNotificacionPlataforma?> ObtenerAsync(
        Guid clienteId, Guid proveedorPlataformaCaeId, CancellationToken cancellationToken = default) =>
        dbContext.UltimosResumenesNotificacionPlataforma.Local
            .FirstOrDefault(u => u.ClienteId == clienteId && u.ProveedorPlataformaCaeId == proveedorPlataformaCaeId)
        ?? await dbContext.UltimosResumenesNotificacionPlataforma
            .FirstOrDefaultAsync(u => u.ClienteId == clienteId && u.ProveedorPlataformaCaeId == proveedorPlataformaCaeId, cancellationToken);

    public void Agregar(UltimoResumenNotificacionPlataforma resumen) => dbContext.UltimosResumenesNotificacionPlataforma.Add(resumen);
}
