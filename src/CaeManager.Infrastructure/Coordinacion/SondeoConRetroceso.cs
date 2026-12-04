namespace CaeManager.Infrastructure.Coordinacion;

/// <summary>
/// Bucle común de los consumidores de cola con elección de líder y <see cref="RetrocesoSondeo"/>: intenta un ciclo
/// como líder, decide la espera según si el ciclo encontró trabajo y espera. Sustituye al <c>PeriodicTimer</c> de
/// periodo fijo de esos servicios.
///
/// <para>
/// <b>Qué cuenta como trabajo.</b> Solo lo que devuelve <c>ciclo</c>. Si esta réplica no es líder, o el ciclo entero
/// falla o se cancela, no hubo trabajo: la réplica que no es líder también retrocede, y su tope acota cuánto tarda en
/// tomar el relevo; una base de datos caída se reintenta cada vez más despacio, hasta el tope. Los servicios, en cambio,
/// cuentan como trabajo el fallo de un Tenant concreto, porque pudo ocurrir con un trabajo ya reclamado: mientras un
/// Tenant falle, su servicio sondea a la cadencia base de antes. La elección de líder no cambia: un cerrojo por ciclo,
/// como antes; solo hay menos ciclos.
/// </para>
///
/// <para>
/// <b>Cadencia.</b> La espera se cuenta desde el inicio del ciclo, no desde su final, igual que el <c>PeriodicTimer</c>
/// de la IA y de Microsoft 365: un ciclo más largo que la espera deja el siguiente para enseguida. La ingesta de
/// WhatsApp esperaba antes los 10 s completos después de cada ciclo; ahora también los cuenta desde el inicio, así que
/// tras un ciclo de más de la espera no hace pausa. Solo pasa con trabajo o con una base de datos lenta, y la latencia
/// no empeora.
/// </para>
/// </summary>
public static class SondeoConRetroceso
{
    /// <param name="esperar">
    /// Cómo esperar la duración calculada; por defecto, <c>Task.Delay</c> con <paramref name="reloj"/>. La ingesta de
    /// WhatsApp espera a su señal con esa duración como máximo.
    /// </param>
    public static async Task EjecutarAsync(
        IEleccionLiderService eleccionLider,
        string claveLider,
        Func<CancellationToken, Task<bool>> ciclo,
        RetrocesoSondeo retroceso,
        TimeProvider reloj,
        Action<Exception> alFallarCiclo,
        CancellationToken stoppingToken,
        Func<TimeSpan, CancellationToken, Task>? esperar = null)
    {
        esperar ??= (espera, cancelacion) => Task.Delay(espera, reloj, cancelacion);

        while (!stoppingToken.IsCancellationRequested)
        {
            var inicio = reloj.GetTimestamp();
            var huboTrabajo = false;

            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync(
                    claveLider, async cancelacion => huboTrabajo = await ciclo(cancelacion), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Un fallo del ciclo no puede tumbar el BackgroundService entero: el siguiente lo reintenta.
                alFallarCiclo(ex);
            }

            var restante = retroceso.Siguiente(huboTrabajo) - reloj.GetElapsedTime(inicio);

            try
            {
                await esperar(restante > TimeSpan.Zero ? restante : TimeSpan.Zero, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
