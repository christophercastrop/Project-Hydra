using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class EventoWebhookRepository(CaeManagerDbContext dbContext) : IEventoWebhookRepository
{
    public Task<EventoWebhook?> ReclamarSiguientePendienteAsync(
        ProveedorIntegracion proveedor, CancellationToken cancellationToken = default)
    {
        var ahoraUtc = DateTime.UtcNow;
        var proveedorValor = (int)proveedor;

        // Ver TrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync:
        // la transacción explícita tiene que ir envuelta en la estrategia de
        // ejecución del contexto — NpgsqlRetryingExecutionStrategy (activa vía
        // EnableRetryOnFailure) no admite una transacción que el propio
        // código abrió sin pasar por CreateExecutionStrategy().
        var estrategia = dbContext.Database.CreateExecutionStrategy();

        return estrategia.ExecuteAsync(async () =>
        {
            // Transacción corta — el lock de fila de FOR UPDATE SKIP LOCKED
            // solo protege mientras esta transacción sigue abierta, y se
            // libera al hacer commit más abajo, justo tras confirmar el
            // cambio a "Procesando". "FOR UPDATE OF eventos" (no de toda la
            // consulta): ConexionesIntegracion solo participa como filtro,
            // bloquear esa fila también no aportaría nada y competiría
            // innecesariamente con quien esté editando la conexión.
            await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            var evento = await dbContext.EventosWebhook
                .FromSqlInterpolated($"""
                    SELECT eventos.* FROM "EventosWebhook" eventos
                    JOIN "ConexionesIntegracion" conexion ON eventos."ConexionIntegracionId" = conexion."Id"
                    WHERE eventos."Estado" = 'Pendiente'
                      AND conexion."Proveedor" = {proveedorValor}
                      AND (eventos."SiguienteIntentoEnUtc" IS NULL OR eventos."SiguienteIntentoEnUtc" <= {ahoraUtc})
                    ORDER BY eventos."FechaRecepcionUtc"
                    LIMIT 1
                    FOR UPDATE OF eventos SKIP LOCKED
                    """)
                .SingleOrDefaultAsync(cancellationToken);

            if (evento is null)
            {
                await transaccion.CommitAsync(cancellationToken);
                return null;
            }

            evento.MarcarEnProceso();
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaccion.CommitAsync(cancellationToken);

            return evento;
        });
    }

    public Task<EventoWebhook?> RenovarReclamoAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default) =>
        CambiarEnProcesoConLaFilaBloqueadaAsync(id, evento =>
        {
            if (evento.Intentos != intentosAlReclamar)
                return Task.FromResult(false);

            evento.MarcarEnProceso();
            return Task.FromResult(true);
        }, cancellationToken);

    public Task<EventoWebhook?> RecuperarEstancadoAsync(
        Guid id, TimeSpan umbral, Func<EventoWebhook, Task>? antesDeGuardar = null, CancellationToken cancellationToken = default) =>
        CambiarEnProcesoConLaFilaBloqueadaAsync(id, async evento =>
        {
            evento.RecuperarSiEstancado(umbral, DateTime.UtcNow);
            if (evento.Estado == EstadoEventoWebhook.Procesando)
                return false; // renovado o reclamado de nuevo desde que se listó: su plazo no ha vencido.

            if (antesDeGuardar is not null)
                await antesDeGuardar(evento);
            return true;
        }, cancellationToken);

    public Task<EventoWebhook?> DevolverAPendienteAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default)
    {
        // Fuera de lo que se reintenta. Si la devolución se confirmó pero se perdió la respuesta, la estrategia de ejecución la
        // repite, y otra réplica pudo reclamar el evento entre medias con los mismos intentos: solo la marca de inicio los
        // distingue. Renovar y recuperar no lo necesitan: renovar deja el evento en Procesando, de donde otro solo lo saca
        // sumando un intento, y su repetición encontraría la marca que ella misma guardó; recuperar decide por el plazo.
        DateTime? inicioDelReclamo = null;

        return CambiarEnProcesoConLaFilaBloqueadaAsync(id, evento =>
        {
            if (evento.Intentos != intentosAlReclamar)
                return Task.FromResult(false);

            inicioDelReclamo ??= evento.IniciadoEnUtc;
            if (evento.IniciadoEnUtc != inicioDelReclamo)
                return Task.FromResult(false);

            evento.DevolverAPendienteTrasCancelacion();
            return Task.FromResult(true);
        }, cancellationToken);
    }

    /// <summary>
    /// Bloquea la fila de un evento en Procesando, deja que <paramref name="cambiar"/> decida sobre lo que hay guardado y, si
    /// devuelve true, lo guarda en la misma transacción. Null, sin escribir, si ya no está en Procesando o devuelve false.
    /// </summary>
    private Task<EventoWebhook?> CambiarEnProcesoConLaFilaBloqueadaAsync(
        Guid id, Func<EventoWebhook, Task<bool>> cambiar, CancellationToken cancellationToken)
    {
        // Cada intento empieza vaciando el contexto, así que no puede llevar nada de quien llama.
        if (dbContext.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Hay otros cambios pendientes antes de bloquear el evento de webhook.");

        // Misma transacción corta que el reclamo, dentro de la estrategia de ejecución por el mismo motivo. Sin SKIP LOCKED: si
        // otro tiene la fila, hay que esperar a que confirme y decidir sobre lo que dejó.
        var estrategia = dbContext.Database.CreateExecutionStrategy();

        return estrategia.ExecuteAsync(async () =>
        {
            // Sin esto, EF devolvería la instancia ya rastreada con sus valores antiguos en vez de la fila bloqueada, y un
            // reintento guardaría también la auditoría del intento revertido.
            dbContext.ChangeTracker.Clear();

            await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            var evento = await dbContext.EventosWebhook
                .FromSqlInterpolated($"""
                    SELECT eventos.* FROM "EventosWebhook" eventos
                    WHERE eventos."Id" = {id}
                      AND eventos."Estado" = 'Procesando'
                    FOR UPDATE OF eventos
                    """)
                .SingleOrDefaultAsync(cancellationToken);

            var cambiado = evento is not null && await cambiar(evento);
            if (cambiado)
                await dbContext.SaveChangesAsync(cancellationToken);

            await transaccion.CommitAsync(cancellationToken);
            return cambiado ? evento : null;
        });
    }

    public async Task<IReadOnlyList<Guid>> ObtenerIdsEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, int maximo, CancellationToken cancellationToken = default)
    {
        var limite = DateTime.UtcNow - umbral;
        return await (from evento in dbContext.EventosWebhook
                      join conexion in dbContext.ConexionesIntegracion on evento.ConexionIntegracionId equals conexion.Id
                      where evento.Estado == EstadoEventoWebhook.Procesando
                            && evento.IniciadoEnUtc != null && evento.IniciadoEnUtc < limite
                            && conexion.Proveedor == proveedor
                      orderby evento.IniciadoEnUtc, evento.Id
                      select evento.Id)
            .Take(maximo)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<EventoWebhook>> ObtenerParaRedactarAsync(
        DateTime limiteUtc, int maximo, CancellationToken cancellationToken = default) =>
        await dbContext.EventosWebhook
            .Where(e => !e.PayloadRedactado
                        && (e.Estado == EstadoEventoWebhook.Completado || e.Estado == EstadoEventoWebhook.DescartadoDefinitivo)
                        && e.FechaRecepcionUtc < limiteUtc)
            .OrderBy(e => e.FechaRecepcionUtc)
            .Take(maximo)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<EventoWebhook>> ObtenerRetenidosAsync(Guid conexionId, CancellationToken cancellationToken = default) =>
        await dbContext.EventosWebhook
            .Where(e => e.ConexionIntegracionId == conexionId && e.Estado == EstadoEventoWebhook.Retenido)
            .ToListAsync(cancellationToken);

    public Task<bool> ExistenRecuperacionesSinIngerirAsync(Guid conexionId, CancellationToken cancellationToken = default) =>
        dbContext.EventosWebhook.AsNoTracking()
            .AnyAsync(e => e.ConexionIntegracionId == conexionId
                && e.CubreDesdeUtc != null
                && (e.Estado == EstadoEventoWebhook.Pendiente
                    || e.Estado == EstadoEventoWebhook.Procesando
                    || e.Estado == EstadoEventoWebhook.Retenido),
                cancellationToken);

    public async Task<IReadOnlyList<string>> ObtenerPayloadsDeRecuperacionesEnCursoAsync(
        Guid conexionId, CancellationToken cancellationToken = default) =>
        await dbContext.EventosWebhook.AsNoTracking()
            .Where(e => e.ConexionIntegracionId == conexionId
                && e.CubreDesdeUtc != null
                && (e.Estado == EstadoEventoWebhook.Pendiente || e.Estado == EstadoEventoWebhook.Procesando))
            .Select(e => e.PayloadCrudo)
            .ToListAsync(cancellationToken);

    public void Agregar(EventoWebhook evento) => dbContext.EventosWebhook.Add(evento);
}
