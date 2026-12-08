using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Persistence;

/// <summary>El veredicto Inbound y las escrituras de fechas comparten un candado transaccional por Documento.</summary>
internal static class CerrojoFechasDocumento
{
    private const string Espacio = "app.fechas_documento:";

    private static FormattableString Sentencia(Guid documentoId) =>
        $"SELECT pg_advisory_xact_lock(hashtextextended({Espacio + documentoId}, 0))";

    internal static Task TomarAsync(CaeManagerDbContext contexto, Guid documentoId, CancellationToken ct) =>
        contexto.Database.ExecuteSqlAsync(Sentencia(documentoId), ct);

    internal static Guid[] DocumentosConFechasModificadas(CaeManagerDbContext contexto) =>
        contexto.Database.IsNpgsql()
            ? contexto.ChangeTracker.Entries<Documento>()
                .Where(e => e.State == EntityState.Modified
                    && e.Entity.Ambito is AmbitoAplicacion.Trabajador or AmbitoAplicacion.Empresa
                    && (e.Property(d => d.FechaEmision).IsModified || e.Property(d => d.FechaVencimiento).IsModified))
                .Select(e => e.Entity.Id)
                .Order()
                .ToArray()
            : [];

    internal static async Task<int> GuardarAsync(
        CaeManagerDbContext contexto, Guid[] documentos, bool aceptarCambios, Func<bool, CancellationToken, Task<int>> guardar,
        CancellationToken ct)
    {
        if (contexto.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            foreach (var documentoId in documentos)
                await TomarAsync(contexto, documentoId, ct);
            return await guardar(aceptarCambios, ct);
        }

        var guardadoIntentado = false;
        Exception? primerFallo = null;
        return await contexto.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            // SavingChanges ya pudo incorporar registros de auditoría o el COMMIT haberse aplicado: no se reintenta y se
            // propaga el fallo del primer intento, que es el que explica el error.
            if (guardadoIntentado)
                throw new InvalidOperationException("El guardado de las fechas del Documento ya se intentó.", primerFallo);

            await using var transaccion = await contexto.Database.BeginTransactionAsync(token);
            try
            {
                foreach (var documentoId in documentos)
                    await TomarAsync(contexto, documentoId, token);
                guardadoIntentado = true;
                var filas = await guardar(false, token);
                if (DetectorCambiosEstadoInterceptor.De(contexto) is { } detector)
                    await detector.ProcesarAntesDeConfirmarAsync(contexto);
                await transaccion.CommitAsync(token);
                if (aceptarCambios)
                    contexto.ChangeTracker.AcceptAllChanges();
                return filas;
            }
            catch (Exception fallo)
            {
                if (guardadoIntentado)
                    primerFallo ??= fallo;
                DetectorCambiosEstadoInterceptor.De(contexto)?.Descartar(contexto);
                throw;
            }
        }, ct);
    }

    internal static int Guardar(
        CaeManagerDbContext contexto, Guid[] documentos, bool aceptarCambios, Func<bool, int> guardar)
    {
        if (contexto.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            foreach (var documentoId in documentos)
                contexto.Database.ExecuteSql(Sentencia(documentoId));
            return guardar(aceptarCambios);
        }

        var guardadoIntentado = false;
        Exception? primerFallo = null;
        return contexto.Database.CreateExecutionStrategy().Execute(() =>
        {
            if (guardadoIntentado)
                throw new InvalidOperationException("El guardado de las fechas del Documento ya se intentó.", primerFallo);

            using var transaccion = contexto.Database.BeginTransaction();
            try
            {
                foreach (var documentoId in documentos)
                    contexto.Database.ExecuteSql(Sentencia(documentoId));
                guardadoIntentado = true;
                var filas = guardar(false);
                transaccion.Commit();
                if (aceptarCambios)
                    contexto.ChangeTracker.AcceptAllChanges();
                return filas;
            }
            catch (Exception fallo) when (guardadoIntentado && primerFallo is null)
            {
                primerFallo = fallo;
                throw;
            }
        });
    }
}
