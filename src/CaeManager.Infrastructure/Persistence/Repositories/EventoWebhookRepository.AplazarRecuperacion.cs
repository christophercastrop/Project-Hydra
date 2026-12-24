using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// La única escritura de la cola que no pasa por el <c>ChangeTracker</c>: solo la marca de inicio de un evento, que no es entrada
/// del estado materializado. Sí es testigo del reclamo: quien tuviera el evento cargado choca al guardarlo.
/// </summary>
public partial class EventoWebhookRepository
{
    public Task AplazarRecuperacionAsync(Guid id, TimeSpan umbral, DateTime ahoraUtc, CancellationToken cancellationToken = default)
    {
        var limite = ahoraUtc - umbral;
        return dbContext.EventosWebhook
            .Where(e => e.Id == id && e.Estado == EstadoEventoWebhook.Procesando && e.IniciadoEnUtc != null && e.IniciadoEnUtc < limite)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, ahoraUtc), cancellationToken);
    }
}
