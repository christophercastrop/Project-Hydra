namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Escritura del consentimiento único de lectura documental y de las revocaciones por Tenant TCE (B-09b). Como todo
/// repositorio con Tenant, solo ve las filas del Tenant activo, el Tenant TEC que es su Tenant propietario: las de otro
/// Tenant no existen para él (filtro de Tenant y RLS). Sin <c>Eliminar</c>: las dos tablas solo añaden filas y cierran
/// la vigente una vez, y el rol de runtime no tiene DELETE sobre ellas. La constancia de continuar sin autorizar
/// (<see cref="ContinuacionSinAutorizacion"/>) solo se añade: no tiene transición.
/// </summary>
public interface IConsentimientoLecturaRepository
{
    /// <summary>El consentimiento sin revocar del Tenant activo, o null. Hay como mucho uno (índice único filtrado).</summary>
    Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoSinRevocarAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// El consentimiento con ese id, revocado o no, o null si no existe en el Tenant activo. El de otro Tenant también da
    /// null (filtro de Tenant y RLS): para quien pregunta es indistinguible de un id inventado.
    /// </summary>
    Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoAsync(Guid consentimientoId, CancellationToken cancellationToken = default);

    void AgregarConsentimiento(ConsentimientoLecturaDocumental consentimiento);

    /// <summary>
    /// Pone en fila las decisiones de ese Tenant sobre la autorización única: autorizar y continuar sin autorizar escriben en
    /// tablas distintas y ningún índice único las enfrenta. Dura hasta el final de la transacción en curso, que es
    /// obligatoria; lo que se lee para decidir se lee después.
    /// </summary>
    Task TomarCandadoDeDecisionAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Si el Tenant activo dio alguna vez el consentimiento con esa versión del texto, aunque después lo revocara.</summary>
    Task<bool> HuboConsentimientoDeVersionAsync(string versionTexto, CancellationToken cancellationToken = default);

    /// <summary>Si el Tenant activo continuó sin autorizar con esa versión del texto.</summary>
    Task<bool> ContinuoSinAutorizarAsync(string versionTexto, CancellationToken cancellationToken = default);

    void AgregarContinuacion(ContinuacionSinAutorizacion continuacion);

    /// <summary>La revocación vigente (sin restablecer) para ese Tenant TCE, o null. Hay como mucho una por par.</summary>
    Task<RevocacionLecturaTenantTce?> ObtenerRevocacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// La revocación con ese id, vigente o restablecida, o null si no existe en el Tenant activo. La de otro Tenant también
    /// da null (filtro de Tenant y RLS).
    /// </summary>
    Task<RevocacionLecturaTenantTce?> ObtenerRevocacionAsync(Guid revocacionId, CancellationToken cancellationToken = default);

    void AgregarRevocacion(RevocacionLecturaTenantTce revocacion);

    /// <summary>
    /// Si el Tenant activo tiene, en sus propias tablas, alguna confirmación del par (en cualquier estado, vigente o
    /// sustituida) o alguna asignación de Trabajador (vigente o retirada) con ese Tenant TCE. Es la relación que sobrevive
    /// cuando la lista de contratos vinculados ya no lo nombra (línea Inbound caducada); no dice nada de otro Tenant.
    /// </summary>
    Task<bool> TieneRelacionPropiaConTenantTceAsync(Guid tenantTceId, CancellationToken cancellationToken = default);
}
