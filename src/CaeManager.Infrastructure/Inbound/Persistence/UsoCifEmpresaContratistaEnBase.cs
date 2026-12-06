using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Inbound implementa el puerto del Núcleo <see cref="IUsoCifEmpresaContratista"/> con el criterio
/// <see cref="ContratoVinculadoSinFinalizar"/>. Lee con el DbContext del Tenant activo: el filtro global (Tenant y baja
/// lógica) y la RLS acotan los contratos y las participaciones a ese Tenant. No lee otro Tenant, no usa ninguna función
/// de la base con otros permisos y no abre otra identidad.
/// </summary>
public sealed class UsoCifEmpresaContratistaEnBase(CaeManagerDbContext dbContext) : IUsoCifEmpresaContratista
{
    public Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.ContratosAcceso
            .AsNoTracking()
            .AnyAsync(ContratoVinculadoSinFinalizar.ConEmpresaContratista(empresaId), cancellationToken);
}
