using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// El bloqueo de la asignación vigente de un Trabajador a un contrato de acceso mientras el Tenant TEC escribe algo que
/// depende de ella (revisión Codex de la PR #568, hallazgo 1): ejecuta la operación en una transacción (o en la ya abierta)
/// con las filas sin retirar de la pareja contrato y Trabajador bloqueadas con FOR SHARE hasta el COMMIT, antes de que la
/// operación lea nada.
/// <para>
/// La retirada (<c>RetirarTrabajadorContratoAccesoCommand</c>, un UPDATE de la fila) y la decisión del Tenant TCE
/// (<c>app_inbound_tce_decidir_asignacion</c>, FOR UPDATE y UPDATE de la misma fila) chocan con FOR SHARE: o esperan al COMMIT
/// de la operación, o la operación espera al suyo y, como cada sentencia de READ COMMITTED toma una instantánea nueva, sus
/// lecturas ven la asignación ya retirada o rechazada. Una asignación nueva no se bloquea: solo podría dar, no quitar.
/// </para>
/// <para>
/// La operación tiene que leer dentro todo lo que decide y guardar dentro. Puede repetirse si la estrategia de ejecución
/// reintenta. Solo bloquea filas del Tenant activo, bajo su RLS, sin otra identidad ni función de la base. Mismo patrón que
/// <see cref="IBloqueoTrabajadoresAsignables"/>.
/// </para>
/// </summary>
public interface IBloqueoAsignacionTrabajadorContrato
{
    Task<Result> EjecutarConAsignacionBloqueadaAsync(
        Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion,
        CancellationToken cancellationToken = default);
}
