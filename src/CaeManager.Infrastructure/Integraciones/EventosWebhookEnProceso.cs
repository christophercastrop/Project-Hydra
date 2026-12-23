using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Lo que <see cref="IngestaWebhookHostedService"/> e <see cref="IngestaWebhookWhatsAppHostedService"/> hacen igual con un
/// evento que se quedó en Procesando: recuperarlo cuando se da por estancado y, si lo corta el apagado, devolverlo a la cola.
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
    /// los más antiguos. El que falla no impide recuperar los demás ni ingerir la cola: se registra y se aplaza
    /// (<see cref="IEventoWebhookRepository.AplazarRecuperacionAsync"/>). Se reintenta cada <paramref name="umbral"/>, sin tope
    /// y sin gastar intentos: darlo por perdido sin haberlo ingerido perdería el mensaje.
    ///
    /// Si tampoco se puede aplazar, se reintenta antes (<paramref name="sinAplazar"/>), por turnos y con hasta la mitad de cada
    /// ciclo: ni esos dejan sin sitio a los demás ni al revés, y que todos lleguen a intentarse no depende de poder escribir.
    /// </summary>
    /// <returns>Cuántos no se pudieron recuperar.</returns>
    public static async Task<int> RecuperarEstancadosAsync(
        ProveedorIntegracion proveedor, Guid tenantId, TimeSpan umbral, EstancadosSinAplazar sinAplazar,
        Func<IServiceProvider, EventoWebhook, Task>? antesDeGuardar,
        IServiceScopeFactory ambitoFactory, TimeProvider reloj, ILogger logger, CancellationToken stoppingToken)
    {
        List<Guid> candidatos;
        using (var ambito = ambitoFactory.CreateScope())
        {
            var repositorio = ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>();
            if (sinAplazar.Del(tenantId) is { Count: > 0 } recordados)
                sinAplazar.ConservarSolo(tenantId, await repositorio.FiltrarEstancadosAsync(proveedor, umbral, recordados, stoppingToken));

            var alFinal = sinAplazar.Del(tenantId);
            var primero = await repositorio.ObtenerIdsEstancadosAsync(
                proveedor, umbral, MaximoRecuperacionesPorCiclo, excluidos: alFinal, stoppingToken);
            var reservados = Math.Min(alFinal.Count, MaximoRecuperacionesPorCiclo / 2);
            candidatos = [.. primero.Take(MaximoRecuperacionesPorCiclo - reservados).Concat(alFinal).Take(MaximoRecuperacionesPorCiclo)];
        }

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
                sinAplazar.Olvidar(tenantId, eventoId);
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
                sinAplazar.Olvidar(tenantId, eventoId);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Sin aplazar, sigue siendo candidato en el siguiente ciclo, pero por turnos con los demás que tampoco se pudieron aplazar.
                sinAplazar.MandarAlFinal(tenantId, eventoId);
                logger.LogError(
                    "Tampoco se pudo aplazar la recuperación del evento de webhook {EventoId} de {Proveedor} del Tenant propietario {TenantId}. {Diagnostico}",
                    eventoId, proveedor, tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    /// <summary>
    /// El apagado cortó el guardado final de una ingesta, que pudo confirmarse sin que llegara la respuesta. Devolver el evento
    /// exige que siga en Procesando con los intentos de este reclamo, y eso basta o no según lo que se guardaba:
    /// <list type="bullet">
    /// <item>Completado, o un fallo: se devuelve. Si se confirmó, el evento ya no cumple esa condición ni volverá a cumplirla,
    /// porque Completado es terminal y un fallo suma un intento.</item>
    /// <item>En espera de verificación o Retenido: no se devuelve. No suman intentos ni son terminales, así que, si se confirmó,
    /// otra réplica pudo reclamarlo ya, y su reclamo cumpliría la condición. Si no se confirmó, lo recupera
    /// <see cref="RecuperarEstancadosAsync"/>, gastando un intento.</item>
    /// </list>
    /// </summary>
    public static Task ResolverGuardadoFinalCortadoAsync(
        EventoWebhook evento, int intentosAlReclamar, IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        var otroPudoReclamarloIgual = evento.Intentos == intentosAlReclamar
            && evento.Estado is EstadoEventoWebhook.Pendiente or EstadoEventoWebhook.Retenido;
        if (!otroPudoReclamarloIgual)
            return DevolverAPendienteAsync(evento.Id, intentosAlReclamar, ambitoFactory, logger);

        logger.LogWarning(
            "El apagado cortó el guardado que dejaba en espera o retenido el evento de webhook {EventoId} y no consta si se confirmó: si no, se recuperará cuando se dé por estancado.",
            evento.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Apagado a mitad de una ingesta, antes de su guardado final (después, <see cref="ResolverGuardadoFinalCortadoAsync"/>): el
    /// evento vuelve a Pendiente enseguida, sin gastar un intento, y no se guarda nada de lo que la ingesta tenía sin confirmar;
    /// retomarlo la repite entera, acuse incluido. No atiende al token de parada, porque ya se ha pedido, y no lanza: si no se
    /// puede, el evento sigue en Procesando y lo recupera <see cref="RecuperarEstancadosAsync"/>.
    /// </summary>
    public static async Task DevolverAPendienteAsync(
        Guid eventoId, int intentosAlReclamar, IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        try
        {
            using var ambito = ambitoFactory.CreateScope();
            var devuelto = await ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>()
                .DevolverAPendienteAsync(eventoId, intentosAlReclamar, CancellationToken.None);
            if (devuelto is null)
                logger.LogInformation(
                    "El apagado cortó la ingesta del evento de webhook {EventoId} y no consta que se devolviera a la cola: ya estaba resuelto o devuelto, o su reclamo cambió. Si sigue en \"Procesando\", se recuperará cuando se dé por estancado.",
                    eventoId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "El apagado cortó la ingesta del evento de webhook {EventoId} y no se pudo devolver a la cola: se recuperará cuando se dé por estancado. {Diagnostico}",
                eventoId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
