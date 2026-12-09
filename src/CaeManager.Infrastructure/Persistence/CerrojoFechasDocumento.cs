using System.Data;
using System.Data.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence;

/// <summary>El veredicto Inbound y las escrituras de fechas comparten la clave del cerrojo por Documento.</summary>
internal static class CerrojoFechasDocumento
{
    private const string Espacio = "app.fechas_documento:";
    private const string SesionPerdida = "La sesión perdió el cerrojo de fechas del Documento original.";

    private static FormattableString Sentencia(Guid documentoId) =>
        $"SELECT pg_advisory_xact_lock(hashtextextended({Espacio + documentoId}, 0))";

    internal static Task TomarAsync(CaeManagerDbContext contexto, Guid documentoId, CancellationToken ct) =>
        contexto.Database.ExecuteSqlAsync(Sentencia(documentoId), ct);

    internal static async Task ExigirEnTransaccionAsync(CaeManagerDbContext contexto, Guid documentoId, CancellationToken ct)
    {
        // Desde aquí, perder la conexión también invalida la transacción. EF no puede reabrirla entre esta consulta y el guardado.
        contexto.ImpedirReaperturaDelCerrojoDeFechas = true;
        var conservaCerrojo = await contexto.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_locks
                WHERE pid = pg_backend_pid() AND locktype = 'advisory'
                  AND granted AND mode = 'ExclusiveLock' AND objsubid = 1
                  AND ((classid::bigint << 32) | objid::bigint) = hashtextextended({Espacio + documentoId}, 0)
            ) AS "Value"
            """).SingleAsync(ct);
        if (!conservaCerrojo)
            throw new InvalidOperationException(SesionPerdida);
    }

    // El cerrojo de sesión usa la misma clave que el transaccional. En la misma conexión se confirma la traza de
    // lectura en autocommit y se abre la transacción del veredicto sin soltar el cerrojo entre ambas.
    internal static async Task<T> EjecutarEnSesionAsync<T>(
        CaeManagerDbContext contexto, Guid documentoId, Func<CancellationToken, Task<T>> operacion, CancellationToken ct)
    {
        await contexto.Database.OpenConnectionAsync(ct);
        try
        {
            await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock(hashtextextended({Espacio + documentoId}, 0))", ct);
            return await operacion(ct);
        }
        finally
        {
            var conexion = (NpgsqlConnection)contexto.Database.GetDbConnection();
            try
            {
                // Incluso si la adquisición se canceló, PostgreSQL pudo concederla antes de que llegara la respuesta.
                if (conexion.State == ConnectionState.Open)
                    await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({Espacio + documentoId}, 0))", CancellationToken.None);
            }
            catch
            {
                // Descarta la sesión física aunque la puerta retenga su apertura lógica o el pool esté sin reset.
                // PostgreSQL libera el cerrojo al terminar la sesión.
                NpgsqlConnection.ClearPool(conexion);
                await conexion.CloseAsync();
                throw;
            }
            finally
            {
                contexto.ImpedirReaperturaDelCerrojoDeFechas = false;
                await contexto.Database.CloseConnectionAsync();
            }
        }
    }

    internal sealed class ReaperturaInterceptor : DbConnectionInterceptor
    {
        internal static ReaperturaInterceptor Instancia { get; } = new();

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            eventData.Context is CaeManagerDbContext { ImpedirReaperturaDelCerrojoDeFechas: true }
                ? throw new InvalidOperationException(SesionPerdida)
                : result;

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ConnectionOpening(connection, eventData, result));
    }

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

            await using var transaccion = await TransaccionDeComando.BeginTransactionAsync(contexto, token);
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

            using var transaccion = TransaccionDeComando.BeginTransaction(contexto);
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
