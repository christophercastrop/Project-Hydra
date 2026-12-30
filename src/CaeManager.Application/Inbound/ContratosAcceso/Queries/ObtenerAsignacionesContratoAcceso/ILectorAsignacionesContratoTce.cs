namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;

/// <summary>
/// Las asignaciones de Trabajadores del Tenant TEC a un contrato de acceso del Tenant TCE, por la función
/// <c>app_inbound_tce_asignaciones_del_contrato_v2</c> de la migración <c>AnadeLecturaAsignacionesConTestigo</c>: son filas del Tenant TEC y la RLS las oculta a la
/// conexión del Tenant TCE. La función toma el Tenant TCE del contexto firmado, exige el gate C1 a C3 del contrato (si no,
/// ninguna fila) y reserva la identidad para asignaciones pendientes o confirmadas sin retirar. Cada lectura que da tiene antes una traza confirmada en
/// <c>AccesosLecturaInbound</c> del Tenant TEC (DN-c; traza confirmada antes de entregar datos): la implementación lanza
/// <see cref="InvalidOperationException"/> si se la llama dentro de una transacción.
/// <para>
/// No comprueba la capacidad, el lado de gestión ni el ámbito efectivo: eso lo hace el único consumidor,
/// <see cref="ObtenerAsignacionesContratoAccesoQueryHandler"/>, antes de llamar.
/// </para>
/// </summary>
public interface ILectorAsignacionesContratoTce
{
    /// <param name="contratoAccesoId">El contrato cuya visibilidad ya comprobó quien llama.</param>
    Task<IReadOnlyList<AsignacionContratoTceLeida>> AsignacionesDelContratoAsync(
        Guid contratoAccesoId, CancellationToken cancellationToken = default);
}

/// <summary>Una fila tal como la devuelve la función; <see cref="Estado"/> es el texto de la columna del Tenant TEC.</summary>
public sealed record AsignacionContratoTceLeida(
    Guid AsignacionId, Guid TrabajadorId, string Nombre, string Apellidos, string? Dni, string Estado, Guid CentroId,
    DateTime AsignadaEnUtc, DateTime? DecididaEnUtc)
{
    public string? EmpresaEmpleadora { get; init; }
    public string? ReferenciaEmpleadora { get; init; }
}
