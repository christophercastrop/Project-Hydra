using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// El bloqueo de las asignaciones del Tenant TEC (revisión Codex de la PR #483, hallazgo 2): ejecuta la operación en una
/// transacción (o en la ya abierta) con las filas de los Trabajadores pedidos bloqueadas con FOR SHARE hasta el COMMIT. Dar de
/// baja o anonimizar un Trabajador es un UPDATE de su fila, que espera a ese COMMIT; y una asignación que llega durante la baja
/// espera a la suya y, al releer después del bloqueo, ya ve al Trabajador eliminado (en READ COMMITTED, cada sentencia toma una
/// instantánea nueva). Sin el bloqueo, una baja entre la comprobación y el guardado dejaba una asignación de un Trabajador
/// eliminado: la FK sigue encontrando su fila.
/// <para>
/// La operación tiene que leer dentro lo que decide (los Trabajadores y las asignaciones vigentes) y guardar dentro. Puede
/// repetirse si la estrategia de ejecución reintenta. Solo bloquea filas del Tenant activo, bajo su RLS, sin otra identidad ni
/// función de la base. Mismo patrón que <c>IBloqueoEmpresaContratistaDelAtajo</c>. El contrato y la Participación del Tenant
/// TCE los bloquea <c>app_inbound_tec_participacion_asignable(p_contrato)</c>, que además serializa las asignaciones del mismo
/// contrato con un candado de transacción, y que la operación llama dentro de esta misma transacción
/// (ver <see cref="AsignacionTrabajadoresTec"/>).
/// </para>
/// </summary>
public interface IBloqueoTrabajadoresAsignables
{
    Task<Result> EjecutarConTrabajadoresBloqueadosAsync(
        IReadOnlyCollection<Guid> trabajadorIds, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);
}
