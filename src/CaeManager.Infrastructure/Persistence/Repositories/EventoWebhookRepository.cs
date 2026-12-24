using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class EventoWebhookRepository(CaeManagerDbContext dbContext) : IEventoWebhookRepository
{
    public async Task<EventoWebhook?> ReclamarSiguientePendienteAsync(
        ProveedorIntegracion proveedor, CancellationToken cancellationToken = default)
    {
        ExigirContextoSinCambios();

        var ahoraUtc = DateTime.UtcNow;
        var proveedorValor = (int)proveedor;

        // El reclamo ya escrito cuya confirmación se ha intentado y no consta. Lo identifica xmin, como en
        // DevolverAPendienteAsync: si la fila conserva la que escribió este reclamo, se confirmó y nadie la ha tocado después.
        // Puede haber varias: al reconocerlo se renueva, y esa confirmación también puede perderse: la fila lleva entonces la
        // anterior o la nueva, según si llegó a guardarse, y las dos son suyas. Límite: tras un ROLLBACK, PostgreSQL no repite la
        // de la transacción deshecha, pero podría dársela a otra si el servidor cae sin haber volcado su WAL.
        (Guid Id, HashSet<string> Filas)? sinRespuesta = null;

        // Ver TrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync:
        // la transacción explícita tiene que ir envuelta en la estrategia de
        // ejecución del contexto — NpgsqlRetryingExecutionStrategy (activa vía
        // EnableRetryOnFailure) no admite una transacción que el propio
        // código abrió sin pasar por CreateExecutionStrategy().
        var estrategia = dbContext.Database.CreateExecutionStrategy();

        try
        {
            return await estrategia.ExecuteAsync(async () =>
            {
                // Sin esto, un reintento encontraría rastreado en Procesando el evento de la transacción deshecha: solo
                // guardaría su marca de inicio, sin sacarlo de Pendiente en la base, y repetiría su auditoría.
                dbContext.ChangeTracker.Clear();

                // Transacción corta — el lock de fila de FOR UPDATE SKIP LOCKED
                // solo protege mientras esta transacción sigue abierta, y se
                // libera al hacer commit más abajo, justo tras confirmar el
                // cambio a "Procesando". "FOR UPDATE OF eventos" (no de toda la
                // consulta): ConexionesIntegracion solo participa como filtro,
                // bloquear esa fila también no aportaría nada y competiría
                // innecesariamente con quien esté editando la conexión.
                await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

                if (sinRespuesta is { } anterior)
                {
                    if (await BloquearSiConservaElReclamoAsync(anterior.Id, anterior.Filas, cancellationToken) is { } propio)
                    {
                        // Pudo pasar mucho desde que se reclamó. Con la marca vencida, otra réplica que ya espere esta fila lo
                        // daría por estancado en cuanto se suelte, mientras quien lo recibe empieza a ingerirlo.
                        propio.MarcarEnProceso();
                        await dbContext.SaveChangesAsync(cancellationToken);
                        anterior.Filas.Add(await LeerVersionDeLaFilaAsync(propio.Id, cancellationToken));
                        await transaccion.CommitAsync(cancellationToken);
                        return propio;
                    }

                    // No se confirmó, y vuelve a ser candidato abajo, o ya lo ha escrito otro: entonces no se toca.
                    sinRespuesta = null;
                    dbContext.ChangeTracker.Clear();
                }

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
                sinRespuesta = (evento.Id, [await LeerVersionDeLaFilaAsync(evento.Id, cancellationToken)]);
                await transaccion.CommitAsync(cancellationToken);

                return evento;
            });
        }
        catch when (sinRespuesta is not null)
        {
            // Nadie va a recibirlo: se agotaron los reintentos o el fallo no se reintenta, como un apagado al confirmar.
            await DevolverReclamoSinEntregarAsync(sinRespuesta.Value.Id, sinRespuesta.Value.Filas);
            throw;
        }
    }

    /// <summary>
    /// Devuelve a la cola, sin gastar un intento, un reclamo que quizá se confirmó y que no se ha entregado a nadie. No atiende
    /// al token de quien llama, que puede ser lo que cortó la confirmación, y no lanza, para no tapar el fallo original: si
    /// tampoco se puede, el evento lo recupera <see cref="RecuperarEstancadoAsync"/>, que sí gasta un intento.
    /// </summary>
    private async Task DevolverReclamoSinEntregarAsync(Guid id, IReadOnlySet<string> filasReclamadas)
    {
        try
        {
            await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                dbContext.ChangeTracker.Clear();
                await using var transaccion = await dbContext.Database.BeginTransactionAsync();

                // Repetirlo no puede quitárselo a otro: devolverlo ya cambia la fila.
                if (await BloquearSiConservaElReclamoAsync(id, filasReclamadas, CancellationToken.None) is { } evento)
                {
                    evento.DevolverAPendienteTrasCancelacion();
                    await dbContext.SaveChangesAsync();
                }

                await transaccion.CommitAsync();
            });
        }
        catch (Exception)
        {
            // Ver el resumen: quien llama relanza el fallo del reclamo.
        }
    }

    /// <summary>
    /// Bloquea la fila y devuelve el evento solo si sigue como lo dejó el reclamo que escribió <paramref name="filasReclamadas"/>.
    /// Busca solo por Id: si la confirmación aún está en curso en el servidor, la fila visible sigue en Pendiente, y filtrar por
    /// Procesando la descartaría en vez de esperar a ver en qué queda.
    /// </summary>
    private async Task<EventoWebhook?> BloquearSiConservaElReclamoAsync(
        Guid id, IReadOnlySet<string> filasReclamadas, CancellationToken cancellationToken)
    {
        var evento = await dbContext.EventosWebhook
            .FromSqlInterpolated($"""
                SELECT eventos.* FROM "EventosWebhook" eventos
                WHERE eventos."Id" = {id}
                FOR UPDATE OF eventos
                """)
            .SingleOrDefaultAsync(cancellationToken);

        return evento is { Estado: EstadoEventoWebhook.Procesando }
            && filasReclamadas.Contains(await LeerVersionDeLaFilaAsync(id, cancellationToken))
                ? evento
                : null;
    }

    /// <summary>xmin: la transacción que escribió la fila. Cambia con cada escritura, y no por bloquearla.</summary>
    private Task<string> LeerVersionDeLaFilaAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Database
            .SqlQuery<string>($"""SELECT eventos.xmin::text AS "Value" FROM "EventosWebhook" eventos WHERE eventos."Id" = {id}""")
            .SingleAsync(cancellationToken);

    /// <summary>Cada intento empieza vaciando el contexto, así que no puede llevar nada de quien llama.</summary>
    private void ExigirContextoSinCambios()
    {
        if (dbContext.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Hay otros cambios pendientes antes de bloquear el evento de webhook.");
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
        // Fuera de lo que se reintenta. Si al confirmar la devolución se pierde la respuesta, la estrategia de ejecución la
        // repite sin saber si se guardó, y otra réplica pudo reclamar el evento entre medias con los mismos intentos. Los
        // distingue xmin, la transacción que escribió la fila: si sigue siendo la que se leyó, nadie la ha tocado, así que no se
        // guardó nada y el reclamo es el mismo. La marca de inicio, que es testigo del guardado, aquí no basta: con los relojes de
        // dos réplicas desfasados, dos reclamos pueden llevar la misma. Renovar y recuperar no lo necesitan: renovar deja el evento en Procesando, de donde
        // otro solo lo saca sumando un intento; recuperar decide por el plazo.
        var confirmacionIntentada = false;
        string? filaLeida = null;

        return CambiarEnProcesoConLaFilaBloqueadaAsync(id, async evento =>
        {
            if (evento.Intentos != intentosAlReclamar)
                return false;

            var fila = await LeerVersionDeLaFilaAsync(id, cancellationToken);
            if (confirmacionIntentada && fila != filaLeida)
                return false;

            filaLeida = fila;
            evento.DevolverAPendienteTrasCancelacion();
            return true;
        }, cancellationToken, antesDeConfirmar: () => confirmacionIntentada = true);
    }

    /// <summary>
    /// Bloquea la fila de un evento en Procesando, deja que <paramref name="cambiar"/> decida sobre lo que hay guardado y, si
    /// devuelve true, lo guarda en la misma transacción. Null, sin escribir, si ya no está en Procesando o devuelve false.
    /// </summary>
    /// <param name="antesDeConfirmar">Se llama con el cambio ya escrito y justo antes de confirmarlo. Un fallo anterior deshace
    /// la transacción; uno posterior deja sin saber si se confirmó.</param>
    private Task<EventoWebhook?> CambiarEnProcesoConLaFilaBloqueadaAsync(
        Guid id, Func<EventoWebhook, Task<bool>> cambiar, CancellationToken cancellationToken, Action? antesDeConfirmar = null)
    {
        ExigirContextoSinCambios();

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
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                antesDeConfirmar?.Invoke();
            }

            await transaccion.CommitAsync(cancellationToken);
            return cambiado ? evento : null;
        });
    }

    public async Task<IReadOnlyList<Guid>> ObtenerIdsEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, int maximo, IReadOnlyCollection<Guid> excluidos,
        CancellationToken cancellationToken = default) =>
        await Estancados(proveedor, umbral)
            .Where(e => !excluidos.Contains(e.Id))
            .OrderBy(e => e.IniciadoEnUtc).ThenBy(e => e.Id)
            .Select(e => e.Id)
            .Take(maximo)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyCollection<Guid>> FiltrarEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        await Estancados(proveedor, umbral)
            .Where(e => ids.Contains(e.Id))
            .Select(e => e.Id)
            .ToListAsync(cancellationToken);

    private IQueryable<EventoWebhook> Estancados(ProveedorIntegracion proveedor, TimeSpan umbral)
    {
        var limite = DateTime.UtcNow - umbral;
        return from evento in dbContext.EventosWebhook
               join conexion in dbContext.ConexionesIntegracion on evento.ConexionIntegracionId equals conexion.Id
               where evento.Estado == EstadoEventoWebhook.Procesando
                     && evento.IniciadoEnUtc != null && evento.IniciadoEnUtc < limite
                     && conexion.Proveedor == proveedor
               select evento;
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

    public void VolverASeguir(EventoWebhook evento) => dbContext.EventosWebhook.Attach(evento);
}
