using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Infrastructure.DocumentosIa;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class TrabajoAnalisisDocumentoRepository(CaeManagerDbContext dbContext)
    : ITrabajoAnalisisDocumentoRepository, IRecuperadorRelevoOficial
{
    public void Agregar(TrabajoAnalisisDocumento trabajo) => dbContext.TrabajosAnalisisDocumento.Add(trabajo);

    public async Task RecuperarRelevoAsync(CancellationToken cancellationToken = default)
    {
        const int lote = 20;
        var vigentes =
            from d in dbContext.Documentos.Operativos()
            join tipo in dbContext.TiposDocumento on d.TipoDocumentoId equals tipo.Id
            join v in dbContext.VerificacionesDocumentoOficial on d.Id equals v.DocumentoId
            where tipo.PerfilDocumentoOficial != PerfilDocumentoOficial.Ninguno && !string.IsNullOrWhiteSpace(d.ArchivoUrl)
            select v;
        var oficiales = dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Tipo == TipoAnalisisDocumento.VerificacionFirmaDigital);
        var sinHuella = await vigentes
            .Where(v => v.HuellaOriginalSha256 == null
                && oficiales.Any(t => t.DocumentoId == v.DocumentoId && t.Estado == EstadoTrabajoAnalisisDocumento.Completado)
                && !oficiales.Any(t => t.DocumentoId == v.DocumentoId &&
                    (t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente || t.Estado == EstadoTrabajoAnalisisDocumento.Procesando))
                && !oficiales.Any(t => t.Id == v.Id))
            .OrderBy(v => v.Id).Take(lote)
            .Select(v => new { v.DocumentoId, v.Id }).ToListAsync(cancellationToken);

        // Una resolución anterior a otra revisión del mismo documento ya es historial.
        // La azul no escribe la marca de resolución con control de concurrencia.
        var revisiones = dbContext.RevisionesIaDocumento;
        var desfasadas = await (
            from v in vigentes
            join r in revisiones.AsTracking() on v.DocumentoId equals r.DocumentoId
            where r.Resuelta && !r.ResolucionConControl && v.Motivos != "" && r.Motivo != v.Motivos
                && !revisiones.Any(otra => otra.DocumentoId == r.DocumentoId && !otra.Resuelta)
                && r.Id == revisiones.Where(otra => otra.DocumentoId == r.DocumentoId)
                    .OrderByDescending(otra => otra.CreadaEnUtc).ThenByDescending(otra => otra.Id)
                    .Select(otra => otra.Id).First()
            orderby r.Id
            select new { Revision = r, v.Motivos, v.FechaEmisionDetectada })
            .Take(lote).ToListAsync(cancellationToken);

        if (sinHuella.Count == 0 && desfasadas.Count == 0) return;
        foreach (var v in sinHuella)
            Agregar(TrabajoAnalisisDocumento.ParaRecuperarVerificacion(v.DocumentoId, v.Id));
        foreach (var lectura in desfasadas)
            lectura.Revision.ReabrirSiDifiereDeLaVerificacion(lectura.Motivos, lectura.FechaEmisionDetectada);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task<TrabajoAnalisisDocumento?> ObtenerSiguientePendienteAsync(CancellationToken cancellationToken = default) =>
        dbContext.TrabajosAnalisisDocumento
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente)
            .OrderBy(t => t.CreadoEnUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<TrabajoAnalisisDocumento?> ReclamarSiguientePendienteAsync(CancellationToken cancellationToken = default)
    {
        var ahoraUtc = DateTime.UtcNow;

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

        return estrategia.ExecuteAsync(async () =>
        {
            // Transacción corta: el lock de fila de FOR UPDATE SKIP LOCKED
            // solo protege mientras la transacción que lo tomó sigue abierta.
            // Se libera al hacer commit más abajo, justo después de
            // confirmar el cambio a "Procesando" — nunca se mantiene abierta
            // durante el análisis en sí.
            await using var transaccion = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            var trabajo = await dbContext.TrabajosAnalisisDocumento
                .FromSqlInterpolated($"""
                    SELECT * FROM "TrabajosAnalisisDocumento"
                    WHERE "Estado" = 'Pendiente'
                      AND ("SiguienteIntentoEnUtc" IS NULL OR "SiguienteIntentoEnUtc" <= {ahoraUtc})
                    ORDER BY "CreadoEnUtc"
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
            await transaccion.CommitAsync(cancellationToken);

            return trabajo;
        });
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
}
