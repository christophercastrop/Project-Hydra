using CaeManager.Application.Common;
using CaeManager.Application.Seguridad.Incidentes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Seguridad.Incidentes;

/// <summary>
/// Único lector de <see cref="ColaAlertasIncidenteSeguridad"/>: saca cada incidente encolado y lo
/// envía por el canal con los reintentos de la cola. Va separado de la cola para que esta sea un
/// singleton corriente (la inyectan las señales) y el servicio de fondo se registre con
/// <c>AddHostedService&lt;T&gt;()</c> y declare su actor de sistema.
///
/// <para>
/// También encola las alertas aplazadas cuando les llega la hora, en un bucle aparte: los reintentos
/// de un envío no retrasan la pasada, y una pasada que falla no detiene las siguientes.
/// </para>
///
/// <para>
/// <b>Parada ordenada.</b> Primero terminan los dos bucles, después se encola lo aplazado y al final se
/// intenta enviar lo que quede. Todo ocurre en este servicio, así que no depende de en qué orden pare el
/// host a los demás.
/// </para>
/// </summary>
public sealed class EnvioAlertasIncidenteSeguridadHostedService(
    ColaAlertasIncidenteSeguridad cola,
    IAlertasAplazadasIncidenteSeguridad aplazadas,
    TimeProvider reloj,
    ILogger<EnvioAlertasIncidenteSeguridadHostedService> logger) : BackgroundService
{
    /// <summary>Cada cuánto se mira si toca enviar una alerta aplazada: es lo más que puede retrasarse.</summary>
    public static readonly TimeSpan IntervaloAplazadas = TimeSpan.FromSeconds(15);

    /// <summary>Tope para enviar lo que quede al parar, dentro de los 30 s de parada del host.</summary>
    public static readonly TimeSpan PlazoDeParada = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();
        await Task.WhenAll(EnviarAsync(stoppingToken), EncolarAplazadasAsync(stoppingToken));

        Encolar(aplazadas.EncolarTodas);
        await cola.EnviarRestantesAsync(PlazoDeParada);
    }

    private async Task EnviarAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var incidenteId in cola.Lector.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await cola.EnviarConReintentosAsync(incidenteId, stoppingToken);
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    // La parada cortó el envío o la espera entre intentos: vuelve a la cola para el
                    // último intento. Hay que salir aquí: mientras quede algo en la cola, el lector lo
                    // entrega sin mirar la cancelación.
                    cola.Encolar(incidenteId);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Parada ordenada.
        }
    }

    private async Task EncolarAplazadasAsync(CancellationToken stoppingToken)
    {
        using var temporizador = new PeriodicTimer(IntervaloAplazadas, reloj);
        try
        {
            while (await temporizador.WaitForNextTickAsync(stoppingToken))
                Encolar(aplazadas.EncolarVencidas);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Parada ordenada.
        }
    }

    private void Encolar(Action pasada)
    {
        try
        {
            pasada();
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Falló una pasada de alertas aplazadas de incidentes de seguridad. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }
    }
}
