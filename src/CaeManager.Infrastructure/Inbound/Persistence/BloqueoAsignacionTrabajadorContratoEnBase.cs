using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// <see cref="IBloqueoAsignacionTrabajadorContrato"/> toma primero el cerrojo de la pareja y en otra sentencia bloquea
/// las filas sin retirar. Así ve incluso una reasignación confirmada mientras esperaba el cerrojo.
/// <para>
/// FOR SHARE y no FOR UPDATE: dos subidas del mismo Trabajador no se esperan entre sí; sí esperan, en los dos sentidos, el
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
        CancellationToken cancellationToken = default)
    {
        // El llamador publica la evaluación de Visitas y B-12 al volver. Necesita que el COMMIT ya haya terminado.
        if (dbContext.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La subida del Trabajador necesita su propia transacción.");

        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarAsync(
            ct => BloquearYEjecutarAsync(contratoAccesoId, trabajadorId, operacion, ct), cancellationToken);
    }

    private async Task<Result> BloquearYEjecutarAsync(
        Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        await dbContext.BloquearAsignacionAsync(contratoAccesoId, trabajadorId, compartido: true, cancellationToken);
        await dbContext.Database.ExecuteSqlAsync(
            $"""
             SELECT 1 FROM "AsignacionesTrabajadorContratoAcceso"
              WHERE "ContratoAccesoId" = {contratoAccesoId} AND "TrabajadorId" = {trabajadorId} AND "RetiradaEnUtc" IS NULL
              ORDER BY "Id" FOR SHARE
             """, cancellationToken);

        // Solo tras la espera se puede abrir la instantánea de X-2 en otra conexión. La escritura
        // conserva ambos bloqueos en READ COMMITTED hasta el COMMIT, también en cada reintento.
        dbContext.TransaccionConAsignacionBloqueada = dbContext.Database.CurrentTransaction!.TransactionId;
        try
        {
            var resultado = await operacion(cancellationToken);
            if (resultado.EsExitoso)
                await dbContext.Database.ExecuteSqlAsync($"SELECT 1", cancellationToken);
            return resultado;
        }
        finally
        {
            dbContext.TransaccionConAsignacionBloqueada = null;
        }
    }
}
