using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Persistence;

/// <inheritdoc cref="ITransaccionDeComando" />
/// <remarks>
/// Mismo patrón que <c>TrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync</c>:
/// la transacción explícita va dentro de <c>CreateExecutionStrategy()</c>, porque
/// <c>NpgsqlRetryingExecutionStrategy</c> no admite una que el código abra por su cuenta.
/// Cada intento empieza con el contexto sin cambios pendientes: un reintento no puede
/// arrastrar lo que el intento anterior dejó añadido o modificado.
///
/// Cada intento empieza también con el alcance de datos sin memoizar (<see cref="IInvalidadorAlcance"/>):
/// <c>InvalidacionAlcanceBehavior</c> lo descarta antes del Command, pero eso ocurre una sola vez, fuera de la
/// estrategia de reintentos. Un cuerpo que autoriza con <see cref="IAlcanceDatosService"/> y cuyo primer intento
/// falla de forma transitoria volvería a autorizar, en el reintento, con la lista memoizada en el primero: una
/// Asignación de Cartera revocada entre los dos intentos seguiría valiendo (revisión Codex r4 de la PR #2172).
/// En el primer intento de un Command es redundante con el behavior y no cambia nada; en una Query solo obliga a
/// resolver otra vez lo que se pida después.
///
/// Por lo mismo descarta en cada intento las lecturas memoizadas del ámbito (<see cref="IMemoPorContexto"/>), las mismas
/// que el behavior descarta antes y después del Command. Entre ellas está la fila de <c>ParametrosSistema</c> del Tenant
/// efectivo (<c>MemoParametrosSistema</c>), que alimenta el estado materializado que el intento escribe: sin descartarla, un
/// reintento tras un cambio de umbrales entre intentos calcularía el estado con los umbrales del intento deshecho.
///
/// Es también la envoltura del estado materializado (diseño § 4.3): antes del COMMIT recalcula lo que el detector recogió
/// de los guardados de la operación, dentro de un SAVEPOINT (<see cref="DetectorCambiosEstadoInterceptor"/>). Un fallo de
/// ese recálculo no hace fallar la operación: va a la cola.
/// </remarks>
public class TransaccionDeComando(
    CaeManagerDbContext dbContext, IInvalidadorAlcance? invalidadorAlcance = null, IEnumerable<IMemoPorContexto>? memos = null)
    : ITransaccionDeComando
{
    public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        => EjecutarAsync(operacion, cancellationToken, confirmarOConservarEfectos: null);

    public Task<Result> EjecutarConRecuperacionAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        => EjecutarAsync(operacion, cancellationToken, confirmarOConservarEfectos: null, recuperarConfirmacion: true);

    internal Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken,
        Action? confirmarOConservarEfectos, bool recuperarConfirmacion = false)
    {
        // Reentrante: un Command que abre su transacción y se ejecuta dentro de otra (el paso
        // de un plan de Vega envía CrearClienteCommand dentro de la suya) se une a la de
        // fuera. Confirmar o deshacer es de quien la abrió: si el Command de dentro falla,
        // devuelve el fallo y quien está fuera tiene que deshacer, como hace
        // EjecutarPlanTareaAsistenteCommandHandler devolviendo ese fallo.
        if (dbContext.Database.CurrentTransaction is not null)
        {
            if (confirmarOConservarEfectos is not null)
                throw new InvalidOperationException("Para observar la confirmación, el comando necesita su propia transacción.");
            return operacion(cancellationToken);
        }

        var estrategia = dbContext.Database.CreateExecutionStrategy();
        var verificar = recuperarConfirmacion && estrategia.RetriesOnFailure;
        (string Xid, Result Resultado)? intento = null;

        return estrategia.ExecuteAsync(async ct =>
        {
            invalidadorAlcance?.Invalidar();
            foreach (var memo in memos ?? []) memo.Invalidar();
            // Una escritura posterior puede haber sustituido ya la nuestra. Solo la transacción
            // propia permite atribuirnos el resultado, incluso si otra escribió exactamente lo mismo.
            if (intento is { } anterior)
            {
                var estado = await dbContext.Database
                    .SqlQuery<string>($"SELECT pg_catalog.pg_xact_status({anterior.Xid}::xid8) AS \"Value\"")
                    .SingleAsync(ct);
                switch (estado)
                {
                    case "committed": return anterior.Resultado;
                    case "aborted": intento = null; break;
                    case "in progress": throw new TimeoutException("La confirmación del comando sigue en curso.");
                    default: throw new InvalidOperationException("No se pudo determinar si el comando se confirmó.");
                }
            }

            await using var transaccion = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var xid = verificar
                    ? await dbContext.Database.SqlQuery<string>($"SELECT pg_catalog.pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct)
                    : null;
                var resultado = await operacion(ct);
                if (resultado.EsFallido)
                {
                    await transaccion.RollbackAsync(ct);
                    dbContext.ChangeTracker.Clear();
                    DetectorCambiosEstadoInterceptor.De(dbContext)?.Descartar(dbContext);
                    return resultado;
                }

                if (DetectorCambiosEstadoInterceptor.De(dbContext) is { } detector)
                    await detector.ProcesarAntesDeConfirmarAsync(dbContext);
                if (xid is not null)
                    intento = (xid, resultado);
                await transaccion.CommitAsync(ct);
                confirmarOConservarEfectos?.Invoke();
                return resultado;
            }
            catch
            {
                // Si hay efectos externos, solo un rollback confirmado de esta transacción permite retirarlos.
                // Un fallo de rollback conserva el error original.
                if (confirmarOConservarEfectos is not null && !await ConfirmarRollbackAsync(transaccion))
                    confirmarOConservarEfectos();
                dbContext.ChangeTracker.Clear();
                DetectorCambiosEstadoInterceptor.De(dbContext)?.Descartar(dbContext);
                throw;
            }
        }, cancellationToken);
    }

    private static async Task<bool> ConfirmarRollbackAsync(IDbContextTransaction transaccion)
    {
        try
        {
            await transaccion.RollbackAsync(CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
