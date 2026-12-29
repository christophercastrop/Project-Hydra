using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: un ajuste se acaba o se anula (B15b-5), y el runtime no tiene DELETE sobre la tabla.
/// </summary>
public class AjusteRequisitoContratoRepository(CaeManagerDbContext dbContext) : IAjusteRequisitoContratoRepository
{
    public Task<AjusteRequisitoContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AjustesRequisitoContrato.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

    public Task<bool> RebajaAlProrrogarAsync(ContratoAcceso contrato, AjusteRequisitoContrato ajuste, CancellationToken ct) =>
        RequisitosN1DelContrato.RebajaAlProrrogarAsync(dbContext, dbContext, contrato, ajuste, ct);

    public void Agregar(AjusteRequisitoContrato ajuste) => dbContext.AjustesRequisitoContrato.Add(ajuste);
}

/// <summary>
/// Sin <c>Eliminar</c>: una Actividad del contrato se cierra o se anula (B15b-5), y el runtime no tiene DELETE sobre la tabla.
/// </summary>
public class ActividadContratoRepository(CaeManagerDbContext dbContext) : IActividadContratoRepository
{
    public Task<ActividadContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ActividadesContrato.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

    public Task<ActividadContrato?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var seguida = dbContext.ChangeTracker.Entries<ActividadContrato>().SingleOrDefault(e => e.Entity.Id == id);
        if (seguida is not null)
        {
            if (seguida.State != EntityState.Unchanged)
                throw new InvalidOperationException("La actividad tiene cambios sin guardar y no se puede releer.");
            seguida.State = EntityState.Detached;
        }
        return ObtenerPorIdAsync(id, cancellationToken);
    }

    public void Agregar(ActividadContrato actividad) => dbContext.ActividadesContrato.Add(actividad);
}
