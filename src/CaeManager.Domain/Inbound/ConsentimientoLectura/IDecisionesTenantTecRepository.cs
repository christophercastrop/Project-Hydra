namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Escritura de lo que decide el Tenant TEC sobre un Tenant TCE y sus contratos de acceso (B-09b, PR 2): la confirmación
/// del par (<see cref="ConfirmacionTenantTce"/>) y la asignación de sus Trabajadores a un contrato y a su Centro
/// (<see cref="AsignacionTrabajadorContratoAcceso"/>). Como todo repositorio con Tenant, solo ve las filas del Tenant activo,
/// el Tenant TEC que es su Tenant propietario (filtro de Tenant y RLS). Sin <c>Eliminar</c>: las dos tablas solo añaden filas
/// y cierran la vigente una vez, y el rol de runtime no tiene DELETE sobre ellas.
/// </summary>
public interface IDecisionesTenantTecRepository
{
    /// <summary>La confirmación vigente (sin sustituir) del par con ese Tenant TCE, o null. Hay como mucho una por par.</summary>
    Task<ConfirmacionTenantTce?> ObtenerConfirmacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default);

    void AgregarConfirmacion(ConfirmacionTenantTce confirmacion);

    /// <summary>
    /// Antes de asignar, toma el cerrojo exclusivo de la pareja hasta el fin de la transacción y relee la asignación
    /// vigente, o null. También protege el hueco que dejó una retirada o un rechazo frente a la subida del Tenant TEC.
    /// </summary>
    Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionVigenteAsync(
        Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default);

    /// <summary>La asignación con ese Id, vigente o retirada, o null si no existe en el Tenant activo.</summary>
    Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionPorIdAsync(Guid asignacionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tras bloquear la pareja, bloquea la fila hasta el fin de la transacción y actualiza la entidad en seguimiento.
    /// La decisión del Tenant TCE puede haber cambiado desde la primera lectura. Devuelve null si la fila desapareció.
    /// </summary>
    Task<AsignacionTrabajadorContratoAcceso?> ReleerParaRetirarAsync(
        AsignacionTrabajadorContratoAcceso asignacion, CancellationToken cancellationToken = default);

    void AgregarAsignacion(AsignacionTrabajadorContratoAcceso asignacion);

    /// <summary>
    /// Cerrojo exclusivo de la pareja contrato y Trabajador hasta el final de la transacción en curso, que tiene que existir.
    /// La retirada lo toma antes de guardar; la emisión y la regeneración de la credencial de acceso del Tenant TCE toman el
    /// mismo cerrojo compartido antes de comprobar la vigencia. La RLS no deja al Tenant TCE bloquear la fila de la asignación,
    /// que es del Tenant TEC, y los dos conocen la pareja sin leer datos del otro Tenant.
    /// </summary>
    Task BloquearAsignacionParaRetirarAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default);
}
