using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// La única escritura de la cola que no pasa por el <c>ChangeTracker</c>: solo el estado, los intentos, el plazo y el error de un
/// evento, que no son entrada del estado materializado.
/// </summary>
public partial class EventoWebhookRepository
{
    public async Task<EstadoEventoWebhook?> AplazarRecuperacionAsync(
        Guid id, TimeSpan umbral, EstadoEventoWebhook alAgotar, DateTime ahoraUtc, CancellationToken cancellationToken = default)
    {
        var limite = ahoraUtc - umbral;
        var estancado = dbContext.EventosWebhook.Where(e =>
            e.Id == id && e.Estado == EstadoEventoWebhook.Procesando && e.IniciadoEnUtc != null && e.IniciadoEnUtc < limite);

        var agotados = await estancado
            .Where(e => e.Intentos + 1 >= EventoWebhook.MaximoIntentosConRecuperacionFallida)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Estado, alAgotar)
                .SetProperty(e => e.Intentos, e => e.Intentos + 1)
                .SetProperty(e => e.ErrorProcesado, "No se pudo recuperar tras quedar en \"Procesando\" sin terminar.")
                .SetProperty(e => e.IniciadoEnUtc, (DateTime?)null)
                .SetProperty(e => e.SiguienteIntentoEnUtc, (DateTime?)null), cancellationToken);
        if (agotados > 0)
            return alAgotar;

        var aplazados = await estancado.ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Intentos, e => e.Intentos + 1)
            .SetProperty(e => e.IniciadoEnUtc, ahoraUtc), cancellationToken);
        return aplazados > 0 ? EstadoEventoWebhook.Procesando : null;
    }
}
