namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Un contrato de acceso de un Tenant TCE vinculado con el Tenant TEC activo, visto desde el Tenant TEC.
/// </summary>
/// <param name="NombreTce">Razón social de la Empresa propia única del Tenant TCE; null si no tiene exactamente una. No se inventa.</param>
/// <param name="FechaCierreReal">El cierre real del contrato, que puede adelantarse a su fin: la base deja de dar lectura al pasarlo.</param>
/// <param name="Estado">El estado del contrato tal y como lo guarda la base (<c>ContratosAcceso.Estado</c>).</param>
public sealed record ContratoVinculadoTecDto(
    Guid ContratoAccesoId,
    Guid TenantTceId,
    string? NombreTce,
    Guid CentroId,
    string? CentroNombre,
    string Estado,
    DateOnly FechaInicio,
    DateOnly? FechaFin,
    DateOnly? FechaCierreReal);

/// <summary>
/// Los contratos de acceso de los Tenants TCE vinculados con el Tenant TEC activo, en cualquier estado. Viven en los
/// Tenants TCE y RLS los oculta, como debe, a la conexión del Tenant TEC: los da la función <c>SECURITY DEFINER</c>
/// <c>app_inbound_tec_contratos_vinculados()</c>, que toma el Tenant TEC del contexto firmado (B-09a2) y solo lista los
/// de Tenants TCE con la línea Inbound vigente. Sin datos de Trabajadores ni de documentos del Tenant TCE.
/// </summary>
public interface ILectorContratosVinculadosTec
{
    Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// De los contratos de <see cref="ContratosVinculadosAsync"/>, los que hoy dan lectura al Tenant TEC activo por una
    /// Participación vigente vinculada a él: el predicado de la lectura efectiva del Tenant TCE
    /// (<c>app_inbound_tenant_contratista_del_contrato</c>), que la función <c>SECURITY DEFINER</c>
    /// <c>app_inbound_tec_participacion_vigente()</c> llama y no copia. Incluye el gate D10 del contrato. Las Participaciones
    /// son del Tenant TCE y RLS las oculta a la conexión del Tenant TEC; de ellas solo sale este dato.
    /// </summary>
    Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default);
}
