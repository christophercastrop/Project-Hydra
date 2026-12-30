namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;

/// <summary>
/// Los Trabajadores del Tenant TEC que el Tenant TCE puede corregir o ya tiene asignados por un contrato de acceso, por la
/// función <c>app_inbound_tce_trabajadores_del_contrato</c>: las asignaciones de ese contrato y las altas hechas por ese mismo
/// Tenant TCE que siguen sin asignar. Da el DNI de los confirmados, de los que esperan confirmación y de esas altas (Chris,
/// 2026-12-24, R2); nunca el de un rechazado o retirado (R3). Deja la misma traza confirmada que la lectura de asignaciones:
/// la implementación lanza <see cref="InvalidOperationException"/> si se la llama dentro de una transacción.
/// <para>
/// No comprueba la capacidad, el lado de gestión, el ámbito efectivo ni el interruptor: lo hace su único consumidor,
/// <see cref="ObtenerTrabajadoresContratistasQueryHandler"/>, antes de llamar.
/// </para>
/// </summary>
public interface ILectorTrabajadoresContratistas
{
    /// <param name="contratoAccesoId">El contrato cuya visibilidad ya comprobó quien llama.</param>
    Task<IReadOnlyList<TrabajadorDelContratoLeido>> TrabajadoresDelContratoAsync(
        Guid contratoAccesoId, CancellationToken cancellationToken = default);
}

/// <summary>Una fila tal como la devuelve la función. Sin asignación, es un alta propia: su Id, su estado y su Centro son null. La versión solo llega si se puede corregir.</summary>
public sealed record TrabajadorDelContratoLeido(
    Guid? AsignacionId, Guid TrabajadorId, string Nombre, string Apellidos, string? Dni, string? Estado, Guid? CentroId,
    string? Puesto, Guid? Version, bool Corregible)
{
    public bool Retirada { get; init; }
}