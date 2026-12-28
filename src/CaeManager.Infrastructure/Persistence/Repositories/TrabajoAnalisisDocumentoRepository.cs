using CaeManager.Domain.DocumentosIa;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class TrabajoAnalisisDocumentoRepository(CaeManagerDbContext dbContext) : ITrabajoAnalisisDocumentoRepository
{
    public void Agregar(TrabajoAnalisisDocumento trabajo) => dbContext.TrabajosAnalisisDocumento.Add(trabajo);

    public Task<TrabajoAnalisisDocumento?> ObtenerSiguientePendienteAsync(CancellationToken cancellationToken = default) =>
        dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente)
            .OrderBy(t => t.SiguienteIntentoEnUtc ?? t.CreadoEnUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<TrabajoAnalisisDocumento?> ReclamarSiguientePendienteAsync(CancellationToken cancellationToken = default)
    {
        ExigirContextoSinCambios();

        var ahoraUtc = DateTime.UtcNow;

        // El reclamo ya escrito cuya confirmación se ha intentado y no consta. Lo identifica xmin: si la fila conserva la que
        // escribió este reclamo, se confirmó y nadie la ha tocado después. No basta la marca de inicio, que dos réplicas con los
        // relojes desfasados pueden repetir. Puede haber varias: al reconocerlo se renueva, y esa confirmación también puede
        // perderse: la fila lleva entonces la anterior o la nueva, según si llegó a guardarse, y las dos son suyas. Límite: tras
        // un ROLLBACK, PostgreSQL no repite la de la transacción deshecha, pero podría dársela a otra si el servidor cae sin
        // haber volcado su WAL.
        (Guid Id, HashSet<string> Filas)? sinRespuesta = null;

        // La transacción explícita hay que envolverla en la estrategia de
        // ejecución del contexto (CreateExecutionStrategy), no abrirla
        // directamente con BeginTransactionAsync — con EnableRetryOnFailure
        // activo (ver ConfiguracionDeContexto), NpgsqlRetryingExecutionStrategy
        // lanza InvalidOperationException en cuanto detecta una transacción
        // iniciada por el propio código: no sabe reintentar de forma segura
        // una transacción que no controla ella misma. Sin este envoltorio, la
        // excepción no llegaba a los tests de integración (su DbContextOptions
        // no activa reintentos) pero sí en la app real — auditoría de colas,
        // 2026-08-30, hallazgo E2E: el reclamo fallaba en CADA sondeo y el
        // trabajo se quedaba "Pendiente" para siempre.
        var estrategia = dbContext.Database.CreateExecutionStrategy();

        try
        {
            return await estrategia.ExecuteAsync(async () =>
            {
                // Sin esto, un reintento encontraría rastreado en Procesando el trabajo de la transacción deshecha, y al
                // guardarlo chocaría con sus propios testigos de concurrencia contra la fila, que sigue en Pendiente.
                dbContext.ChangeTracker.Clear();

                // Transacción corta: el lock de fila de FOR UPDATE SKIP LOCKED
                // solo protege mientras la transacción que lo tomó sigue abierta.
                // Se libera al hacer commit más abajo, justo después de
                // confirmar el cambio a "Procesando" — nunca se mantiene abierta
                // durante el análisis en sí.
                await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

                if (sinRespuesta is { } anterior)
                {
                    if (await BloquearSiConservaElReclamoAsync(anterior.Id, anterior.Filas, cancellationToken) is { } propio)
                    {
                        // Pudo pasar mucho desde que se reclamó. Con la marca vencida, otra réplica podría darlo por
                        // estancado mientras quien lo recibe empieza a analizarlo.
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

                var trabajo = await dbContext.TrabajosAnalisisDocumento
                    .FromSqlInterpolated($"""
                        SELECT * FROM "TrabajosAnalisisDocumento"
                        WHERE "Estado" = 'Pendiente'
                          AND ("SiguienteIntentoEnUtc" IS NULL OR "SiguienteIntentoEnUtc" <= {ahoraUtc})
                        ORDER BY COALESCE("SiguienteIntentoEnUtc", "CreadoEnUtc"), "CreadoEnUtc"
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED
                        """)
                    .SingleOrDefaultAsync(cancellationToken);

                if (trabajo is null)
                {
                    await transaccion.CommitAsync(cancellationToken);
                    return null;
                }

                trabajo.MarcarEnProceso();
                await dbContext.SaveChangesAsync(cancellationToken);
                sinRespuesta = (trabajo.Id, [await LeerVersionDeLaFilaAsync(trabajo.Id, cancellationToken)]);
                await transaccion.CommitAsync(cancellationToken);

                return trabajo;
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
    /// tampoco se puede, el trabajo lo recupera <see cref="TrabajoAnalisisDocumento.RecuperarSiEstancado"/>, que sí gasta un
    /// intento.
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
                if (await BloquearSiConservaElReclamoAsync(id, filasReclamadas, CancellationToken.None) is { } trabajo)
                {
                    trabajo.DevolverAPendienteTrasCancelacion();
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
    /// Bloquea la fila y devuelve el trabajo solo si sigue como lo dejó el reclamo que escribió <paramref name="filasReclamadas"/>.
    /// Busca solo por Id: si la confirmación aún está en curso en el servidor, la fila visible sigue en Pendiente, y filtrar por
    /// Procesando la descartaría en vez de esperar a ver en qué queda.
    /// </summary>
    private async Task<TrabajoAnalisisDocumento?> BloquearSiConservaElReclamoAsync(
        Guid id, IReadOnlySet<string> filasReclamadas, CancellationToken cancellationToken)
    {
        var trabajo = await dbContext.TrabajosAnalisisDocumento
            .FromSqlInterpolated($"""
                SELECT * FROM "TrabajosAnalisisDocumento"
                WHERE "Id" = {id}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken);

        return trabajo is { Estado: EstadoTrabajoAnalisisDocumento.Procesando }
            && filasReclamadas.Contains(await LeerVersionDeLaFilaAsync(id, cancellationToken))
                ? trabajo
                : null;
    }

    /// <summary>xmin: la transacción que escribió la fila. Cambia con cada escritura, y no por bloquearla.</summary>
    private Task<string> LeerVersionDeLaFilaAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Database
            .SqlQuery<string>($"""SELECT trabajos.xmin::text AS "Value" FROM "TrabajosAnalisisDocumento" trabajos WHERE trabajos."Id" = {id}""")
            .SingleAsync(cancellationToken);

    /// <summary>Cada intento empieza vaciando el contexto, así que no puede llevar nada de quien llama.</summary>
    private void ExigirContextoSinCambios()
    {
        if (dbContext.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Hay otros cambios pendientes antes de reclamar un trabajo de análisis.");
    }

    public async Task<IReadOnlyList<TrabajoAnalisisDocumento>> ObtenerEstancadosAsync(
        TimeSpan umbral, CancellationToken cancellationToken = default)
    {
        var limite = DateTime.UtcNow - umbral;
        return await dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Procesando && t.IniciadoEnUtc != null && t.IniciadoEnUtc < limite)
            .ToListAsync(cancellationToken);
    }

    public Task<int> ContarActivosAsync(CancellationToken cancellationToken = default) =>
        dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente || t.Estado == EstadoTrabajoAnalisisDocumento.Procesando)
            .CountAsync(cancellationToken);

    public async Task<IReadOnlyList<TrabajoAnalisisDocumento>> ObtenerPorDocumentosAsync(
        IReadOnlyCollection<Guid> documentoIds, TipoAnalisisDocumento tipo, CancellationToken cancellationToken = default)
    {
        // EF devolvería las instancias ya rastreadas tal como se leyeron: se sueltan para volver a leerlas.
        foreach (var rastreado in dbContext.ChangeTracker.Entries<TrabajoAnalisisDocumento>()
                     .Where(e => e.State == EntityState.Unchanged && documentoIds.Contains(e.Entity.DocumentoId)).ToList())
            rastreado.State = EntityState.Detached;

        return await dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Tipo == tipo && documentoIds.Contains(t.DocumentoId))
            .OrderByDescending(t => t.CreadoEnUtc)
            .ToListAsync(cancellationToken);
    }
}
