using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: retirar un «No aplica» es editarlo con fin hoy (D-23) y el runtime no tiene DELETE sobre la tabla.
/// El filtro global de Tenant y la RLS acotan las filas.
/// </summary>
public class ExcepcionRequisitoRepository(CaeManagerDbContext dbContext) : IExcepcionRequisitoRepository
{
    public Task<ExcepcionRequisito?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ExcepcionesRequisito.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

    public void Agregar(ExcepcionRequisito excepcion) => dbContext.ExcepcionesRequisito.Add(excepcion);
}
