using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Senales;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

/// <summary>Proceso B-12b. Cada contrato tiene su propio contexto bajo la RLS del Tenant del Cliente empresarial.</summary>
internal sealed class IndicePendientesInbound(
    IServiceScopeFactory ambitos, TimeProvider reloj, ILogger logger, Func<bool> habilitado)
{
    internal const string Clave = "Inbound:IndicePendientes:Habilitado";
    private readonly Dictionary<Guid, DateOnly> _ultimaPasada = [];
    private readonly Dictionary<(Guid Tenant, Guid Contrato), (int Fallos, DateTimeOffset Hasta)> _reintentos = [];

    internal async Task<bool> ProcesarTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora);
        var completa = _ultimaPasada.GetValueOrDefault(tenantId) != hoy;
        HashSet<Guid> contratos;
        await using (var ambito = ambitos.CreateAsyncScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            if (!habilitado() || !await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(db, tenantId, ahora.UtcDateTime, ct))
                return false;

            var ids = Senales(db).Select(s => s.ContratoAccesoId);
            if (completa)
            {
                // Incluye subidas anteriores al alta, a la confirmación o al arranque del proceso.
                // Las pendientes de contratos ya no visibles también necesitan una retirada.
                ids = ids.Union(db.ContratosAcceso.Where(c => c.TenantContratistaId != null).Select(c => c.Id))
                    .Union(Pendientes(db).Select(p => p.ContratoAccesoId));
            }
            contratos = await ids.Distinct().ToHashSetAsync(ct);
        }

        contratos.UnionWith(_reintentos.Keys.Where(k => k.Tenant == tenantId).Select(k => k.Contrato));
        var huboTrabajo = false;
        foreach (var contratoId in contratos)
        {
            ct.ThrowIfCancellationRequested();
            if (!habilitado())
                return huboTrabajo;
            var clave = (tenantId, contratoId);
            if (_reintentos.TryGetValue(clave, out var intento) && intento.Hasta > ahora)
                continue;
            try
            {
                await using var ambito = ambitos.CreateAsyncScope();
                var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                if (!await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(db, tenantId, reloj.GetUtcNow().UtcDateTime, ct))
                    return huboTrabajo;
                await ConciliarContratoAsync(db, contratoId, reloj, ct);
                _reintentos.Remove(clave);
                huboTrabajo = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // No repetir las lecturas con traza de los demás contratos por un fallo aislado.
                var fallos = intento.Fallos + 1;
                _reintentos[clave] = (fallos, reloj.GetUtcNow() + CaducidadesInboundHostedService.EsperaTrasFallos(fallos));
                logger.LogError("Falló la conciliación del índice Inbound del Tenant propietario {TenantId}. Tipo {Tipo}.",
                    tenantId, ex.GetBaseException().GetType().Name);
            }
        }
        _ultimaPasada[tenantId] = hoy;
        return huboTrabajo;
    }

    private static IQueryable<SenalInbound> Senales(CaeManagerDbContext db) =>
        db.SenalesInbound.Where(s => s.Tipo == TipoSenalInbound.DocumentoSubido && s.ProcesadaEnUtc == null);

    private static IQueryable<PendienteValidacionInbound> Pendientes(CaeManagerDbContext db) =>
        db.PendientesValidacionInbound.Where(p => p.Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto);

    internal static async Task ConciliarContratoAsync(CaeManagerDbContext db, Guid contratoId, TimeProvider reloj, CancellationToken ct)
    {
        var reintento = false;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            // El contexto es exclusivo de este contrato. Si falló el segundo guardado o se
            // perdió la respuesta del commit, volver a leer el estado real de ambas tablas.
            if (reintento)
                db.ChangeTracker.Clear();
            reintento = true;
            await ConciliarUnaVezAsync(db, contratoId, reloj, token);
        }, ct);
    }

    private static async Task ConciliarUnaVezAsync(CaeManagerDbContext db, Guid contratoId, TimeProvider reloj, CancellationToken ct)
    {
        // Nunca marcar una señal llegada después de tomar esta lista. La traza de la lectura
        // se confirma por separado. Un error de lectura no equivale a una revocación.
        var senales = await Senales(db).Where(s => s.ContratoAccesoId == contratoId).ToListAsync(ct);
        var subidas = await new LectorIndiceInboundEnBase(db).LeerAsync(contratoId, ct);
        var pendientes = await Pendientes(db).Where(p => p.ContratoAccesoId == contratoId).ToListAsync(ct);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var conciliador = new ConciliadorIndiceInbound(db, db, db, db);
        var nuevas = await conciliador.ConciliarAsync(contratoId, subidas ?? [], pendientes, ahora, ct);
        // El índice único parcial exige liberar el par contrato y Documento antes de
        // insertar su reemplazo. La traza ya se confirmó fuera de esta transacción.
        var reemplaza = nuevas.Select(n => n.DocumentoOrigenId).Intersect(pendientes.Select(p => p.DocumentoOrigenId)).Any();
        if (reemplaza)
        {
            await new TransaccionDeComando(db).EjecutarConRecuperacionAsync(async token =>
            {
                await db.SaveChangesAsync(token);
                await GuardarIndiceYAcusesAsync(token);
                return Result.Exito();
            }, ct);
        }
        else
        {
            await GuardarIndiceYAcusesAsync(ct);
        }

        async Task GuardarIndiceYAcusesAsync(CancellationToken token)
        {
            db.PendientesValidacionInbound.AddRange(nuevas);
            foreach (var senal in senales)
                senal.MarcarProcesada(ahora);
            await db.SaveChangesAsync(token);
        }
    }
}
