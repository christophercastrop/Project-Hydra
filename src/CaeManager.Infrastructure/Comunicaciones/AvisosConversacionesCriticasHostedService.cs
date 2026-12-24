using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>
/// Reintenta únicamente los avisos persistentes pendientes. No envía correo ni atribuye rendimiento a personas.
/// <para>
/// Mira cada minuto qué está pendiente. El aviso que no se puede entregar se reintenta a los 1, 2, 4, 8 y, desde ahí, cada 15
/// minutos. Con <see cref="FallosParaAlertar"/> fallos seguidos, unos 15 minutos sin entregarse, avisa a la guardia por
/// <see cref="IAlertaOperativa"/>, una vez al día por conversación mientras siga sin entregarse. Un evento nuevo de la misma conversación empieza de cero.
/// </para>
/// </summary>
public class AvisosConversacionesCriticasHostedService(IServiceScopeFactory scopes, IEleccionLiderService lider,
    TimeProvider reloj, IAlertaOperativa alerta,
    ILogger<AvisosConversacionesCriticasHostedService> logger) : BackgroundService
{
    /// <summary>Es un aviso Crítico: en cuanto haya destinatario debe salir pronto.</summary>
    internal static readonly TimeSpan EsperaMaxima = TimeSpan.FromMinutes(15);

    /// <summary>Los intentos caen en los minutos 0, 1, 3, 7 y 15: el quinto fallo son 15 minutos sin entregar.</summary>
    internal const int FallosParaAlertar = 5;

    private static readonly TimeSpan Intervalo = TimeSpan.FromMinutes(1);

    private sealed record Espera(Guid EventoId, int Fallos, DateTimeOffset NoAntesDe, DateOnly? AvisadoElDia);

    // shortcut: memoria del proceso; al reiniciar, al cambiar de líder o con dos instancias vivas se empieza de cero, que adelanta un reintento y puede repetir
    // la alerta del día. Persistirla solo compensa si esas repeticiones llegan a molestar a la guardia.
    private readonly Dictionary<(Guid TenantId, Guid ConversacionId), Espera> _esperas = [];

    /// <summary>1 minuto tras el primer fallo, el doble tras cada uno más, como mucho <see cref="EsperaMaxima"/>.</summary>
    internal static TimeSpan EsperaTrasFallos(int fallos) =>
        TimeSpan.FromMinutes(Math.Min(Math.Pow(2, Math.Clamp(fallos - 1, 0, 10)), EsperaMaxima.TotalMinutes));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var temporizador = new PeriodicTimer(Intervalo);
        do
        {
            try
            {
                await lider.IntentarEjecutarComoLiderAsync("avisos-conversaciones-criticas", ProcesarAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el reintento de avisos de conversaciones Críticas. {Diagnostico}",
                    DiagnosticoExcepcion.Describir(ex));
            }
        } while (await temporizador.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task ProcesarAsync(CancellationToken cancellationToken)
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        List<Guid> tenants;
        using (var scope = scopes.CreateScope())
            tenants = await scope.ServiceProvider.GetRequiredService<ITenantsQueryContext>().Tenants
                .Select(t => t.Id).ToListAsync(cancellationToken);
        Olvidar(clave => !tenants.Contains(clave.TenantId));
        foreach (var tenantId in tenants)
        {
            try
            {
                using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
                Dictionary<Guid, Guid> pendientes;
                using (var scope = scopes.CreateScope())
                    pendientes = await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Conversaciones
                        .Where(c => c.AvisoCriticaPendienteId != null)
                        .Select(c => new { c.Id, EventoId = c.AvisoCriticaPendienteId!.Value })
                        .ToDictionaryAsync(c => c.Id, c => c.EventoId, cancellationToken);
                // Solo tras leer los de este Tenant: si su lectura falla, sus esperas se conservan.
                Olvidar(clave => clave.TenantId == tenantId && !pendientes.ContainsKey(clave.ConversacionId));
                foreach (var (id, eventoLeido) in pendientes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_esperas.TryGetValue((tenantId, id), out var espera) && espera.EventoId == eventoLeido
                        && reloj.GetUtcNow() < espera.NoAntesDe)
                        continue;
                    try
                    {
                        using var scope = scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                        var conversacion = await db.Conversaciones.SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
                        if (conversacion?.AvisoCriticaPendienteId is not { } eventoId)
                        {
                            _esperas.Remove((tenantId, id));
                            continue;
                        }
                        var contexto = scope.ServiceProvider.GetRequiredService<IContextoOperativoConversacionService>();
                        var operacion = await contexto.ResolverAsync(tenantId, conversacion.ClienteId, conversacion.EmpresaId, cancellationToken);
                        if (operacion is null)
                        {
                            logger.LogWarning(
                                "El aviso de la conversación {ConversacionId} del Tenant propietario {TenantId} sigue pendiente: no se resuelve qué Operador CAE la lleva.",
                                id, tenantId);
                            AnotarFallo(tenantId, id, eventoId);
                            continue;
                        }
                        await contexto.AvisarCriticaAsync(operacion, eventoId, cancellationToken);
                        _esperas.Remove((tenantId, id));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            "El aviso de la conversación {ConversacionId} sigue pendiente. {Diagnostico}",
                            id, DiagnosticoExcepcion.Describir(ex));
                        AnotarFallo(tenantId, id, eventoLeido);
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested || ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    "No se pudieron reintentar los avisos del Tenant propietario {TenantId}. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private void Olvidar(Func<(Guid TenantId, Guid ConversacionId), bool> sobra)
    {
        foreach (var clave in _esperas.Keys.Where(sobra).ToList())
            _esperas.Remove(clave);
    }

    private void AnotarFallo(Guid tenantId, Guid conversacionId, Guid eventoId)
    {
        _esperas.TryGetValue((tenantId, conversacionId), out var previa);
        var fallos = previa is not null && previa.EventoId == eventoId ? previa.Fallos + 1 : 1;
        var hoy = DiaDeNegocio.Hoy(reloj);
        var alertar = fallos >= FallosParaAlertar && previa?.AvisadoElDia != hoy;

        // Medio intervalo de margen: con la espera exacta, un ciclo que llega un instante antes perdería el suyo.
        _esperas[(tenantId, conversacionId)] = new(eventoId, fallos,
            reloj.GetUtcNow() + EsperaTrasFallos(fallos) - Intervalo / 2, alertar ? hoy : previa?.AvisadoElDia);

        // Solo identificadores: nunca el asunto, nombres, direcciones ni el mensaje de una excepción.
        if (alertar)
            alerta.Emitir(
                $"El aviso de la conversación Crítica {conversacionId} del Tenant propietario {tenantId} lleva {fallos} intentos " +
                $"seguidos sin entregarse. Se reintenta cada {EsperaMaxima.TotalMinutes:0} minutos como mucho.",
                NivelAlertaOperativa.Aviso);
    }
}
