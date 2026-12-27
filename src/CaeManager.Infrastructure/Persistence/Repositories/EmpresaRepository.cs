using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class EmpresaRepository(CaeManagerDbContext dbContext) : IEmpresaRepository
{
    public Task<Empresa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.Empresas.Where(e => e.Id == id), cancellationToken);

    public async Task<IReadOnlyList<Empresa>> ListarActualizadasAsync(CancellationToken cancellationToken = default) =>
        await dbContext.ListarActualesAsync(dbContext.Empresas, e => !e.EstaEliminado, cancellationToken);

    public Task<bool> ExisteConRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        ActivasPorRazonSocial(razonSocial).AnyAsync(e => excluirId == null || e.Id != excluirId, cancellationToken);

    public async Task<IReadOnlyList<Empresa>> ListarActivasPorRazonSocialAsync(string razonSocial, CancellationToken cancellationToken = default) =>
        await ActivasPorRazonSocial(razonSocial).AsNoTracking().ToListAsync(cancellationToken);

    private IQueryable<Empresa> ActivasPorRazonSocial(string razonSocial) =>
        dbContext.Empresas.Where(e => e.RazonSocial.ToUpper() == razonSocial.Trim().ToUpper());

    public Task<Empresa?> ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        var normalizada = razonSocial.Trim();
        // El índice compara el valor persistido exacto e incluye bajas.
        return EmpresasDelTenantPropietarioIncluyendoBajas()
            .FirstOrDefaultAsync(e => e.RazonSocial == normalizada && (excluirId == null || e.Id != excluirId), cancellationToken);
    }

    public async Task<IReadOnlyList<Empresa>> ListarPorRazonSocialIncluyendoBajasAsync(string razonSocial, CancellationToken cancellationToken = default)
    {
        // La misma comparación que ActivasPorRazonSocial, sobre las bajas incluidas del Tenant propietario.
        return await EmpresasDelTenantPropietarioIncluyendoBajas()
            .Where(e => e.RazonSocial.ToUpper() == razonSocial.Trim().ToUpper())
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> ExisteConCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        await ObtenerDuplicadaPorCifAsync(cif, excluirId, cancellationToken) is not null;

    public Task<Empresa?> ObtenerDuplicadaPorCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        var normalizado = cif.Trim().ToUpperInvariant();
        return EmpresasDelTenantPropietarioIncluyendoBajas()
            .FirstOrDefaultAsync(e => e.Cif == normalizado && (excluirId == null || e.Id != excluirId), cancellationToken);
    }

    public async Task<IReadOnlyList<IdentidadEmpresa>> ListarIdentidadesIncluyendoBajasAsync(CancellationToken cancellationToken = default) =>
        await EmpresasDelTenantPropietarioIncluyendoBajas()
            .Select(e => new IdentidadEmpresa(e.Id, e.Cif, e.RazonSocial, e.EstaEliminado))
            .ToListAsync(cancellationToken);

    private IQueryable<Empresa> EmpresasDelTenantPropietarioIncluyendoBajas()
    {
        // Ambos índices incluyen bajas. Al retirar el filtro combinado, se repone explícitamente el
        // Tenant propietario; sin Tenant propietario resuelto no se ve ninguna fila. RLS sigue aplicándose.
        return dbContext.Empresas.IgnoreQueryFilters().AsNoTracking()
            .Where(e => dbContext.TenantPropietarioId != null && e.TenantId == dbContext.TenantPropietarioId);
    }

    public Task<bool> TieneTrabajadoresAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.Set<Trabajador>().AnyAsync(t => t.EmpresaId == empresaId, cancellationToken);

    public Task<bool> TieneCentrosComoTitularAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.Set<Centro>().AnyAsync(c => c.ClienteId == empresaId, cancellationToken);

    public Task<bool> TieneTrabajadoresComoSubcontrataAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.Set<Trabajador>().AnyAsync(t => t.SubcontrataId == empresaId, cancellationToken);

    public Task<bool> TieneVehiculosAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.Set<Vehiculo>().AnyAsync(v => v.EmpresaId == empresaId || v.SubcontrataId == empresaId, cancellationToken);

    public void Agregar(Empresa empresa) => dbContext.Empresas.Add(empresa);
}
