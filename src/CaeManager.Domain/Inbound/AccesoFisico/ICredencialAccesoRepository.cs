using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.AccesoFisico;

public interface ICredencialAccesoRepository
{
    /// <summary>
    /// Bloquea el contrato y la asignación del Trabajador hasta confirmar la escritura, junto con los demás contratos del
    /// Tenant TCE en los que el Trabajador tiene una evidencia y los Centros de todos ellos. Comunica a la operación el Id del
    /// Cliente empresarial si el contrato, su Centro (sin baja lógica, A-4) y la asignación siguen vigentes tras la espera, o
    /// null en caso contrario. También entrega los demás contratos de acceso con asignación confirmada del Trabajador tras la
    /// espera, ya bloqueados (A-3). Con <paramref name="incluirTodosLosDelTenantTec"/> bloquea además todos los contratos del
    /// Tenant TEC en el Tenant TCE: solo lo pide revocar por fin de la relación, que afirma que no queda ninguno y tiene que
    /// esperar a la renovación de uno que hoy no está vigente. Emitir y regenerar no lo necesitan.
    /// Si se pierde la respuesta de la confirmación, la operación no se repite a ciegas: se devuelve su resultado cuando consta
    /// confirmada y, si no puede saberse, se lanza la excepción de confirmación incierta.
    /// </summary>
    Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
        Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
        Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> operacion, CancellationToken cancellationToken);

    /// <summary>
    /// El día de negocio con el que la base decide las vigencias en la transacción activa, sea la de
    /// <see cref="ConVigenciaBloqueadaAsync{T}"/> o la de una lectura en instantánea: el del inicio de esa transacción, con su
    /// reloj y no con el de la aplicación. Sin transacción activa, falla.
    /// </summary>
    Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// La credencial con ese id en el Tenant TCE actual, con seguimiento, para modificarla. Si el contexto ya la tenía rastreada
    /// sin cambios, la relee de la base: la versión que compara el comando es la vigente, no la de una lectura anterior del mismo
    /// circuito.
    /// </summary>
    Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// La credencial con ese id en el Tenant TCE actual, leída de la base sin seguimiento: la comprobación en portería (AF-05b) no
    /// debe recibir una copia rastreada por el contexto, que en un circuito largo seguiría Emitida después de que otra sesión la
    /// revoque. No sirve para modificarla.
    /// </summary>
    Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// La credencial Emitida de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, si la hay, releída si el contexto ya la
    /// tenía rastreada sin cambios.
    /// </summary>
    Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// La serie más alta de las credenciales de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, de cualquier estado; nula
    /// si no tuvo ninguna. La serie de la emisión siguiente (<see cref="CredencialAcceso.Emitir"/>).
    /// </summary>
    Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las credenciales del Tenant TCE actual, de cualquier estado, de esos Trabajadores (por su <c>TrabajadorOrigenId</c>), leídas
    /// sin seguimiento. Solo para leer: la pantalla de credenciales de un contrato de acceso.
    /// </summary>
    Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
        IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default);

    void Agregar(CredencialAcceso credencial);
}
