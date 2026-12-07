using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>
/// Lanza, por sondeo, la lectura por Vega de los adjuntos de entrada de cada Tenant activo
/// (<see cref="LecturaVegaAdjuntosEntrantesService"/>, DN-K). Mismo patrón que <c>IngestaWebhookHostedService</c>:
/// actor de sistema, elección de líder, un Tenant a la vez dentro de <see cref="AmbitoTenantExplicito"/> y un fallo de un
/// Tenant que no corta a los siguientes. Con <see cref="LecturaVegaAdjuntoOptions.Activa"/> (interruptor propio de este
/// paso) o <see cref="ExtraccionDocumentoAdjuntoOptions.Activa"/> (compartida con F-05) apagadas, ambas por defecto, o
/// sin <see cref="LecturaVegaAdjuntoOptions.TopeDiarioPorTenant"/> válido (falla cerrado), no pide el liderazgo, no abre
/// ningún ámbito ni enumera ningún Tenant.
/// </summary>
public class LecturaVegaAdjuntosHostedService(
    IServiceScopeFactory ambitoFactory, IEleccionLiderService eleccionLider,
    IOptions<LecturaVegaAdjuntoOptions> opcionesLectura, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones,
    ILogger<LecturaVegaAdjuntosHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);
        var avisadoSinTope = false;
        do
        {
            // Falla cerrado: con el interruptor encendido pero sin tope diario válido no se lee nada, y se avisa una vez.
            if (opcionesLectura.Value.Activa && !opcionesLectura.Value.PuedeLeer && !avisadoSinTope)
            {
                avisadoSinTope = true;
                logger.LogWarning(
                    "LecturaVegaAdjunto:Activa está encendida sin LecturaVegaAdjunto:TopeDiarioPorTenant positivo; la lectura por Vega en segundo plano no lee nada.");
            }

            if (!opcionesLectura.Value.PuedeLeer || !opciones.Value.Activa)
                continue;

            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync("lectura-vega-adjuntos", LeerTodosLosTenantsAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló un ciclo de la lectura por Vega de los adjuntos de entrada. {Diagnostico}",
                    DiagnosticoExcepcion.Describir(ex));
            }
        }
        while (await temporizador.WaitForNextTickAsync(stoppingToken));
    }

    private async Task LeerTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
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
            try
            {
                // El Tenant se fija antes de abrir el ámbito, como en CierreConversacionesResueltasHostedService: así
                // cualquier servicio que lo lea al construirse ya ve el Tenant propietario.
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);
                using var ambito = ambitoFactory.CreateScope();
                await ambito.ServiceProvider.GetRequiredService<LecturaVegaAdjuntosEntrantesService>()
                    .LeerPendientesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló la lectura por Vega de los adjuntos de entrada del tenant {TenantId}; se continúa con el resto. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }
}
