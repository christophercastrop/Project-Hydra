using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Consentimiento único de lectura documental (CA-22, D-5; B-09a): el Tenant TEC, Tenant propietario de sus Documentos, deja
/// que los lean todos los Tenants TCE con los que tenga un contrato de acceso en TALVEG, también los futuros. No incluye
/// ninguna conexión por API. Esta fila sola no da lectura: cuentan además <see cref="RevocacionLecturaTenantTce"/>, el
/// contrato de acceso y los Trabajadores asignados con la asignación Confirmada por el Tenant TCE. El Tenant TCE nunca la ve (RLS); solo sabe si lee por
/// <c>app_inbound_autorizacion_del_contrato(uuid)</c>, que aplica <c>app_inbound_lectura_del_contrato</c>.
/// (<c>app_inbound_tce_tenants_tec_con_lectura()</c> sigue en la base, sin <c>EXECUTE</c> para ningún rol de aplicación.)
/// <para>
/// Solo añade: la única transición es <see cref="Revocar"/>, global, una vez y definitiva; volver a consentir es otra fila.
/// Un índice único filtrado y un disparador lo repiten en la base. El texto legal no vive aquí (B9-1), solo su versión.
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

    /// <summary>Empresa propia elegida por el Tenant propietario. Sin elección nunca se entregan Documentos de Empresa.</summary>
    public Guid? EmpresaPropiaElegidaId { get; private set; }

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
    public static ConsentimientoLecturaDocumental Otorgar(Guid otorgadoPorUsuarioId, string versionTexto, DateTime ahoraUtc, Guid? empresaId = null)
    {
        if (empresaId == Guid.Empty)
            throw new ArgumentException("La Empresa propia elegida debe tener identificador.", nameof(empresaId));
        if (otorgadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El consentimiento debe tener quien lo da.", nameof(otorgadoPorUsuarioId));
        if (string.IsNullOrWhiteSpace(versionTexto))
            throw new ArgumentException("El consentimiento debe registrar la versión del texto aceptado.", nameof(versionTexto));
        if (versionTexto.Length > LongitudMaximaVersionTexto)
            throw new ArgumentException(
                $"La versión del texto no puede pasar de {LongitudMaximaVersionTexto} caracteres.", nameof(versionTexto));

        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));

        return new ConsentimientoLecturaDocumental
        {
            OtorgadoPorUsuarioId = otorgadoPorUsuarioId,
            OtorgadoEnUtc = ahoraUtc,
            VersionTexto = versionTexto,
            EmpresaPropiaElegidaId = empresaId,
        };
    }

    /// <summary>Revoca el consentimiento para todos los Tenants TCE. Una sola vez y para siempre.</summary>
    public void Revocar(Guid revocadoPorUsuarioId, DateTime ahoraUtc)
    {
        if (revocadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La revocación debe tener un autor.", nameof(revocadoPorUsuarioId));
        if (EstaRevocado)
            throw new InvalidOperationException("El consentimiento de lectura ya estaba revocado.");
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));
        if (ahoraUtc < OtorgadoEnUtc)
            throw new ArgumentException("La revocación no puede ser anterior al consentimiento.", nameof(ahoraUtc));

        RevocadoPorUsuarioId = revocadoPorUsuarioId;
        RevocadoEnUtc = ahoraUtc;
    }
}
