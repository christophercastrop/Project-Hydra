using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.BandejaSalida;

/// <summary>
/// Servicio de fondo de la bandeja de salida (IN-41): cada <see cref="IntervaloSondeo"/>, la réplica que gana la elección de
/// líder recorre los Tenants propietarios uno a uno y despacha su lote con <see cref="DespachadorBandejaSalida"/>. Mismo
/// patrón que <c>ColaEstadoMaterializadoHostedService</c>: todos los Tenants (también los no activos, para que un hecho ya
/// registrado no se quede sin entregar), un fallo de un Tenant no deja sin despachar al resto, y aunque dos réplicas
/// despacharan a la vez, el <c>FOR UPDATE SKIP LOCKED</c> del reclamo y la marca única de procesado impiden repetir un efecto.
/// </summary>
public sealed class DespachadorBandejaSalidaHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    DespachadorBandejaSalida despachador,
    ILogger<DespachadorBandejaSalidaHostedService> logger) : BackgroundService
{
    /// <summary>Clave de la elección de líder.</summary>
    public const string ClaveDeLider = "despachador-bandeja-salida";

    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lo que escribe este servicio lo escribe la propia plataforma (P41c), declarado en el punto de entrada.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);
        do
        {
            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync(ClaveDeLider, ProcesarAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Falló un ciclo del despachador de la bandeja de salida. {CodigoError} {Diagnostico}",
                    "DespachoSalida.CicloFallido", DiagnosticoExcepcion.Describir(ex));
            }
        }
        while (await temporizador.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Un ciclo sobre todos los Tenants, uno a uno; interno para los tests, sin elección de líder ni temporizador.</summary>
    internal async Task ProcesarAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        // Tenants es catálogo global (sin TenantId): listarlo no cruza nada.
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
            try
            {
                await despachador.DespacharTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el despacho de la bandeja de salida del Tenant propietario {TenantId}; se continúa con el resto. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }
}
