using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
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

    internal async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken,
        Action? confirmarOConservarEfectos, bool recuperarConfirmacion = false, Action<Exception>? alFallar = null)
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
            return await operacion(cancellationToken);
        }

        var estrategia = dbContext.Database.CreateExecutionStrategy();
        var verificar = recuperarConfirmacion && dbContext.Database.IsNpgsql();
        var conCambiosPrevios = verificar && dbContext.ChangeTracker.HasChanges();
        var descartadosAntesDeInvocar = false;
        Intento? intento = null;

        try
        {
            return await estrategia.ExecuteAsync(EjecutarIntentoAsync, cancellationToken);
        }
        catch (Exception) when (intento is { } ultimo)
        {
            // EF puede agotar sus reintentos al confirmar o al consultar el estado. Esta estrategia
            // solo repite lecturas, incluso si se canceló la petición después de enviar el COMMIT.
            try
            {
                if (await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(
                    ct => ConfirmadoAsync(ultimo, ct), CancellationToken.None))
                    return ultimo.Resultado;
            }
            catch (Exception ex)
            {
                throw new ConfirmacionDeComandoInciertaException(ex);
            }
            throw;
        }

        async Task<Result> EjecutarIntentoAsync(CancellationToken ct)
        {
            if (descartadosAntesDeInvocar)
                throw new InvalidOperationException(
                    "No se puede iniciar la operación sin los cambios pendientes descartados antes de invocarla.");

            invalidadorAlcance?.Invalidar();
            foreach (var memo in memos ?? []) memo.Invalidar();
            if (intento is { } anterior)
            {
                if (await ConfirmadoAsync(anterior, ct))
                    return anterior.Resultado;
                intento = null;
            }

            await using var transaccion = await dbContext.Database.BeginTransactionAsync(ct);
            var testigo = verificar ? new TestigoAuditoria() : null;
            var operacionInvocada = false;
            try
            {
                var xid = verificar
                    ? await dbContext.Database.SqlQuery<string>($"SELECT pg_catalog.pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct)
                    : null;
                if (testigo is not null)
                    dbContext.ChangeTracker.StateChanged += testigo.Registrar;
                operacionInvocada = true;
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
                if (xid is not null && testigo is not null)
                    intento = new Intento(xid, resultado, testigo);
                await transaccion.CommitAsync(ct);
                confirmarOConservarEfectos?.Invoke();
                return resultado;
            }
            catch (Exception ex)
            {
                // Si hay efectos externos, solo un rollback confirmado de esta transacción permite retirarlos.
                // Un fallo de rollback conserva el error original.
                if (confirmarOConservarEfectos is not null && !await ConfirmarRollbackAsync(transaccion))
                    confirmarOConservarEfectos();
                dbContext.ChangeTracker.Clear();
                DetectorCambiosEstadoInterceptor.De(dbContext)?.Descartar(dbContext);
                alFallar?.Invoke(ex);
                // Si falla la lectura del xid, el delegado aún no ha contado su primer intento.
                // No puede detectar que Clear descartó, por ejemplo, la asignación del adjunto.
                descartadosAntesDeInvocar = !operacionInvocada && conCambiosPrevios;
                throw;
            }
            finally
            {
                if (testigo is not null)
                    dbContext.ChangeTracker.StateChanged -= testigo.Registrar;
            }
        }
    }

    private sealed record Intento(string Xid, Result Resultado, TestigoAuditoria Testigo);

    private async Task<bool> ConfirmadoAsync(Intento anterior, CancellationToken ct)
    {
        var estado = await dbContext.Database
            .SqlQuery<string>($"SELECT pg_catalog.pg_xact_status({anterior.Xid}::xid8) AS \"Value\"")
            .SingleAsync(ct);
        switch (estado)
        {
            case "aborted": return false;
            case "in progress": throw new TimeoutException("La confirmación del comando sigue en curso.");
            case "committed" when await anterior.Testigo.ExisteAsync(dbContext, ct): return true;
            default: throw new InvalidOperationException("No se pudo atribuir la confirmación al comando.");
        }
    }

    // Tras perderse el WAL de asignación, otra transacción puede confirmar incluso el mismo xid8.
    // Solo sirve una auditoría insertada en este intento. El contexto puede rastrear filas antiguas
    // y se vacía tras el fallo del COMMIT. Conservamos solo el Id, el Tenant y la tabla, con los filtros y la RLS al leer.
    private sealed class TestigoAuditoria
    {
        private Guid? _id;
        private Guid _tenantId;
        private bool _dePlataforma;

        public void Registrar(object? origen, EntityStateChangedEventArgs cambio)
        {
            if (_id is not null || cambio.OldState != EntityState.Added || cambio.NewState != EntityState.Unchanged)
                return;
            if (cambio.Entry.Entity is RegistroAuditoria registro)
            {
                _id = registro.Id;
                _tenantId = registro.TenantId;
            }
            else if (cambio.Entry.Entity is RegistroAuditoriaPlataforma plataforma)
            {
                _id = plataforma.Id;
                _dePlataforma = true;
            }
        }

        public async Task<bool> ExisteAsync(CaeManagerDbContext contexto, CancellationToken ct)
        {
            if (_id is not { } id)
                return false;
            if (_dePlataforma)
                return await contexto.RegistrosAuditoriaPlataforma.AnyAsync(r => r.Id == id, ct);
            if (_tenantId == contexto.TenantPropietarioId)
                return await contexto.RegistrosAuditoria.AnyAsync(r => r.Id == id, ct);

            // Una Asignación de Cartera se escribe, y se audita, con el Tenant propietario como Tenant activo. Aquí ya se ha
            // salido de ese ámbito: sin volver a él, el filtro y la RLS esconden la fila que este mismo intento guardó.
            using (AmbitoTenantExplicito.Establecer(_tenantId))
                return await contexto.RegistrosAuditoria.AnyAsync(r => r.Id == id, ct);
        }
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
