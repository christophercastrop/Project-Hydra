using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

/// <summary>
/// Servicio de fondo diario de caducidades de Inbound (IN-42): una vez por día de negocio de Madrid, la réplica que gana la
/// elección de líder recorre los Tenants propietarios uno a uno y le pide a <see cref="EmisorCaducidadesInbound"/> que registre
/// en la bandeja de salida los hechos <see cref="DocumentoCaducado"/> y <see cref="DocumentoPorVencer"/> del día.
///
/// <para>
/// <b>Reloj de negocio.</b> El «hoy» sale de <see cref="DiaDeNegocio.Hoy(TimeProvider)"/> con el <see cref="TimeProvider"/>
/// inyectado, nunca de <c>DateTime.UtcNow</c>; la espera hasta el ciclo siguiente se calcula con el primer segundo del día
/// siguiente de Madrid, igual que el cambio de día del estado materializado.
/// </para>
///
/// <para>
/// <b>Identidad y aislamiento.</b> La misma que la cola y el despachador de la bandeja: el actor Sistema de la plataforma
/// (<see cref="AmbitoActorAuditoria.EstablecerSistema"/>) y, por cada Tenant, un <see cref="AmbitoTenantExplicito"/> con su
/// <c>CreateScope()</c>, con la conexión <c>cae_app_runtime</c> bajo la RLS forzada. Ninguna identidad salta la RLS, y un fallo de
/// un Tenant no deja sin pasada al resto. Los Tenants sin la cadena C-1 encendida (IN-40) no leen ni emiten nada.
/// </para>
///
/// <para>
/// <b>Una pasada por Tenant y día.</b> Tras una pasada correcta el servicio apunta, en memoria, el día en que la hizo y no la
/// repite hasta el día siguiente; un fallo la deja para el ciclo siguiente (cada <see cref="IntervaloMaximo"/>). Si cambia el
/// líder o se reinicia el proceso, la pasada de ese día se repite entera, y es inocua: los hechos llevan clave determinista y
/// no se registran dos veces.
/// </para>
/// </summary>
public sealed class CaducidadesInboundHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    TimeProvider reloj,
    ILogger<CaducidadesInboundHostedService> logger) : BackgroundService
{
    /// <summary>Clave de la elección de líder.</summary>
    public const string ClaveDeLider = "caducidades-inbound";

    /// <summary>Espera máxima entre dos ciclos: lo que tarda en reintentarse el Tenant cuya pasada falló.</summary>
    public static readonly TimeSpan IntervaloMaximo = TimeSpan.FromMinutes(15);

    /// <summary>Margen tras la medianoche de Madrid, para que el ciclo caiga ya en el día nuevo.</summary>
    public static readonly TimeSpan MargenTrasMedianoche = TimeSpan.FromSeconds(1);

    // Último día de negocio con pasada correcta, por Tenant (memoria de esta ranura: si cambia el líder, la otra repite una vez).
    private readonly Dictionary<Guid, DateOnly> _ultimoDiaHecho = [];

    /// <summary>Cuánto esperar desde <paramref name="ahora"/> hasta el ciclo siguiente: hasta el primer segundo del día de Madrid siguiente, o <see cref="IntervaloMaximo"/> si llega antes.</summary>
    public static TimeSpan EsperaHastaLaSiguienteComprobacion(DateTimeOffset ahora)
    {
        var medianoche = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(DiaDeNegocio.De(ahora).AddDays(1)), TimeSpan.Zero);
        var hastaMedianoche = medianoche - ahora + MargenTrasMedianoche;
        var espera = hastaMedianoche < IntervaloMaximo ? hastaMedianoche : IntervaloMaximo;
        return espera < MargenTrasMedianoche ? MargenTrasMedianoche : espera;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lo que escribe este servicio lo escribe la propia plataforma (P41c), declarado en el punto de entrada.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync(ClaveDeLider, ProcesarAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Falló un ciclo del servicio de caducidades de Inbound.");
            }

            try
            {
                await Task.Delay(EsperaHastaLaSiguienteComprobacion(reloj.GetUtcNow()), reloj, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Un ciclo sobre todos los Tenants, uno a uno, con el día de negocio de ahora. Interno para los tests, sin elección de
    /// líder ni espera. Devuelve lo emitido por Tenant en este ciclo (los que ya tenían su pasada del día no aparecen).
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, ResultadoEmisionCaducidades>> ProcesarAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        var hoy = DiaDeNegocio.Hoy(reloj);
        List<Guid> tenants;
        using (var ambito = ambitoFactory.CreateScope())
        {
            // Tenants es catálogo global (sin TenantId): listarlo no cruza nada.
            tenants = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        var resultados = new Dictionary<Guid, ResultadoEmisionCaducidades>();
        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (_ultimoDiaHecho.TryGetValue(tenantId, out var hecho) && hecho >= hoy)
                continue;

            try
            {
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);
                using var ambito = ambitoFactory.CreateScope();
                var resultado = await ambito.ServiceProvider.GetRequiredService<EmisorCaducidadesInbound>()
                    .EmitirAsync(hoy, stoppingToken);
                resultados[tenantId] = resultado;
                _ultimoDiaHecho[tenantId] = hoy;
                if (resultado.Caducados + resultado.PorVencer > 0)
                {
                    logger.LogInformation(
                        "Caducidades de Inbound del Tenant propietario {TenantId}: {Caducados} caducados y {PorVencer} por vencer emitidos ({YaEmitidos} ya estaban).",
                        tenantId, resultado.Caducados, resultado.PorVencer, resultado.YaEmitidos);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Falló el servicio de caducidades de Inbound del Tenant propietario {TenantId}; se continúa con el resto y se reintenta en el ciclo siguiente.",
                    tenantId);
            }
        }

        return resultados;
    }
}
