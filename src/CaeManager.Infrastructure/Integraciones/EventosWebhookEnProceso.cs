using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Lo que <see cref="IngestaWebhookHostedService"/> e <see cref="IngestaWebhookWhatsAppHostedService"/> hacen igual con un
/// evento que se quedó en Procesando: recuperarlo cuando se da por estancado y devolverlo a la cola si lo corta el apagado.
/// Cada operación va en un ámbito nuevo, que no comparte cambios sin guardar con ninguna otra. Quien llama ya ha
/// establecido la coordenada del Tenant propietario (<c>AmbitoTenantExplicito</c>).
/// </summary>
internal static class EventosWebhookEnProceso
{
    /// <summary>
    /// Estancados de un Tenant propietario que se intentan recuperar en cada ciclo. Cada uno puede tardar en fallar, y hasta
    /// que terminan no se ingiere la cola de ese Tenant ni se pasa al siguiente. Los que no entran van en los ciclos siguientes.
    /// </summary>
    internal const int MaximoRecuperacionesPorCiclo = 10;

    /// <summary>
    /// Recupera los eventos estancados de un proveedor, como mucho <see cref="MaximoRecuperacionesPorCiclo"/> y empezando por
    /// los más antiguos: aplazar uno lo manda al final. El que falla no impide recuperar los demás ni ingerir la cola: se
    /// registra y se aplaza (<see cref="IEventoWebhookRepository.AplazarRecuperacionAsync"/>). Se reintenta cada
    /// <paramref name="umbral"/>, sin tope y sin gastar intentos: darlo por perdido sin haberlo ingerido perdería el mensaje.
    /// </summary>
    /// <returns>Cuántos no se pudieron recuperar.</returns>
    public static async Task<int> RecuperarEstancadosAsync(
        ProveedorIntegracion proveedor, Guid tenantId, TimeSpan umbral,
        Func<IServiceProvider, EventoWebhook, Task>? antesDeGuardar,
        IServiceScopeFactory ambitoFactory, TimeProvider reloj, ILogger logger, CancellationToken stoppingToken)
    {
        IReadOnlyList<Guid> candidatos;
        using (var ambito = ambitoFactory.CreateScope())
            candidatos = await ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>()
                .ObtenerIdsEstancadosAsync(proveedor, umbral, MaximoRecuperacionesPorCiclo, stoppingToken);

        var fallidos = 0;
        foreach (var eventoId in candidatos)
        {
            try
            {
                using var ambito = ambitoFactory.CreateScope();
                var servicios = ambito.ServiceProvider;

                // La lista se leyó sin bloqueo: si otro proceso renovó el reclamo entre medias, no se recupera.
                var recuperado = await servicios.GetRequiredService<IEventoWebhookRepository>().RecuperarEstancadoAsync(
                    eventoId, umbral, antesDeGuardar is null ? null : evento => antesDeGuardar(servicios, evento), stoppingToken);
                if (recuperado is null) continue;

                logger.LogWarning(
                    "Evento de webhook {EventoId} de {Proveedor} (tenant {TenantId}) llevaba más de {Umbral} en \"Procesando\" — se recupera.",
                    eventoId, proveedor, tenantId, umbral);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "No se pudo recuperar el evento de webhook {EventoId} de {Proveedor} del Tenant propietario {TenantId}; se reintentará y se sigue con los demás. {Diagnostico}",
                    eventoId, proveedor, tenantId, DiagnosticoExcepcion.Describir(ex));
                fallidos++;
                await AplazarAsync(eventoId);
            }
        }

        return fallidos;

        async Task AplazarAsync(Guid eventoId)
        {
            try
            {
                using var ambito = ambitoFactory.CreateScope();
                await ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>().AplazarRecuperacionAsync(
                    eventoId, umbral, reloj.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Sin aplazar, vuelve a ser candidato en el siguiente ciclo. Los demás siguen adelante igual.
                logger.LogError(
                    "Tampoco se pudo aplazar la recuperación del evento de webhook {EventoId} de {Proveedor} del Tenant propietario {TenantId}. {Diagnostico}",
                    eventoId, proveedor, tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    /// <summary>
    /// Apagado a mitad de una ingesta: el evento vuelve a Pendiente enseguida, sin gastar un intento, y no se guarda nada de lo
    /// que la ingesta tenía sin confirmar; retomarlo la repite entera, acuse incluido. No atiende al token de parada, porque
    /// ya se ha pedido, y no lanza: si no se puede, el evento sigue en Procesando y lo recupera
    /// <see cref="RecuperarEstancadosAsync"/>.
    /// </summary>
    public static async Task DevolverAPendienteAsync(
        Guid eventoId, int intentosAlReclamar, IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        try
        {
            using var ambito = ambitoFactory.CreateScope();
            await ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>()
                .DevolverAPendienteAsync(eventoId, intentosAlReclamar, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "El apagado cortó la ingesta del evento de webhook {EventoId} y no se pudo devolver a la cola: se recuperará cuando se dé por estancado. {Diagnostico}",
                eventoId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
