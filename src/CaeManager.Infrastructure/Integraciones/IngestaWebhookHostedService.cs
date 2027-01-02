using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Consume la cola de <see cref="EventoWebhook"/> por sondeo corto — mismo
/// patrón que <c>ProcesadorAnalisisDocumentoHostedService</c> (P2 #22).
/// Un tenant a la vez, dentro de <see cref="AmbitoTenantExplicito"/>, y
/// envuelto en elección de líder (P3-30) para que solo una réplica procese
/// cada tick.
/// </summary>
public class IngestaWebhookHostedService(
    IServiceScopeFactory ambitoFactory, IEleccionLiderService eleccionLider, TimeProvider reloj,
    ILogger<IngestaWebhookHostedService> logger)
    : BackgroundService
{
    internal static readonly TimeSpan IntervaloSondeo = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tope del retroceso con la cola vacía (<see cref="RetrocesoSondeo"/>, R-16): 10, 20, 40, 60, 60… s. Una
    /// notificación de Graph que llega con la cola en reposo se ingiere como mucho 60 s después más lo que tarde el
    /// ciclo, 50 s más que con el sondeo fijo de 10 s; mientras hay eventos, la cadencia sigue siendo de 10 s.
    /// </summary>
    internal static readonly TimeSpan TopeSondeo = TimeSpan.FromSeconds(60);

    /// <summary>Mismo umbral que <c>ProcesadorAnalisisDocumentoHostedService.UmbralEstancado</c> — la ingesta de Graph es más rápida que un análisis IA, pero un proceso caído a mitad de ingesta deja el evento igual de atascado.</summary>
    private static readonly TimeSpan UmbralEstancado = TimeSpan.FromMinutes(15);

    /// <summary>Máximo de eventos que se procesan de un mismo tenant antes de pasar al siguiente dentro del mismo tick — ver el comentario del mismo nombre en <c>ProcesadorAnalisisDocumentoHostedService</c>.</summary>
    private const int LoteMaximoPorTenant = 50;

    /// <summary>
    /// Veces que se ingiere un evento si su guardado choca con la versión de lo que otra persona acaba de cambiar, contando la
    /// primera. Se repite enseguida y en un ámbito nuevo, que lee lo ya confirmado: esperar <see cref="UmbralEstancado"/> puede
    /// dejar fuera de plazo el acuse de otro correo del mismo evento. Cada repetición renueva el reclamo y tiene su propio
    /// umbral. Si el evento ya es de otro reclamo, ni se renueva ni se repite: lo termina quien lo tiene. Agotadas, el evento
    /// se queda en Procesando y lo recupera <see cref="RecuperarEstancadosAsync"/>, como con cualquier otro fallo del guardado.
    /// </summary>
    internal const int MaximoIngestasPorChoque = 3;

    /// <summary>Se conserva entre ciclos: el servicio es una única instancia mientras vive el proceso.</summary>
    private readonly EstancadosSinAplazar _sinAplazar = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        await SondeoConRetroceso.EjecutarAsync(
            eleccionLider, "ingesta-webhook-microsoft365", SondearTodosLosTenantsAsync,
            new RetrocesoSondeo(IntervaloSondeo, TopeSondeo), reloj,
            ex => logger.LogError("Falló un ciclo de sondeo de la cola de ingesta de webhooks. {Diagnostico}", DiagnosticoExcepcion.Describir(ex)),
            stoppingToken);
    }

    /// <summary>Devuelve si algún Tenant tenía eventos que ingerir en este tick (ver <see cref="RetrocesoSondeo"/>).</summary>
    private async Task<bool> SondearTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        var huboTrabajo = false;
        List<Guid> tenantsActivos;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenantsActivos = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
                .Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        foreach (var tenantId in tenantsActivos)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Aislado igual que en ProcesadorAnalisisDocumentoHostedService:
            // sin este try/catch, una excepción en el tenant k (p. ej. Graph
            // devolviendo un error persistente para su conexión) abortaba
            // este foreach entero y dejaba sin procesar a k+1..N — como el
            // orden de tenantsActivos es estable, el mismo tenant volvía a
            // fallar en el mismo punto en cada tick y bloqueaba indefinidamente
            // a los mismos siguientes.
            try
            {
                huboTrabajo |= await ProcesarPendientesDelTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el sondeo de la cola de ingesta de webhooks del Tenant propietario {TenantId}. El ciclo continúa con los demás. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));

                // Pudo fallar con un evento ya reclamado: no se retrocede por él (ver SondeoConRetroceso).
                huboTrabajo = true;
            }
        }

        return huboTrabajo;
    }

    /// <summary>Devuelve si reclamó al menos un evento de este Tenant.</summary>
    private async Task<bool> ProcesarPendientesDelTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        // El interruptor se comprueba una vez por tick de sondeo (no por
        // evento): apagarlo dentro de un lote en curso no interrumpe los
        // eventos ya cogidos, solo evita que se coja el siguiente lote.
        using (var ambitoComprobacion = ambitoFactory.CreateScope())
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);
            var registroComprobacion = ambitoComprobacion.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
            if (!await registroComprobacion.EstaActivoAsync(CatalogoAutomatizaciones.IngestaCorreoM365, stoppingToken))
                return false;
        }

        var fallidos = await RecuperarEstancadosAsync(tenantId, stoppingToken);

        var huboActividad = false;
        var procesadosEnEsteTick = 0;
        Guid? eventoQueChoco = null;
        var ingestasDelEvento = 0;
        var intentosAlReclamar = 0;
        try
        {
            while (eventoQueChoco is not null
                || (!stoppingToken.IsCancellationRequested && procesadosEnEsteTick < LoteMaximoPorTenant))
            {
                using var ambito = ambitoFactory.CreateScope();
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);

                var eventoRepositorio = ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>();

                // Reclamo atómico (FOR UPDATE SKIP LOCKED + "Procesando" en la
                // misma transacción) — ver el comentario de
                // IEventoWebhookRepository.ReclamarSiguientePendienteAsync.
                EventoWebhook? evento;
                if (eventoQueChoco is { } eventoId)
                {
                    eventoQueChoco = null;
                    // CancellationToken.None: con el apagado ya pedido, ProcesarAsync lo ve y el evento vuelve a Pendiente abajo.
                    evento = await eventoRepositorio.RenovarReclamoAsync(eventoId, intentosAlReclamar, CancellationToken.None);
                    if (evento is null) continue; // este reclamo ya no vale: otro lo resolvió o lo recuperó.
                    ingestasDelEvento++;
                }
                else
                {
                    evento = await eventoRepositorio.ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365, stoppingToken);
                    if (evento is null) break;

                    ingestasDelEvento = 1;
                    intentosAlReclamar = evento.Intentos; // antes de ProcesarAsync, que puede sumar uno.
                    procesadosEnEsteTick++;
                    huboActividad = true;
                }

                var ingesta = ambito.ServiceProvider.GetRequiredService<IngestaWebhookService>();

                try
                {
                    await ingesta.ProcesarAsync(evento, stoppingToken);

                    // Si el apagado ya se pidió, devolvemos el reclamo antes de iniciar el guardado final.
                    stoppingToken.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested)
                {
                    // Apagado normal: se devuelve a Pendiente de inmediato en vez de dejarlo en "Procesando" hasta que
                    // RecuperarEstancadosAsync lo note. En otro contexto: guardar este confirmaría la ingesta a medias, y al
                    // retomarla el mensaje ya estaría y no saldrían ni sus adjuntos ni su acuse. También si lo que sale no es una
                    // cancelación: el apagado puede cortar una conexión, y eso no debe gastar un intento. También se descarta
                    // una renovación de la credencial de Microsoft 365 aún sin guardar: el siguiente intento vuelve a canjear
                    // el token anterior.
                    if (ex is not OperationCanceledException)
                        logger.LogError(
                            "La ingesta del evento de webhook {EventoId} del Tenant propietario {TenantId} falló durante el apagado; vuelve a la cola. {Diagnostico}",
                            evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                    await EventosWebhookEnProceso.DevolverAPendienteAsync(evento.Id, intentosAlReclamar, ambitoFactory, logger);
                    await CompensacionBlobsHuerfanosIngesta.CompensarCorreoCortadoAsync(
                        evento, ingesta.ArchivosGuardados, ambitoFactory, logger);
                    throw new OperationCanceledException(stoppingToken);
                }
                catch (Exception ex)
                {
                    // Los demás eventos siguen. Este queda en "Procesando" y lo recupera RecuperarEstancadosAsync, gastando un intento.
                    fallidos++;
                    logger.LogError(
                        "No se pudo ingerir el evento de webhook {EventoId} del Tenant propietario {TenantId}; se sigue con los demás. {Diagnostico}",
                        evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                    await CompensacionBlobsHuerfanosIngesta.CompensarCorreoCortadoAsync(
                        evento, ingesta.ArchivosGuardados, ambitoFactory, logger);
                    continue;
                }

                var salidas = new SalidasIngesta(ambito.ServiceProvider, ambitoFactory, tenantId, evento.ConexionIntegracionId, logger);
                try
                {
                    foreach (var acuse in ingesta.AcusesPendientes)
                        salidas.RegistrarAcuse(acuse);
                    await ambito.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    await salidas.EntregarConfirmadasAsync();
                    // Los adjuntos ya subidos no deben quedar huérfanos si el registro que los referenciaría no se guardó. Si no
                    // consta que no se guardó, se conservan: ver CompensacionBlobsHuerfanosIngesta.
                    await CompensacionBlobsHuerfanosIngesta.CompensarGuardadoFallidoAsync(
                        evento, ingesta.ArchivosGuardados, ex, ambitoFactory, logger);

                    // No se guardó nada y los acuses salen después de guardar: repetirlo no envía nada dos veces. Solo si la
                    // ingesta se completó o solo falta completar un correo que ya entra: si Graph falló con un correo o el evento
                    // quedó en espera, repetirlo ya se saltaría esa espera.
                    if (ex is not DbUpdateConcurrencyException
                        || (evento.Estado != EstadoEventoWebhook.Completado && !ingesta.SoloFaltaCompletar)
                        || ingestasDelEvento >= MaximoIngestasPorChoque)
                    {
                        if (stoppingToken.IsCancellationRequested)
                        {
                            await EventosWebhookEnProceso.ResolverGuardadoFinalCortadoAsync(evento, intentosAlReclamar, ambitoFactory, logger);
                            stoppingToken.ThrowIfCancellationRequested();
                        }

                        // Los demás eventos siguen; este queda en "Procesando", como arriba.
                        fallidos++;
                        logger.LogError(
                            "No se pudo guardar la ingesta del evento de webhook {EventoId} del Tenant propietario {TenantId}; se sigue con los demás. {Diagnostico}",
                            evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                        continue;
                    }

                    logger.LogWarning(
                        "El guardado del evento de webhook {EventoId} chocó con un cambio simultáneo (ingesta {Ingesta} de {Maximo}); se repite si su reclamo sigue vigente.",
                        evento.Id, ingestasDelEvento, MaximoIngestasPorChoque);
                    eventoQueChoco = evento.Id;
                    continue;
                }

                // Tras confirmar, dentro del ámbito de este Tenant y del actor de sistema: ver AcuseAutomaticoBuzonService.
                var envio = ambito.ServiceProvider.GetRequiredService<AcuseAutomaticoBuzonService>();
                envio.IntentoDeAcuse = salidas.IntentoDeAcuse;
                await envio.EnviarAsync(ingesta.AcusesPendientes, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await RegistrarEjecucionAsync(tenantId, exitosa: false, stoppingToken,
                mensajeError: "No se pudo completar la ingesta de webhooks de Microsoft 365.");
            throw;
        }

        if (fallidos > 0)
        {
            await RegistrarEjecucionAsync(tenantId, exitosa: false, stoppingToken,
                mensajeError: "No se pudo completar la ingesta de webhooks de Microsoft 365.");
            return huboActividad;
        }

        // Se registra "última ejecución" solo cuando hubo algo que
        // procesar — el sondeo corre cada 10 s (hasta 60 s en reposo) indefinidamente, y marcar
        // "ejecutado" en cada tick vacío no aportaría nada a la pantalla
        // de Automatizaciones, solo ruido en la fecha.
        if (huboActividad)
            await RegistrarEjecucionAsync(tenantId, exitosa: true, stoppingToken, elementosAfectados: procesadosEnEsteTick);

        return huboActividad;
    }

    /// <summary>Devuelve cuántos no se pudieron recuperar.</summary>
    private async Task<int> RecuperarEstancadosAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);

        // Recuperarlo puede agotar sus intentos: entonces se pierde y marca el hueco (disparador a), en el mismo guardado.
        // Si lo que falla es ese guardado, el correo no se descarta sin su marca: sigue en Procesando y se reintenta.
        return await EventosWebhookEnProceso.RecuperarEstancadosAsync(
            ProveedorIntegracion.Microsoft365, tenantId, UmbralEstancado, _sinAplazar,
            (servicios, evento) => IngestaWebhookService.RegistrarHuecoSiDescartadoAsync(
                evento, servicios.GetRequiredService<IConexionIntegracionRepository>(), stoppingToken),
            ambitoFactory, reloj, logger, stoppingToken);
    }

    private async Task RegistrarEjecucionAsync(
        Guid tenantId, bool exitosa, CancellationToken stoppingToken,
        string? mensajeError = null, int? elementosAfectados = null)
    {
        using var ambito = ambitoFactory.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        var registro = ambito.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
        await registro.RegistrarEjecucionAsync(
            CatalogoAutomatizaciones.IngestaCorreoM365, exitosa, stoppingToken,
            mensajeError: mensajeError, elementosAfectados: elementosAfectados);
    }
}
