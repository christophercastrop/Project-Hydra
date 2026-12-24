using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Redacta el payload crudo de <see cref="EventoWebhook"/> ya resuelto
/// (Completado/DescartadoDefinitivo) pasado <see cref="RetencionEventosWebhookOptions.DiasRetencion"/>
/// (auditoría módulo 6). Sondeo diario de sobra: la retención se cuenta en
/// días, no en minutos. Envuelto en elección de líder e iterado por Tenant
/// propietario —todos, también los suspendidos—, con el mismo patrón que
/// <see cref="RenovacionSuscripcionWebhookHostedService"/>.
/// </summary>
public class RedaccionPayloadWebhookHostedService(
    IServiceScopeFactory ambitoFactory, IEleccionLiderService eleccionLider,
    IOptions<RetencionEventosWebhookOptions> opciones, ILogger<RedaccionPayloadWebhookHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromHours(24);

    /// <summary>Tamaño de lote por tenant y vuelta — acota la memoria de un backlog grande sin dejar de avanzar hasta agotarlo.</summary>
    private const int TamanoLote = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        if (!opciones.Value.Activa)
        {
            logger.LogInformation("Redacción de payload de webhook desactivada (RetencionEventosWebhook:Activa=false) — no se ejecuta.");
            return;
        }

        using var temporizador = new PeriodicTimer(IntervaloSondeo);

        await IntentarRedactarTodosLosTenantsAsync(stoppingToken);

        while (await temporizador.WaitForNextTickAsync(stoppingToken))
            await IntentarRedactarTodosLosTenantsAsync(stoppingToken);
    }

    private async Task IntentarRedactarTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync("redaccion-payload-webhook", RedactarTodosLosTenantsAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError("Falló un ciclo de redacción de payload de webhook. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task RedactarTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        // Todos los Tenants, no solo los activos: el plazo de retención se cuenta desde que se recibió el evento y no
        // depende del estado de su Tenant propietario.
        List<Guid> tenants;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenants = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Aislado igual que RenovacionSuscripcionWebhookHostedService:
            // un tenant con datos inesperados no debe dejar sin redactar a
            // los siguientes.
            try
            {
                await RedactarPendientesDelTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló la redacción de payload de webhook del Tenant propietario {TenantId}; se continúa con el resto de Tenants en este ciclo. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task RedactarPendientesDelTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        var limiteUtc = DateTime.UtcNow.AddDays(-opciones.Value.DiasRetencion);

        // Bucle de lotes: sigue mientras el tenant tenga candidatos, con un
        // ámbito/DbContext nuevo por lote para no acumular tracking sin
        // límite en un backlog grande.
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();

            using var ambito = ambitoFactory.CreateScope();
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);

            var repositorio = ambito.ServiceProvider.GetRequiredService<IEventoWebhookRepository>();
            var candidatos = await repositorio.ObtenerParaRedactarAsync(limiteUtc, TamanoLote, stoppingToken);
            if (candidatos.Count == 0) return;

            foreach (var evento in candidatos)
                evento.RedactarPayload();

            await ambito.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(stoppingToken);

            // Un lote incompleto significa que ya no quedan más candidatos.
            if (candidatos.Count < TamanoLote) return;
        }
    }
}
