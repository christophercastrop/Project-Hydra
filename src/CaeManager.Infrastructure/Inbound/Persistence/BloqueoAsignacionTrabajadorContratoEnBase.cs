using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// <see cref="IBloqueoAsignacionTrabajadorContrato"/> con el patrón de <see cref="BloqueoTrabajadoresAsignablesEnBase"/>:
/// dentro de la transacción de la operación (o de la ya abierta) y antes de que lea nada, las filas sin retirar de la pareja
/// contrato y Trabajador con FOR SHARE, en orden de Id.
/// <para>
/// FOR SHARE y no FOR UPDATE: dos subidas del mismo Trabajador no se esperan entre sí; sí esperan, en los dos sentidos, el
/// UPDATE de la retirada y el FOR UPDATE de la decisión del Tenant TCE. El runtime puede bloquear la fila porque tiene UPDATE
/// sobre dos de sus columnas (las de la retirada), y la RLS la acota al Tenant activo: un contrato o un Trabajador de otro
/// Tenant no bloquea nada y la relectura de la operación lo rechaza.
/// </para>
/// <para>
/// <b>Transacción sana antes del COMMIT.</b> La operación puede publicar notificaciones que se tragan sus excepciones (la
/// evaluación del expediente de visita tras un alta de Documento). Si una sentencia SQL suya falló, la transacción queda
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
        // Un Command que ya abrió su transacción: el bloqueo dura lo que ella, y confirmar o deshacer es de quien la abrió.
        if (dbContext.Database.CurrentTransaction is not null)
            return BloquearYEjecutarAsync(contratoAccesoId, trabajadorId, operacion, cancellationToken);

        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarAsync(
            ct => BloquearYEjecutarAsync(contratoAccesoId, trabajadorId, operacion, ct), cancellationToken);
    }

    private async Task<Result> BloquearYEjecutarAsync(
        Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"""
             SELECT 1 FROM "AsignacionesTrabajadorContratoAcceso"
              WHERE "ContratoAccesoId" = {contratoAccesoId} AND "TrabajadorId" = {trabajadorId} AND "RetiradaEnUtc" IS NULL
              ORDER BY "Id" FOR SHARE
             """, cancellationToken);

        // Después del bloqueo: en READ COMMITTED, cada lectura de la operación toma una instantánea posterior a la espera.
        var resultado = await operacion(cancellationToken);
        if (resultado.EsExitoso)
            await dbContext.Database.ExecuteSqlAsync($"SELECT 1", cancellationToken);
        return resultado;
    }
}
