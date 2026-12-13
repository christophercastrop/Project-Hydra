using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Ejecuta la subida en una transacción propia. Antes de revalidar el requerimiento toma el cerrojo compartido de la
/// pareja contrato y Trabajador, incluso sin asignación, y después FOR SHARE de sus filas sin retirar hasta el COMMIT.
/// <para>
/// Asignar y retirar toman el cerrojo exclusivo de la pareja. Así no puede aparecer una reasignación entre el FOR SHARE
/// y la lectura. Confirmar y rechazar desde el Tenant TCE toman FOR UPDATE de la fila y esperan al FOR SHARE o lo preceden.
/// Cada lectura posterior a la espera ve los cambios confirmados en READ COMMITTED. Los requerimientos se leen en una
/// instantánea REPEATABLE READ de otra conexión, abierta también después de la espera.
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
}
