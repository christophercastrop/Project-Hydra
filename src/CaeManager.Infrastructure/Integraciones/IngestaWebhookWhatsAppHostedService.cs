using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Consumidor de la cola de <see cref="EventoWebhook"/> del proveedor
/// WhatsApp — clon de <see cref="IngestaWebhookHostedService"/> con dos
/// diferencias deliberadas: lock de líder propio ("ingesta-webhook-whatsapp",
/// para que un backlog de correo no retrase el chat) y espera híbrida
/// señal-o-tick (<see cref="ISenalIngestaWhatsApp"/>): el webhook despierta
/// al consumidor al persistir el evento, y el tick (10 s, que en reposo
/// retrocede hasta 60 s) es la red de seguridad cuando la señal se pierde
/// (reinicio, réplica no líder).
///
/// Publica <see cref="MensajeWhatsAppRecibidoEvent"/> vía IPublisher DESPUÉS
/// de SaveChanges de cada tanda — nunca antes del commit.
/// </summary>
public class IngestaWebhookWhatsAppHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    ISenalIngestaWhatsApp senal,
    TimeProvider reloj,
    ILogger<IngestaWebhookWhatsAppHostedService> logger)
    : BackgroundService
{
    internal static readonly TimeSpan IntervaloSondeo = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tope del retroceso con la cola vacía (<see cref="RetrocesoSondeo"/>, R-16): 10, 20, 40, 60, 60… s. Solo alarga
    /// la red de seguridad: con la señal, un mensaje se ingiere en cuanto se persiste. Sin señal (reinicio, réplica no
    /// líder), espera como mucho 60 s desde el inicio del último ciclo, 50 s más que con el tick fijo de 10 s.
    /// </summary>
    internal static readonly TimeSpan TopeSondeo = TimeSpan.FromSeconds(60);

    /// <summary>Mismo umbral que <c>IngestaWebhookHostedService.UmbralEstancado</c>.</summary>
    private static readonly TimeSpan UmbralEstancado = TimeSpan.FromMinutes(15);

    /// <summary>Ver el comentario del mismo nombre en <c>IngestaWebhookHostedService</c>.</summary>
    private const int LoteMaximoPorTenant = 50;

    /// <summary>Se conserva entre ciclos, como en <c>IngestaWebhookHostedService</c>.</summary>
    private readonly EstancadosSinAplazar _sinAplazar = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        // La señal sigue despertando al consumidor en cuanto el webhook persiste el evento: el retroceso solo alarga
        // la red de seguridad del tick, que es lo único que espera cuando la señal se pierde.
        await SondeoConRetroceso.EjecutarAsync(
            eleccionLider, "ingesta-webhook-whatsapp", SondearTodosLosTenantsAsync,
            new RetrocesoSondeo(IntervaloSondeo, TopeSondeo), reloj,
            ex => logger.LogError("Falló un ciclo de sondeo de la cola de ingesta de webhooks de WhatsApp. {Diagnostico}", DiagnosticoExcepcion.Describir(ex)),
            stoppingToken,
            senal.EsperarAsync);
    }

    /// <summary>Devuelve si algún Tenant tenía eventos que ingerir en este ciclo (ver <see cref="RetrocesoSondeo"/>).</summary>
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

            // Aislado igual que en IngestaWebhookHostedService — sin esto,
            // un tenant con un problema persistente (p. ej. token de
            // WhatsApp caducado) bloqueaba a los siguientes en cada tick.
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
                    "Falló el sondeo de la cola de ingesta de webhooks de WhatsApp del Tenant propietario {TenantId}. El ciclo continúa con los demás. {Diagnostico}",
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
        // Mismo interruptor de Automatizaciones que su mellizo M365 (salud de
        // plataforma, A-06) — hasta este cambio, WhatsApp ingería sin que el
        // catálogo lo supiera ni el Administrador pudiera apagarlo. Se
        // comprueba una vez por tick, no por evento — ver IngestaWebhookHostedService.
        using (var ambitoComprobacion = ambitoFactory.CreateScope())
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);
            var registroComprobacion = ambitoComprobacion.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
            if (!await registroComprobacion.EstaActivoAsync(CatalogoAutomatizaciones.IngestaWhatsApp, stoppingToken))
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
                EventoWebhook? evento;
                if (eventoQueChoco is { } eventoId)
                {
                    eventoQueChoco = null;
                    // CancellationToken.None: ver IngestaWebhookHostedService.
                    evento = await eventoRepositorio.RenovarReclamoAsync(eventoId, intentosAlReclamar, CancellationToken.None);
                    if (evento is null) continue; // este reclamo ya no vale: otro lo resolvió o lo recuperó.
                    ingestasDelEvento++;
                }
                else
                {
                    evento = await eventoRepositorio.ReclamarSiguientePendienteAsync(ProveedorIntegracion.WhatsApp, stoppingToken);
                    if (evento is null) break;

                    ingestasDelEvento = 1;
                    intentosAlReclamar = evento.Intentos; // antes de ProcesarAsync, que puede sumar uno.
                    procesadosEnEsteTick++;
                    huboActividad = true;
                }

                var ingesta = ambito.ServiceProvider.GetRequiredService<IngestaWebhookWhatsAppService>();
                ingesta.SeRepiteSiChoca = ingestasDelEvento < IngestaWebhookHostedService.MaximoIngestasPorChoque;
                IReadOnlyList<MensajeWhatsAppRecibidoEvent> avisos;
                try
                {
                    avisos = await ingesta.ProcesarAsync(evento, stoppingToken);
                    stoppingToken.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested)
                {
                    // Apagado normal, salga o no una cancelación — ver IngestaWebhookHostedService para el mismo razonamiento. Lo
                    // que confirmó un guardado previo se queda y se avisa ahora: al retomarlo se reconoce por su wamid y se salta.
                    if (ex is not OperationCanceledException)
                        logger.LogError(
                            "La ingesta del evento de webhook de WhatsApp {EventoId} del Tenant propietario {TenantId} falló durante el apagado; vuelve a la cola. {Diagnostico}",
                            evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                    await EventosWebhookEnProceso.DevolverAPendienteAsync(evento.Id, intentosAlReclamar, ambitoFactory, logger);
                    CompensacionBlobsHuerfanosIngesta.ConservarWhatsAppCortado(evento, ingesta.ArchivosGuardados, logger);
                    await PublicarAvisosAsync(ingesta.AvisosGuardados);
                    throw new OperationCanceledException(stoppingToken);
                }
                catch (Exception ex) when (ingesta.EsChoqueRepetible(ex))
                {
                    // Chocó un guardado previo: se repite como cuando choca el final, con el mismo tope y sin gastar un intento.
                    await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppDescartadoAsync(
                        evento, ingesta.ArchivosGuardados, ingesta.FallosDeGuardadosPrevios, ambitoFactory, logger);
                    await PublicarAvisosAsync(ingesta.AvisosGuardados);
                    logger.LogWarning(
                        "Un guardado previo del evento de webhook de WhatsApp {EventoId} chocó con un cambio simultáneo (ingesta {Ingesta} de {Maximo}); se repite.",
                        evento.Id, ingestasDelEvento, IngestaWebhookHostedService.MaximoIngestasPorChoque);
                    eventoQueChoco = evento.Id;
                    continue;
                }
                catch (Exception ex)
                {
                    // Los demás eventos siguen; este queda en "Procesando" — ver IngestaWebhookHostedService.
                    fallidos++;
                    logger.LogError(
                        "No se pudo ingerir el evento de webhook de WhatsApp {EventoId} del Tenant propietario {TenantId}; se sigue con los demás. {Diagnostico}",
                        evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                    CompensacionBlobsHuerfanosIngesta.ConservarWhatsAppCortado(evento, ingesta.ArchivosGuardados, logger);
                    await PublicarAvisosAsync(ingesta.AvisosGuardados);
                    continue;
                }

                try
                {
                    await ambito.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    // Un guardado previo pudo confirmar mensajes, con sus adjuntos.
                    await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(
                        evento, ingesta.ArchivosGuardados, ex, ambitoFactory, logger);
                    await PublicarAvisosAsync(ingesta.AvisosGuardados);

                    // Un choque de versión se repite enseguida, como en IngestaWebhookHostedService, con dos salvedades. Si en
                    // esta ingesta se intentó la respuesta automática de triaje, ya no es solo un guardado deshecho: repetirla
                    // podría enviar otra si la conversación recién creada se cerró entre medias. Y si la ingesta no se
                    // completó, la compensación de arriba conserva sus archivos: cada repetición dejaría otros.
                    if (ex is not DbUpdateConcurrencyException || ingesta.RespuestaAutomaticaIntentada
                        || evento.Estado != EstadoEventoWebhook.Completado
                        || ingestasDelEvento >= IngestaWebhookHostedService.MaximoIngestasPorChoque)
                    {
                        if (stoppingToken.IsCancellationRequested)
                        {
                            await EventosWebhookEnProceso.ResolverGuardadoFinalCortadoAsync(evento, intentosAlReclamar, ambitoFactory, logger);
                            stoppingToken.ThrowIfCancellationRequested();
                        }

                        fallidos++;
                        logger.LogError(
                            "No se pudo guardar la ingesta del evento de webhook de WhatsApp {EventoId} del Tenant propietario {TenantId}; se sigue con los demás. {Diagnostico}",
                            evento.Id, tenantId, DiagnosticoExcepcion.Describir(ex));
                        continue;
                    }

                    logger.LogWarning(
                        "El guardado del evento de webhook de WhatsApp {EventoId} chocó con un cambio simultáneo (ingesta {Ingesta} de {Maximo}); se repite si su reclamo sigue vigente.",
                        evento.Id, ingestasDelEvento, IngestaWebhookHostedService.MaximoIngestasPorChoque);
                    eventoQueChoco = evento.Id;
                    continue;
                }

                await PublicarAvisosAsync(avisos);

                // La ingesta falló y descartó lo que no había guardado, o deshizo un guardado previo y repitió ese mensaje antes
                // de completarse: hay archivos que no usa ningún mensaje.
                if (evento.Estado != EstadoEventoWebhook.Completado || ingesta.FallosDeGuardadosPrevios.Count > 0)
                    await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppDescartadoAsync(
                        evento, ingesta.ArchivosGuardados, ingesta.FallosDeGuardadosPrevios, ambitoFactory, logger);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await RegistrarEjecucionAsync(tenantId, exitosa: false, stoppingToken,
                mensajeError: "No se pudo completar la ingesta de webhooks de WhatsApp.");
            throw;
        }

        if (fallidos > 0)
        {
            await RegistrarEjecucionAsync(tenantId, exitosa: false, stoppingToken,
                mensajeError: "No se pudo completar la ingesta de webhooks de WhatsApp.");
            return huboActividad;
        }

        // Igual que IngestaWebhookHostedService: solo se registra "última
        // ejecución" cuando hubo algo que procesar, para no ensuciar la
        // pantalla de Automatizaciones con un tick vacío cada 10 a 60 s.
        if (huboActividad)
            await RegistrarEjecucionAsync(tenantId, exitosa: true, stoppingToken, elementosAfectados: procesadosEnEsteTick);

        return huboActividad;
    }

    /// <summary>
    /// Tras el commit: los suscriptores (tiempo real de la UI) ya pueden leer el mensaje. Un suscriptor que falle no debe frenar
    /// la cola: cada publicación va en su propio try/catch. Sin el apagado: el mensaje ya consta y nadie volvería a avisar de él.
    /// En un ámbito propio: el de la ingesta puede tener a medias lo que no se guardó, y un suscriptor no debe verlo ni guardarlo.
    /// </summary>
    private async Task PublicarAvisosAsync(IReadOnlyList<MensajeWhatsAppRecibidoEvent> avisos)
    {
        if (avisos.Count == 0)
            return;

        using var ambito = ambitoFactory.CreateScope();
        var publicador = ambito.ServiceProvider.GetRequiredService<IPublisher>();
        foreach (var aviso in avisos)
        {
            try
            {
                await publicador.Publish(aviso, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Falló la publicación del aviso de mensaje WhatsApp de la conversación {ConversacionId}. {Diagnostico}",
                    aviso.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task RegistrarEjecucionAsync(
        Guid tenantId, bool exitosa, CancellationToken stoppingToken,
        string? mensajeError = null, int? elementosAfectados = null)
    {
        using var ambito = ambitoFactory.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        var registro = ambito.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
        await registro.RegistrarEjecucionAsync(
            CatalogoAutomatizaciones.IngestaWhatsApp, exitosa, stoppingToken,
            mensajeError: mensajeError, elementosAfectados: elementosAfectados);
    }

    /// <summary>Devuelve cuántos no se pudieron recuperar.</summary>
    private async Task<int> RecuperarEstancadosAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);

        // WhatsApp no tiene marca de hueco: no hay nada más que guardar con la recuperación.
        return await EventosWebhookEnProceso.RecuperarEstancadosAsync(
            ProveedorIntegracion.WhatsApp, tenantId, UmbralEstancado, _sinAplazar, antesDeGuardar: null, ambitoFactory, reloj, logger, stoppingToken);
    }
}
