using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class InvitacionAltaTecRepository(CaeManagerDbContext dbContext) : IInvitacionAltaTecRepository
{
    public bool PuedeIniciar => dbContext.Database.CurrentTransaction is null
        && System.Transactions.Transaction.Current is null
        && !dbContext.ChangeTracker.HasChanges();

    public Task<InvitacionAltaTecInbound?> ObtenerAsync(Guid contratoAccesoId, CancellationToken cancellationToken)
    {
        var seguida = dbContext.ChangeTracker.Entries<InvitacionAltaTecInbound>()
            .FirstOrDefault(e => e.Entity.ContratoAccesoId == contratoAccesoId);
        if (seguida is not null)
        {
            if (seguida.State != EntityState.Unchanged)
                throw new InvalidOperationException("La invitación tiene cambios sin guardar.");
            seguida.State = EntityState.Detached;
        }

        return dbContext.InvitacionesAltaTecInbound.SingleOrDefaultAsync(
            i => i.ContratoAccesoId == contratoAccesoId,
            cancellationToken);
    }

    public void Agregar(InvitacionAltaTecInbound invitacion) => dbContext.InvitacionesAltaTecInbound.Add(invitacion);
}
