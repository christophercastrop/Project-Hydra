using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Persistence;

/// <summary>
/// Por defecto, una transacción de solo lectura REPEATABLE READ alrededor de varias consultas: todas ven la misma foto
/// de la base, fijada por la primera, y lo que otra conexión confirme después no se ve. Mismo patrón que el cotejo
/// nocturno del estado materializado (<c>CambioDeDiaEstadoMaterializado</c>): la transacción va dentro de
/// <c>CreateExecutionStrategy()</c>, porque <c>NpgsqlRetryingExecutionStrategy</c> no admite una que el código abra por su
/// cuenta; se declara de solo lectura y la base lo hace cumplir; y se confirma al terminar (no hay nada que deshacer).
/// Si el contexto ya tiene una transacción (ambiente) no se abre otra: la lectura se ejecuta dentro de ella y comparte su
/// nivel de aislamiento. La lectura confirmada requiere READ COMMITTED para ver la confirmación tras el cerrojo.
/// </summary>
internal static class InstantaneaDeLectura
{
    public static Task<T> EjecutarAsync<T>(
        DbContext dbContext, Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null)
            return lectura(cancellationToken);

        return EnTransaccionPropiaAsync(dbContext, lectura, cancellationToken);
    }

    /// <summary>
    /// Como <see cref="EjecutarAsync{T}"/>, pero sin aceptar una foto más débil que la pedida: quien decide una autorización
    /// combinando varias lecturas (la credencial de acceso físico Inbound, R4-01) necesita que todas sean de la misma foto, y
    /// una transacción ambiente en READ COMMITTED se la daría por buena sin serlo (revisión Codex, ronda 2 de la #447).
    ///
    /// <list type="bullet">
    /// <item>Transacción de EF ya abierta en REPEATABLE READ o SERIALIZABLE: la lectura corre en ella y comparte su foto (es el
    /// caso de una instantánea anidada en otra).</item>
    /// <item>Transacción de EF ya abierta con un aislamiento menor: falla cerrado con <see cref="InvalidOperationException"/>.
    /// No se baja ni se sube el aislamiento de una transacción ajena, y un SAVEPOINT no cambia la foto de READ COMMITTED.</item>
    /// <item><c>System.Transactions.TransactionScope</c> ambiente: falla cerrado. EF no lo ve en <c>CurrentTransaction</c>, la
    /// conexión se alistaría en él con el aislamiento del ámbito, y abrir aquí una transacción propia chocaría con él. Hoy
    /// nadie en <c>src</c> usa <c>TransactionScope</c>; quien lo necesite tendrá que abrir el ámbito en REPEATABLE READ y
    /// resolver antes cómo se compone con esta comprobación.</item>
    /// <item>Sin transacción: abre la suya, como <see cref="EjecutarAsync{T}"/>.</item>
    /// </list>
    /// </summary>
    public static Task<T> EjecutarEstrictaAsync<T>(
        DbContext dbContext, Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken)
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La instantánea de lectura no admite un TransactionScope ambiente: la conexión tomaría su aislamiento y no se " +
                "puede garantizar una sola foto REPEATABLE READ.");

        if (dbContext.Database.CurrentTransaction is { } ambiente)
        {
            var aislamiento = ambiente.GetDbTransaction().IsolationLevel;
            if (aislamiento is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable))
                throw new InvalidOperationException(
                    $"La instantánea de lectura necesita REPEATABLE READ o superior y la transacción abierta en el contexto es " +
                    $"{aislamiento}: sus lecturas podrían ver momentos distintos.");
            return lectura(cancellationToken);
        }

        return EnTransaccionPropiaAsync(dbContext, lectura, cancellationToken);
    }

    // La primera lectura tras esperar un cerrojo debe ver lo confirmado durante la espera.
    public static Task<T> EjecutarConfirmadaAsync<T>(
        DbContext dbContext, Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken)
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La lectura confirmada requiere una transacción explícita de EF.");
        if (dbContext.Database.CurrentTransaction is { } ambiente)
        {
            if (ambiente.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
                throw new InvalidOperationException("La lectura tras el cerrojo necesita READ COMMITTED.");
            return lectura(cancellationToken);
        }

        return EnTransaccionPropiaAsync(dbContext, lectura, cancellationToken, IsolationLevel.ReadCommitted);
    }

    private static Task<T> EnTransaccionPropiaAsync<T>(
        DbContext dbContext, Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken,
        IsolationLevel aislamiento = IsolationLevel.RepeatableRead)
    {
        var estrategia = dbContext.Database.CreateExecutionStrategy();
        return estrategia.ExecuteAsync(async ct =>
        {
            await using var transaccion = await dbContext.Database.BeginTransactionAsync(aislamiento, ct);
            await dbContext.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            var resultado = await lectura(ct);
            await transaccion.CommitAsync(ct);
            return resultado;
        }, cancellationToken);
    }
}
