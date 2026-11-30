using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Consentimiento único de lectura documental (CA-22, D-5; B-09a): el acto con el que el Tenant TEC, Tenant propietario de
/// sus Documentos, deja que los lean todos los Tenants TCE con los que tenga un contrato de acceso en TALVEG, también los
/// futuros. Se da una vez, al iniciar sesión por primera vez, y no se presume aunque el Tenant TEC use Acredita. No incluye
/// ninguna conexión por API, que es de Outbound.
///
/// <para>
/// <b>Esta fila sola no da lectura.</b> Lo que el Tenant TCE lee lo deciden además la revocación por Tenant TCE
/// (<see cref="RevocacionLecturaTenantTce"/>), el contrato de acceso y los Trabajadores asignados a él y a su Centro. El
/// Tenant TCE nunca ve esta fila: RLS solo la enseña al Tenant TEC, y el Tenant TCE solo sabe si tiene lectura por la
/// función <c>app_inbound_tce_tenants_tec_con_lectura()</c> (migración <c>AnadeConsentimientoLecturaDocumental</c>).
/// </para>
///
/// <para>
/// <b>Solo añade (append-only).</b> Ningún método cambia lo que se aceptó (quién, cuándo y qué versión del texto). La única
/// transición es <see cref="Revocar"/>, global, una sola vez y definitiva: volver a consentir es otra fila. Un índice único
/// filtrado deja un solo consentimiento sin revocar por Tenant TEC, y un disparador repite la inmutabilidad para cualquier
/// rol. El texto legal no vive aquí (B9-1): solo la versión que se aceptó.
/// </para>
/// </summary>
public class ConsentimientoLecturaDocumental : EntidadConTenant
{
    /// <summary>Longitud máxima de <see cref="VersionTexto"/>.</summary>
    public const int LongitudMaximaVersionTexto = 32;

    /// <summary>Quien lo dio: el actor real, Guid suelto hacia <c>ApplicationUser</c>.</summary>
    public Guid OtorgadoPorUsuarioId { get; private set; }

    public DateTime OtorgadoEnUtc { get; private set; }

    /// <summary>La versión del texto del consentimiento que se aceptó. Sin contenido legal.</summary>
    public string VersionTexto { get; private set; } = string.Empty;

    /// <summary>Quien lo revocó. Se escribe una sola vez, junto con <see cref="RevocadoEnUtc"/>.</summary>
    public Guid? RevocadoPorUsuarioId { get; private set; }

    public DateTime? RevocadoEnUtc { get; private set; }

    public bool EstaRevocado => RevocadoEnUtc is not null;

    private ConsentimientoLecturaDocumental()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Da el consentimiento. Quién puede darlo (el Administrador del Tenant TEC, B9-2) y que no haya otro sin revocar lo
    /// decide Application; la base repite lo segundo con <c>IX_ConsentimientosLectura_UnoSinRevocarPorTenant</c>.
    /// </summary>
    public static ConsentimientoLecturaDocumental Otorgar(Guid otorgadoPorUsuarioId, string versionTexto, DateTime ahoraUtc)
    {
        if (otorgadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El consentimiento debe tener quien lo da.", nameof(otorgadoPorUsuarioId));
        if (string.IsNullOrWhiteSpace(versionTexto))
            throw new ArgumentException("El consentimiento debe registrar la versión del texto aceptado.", nameof(versionTexto));
        if (versionTexto.Length > LongitudMaximaVersionTexto)
            throw new ArgumentException(
                $"La versión del texto no puede pasar de {LongitudMaximaVersionTexto} caracteres.", nameof(versionTexto));

        return new ConsentimientoLecturaDocumental
        {
            OtorgadoPorUsuarioId = otorgadoPorUsuarioId,
            OtorgadoEnUtc = ahoraUtc,
            VersionTexto = versionTexto,
        };
    }

    /// <summary>Revoca el consentimiento para todos los Tenants TCE. Una sola vez y para siempre.</summary>
    public void Revocar(Guid revocadoPorUsuarioId, DateTime ahoraUtc)
    {
        if (revocadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La revocación debe tener un autor.", nameof(revocadoPorUsuarioId));
        if (EstaRevocado)
            throw new InvalidOperationException("El consentimiento de lectura ya estaba revocado.");
        if (ahoraUtc < OtorgadoEnUtc)
            throw new ArgumentException("La revocación no puede ser anterior al consentimiento.", nameof(ahoraUtc));

        RevocadoPorUsuarioId = revocadoPorUsuarioId;
        RevocadoEnUtc = ahoraUtc;
    }
}
