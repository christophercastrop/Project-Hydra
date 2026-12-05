using CaeManager.Domain.Common;

namespace CaeManager.Domain.Plataforma;

/// <summary>
/// <b>Auditoría de plataforma</b>: una fila por cada acción que hace un Actor de Plataforma TALVEG sobre
/// la plataforma misma, no sobre los datos de un Tenant (DECISION_LOG 2026-11-25, O0-2: el Command de
/// rotación de la clave de firma de credenciales exige la concesión AdminPlataforma global, segundo
/// factor y motivo, y deja aquí su rastro).
///
/// <para>
/// Plano de Plataforma, sin <c>TenantId</c> ni filtro de EF: la fila no es dato de ningún Tenant
/// propietario. <see cref="TenantObjetivoId"/> es un dato descriptivo, no una coordenada de aislamiento,
/// y es nulo cuando la acción no apunta a ningún Tenant (la rotación de la clave es global).
/// </para>
///
/// <para>
/// Solo se añade, nunca se reescribe ni se borra. En la base (migración
/// <c>AnadeRegistrosAuditoriaPlataforma</c>): RLS con FORCE, lectura y alta solo para quien tenga la
/// concesión AdminPlataforma global vigente sobre la identidad del contexto RLS firmado, el alta solo a su
/// propio nombre y con <see cref="FechaUtc"/> a menos de cinco minutos de <c>now()</c>, y
/// <c>cae_app_runtime</c> con SELECT e INSERT y sin UPDATE, DELETE ni TRUNCATE.
/// </para>
///
/// <para>
/// Sin datos de ningún Tenant ni secretos. <see cref="ActorUsuarioId"/> es el seudónimo (Guid suelto hacia la
/// cuenta) del Actor real, una persona física, así que la tabla sí trata un dato personal suyo, y
/// <see cref="Motivo"/> es texto libre suyo. <see cref="Detalle"/> es para identificadores técnicos (por
/// ejemplo el kid nuevo y el retirado), nunca para material de clave ni para texto libre de terceros.
/// </para>
/// </summary>
public class RegistroAuditoriaPlataforma : Entity
{
    public const int LongitudMaximaMotivo = 500;
    public const int LongitudMaximaDetalle = 500;

    /// <summary>Cuándo se hizo la acción.</summary>
    public DateTime FechaUtc { get; private set; }

    /// <summary>
    /// El Actor real que hizo la acción, nunca un Usuario simulado. La base exige que coincida con la
    /// identidad del contexto RLS firmado.
    /// </summary>
    public Guid ActorUsuarioId { get; private set; }

    public AccionAuditoriaPlataforma Accion { get; private set; }

    /// <summary>Por qué, en palabras del Actor de Plataforma TALVEG. Obligatorio.</summary>
    public string Motivo { get; private set; } = string.Empty;

    /// <summary>
    /// Si la acción se hizo con el segundo factor activo y el TOTP superado en la sesión de inicio actual dentro de la
    /// ventana reciente (<c>SignInManagerCuentaDesactivada.VentanaTotpReciente</c>, 12 horas), no en ese mismo paso: el
    /// mismo criterio que Subencargados (<c>AutorizacionSubencargados.ActorDePlataformaAsync</c>).
    /// </summary>
    public bool SegundoFactorVerificado { get; private set; }

    /// <summary>Tenant al que apunta la acción, si apunta a alguno. Dato, no aislamiento.</summary>
    public Guid? TenantObjetivoId { get; private set; }

    /// <summary>Identificadores técnicos de la acción, acotados; sin datos personales ni secretos.</summary>
    public string? Detalle { get; private set; }

    /// <summary>Solo para EF.</summary>
    protected RegistroAuditoriaPlataforma()
    {
    }

    public static RegistroAuditoriaPlataforma Registrar(
        Guid actorUsuarioId,
        AccionAuditoriaPlataforma accion,
        string motivo,
        bool segundoFactorVerificado,
        DateTime fechaUtc,
        Guid? tenantObjetivoId = null,
        string? detalle = null)
    {
        if (actorUsuarioId == Guid.Empty)
            throw new ArgumentException("La auditoría de plataforma debe identificar al Actor real.", nameof(actorUsuarioId));
        if (!Enum.IsDefined(accion))
            throw new ArgumentOutOfRangeException(nameof(accion), accion, "Acción de plataforma desconocida.");
        if (tenantObjetivoId == Guid.Empty)
            throw new ArgumentException("El Tenant objetivo, si se informa, no puede ser vacío.", nameof(tenantObjetivoId));
        if (fechaUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La fecha de la auditoría de plataforma tiene que ser UTC.", nameof(fechaUtc));

        var motivoLimpio = motivo?.Trim();
        if (string.IsNullOrEmpty(motivoLimpio))
            throw new ArgumentException("La acción de plataforma exige un motivo.", nameof(motivo));
        if (motivoLimpio.Length > LongitudMaximaMotivo)
            throw new ArgumentException(
                $"El motivo no puede pasar de {LongitudMaximaMotivo} caracteres.", nameof(motivo));

        var detalleLimpio = string.IsNullOrWhiteSpace(detalle) ? null : detalle.Trim();
        if (detalleLimpio is { Length: > LongitudMaximaDetalle })
            throw new ArgumentException(
                $"El detalle no puede pasar de {LongitudMaximaDetalle} caracteres.", nameof(detalle));

        return new RegistroAuditoriaPlataforma
        {
            FechaUtc = fechaUtc,
            ActorUsuarioId = actorUsuarioId,
            Accion = accion,
            Motivo = motivoLimpio,
            SegundoFactorVerificado = segundoFactorVerificado,
            TenantObjetivoId = tenantObjetivoId,
            Detalle = detalleLimpio,
        };
    }
}
