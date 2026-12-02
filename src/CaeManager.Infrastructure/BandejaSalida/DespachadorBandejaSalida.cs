using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CaeManager.Infrastructure.BandejaSalida;

/// <summary>
/// Despacha la bandeja de salida de <b>un</b> Tenant propietario (IN-41; diseño REC-022, § 5.2 a 5.5). Entrega al menos una
/// vez; la idempotencia del efecto la da la marca <see cref="ProcesamientoEventoBandejaSalida"/>.
///
/// <para>
/// <b>Aislamiento.</b> Cada fase abre su propio scope de DI dentro de un <see cref="AmbitoTenantExplicito"/> del Tenant: el
/// filtro global de EF, el sellado de las escrituras y la coordenada RLS de la conexión (<c>cae_app_runtime</c>, contexto
/// firmado que el interceptor fija al abrir la conexión y realinea antes de cada transacción) son los de ese Tenant. El SQL
/// del reclamo lleva además el <c>TenantId</c> explícito. Nunca hay una consulta que cruce Tenants ni
/// <c>IgnoreQueryFilters</c>.
/// </para>
///
/// <para>
/// <b>Fases.</b>
/// <list type="number">
/// <item>Reclamo: un lote con <c>FOR UPDATE SKIP LOCKED</c> y un plazo (<see cref="PlazoReclamo"/>) en una transacción
/// corta, dentro de la estrategia de ejecución.</item>
/// <item>Por cada evento y cada suscriptor que atiende su tipo, una transacción propia: si ya hay marca, nada; si no,
/// efecto del suscriptor y marca en el mismo <c>SaveChanges</c>. Si la marca choca con el índice único, otro despachador
/// ganó: su transacción (efecto incluido) se deshace y se trata como ya procesado.</item>
/// <item>Cierre: todos bien (o ninguno que lo atienda) → Despachado; si alguno falló → fallo con espera, y en el reintento
/// los que ya marcaron no se repiten.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Sin orden garantizado.</b> El reclamo va por (siguiente intento, ocurrido, id), pero un fallo reprograma un evento
/// detrás de otros posteriores y dos transacciones pueden confirmar en otro orden que el de su <c>OcurridoEnUtc</c>: las
/// reacciones no pueden depender del orden.
/// </para>
/// </summary>
public sealed class DespachadorBandejaSalida(
    IServiceScopeFactory ambitoFactory, TimeProvider reloj, ILogger<DespachadorBandejaSalida> logger)
{
    /// <summary>Eventos que reclama un Tenant por ciclo como mucho, para que uno con mucha cola no deje esperando al resto.</summary>
    public const int EventosPorTenantYCiclo = 50;

    /// <summary>
    /// Cuánto dura un reclamo. Holgado frente a lo que tarda un lote (cada suscriptor escribe en una transacción corta):
    /// vencido, otro despachador puede volver a reclamar el evento, y la marca evita repetir el efecto.
    /// </summary>
    public static readonly TimeSpan PlazoReclamo = TimeSpan.FromMinutes(5);

    private const string IndiceMarcaUnica = "UX_ProcesamientosEventoBandejaSalida_EventoSuscriptor";

    /// <summary>Reclama y despacha un lote del Tenant. Devuelve cuántos eventos reclamó.</summary>
    public async Task<int> DespacharTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> reclamados;
        using (AmbitoTenantExplicito.Establecer(tenantId))
        using (var ambito = ambitoFactory.CreateScope())
        {
            reclamados = await ReclamarLoteAsync(ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), tenantId,
                EventosPorTenantYCiclo, Ahora(), PlazoReclamo, cancellationToken);
        }

        foreach (var eventoId in reclamados)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DespacharEventoAsync(tenantId, eventoId, cancellationToken);
        }

        return reclamados.Count;
    }

    /// <summary>
    /// Reclamo del lote en una transacción corta con el <c>TenantId</c> explícito además de la RLS. Interno para que los
    /// tests lo ejerciten sin ámbito de Tenant (falla cerrado: cero filas).
    /// </summary>
    internal static Task<IReadOnlyList<Guid>> ReclamarLoteAsync(
        CaeManagerDbContext dbContext, Guid tenantId, int maximo, DateTime ahoraUtc, TimeSpan plazo, CancellationToken cancellationToken)
    {
        // Con EnableRetryOnFailure, una transacción explícita solo se admite dentro de la estrategia de ejecución.
        return dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            dbContext.ChangeTracker.Clear();
            await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            // "Estado" = 0 es Pendiente (valores congelados de EstadoEventoBandejaSalida). Un reclamo vencido vuelve a ser
            // reclamable. Sin orden garantizado entre eventos: ver el comentario de la clase.
            var eventos = await dbContext.EventosBandejaSalida
                .FromSqlInterpolated($"""
                    SELECT * FROM "EventosBandejaSalida"
                    WHERE "TenantId" = {tenantId}
                      AND "Estado" = 0
                      AND "SiguienteIntentoEnUtc" <= {ahoraUtc}
                      AND ("ReclamadoHastaUtc" IS NULL OR "ReclamadoHastaUtc" <= {ahoraUtc})
                    ORDER BY "SiguienteIntentoEnUtc", "OcurridoEnUtc", "Id"
                    LIMIT {maximo}
                    FOR UPDATE SKIP LOCKED
                    """)
                .ToListAsync(cancellationToken);

            foreach (var evento in eventos)
                evento.Reclamar(ahoraUtc, plazo);

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaccion.CommitAsync(cancellationToken);

            return (IReadOnlyList<Guid>)eventos
                .OrderBy(e => e.SiguienteIntentoEnUtc).ThenBy(e => e.OcurridoEnUtc).ThenBy(e => e.Id)
                .Select(e => e.Id).ToList();
        });
    }

    /// <summary>
    /// Entrega un evento ya reclamado a sus suscriptores y lo cierra. Público para los tests de idempotencia, que lo llaman
    /// a la vez desde dos conexiones sin pasar por el reclamo.
    /// </summary>
    public async Task DespacharEventoAsync(Guid tenantId, Guid eventoId, CancellationToken cancellationToken)
    {
        EventoBandejaSalidaLeido leido;
        List<string> suscriptores;
        using (AmbitoTenantExplicito.Establecer(tenantId))
        using (var ambito = ambitoFactory.CreateScope())
        {
            var evento = await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().EventosBandejaSalida
                .AsNoTracking()
                .SingleOrDefaultAsync(e => e.Id == eventoId && e.TenantId == tenantId, cancellationToken);
            if (evento is null || evento.Estado != EstadoEventoBandejaSalida.Pendiente)
                return;

            leido = new EventoBandejaSalidaLeido(
                evento.Id, evento.Tipo, evento.VersionEsquema, evento.AgregadoId, evento.Payload, evento.OcurridoEnUtc);
            suscriptores = ambito.ServiceProvider.GetServices<ISuscriptorEventoBandejaSalida>()
                .Where(s => s.Atiende(evento.Tipo))
                .Select(s => s.Nombre)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        // Cada suscriptor en su transacción: un fallo no deshace lo que otro ya confirmó con su marca.
        (string Suscriptor, Exception Excepcion)? primerFallo = null;
        foreach (var suscriptor in suscriptores)
        {
            try
            {
                await ProcesarConSuscriptorAsync(tenantId, leido, suscriptor, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // El evento sigue reclamado hasta que venza el plazo; entonces se vuelve a reclamar.
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "El suscriptor {Suscriptor} falló con el evento {EventoId} ({Tipo}) del Tenant propietario {TenantId}.",
                    suscriptor, leido.Id, leido.Tipo, tenantId);
                primerFallo ??= (suscriptor, ex);
            }
        }

        using (AmbitoTenantExplicito.Establecer(tenantId))
        using (var ambito = ambitoFactory.CreateScope())
        {
            var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var evento = await dbContext.EventosBandejaSalida
                .SingleOrDefaultAsync(e => e.Id == eventoId && e.TenantId == tenantId, cancellationToken);
            if (evento is null || evento.Estado != EstadoEventoBandejaSalida.Pendiente)
                return;

            if (primerFallo is { } fallo)
                evento.RegistrarFallo($"Suscriptor {fallo.Suscriptor}: {fallo.Excepcion.GetType().Name}", fallo.Excepcion.Message, Ahora());
            else
                evento.MarcarDespachado(Ahora());

            await dbContext.SaveChangesAsync(cancellationToken);

            if (evento.Estado == EstadoEventoBandejaSalida.Fallido)
                logger.LogError("El evento {EventoId} ({Tipo}) del Tenant propietario {TenantId} agotó sus {Maximo} intentos: Fallido.",
                    evento.Id, evento.Tipo, tenantId, EventoBandejaSalida.MaximoIntentos);
        }
    }

    private async Task ProcesarConSuscriptorAsync(
        Guid tenantId, EventoBandejaSalidaLeido evento, string nombreSuscriptor, CancellationToken cancellationToken)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = ambitoFactory.CreateScope();
        var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var suscriptor = ambito.ServiceProvider.GetServices<ISuscriptorEventoBandejaSalida>()
            .First(s => string.Equals(s.Nombre, nombreSuscriptor, StringComparison.Ordinal));

        try
        {
            await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                // Un reintento de la estrategia vuelve a empezar: sin lo que el intento anterior dejó en el seguimiento.
                dbContext.ChangeTracker.Clear();
                await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

                if (await dbContext.ProcesamientosEventoBandejaSalida
                        .AnyAsync(p => p.EventoId == evento.Id && p.Suscriptor == nombreSuscriptor, cancellationToken))
                {
                    await transaccion.CommitAsync(cancellationToken);
                    return;
                }

                await suscriptor.ProcesarAsync(evento, cancellationToken);
                dbContext.ProcesamientosEventoBandejaSalida.Add(
                    ProcesamientoEventoBandejaSalida.Registrar(evento.Id, nombreSuscriptor, Ahora()));
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaccion.CommitAsync(cancellationToken);
            });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                                           {
                                               SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: IndiceMarcaUnica,
                                           })
        {
            // Otro despachador procesó el mismo evento con este suscriptor y confirmó antes: su efecto es el que vale, y
            // el de esta transacción ya se deshizo con ella.
            logger.LogInformation(
                "El evento {EventoId} ya lo había procesado {Suscriptor} en otro despacho; se trata como procesado.",
                evento.Id, nombreSuscriptor);
        }
    }

    private DateTime Ahora() => reloj.GetUtcNow().UtcDateTime;
}
