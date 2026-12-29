using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Common;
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
/// <item>Cierre: todos bien → Despachado; ninguno que lo atienda → aplazado sin gastar intento, y Fallido pasado
/// <see cref="EventoBandejaSalida.PlazoMaximoSinSuscriptor"/>, nunca Despachado; si alguno falló → fallo con espera, y en
/// el reintento los que ya marcaron no se repiten. <see cref="EventoBandejaSalida.UltimoError"/> lleva solo la clasificación (suscriptor
/// y tipo de la excepción); el registro añade el diagnóstico sin el mensaje de la excepción.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Sin suscriptor.</b> Durante un relevo, la versión anterior puede reclamar un hecho que solo atiende la nueva: lo suelta
/// y lo aplaza para que lo tome esta. En cada lote, los aplazados van detrás de los demás: por muchos que haya, no ocupan
/// el sitio de un evento que sí se puede entregar.
/// </para>
///
/// <para>
/// <b>Sin orden garantizado.</b> El reclamo va por (siguiente intento, ocurrido, id), con los aplazados al final, pero un
/// fallo reprograma un evento detrás de otros posteriores y dos transacciones pueden confirmar en otro orden que el de su
/// <c>OcurridoEnUtc</c>: las reacciones no pueden depender del orden.
/// </para>
///
/// <para>
/// <b>Huecos declarados</b> (no resueltos en IN-41b):
/// <list type="bullet">
/// <item>Un evento que atiende al menos un suscriptor queda Despachado cuando ese termina, y no se reentrega a otro que se
/// registre después. Antes de que una segunda reacción dependa de un tipo que ya se registra (IN-09 y siguientes), hace falta
/// un relleno de los eventos anteriores, contar con el relevo entre versiones o darle un tipo propio.</item>
/// <item>Un evento Fallido se queda en la tabla sin comando de reproceso ni alerta operativa: solo el log de error (diseño
/// REC-022, § 5.5; qué fallos despiertan a alguien es la decisión D-1).</item>
/// <item>Todo fallo gasta intento: no se distingue un fallo transitorio de uno definitivo, que no debería gastar los
/// intentos restantes en algo que no va a cambiar (diseño REC-022, § 5.4).</item>
/// </list>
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

    /// <summary>
    /// Reclama y despacha un lote del Tenant. Devuelve cuántos eventos reclamó. Cada evento va aislado: si su lectura o su
    /// cierre lanzan, se anota un fallo en ese evento (gasta intento, así que acaba en Fallido como cualquier otro) y el
    /// lote sigue con el siguiente.
    /// </summary>
    internal async Task<int> DespacharTenantAsync(Guid tenantId, CancellationToken cancellationToken)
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
            try
            {
                await DespacharEventoAsync(tenantId, eventoId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el despacho del evento {EventoId} del Tenant propietario {TenantId}; se sigue con el resto del lote. {Diagnostico}",
                    eventoId, tenantId, DiagnosticoExcepcion.Describir(ex));
                await AnotarFalloDelDespachoAsync(tenantId, eventoId, ex, cancellationToken);
            }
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
            // reclamable. Los aplazados por falta de suscriptor, al final: solo ocupan los huecos del lote. Sin orden
            // garantizado entre eventos: ver el comentario de la clase.
            var eventos = await dbContext.EventosBandejaSalida
                .FromSqlInterpolated($"""
                    SELECT * FROM "EventosBandejaSalida"
                    WHERE "TenantId" = {tenantId}
                      AND "Estado" = 0
                      AND "SiguienteIntentoEnUtc" <= {ahoraUtc}
                      AND ("ReclamadoHastaUtc" IS NULL OR "ReclamadoHastaUtc" <= {ahoraUtc})
                    ORDER BY ("UltimoError" IS NOT DISTINCT FROM {EventoBandejaSalida.SinSuscriptor}),
                             "SiguienteIntentoEnUtc", "OcurridoEnUtc", "Id"
                    LIMIT {maximo}
                    FOR UPDATE SKIP LOCKED
                    """)
                .ToListAsync(cancellationToken);

            foreach (var evento in eventos)
                evento.Reclamar(ahoraUtc, plazo);

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaccion.CommitAsync(cancellationToken);

            return (IReadOnlyList<Guid>)eventos
                .OrderBy(e => e.AplazadoSinSuscriptor)
                .ThenBy(e => e.SiguienteIntentoEnUtc).ThenBy(e => e.OcurridoEnUtc).ThenBy(e => e.Id)
                .Select(e => e.Id).ToList();
        });
    }

    /// <summary>
    /// Entrega un evento ya reclamado a sus suscriptores y lo cierra. Lo que lance fuera de los suscriptores (la lectura o
    /// el cierre) sale de aquí; <see cref="DespacharTenantAsync"/> lo aísla y lo anota en el evento.
    /// </summary>
    internal async Task DespacharEventoAsync(Guid tenantId, Guid eventoId, CancellationToken cancellationToken)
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
                logger.LogError(
                    "El suscriptor {Suscriptor} falló con el evento {EventoId} ({Tipo}) del Tenant propietario {TenantId}. {Diagnostico}",
                    suscriptor, leido.Id, leido.Tipo, tenantId, DiagnosticoExcepcion.Describir(ex));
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

            if (suscriptores.Count == 0)
            {
                await AplazarSinSuscriptorAsync(dbContext, evento, cancellationToken);
                return;
            }

            // Se guarda el suscriptor y el tipo de excepción. El registro añade un diagnóstico sin datos del evento.
            if (primerFallo is { } fallo)
                evento.RegistrarFallo($"Suscriptor {fallo.Suscriptor}: {fallo.Excepcion.GetType().Name}", Ahora());
            else
                evento.MarcarDespachado(Ahora());

            await dbContext.SaveChangesAsync(cancellationToken);

            if (evento.Estado == EstadoEventoBandejaSalida.Fallido)
                logger.LogError("El evento {EventoId} ({Tipo}) del Tenant propietario {TenantId} agotó sus {Maximo} intentos: Fallido.",
                    evento.Id, evento.Tipo, tenantId, EventoBandejaSalida.MaximoIntentos);
        }
    }

    /// <summary>
    /// Avisa una vez por evento, al aplazarlo por primera vez, y otra si agota el plazo: las esperas intermedias no llenan
    /// el registro.
    /// </summary>
    private async Task AplazarSinSuscriptorAsync(
        CaeManagerDbContext dbContext, EventoBandejaSalida evento, CancellationToken cancellationToken)
    {
        var yaAplazado = evento.AplazadoSinSuscriptor;
        evento.AplazarPorFaltaDeSuscriptor(Ahora());
        await dbContext.SaveChangesAsync(cancellationToken);

        if (evento.Estado == EstadoEventoBandejaSalida.Fallido)
            logger.LogError(
                "El evento {EventoId} ({Tipo}) del Tenant propietario {TenantId} lleva más de {Dias} días sin suscriptor que lo atienda: Fallido.",
                evento.Id, evento.Tipo, evento.TenantId, EventoBandejaSalida.PlazoMaximoSinSuscriptor.TotalDays);
        else if (!yaAplazado)
            logger.LogWarning(
                "Ningún suscriptor atiende el evento {EventoId} ({Tipo}) del Tenant propietario {TenantId}: se aplaza sin gastar intento.",
                evento.Id, evento.Tipo, evento.TenantId);
    }

    /// <summary>
    /// La lectura o el cierre de un evento lanzaron: se anota como un fallo más, en un scope nuevo, para que gaste intento y
    /// no se reintente sin fin al vencer cada reclamo. Si tampoco esto se puede guardar, queda en el log y el evento vuelve
    /// a reclamarse al vencer el plazo.
    /// </summary>
    private async Task AnotarFalloDelDespachoAsync(Guid tenantId, Guid eventoId, Exception excepcion, CancellationToken cancellationToken)
    {
        try
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);
            using var ambito = ambitoFactory.CreateScope();
            var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var evento = await dbContext.EventosBandejaSalida
                .SingleOrDefaultAsync(e => e.Id == eventoId && e.TenantId == tenantId, cancellationToken);
            if (evento is null || evento.Estado != EstadoEventoBandejaSalida.Pendiente)
                return;

            evento.RegistrarFallo($"Despacho: {excepcion.GetType().Name}", Ahora());
            await dbContext.SaveChangesAsync(cancellationToken);

            // La misma señal que el cierre normal: hoy el log es el único aviso de un Fallido.
            if (evento.Estado == EstadoEventoBandejaSalida.Fallido)
                logger.LogError("El evento {EventoId} ({Tipo}) del Tenant propietario {TenantId} agotó sus {Maximo} intentos: Fallido.",
                    evento.Id, evento.Tipo, tenantId, EventoBandejaSalida.MaximoIntentos);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                "No se pudo anotar el fallo del evento {EventoId} del Tenant propietario {TenantId}; se reclamará al vencer el plazo. {Diagnostico}",
                eventoId, tenantId, DiagnosticoExcepcion.Describir(ex));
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
            // La envoltura de los comandos: estrategia de ejecución, contexto vacío en cada intento y recálculo del estado
            // materializado antes del COMMIT, porque el efecto de un suscriptor puede tocar entradas del cálculo.
            await ambito.ServiceProvider.GetRequiredService<ITransaccionDeComando>().EjecutarAsync(async ct =>
            {
                if (await dbContext.ProcesamientosEventoBandejaSalida
                        .AnyAsync(p => p.EventoId == evento.Id && p.Suscriptor == nombreSuscriptor, ct))
                    return Result.Exito();

                var procesadoEnUtc = await suscriptor.ProcesarAsync(evento, ct);
                dbContext.ProcesamientosEventoBandejaSalida.Add(
                    ProcesamientoEventoBandejaSalida.Registrar(evento.Id, nombreSuscriptor, procesadoEnUtc));
                await dbContext.SaveChangesAsync(ct);
                return Result.Exito();
            }, cancellationToken);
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
