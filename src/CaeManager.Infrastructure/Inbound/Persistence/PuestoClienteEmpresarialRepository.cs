using CaeManager.Domain.Inbound.Puestos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PuestoClienteEmpresarialRepository(CaeManagerDbContext dbContext) : IPuestoClienteEmpresarialRepository
{
    public async Task<PuestoClienteEmpresarial?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var puesto = await dbContext.ObtenerActualAsync(
            dbContext.PuestosClienteEmpresarial.Where(p => p.Id == id), cancellationToken);
        if (puesto is not null)
            await dbContext.RecargarColeccionAsync(puesto, p => p.Documentos, cancellationToken);
        return puesto;
    }

    public Task<bool> ExisteConNombreAsync(
        Guid clienteEmpresarialId, string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        var buscado = nombre.Trim().ToLower();
        return dbContext.PuestosClienteEmpresarial.AnyAsync(
            p => p.ClienteEmpresarialId == clienteEmpresarialId && p.Id != excluirId && p.Nombre.ToLower() == buscado,
            cancellationToken);
    }

    public void Agregar(PuestoClienteEmpresarial puesto) => dbContext.PuestosClienteEmpresarial.Add(puesto);

    public Task<HabilitacionPuestoClienteEmpresarial?> ObtenerHabilitacionAsync(
        Guid clienteEmpresarialId, Guid puestoId, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(
            dbContext.HabilitacionesPuestoClienteEmpresarial.Where(h => h.ClienteEmpresarialId == clienteEmpresarialId
                && (h.PuestoCatalogoId == puestoId || h.PuestoPropioId == puestoId)),
            cancellationToken);

    public void Agregar(HabilitacionPuestoClienteEmpresarial habilitacion) =>
        dbContext.HabilitacionesPuestoClienteEmpresarial.Add(habilitacion);
}
