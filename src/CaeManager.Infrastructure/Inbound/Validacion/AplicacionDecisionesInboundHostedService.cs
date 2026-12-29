using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound.Validacion;

/// <summary>
/// Aplica las decisiones de Validar cuya ventana de Deshacer ya pasó, aunque quien las tomó haya cerrado la validación
/// (issue 761). Apagado salvo con <see cref="AplicacionDecisionesEnServidor.Clave"/> y la validación de Inbound encendidas;
/// las dos se leen en cada ciclo. Con <see cref="AplicacionDecisionesEnServidor.Completa"/> en falso no arranca.
///
/// <para>
/// <b>Con qué autoridad.</b> Con la de quien decidió, comprobada otra vez ahora y solo para esa decisión: un ámbito de
/// servicios por decisión, su <see cref="IdentidadParaUnaDecision"/> y el mismo comando que envía la pantalla, limitado al
/// pedido (<see cref="MaterializarVeredictosInboundCommand.SoloElPedido"/>). Esa identidad solo se concede si la cuenta
/// conserva el sello de la sesión que decidió (<see cref="VeredictoInbound.SelloAutorSha256"/>). Capacidad, cartera, D-12, línea Inbound y RLS los
/// deciden el comando y la base, como en una sesión. La auditoría registra que lo hizo el Sistema.
/// </para>
///
/// <para>
/// <b>Qué no aplica.</b> Rechazos, decisiones sin sello ni las de quien no es del Tenant propietario: quedan para quien
/// abra la cola.
/// </para>
///
/// <para>
/// <b>Lo que no se puede aplicar.</b> Si sigue en ventana, esa decisión espera
/// (<see cref="EsperaTrasIntentos"/>) y deja su plaza a las demás. La espera es memoria de este
/// proceso: si se reinicia, se vuelve a probar. Aplicarla a la vez que una pantalla no deja dos evidencias: lo impiden el
/// bloqueo de fila y el disparador de la base, no la elección de líder.
/// </para>
/// </summary>
public sealed class AplicacionDecisionesInboundHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    TimeProvider reloj,
    ILogger<AplicacionDecisionesInboundHostedService> logger,
    IConfiguration configuracion) : BackgroundService
{
    /// <summary>Clave de la elección de líder.</summary>
    public const string ClaveDeLider = "aplicacion-decisiones-inbound";

    /// <summary>Entre dos ciclos.</summary>
    public static readonly TimeSpan Intervalo = TimeSpan.FromSeconds(5);

    /// <summary>Tras un ciclo que falló entero, para no repetir el mismo error cada <see cref="Intervalo"/>.</summary>
    public static readonly TimeSpan EsperaTrasCicloFallido = TimeSpan.FromMinutes(1);

    /// <summary>Lo que se deja a la pantalla abierta, que la aplica al vencer el plazo, antes de hacerlo aquí.</summary>
    public static readonly TimeSpan Margen = TimeSpan.FromSeconds(5);

    /// <summary>Tope por Tenant y ciclo, para que uno no retrase a los demás.</summary>
    public const int MaximoPorTenant = 25;

    private static readonly TimeSpan EsperaTrasPrimerIntento = TimeSpan.FromMinutes(5);

    /// <summary>Cada intento lee el original y deja su acceso registrado en el Tenant de la Empresa contratista: como mucho, dos al día.</summary>
    public static readonly TimeSpan EsperaMaxima = TimeSpan.FromHours(12);

    private readonly Dictionary<Guid, (int Intentos, DateTimeOffset NoAntesDe)> _enEspera = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AplicacionDecisionesEnServidor.Completa)
        {
            if (Encendido())
                logger.LogWarning("{Clave} está encendida, pero esta versión todavía no aplica decisiones desde el servidor.", AplicacionDecisionesEnServidor.Clave);
            return;
        }

        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        while (!stoppingToken.IsCancellationRequested)
        {
            var espera = Intervalo;
            try
            {
                if (Encendido())
                    await eleccionLider.IntentarEjecutarComoLiderAsync(ClaveDeLider, ProcesarAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                espera = EsperaTrasCicloFallido;
                logger.LogError("Falló un ciclo de aplicación de decisiones de Inbound. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            }

            try
            {
                await Task.Delay(espera, reloj, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Cuánto espera una decisión tras <paramref name="intentos"/> sin aplicarse: 5, 10, 20… minutos, como mucho <see cref="EsperaMaxima"/>.</summary>
    public static TimeSpan EsperaTrasIntentos(int intentos)
    {
        var espera = EsperaTrasPrimerIntento * Math.Pow(2, Math.Clamp(intentos - 1, 0, 10));
        return espera < EsperaMaxima ? espera : EsperaMaxima;
    }

    private bool Encendido() =>
        AplicacionDecisionesEnServidor.EstaHabilitada(configuracion[AplicacionDecisionesEnServidor.Clave])
        && new DisponibilidadColaInicioInbound(() => configuracion[DisponibilidadColaInicioInbound.Clave]).Habilitada;

    /// <summary>Un ciclo sobre todos los Tenants, uno a uno. Interno para los tests, sin elección de líder ni espera.</summary>
    internal async Task ProcesarAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        // Lo que ya no se reintenta (aplicado, deshecho o descartado desde otra vía) no se guarda para siempre.
        foreach (var id in _enEspera.Where(e => e.Value.NoAntesDe.AddDays(1) < reloj.GetUtcNow()).Select(e => e.Key).ToList())
            _enEspera.Remove(id);

        List<Guid> tenants;
        using (var ambito = ambitoFactory.CreateScope())
        {
            // Tenants es catálogo global (sin TenantId): listarlo no cruza nada.
            tenants = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();
            // Se puede apagar a mitad de un ciclo largo.
            if (!Encendido())
                return;
            using var tenant = AmbitoTenantExplicito.Establecer(tenantId);
            try
            {
                foreach (var pendiente in await PendientesAsync(tenantId, stoppingToken))
                    await AplicarAsync(tenantId, pendiente, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError("No se pudieron leer las decisiones de Inbound por aplicar del Tenant propietario {TenantId}. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task<List<Pendiente>> PendientesAsync(Guid tenantId, CancellationToken ct)
    {
        var ahora = reloj.GetUtcNow();
        var limite = ahora.UtcDateTime - Margen;
        var enEspera = _enEspera.Where(e => e.Value.NoAntesDe > ahora).Select(e => e.Key).ToArray();

        await using var ambito = ambitoFactory.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        return await db.VeredictosInbound
            .Where(v => v.Estado == EstadoVeredictoInbound.EnVentana && v.Tipo == TipoVeredictoInbound.Validado
                && v.EfectivoDesdeUtc < limite && !enEspera.Contains(v.Id) && v.SelloAutorSha256 != null
                && db.Users.Any(u => u.Id == v.RegistradoPorUsuarioId && u.TenantId == tenantId))
            .OrderBy(v => v.EfectivoDesdeUtc).ThenBy(v => v.Id)
            .Take(MaximoPorTenant)
            .Select(v => new Pendiente(v.Id, v.RegistradoPorUsuarioId, v.SelloAutorSha256, v.EfectivoDesdeUtc))
            .ToListAsync(ct);
    }

    private async Task AplicarAsync(Guid tenantId, Pendiente pendiente, CancellationToken ct)
    {
        var (decisionId, autorId, sello, vencidaDesdeUtc) = pendiente;
        try
        {
            await using var ambito = ambitoFactory.CreateAsyncScope();
            if (!await ambito.ServiceProvider.GetRequiredService<AperturaIdentidadParaUnaDecision>().AbrirAsync(autorId, sello, ct))
            {
                Aplazar("quien la tomó ya no puede actuar");
                return;
            }

            var resultado = await ambito.ServiceProvider.GetRequiredService<ISender>()
                .Send(new MaterializarVeredictosInboundCommand(decisionId) { SoloElPedido = true }, ct);
            if (resultado.EsExitoso && resultado.Valor == 1)
            {
                _enEspera.Remove(decisionId);
                logger.LogInformation("Decisión de Inbound {DecisionId} del Tenant propietario {TenantId} aplicada.", decisionId, tenantId);
                return;
            }

            // Sin efecto: la aplicó o la cerró otra vía, está fuera de la cartera de hoy, o el comando ya registró por qué espera.
            Aplazar(resultado.EsFallido ? resultado.Error.Codigo : "sin efecto");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Aplazar(DiagnosticoExcepcion.Describir(ex));
        }

        void Aplazar(string motivo)
        {
            var intentos = _enEspera.GetValueOrDefault(decisionId).Intentos + 1;
            var espera = EsperaTrasIntentos(intentos);
            _enEspera[decisionId] = (intentos, reloj.GetUtcNow() + espera);
            logger.LogWarning(
                "La decisión de Inbound {DecisionId} del Tenant propietario {TenantId} no se aplicó en el intento {Intento}: espera desde {VencidaDesdeUtc:O} y se vuelve a probar en {Minutos} minutos si sigue pendiente. {Motivo}",
                decisionId, tenantId, intentos, vencidaDesdeUtc, espera.TotalMinutes, motivo);
        }
    }

    private sealed record Pendiente(Guid DecisionId, Guid AutorId, string? HuellaSello, DateTime VencidaDesdeUtc);
}
