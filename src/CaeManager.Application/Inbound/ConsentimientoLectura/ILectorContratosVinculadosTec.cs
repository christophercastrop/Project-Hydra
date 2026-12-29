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
    DateOnly? FechaCierreReal)
{
    /// <summary>
    /// El Tenant TCE ha dado de baja el Centro (<c>app_inbound_tec_estado_centros()</c>). El contrato se sigue consultando,
    /// pero no se acepta ni admite asignaciones.
    /// </summary>
    public bool CentroEliminado { get; init; }
}

/// <summary>
/// Los contratos de acceso visibles por Participación del Tenant TEC activo, sin filtrar por el estado del contrato. Viven en los
/// Tenants TCE y RLS los oculta, como debe, a la conexión del Tenant TEC: los da la función <c>SECURITY DEFINER</c>
/// <c>app_inbound_tec_contratos_vinculados()</c>, que toma el Tenant TEC del contexto firmado (B-09a2) y solo lista los
/// de Tenants TCE con la línea Inbound vigente en los que ese Tenant TEC tiene una Participación sin eliminar,
/// Activa aunque sea futura o Retirada con efecto posterior a hoy en Europe/Madrid.
/// Sin datos de Trabajadores ni de documentos del Tenant TCE.
/// </summary>
public interface ILectorContratosVinculadosTec
{
    Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Identificadores de los contratos vinculados que cuentan hoy para la lectura del Tenant TCE por una Participación
    /// vigente vinculada al Tenant TEC activo. <c>app_inbound_tec_participacion_vigente()</c> usa el criterio de
    /// <c>app_inbound_tenant_contratista_del_contrato</c>, incluida la vigencia del contrato (D10).
    /// </summary>
    Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Si el contrato vinculado admite hoy asignaciones de Trabajadores del Tenant TEC activo
    /// (<c>app_inbound_tec_participacion_asignable(p_contrato)</c>): contrato Pendiente de confirmar, Activo o Suspendido y sin cierre
    /// real, con su Centro sin baja y una Participación Activa del Tenant TEC; sin exigir que el contrato haya empezado. Toma <c>FOR SHARE</c> de
    /// ese contrato y de las Participaciones Activas del Tenant TEC en él, y de nada más, hasta el final de la transacción que
    /// la llame: dentro de la del guardado, nadie los cierra ni los retira hasta el COMMIT. Antes toma además un candado
    /// exclusivo de transacción por contrato (<c>pg_advisory_xact_lock</c>), solo si el contrato es del Tenant TEC: serializa
    /// las asignaciones del mismo contrato, y una llamada en autocommit espera a la asignación en curso de ese contrato.
    /// </summary>
    Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los límites de Trabajadores del contrato que superaría asignar además <paramref name="trabajadorIds"/>
    /// (<c>app_inbound_tec_limites_superados</c>); vacío si caben. Cuentan las asignaciones pendientes y las confirmadas. Un
    /// contrato sin plazas que contar (<see cref="PlazasDelContratoAsync"/>) no se puede comprobar y falla. Para
    /// decidir se llama después de <see cref="ContratoAdmiteAsignacionesAsync"/> o de <see cref="PlazasDelContratoAsync"/> y en su
    /// misma transacción, cuyo candado impide que dos asignaciones a la vez ocupen la última plaza.
    /// </summary>
    Task<IReadOnlyList<LimiteTrabajadoresSuperado>> LimitesSuperadosAsync(
        Guid contratoAccesoId, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si los Trabajadores del Tenant TEC activo ya asignados al contrato ocupan plaza. Con el Centro de baja el contrato no admite
    /// asignaciones, pero las que tiene siguen contando: al restaurar el Centro vuelven a valer. Deja tomado el candado del
    /// contrato, como <see cref="ContratoAdmiteAsignacionesAsync"/>.
    /// </summary>
    Task<PlazasDelContratoTec> PlazasDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default);
}

/// <summary>Si un contrato de acceso tiene plazas que contar.</summary>
public enum PlazasDelContratoTec
{
    /// <summary>Terminado, cerrado, sin Participación Activa del Tenant TEC o de otro.</summary>
    NoCuentan = 0,
    Cuentan = 1,

    /// <summary>Cuentan, pero el límite no se puede ampliar mientras el Centro siga de baja.</summary>
    CuentanConCentroDeBaja = 2,
}

/// <summary>Un límite de Trabajadores superado: el de una subcontratista que figura en el contrato o el de la Empresa contratista, que cuenta a los demás.</summary>
public sealed record LimiteTrabajadoresSuperado(bool DeSubcontratista);
