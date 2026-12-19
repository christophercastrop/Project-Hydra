using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Ejecuta la subida en una transacción propia. Antes de revalidar el requerimiento toma el cerrojo compartido de la
/// pareja contrato y Trabajador, incluso sin asignación, y después FOR SHARE de sus filas sin retirar hasta el COMMIT.
/// <para>
/// Asignar y retirar toman el cerrojo exclusivo de la pareja. Así no puede aparecer una reasignación entre el FOR SHARE
/// y la lectura. Confirmar y rechazar desde el Tenant TCE toman FOR UPDATE de la fila y esperan al FOR SHARE o lo preceden.
/// La escritura sigue en READ COMMITTED. Se reserva otra conexión antes del cerrojo de la pareja y solo después
/// de esperar ambos bloqueos se inicia en ella la instantánea REPEATABLE READ de los requerimientos.
/// </para>
/// <para>
/// La operación tiene que leer dentro todo lo que decide y guardar dentro. Puede repetirse si la estrategia de ejecución
/// reintenta. La autorización se comprueba bajo la RLS del Tenant activo en cada escritura.
/// </para>
/// </summary>
public interface IBloqueoAsignacionTrabajadorContrato
{
    Task<Result> EjecutarConAsignacionBloqueadaAsync(
        Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// La subida de un Documento de Empresa: no hay asignación que bloquear, pero al sustituir también relee los
    /// requerimientos con el original bloqueado. Misma transacción propia y misma conexión de lectura reservada.
    /// </summary>
    Task<Result> EjecutarConLecturaReservadaAsync(
        Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Dentro de la operación, antes de leer los originales vigentes: serializa hasta el COMMIT las subidas del mismo
    /// Trabajador o Empresa y tipo propio. Sin ello, dos altas simultáneas no verían la una el original de la otra y
    /// dejarían dos vigentes, que después impiden cualquier renovación.
    /// </summary>
    Task SerializarOriginalAsync(Guid sujetoId, Guid tipoDocumentoId, CancellationToken cancellationToken = default);
}
