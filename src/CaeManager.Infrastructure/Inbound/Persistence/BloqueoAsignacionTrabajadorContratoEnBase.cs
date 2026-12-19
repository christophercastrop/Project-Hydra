using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// <see cref="IBloqueoAsignacionTrabajadorContrato"/> toma primero el cerrojo de la pareja y en otra sentencia bloquea
/// las filas sin retirar. Así ve incluso una reasignación confirmada mientras esperaba el cerrojo.
/// <para>
/// FOR SHARE y no FOR UPDATE: dos subidas del mismo Trabajador solo se esperan entre sí si son del mismo tipo
/// (<see cref="SerializarOriginalAsync"/>); sí esperan, en los dos sentidos, el
/// UPDATE de la retirada y el FOR UPDATE de la decisión del Tenant TCE. El runtime puede bloquear la fila porque tiene UPDATE
/// sobre dos de sus columnas (las de la retirada). La RLS limita las filas al Tenant activo.
/// </para>
/// <para>
/// <b>Transacción sana antes del COMMIT.</b> Si la operación absorbe un error de una sentencia SQL, la transacción queda
/// abortada y PostgreSQL convierte el COMMIT en un ROLLBACK sin error: la subida se daría por hecha sin Documento. Por eso,
/// con la operación en éxito, se ejecuta una sentencia más antes de devolver: en una transacción abortada falla (25P02) y la
/// subida falla con ella.
/// </para>
/// </summary>
public sealed class BloqueoAsignacionTrabajadorContratoEnBase(CaeManagerDbContext dbContext, ITransaccionDeComando? transaccion = null)
    : IBloqueoAsignacionTrabajadorContrato
{
    public Task<Result> EjecutarConAsignacionBloqueadaAsync(
        Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion,
        CancellationToken cancellationToken = default) =>
        EjecutarAsync(ct => BloquearAsignacionAsync(contratoAccesoId, trabajadorId, ct), operacion, cancellationToken);

    public Task<Result> EjecutarConLecturaReservadaAsync(
        Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
        EjecutarAsync(_ => Task.CompletedTask, operacion, cancellationToken);

    // Solo lo toman las subidas. Orden con un Trabajador: pareja de la asignación, este candado y fila del original.
    // Con una Empresa: este candado, candado de altas de Empresa y fila del original.
    public async Task SerializarOriginalAsync(Guid sujetoId, Guid tipoDocumentoId, CancellationToken cancellationToken = default)
    {
        if (dbContext.AsignacionBloqueada is null)
            throw new InvalidOperationException("El candado del original se toma dentro de la transacción de la subida.");
        var clave = $"inbound.original_tec:{sujetoId}:{tipoDocumentoId}";
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
    }

    private Task<Result> EjecutarAsync(
        Func<CancellationToken, Task> bloquear, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        // El llamador publica la evaluación de Visitas y B-12 al volver. Necesita que el COMMIT ya haya terminado.
        if (dbContext.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La subida necesita su propia transacción.");

        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarAsync(
            ct => ReservarYEjecutarAsync(bloquear, operacion, ct), cancellationToken);
    }

    private async Task BloquearAsignacionAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken)
    {
        await dbContext.BloquearAsignacionAsync(contratoAccesoId, trabajadorId, compartido: true, cancellationToken);
        await dbContext.Database.ExecuteSqlAsync(
            $"""
             SELECT 1 FROM "AsignacionesTrabajadorContratoAcceso"
              WHERE "ContratoAccesoId" = {contratoAccesoId} AND "TrabajadorId" = {trabajadorId} AND "RetiradaEnUtc" IS NULL
              ORDER BY "Id" FOR SHARE
             """, cancellationToken);
    }

    private async Task<Result> ReservarYEjecutarAsync(
        Func<CancellationToken, Task> bloquear, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        // Reservar por EF dentro de cada intento, antes de que una retirada o un rechazo pueda ocupar
        // la última conexión esperando nuestros bloqueos. X-2 aún no abre su transacción de lectura.
        // Cada subida necesita dos conexiones. Si las primeras ocupan todo el conjunto,
        // las subidas esperan aquí sin bloquear asignaciones. El intento que agota el plazo falla sin escribir
        // y libera su primera conexión. EF puede reintentarlo hasta 6 veces ante una TimeoutException o una
        // NpgsqlException transitoria, como la que lanza el pool al agotarse el plazo.
        await using var lectura = dbContext.CrearLecturaDeSubida();
        var conexion = lectura.GetService<IRelationalConnection>();
        await conexion.OpenAsync(cancellationToken);
        try
        {
            await bloquear(cancellationToken);

            dbContext.AsignacionBloqueada = (dbContext.Database.CurrentTransaction!.TransactionId, lectura);
            var resultado = await operacion(cancellationToken);
            if (resultado.EsExitoso)
                await dbContext.Database.ExecuteSqlAsync($"SELECT 1", cancellationToken);
            return resultado;
        }
        finally
        {
            dbContext.AsignacionBloqueada = null;
            await conexion.CloseAsync();
        }
    }
}
