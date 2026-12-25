using CaeManager.Domain.Vehiculos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class VehiculoRepository(CaeManagerDbContext dbContext) : IVehiculoRepository
{
    public Task<Vehiculo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.Vehiculos.Include(v => v.Conductores).FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

    public Task<bool> ExisteConMatriculaAsync(string numeroPlaca, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        var matricula = Vehiculo.NormalizarMatricula(numeroPlaca);
        return dbContext.Vehiculos.AnyAsync(
            v => v.NumeroPlaca == matricula && (excluirId == null || v.Id != excluirId),
            cancellationToken);
    }

    public Task<PertenenciaVehiculoEnPapelera?> ObtenerPertenenciaEnPapeleraAsync(string numeroPlaca, CancellationToken cancellationToken = default)
    {
        var matricula = Vehiculo.NormalizarMatricula(numeroPlaca);
        return dbContext.Vehiculos.IgnoreQueryFilters().AsNoTracking()
            // El Tenant propietario se repone a mano: el filtro global se ha quitado para ver la papelera.
            .Where(v => dbContext.TenantPropietarioId != null && v.TenantId == dbContext.TenantPropietarioId
                && v.EstaEliminado && v.NumeroPlaca == matricula)
            .Select(v => new PertenenciaVehiculoEnPapelera(v.EmpresaId, v.SubcontrataId))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public void Agregar(Vehiculo vehiculo) => dbContext.Vehiculos.Add(vehiculo);
    public void QuitarConductor(VehiculoTrabajador conductor) => dbContext.Set<VehiculoTrabajador>().Remove(conductor);
}
