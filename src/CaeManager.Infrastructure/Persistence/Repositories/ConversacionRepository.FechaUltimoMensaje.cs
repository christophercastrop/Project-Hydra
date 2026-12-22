using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class ConversacionRepository
{
    /// <summary>
    /// Una sola sentencia, sin el ChangeTracker: la condición se evalúa sobre la fila ya bloqueada, así que dos simultáneas
    /// dejan la fecha mayor y no se pisa lo que otra persona haya guardado. Pasa por el filtro de Tenant y la RLS. Renueva la
    /// versión, como cualquier otro cambio de la fila: quien la tenga cargada con la fecha anterior choca en vez de restaurarla.
    /// No pasa por <c>AuditoriaInterceptor</c>: es un dato derivado del mensaje, y su alta ya se auditó al guardarlo.
    /// </summary>
    public Task AdelantarFechaUltimoMensajeAsync(Guid conversacionId, DateTime fechaUtc, CancellationToken cancellationToken = default)
    {
        var version = Guid.NewGuid();
        return dbContext.Conversaciones
            .Where(c => c.Id == conversacionId && c.FechaUltimoMensajeUtc < fechaUtc)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.FechaUltimoMensajeUtc, fechaUtc).SetProperty(c => c.Version, version), cancellationToken);
    }
}
