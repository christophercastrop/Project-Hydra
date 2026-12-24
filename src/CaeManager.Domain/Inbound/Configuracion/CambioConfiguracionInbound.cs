using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>
/// Un cambio de la configuración de Inbound de un Tenant TCE (IN-40a): versión anterior y nueva, qué ajuste, valor anterior
/// y nuevo, quién y cuándo. Vive en el Tenant TCE, Tenant propietario de la configuración, con la RLS estándar.
///
/// <para>
/// <b>Solo inserción.</b> Lo crea <see cref="ConfiguracionInboundTenant"/> en cada cambio efectivo, nunca otro código; nada lo
/// modifica. Lo borra solo la retirada de un Tenant de demostración (<c>RetiradaTenantDemoService</c>), con la identidad de
/// bootstrap: carga y marca para borrar cada fila del Tenant, historial y configuración por separado, y un único guardado
/// las ordena por la FK. La cascada de esa FK es la red si alguien borra solo la configuración, no el camino de la
/// retirada. La base lo repite: el runtime tiene <c>SELECT</c> e <c>INSERT</c>, sin <c>UPDATE</c> ni <c>DELETE</c>, y
/// tampoco puede borrar la configuración.
/// </para>
/// </summary>
public class CambioConfiguracionInbound : EntidadConTenant
{
    public const int LongitudMaximaAjuste = 30;
    public const int LongitudMaximaValor = 30;

    /// <summary>Código del ajuste del modo de alta por CIF.</summary>
    public const string CodigoAltaPorCif = "AltaPorCif";
    public const string CodigoAltaSubcontratacion = "AltaSubcontratacion";
    public const string CodigoPlazoRegistrosAcceso = "PlazoRegistrosAccesoDias";

    /// <summary>
    /// Código de <see cref="ConfiguracionInboundTenant.RechazarAutomaticamenteDocumentosNoVisualizables"/>: más corto que la
    /// propiedad porque el código cabe en <see cref="LongitudMaximaAjuste"/>. Sus valores son <see cref="ValorActivado"/> y
    /// <see cref="ValorDesactivado"/>.
    /// </summary>
    public const string CodigoRechazoNoVisualizables = "RechazoNoVisualizables";

    /// <summary>Los dos valores de un ajuste de sí o no en el historial.</summary>
    public const string ValorActivado = "Activado";
    public const string ValorDesactivado = "Desactivado";

    /// <summary>Códigos de todos los ajustes del Tenant TCE: las cadenas, las modalidades de alta, el plazo y el rechazo automático.</summary>
    public static IReadOnlyList<string> CodigosDeAjuste { get; } =
        [.. Enum.GetValues<CadenaInbound>().Select(CodigoDe), CodigoAltaPorCif, CodigoAltaSubcontratacion, CodigoPlazoRegistrosAcceso,
            CodigoRechazoNoVisualizables];

    public Guid ConfiguracionInboundTenantId { get; private set; }
    public int VersionAnterior { get; private set; }
    public int VersionNueva { get; private set; }
    public string Ajuste { get; private set; } = string.Empty;
    public string ValorAnterior { get; private set; } = string.Empty;
    public string ValorNuevo { get; private set; } = string.Empty;
    public Guid CambiadoPorUsuarioId { get; private set; }
    public DateTime CambiadoEnUtc { get; private set; }

    private CambioConfiguracionInbound()
    {
    }

    internal CambioConfiguracionInbound(
        Guid configuracionInboundTenantId, int versionAnterior, int versionNueva, string ajuste, string valorAnterior,
        string valorNuevo, Guid cambiadoPorUsuarioId, DateTime cambiadoEnUtc)
    {
        if (configuracionInboundTenantId == Guid.Empty)
            throw new ArgumentException("El cambio debe pertenecer a una configuración de Inbound.", nameof(configuracionInboundTenantId));
        if (cambiadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El cambio debe registrar quién lo hizo.", nameof(cambiadoPorUsuarioId));
        if (versionAnterior < 0 || versionNueva != versionAnterior + 1)
            throw new ArgumentException("Cada cambio sube la versión en uno.", nameof(versionNueva));
        if (!CodigosDeAjuste.Contains(ajuste))
            throw new ArgumentException("Ajuste de configuración de Inbound desconocido.", nameof(ajuste));
        if (valorAnterior == valorNuevo)
            throw new ArgumentException("Un cambio cambia el valor del ajuste.", nameof(valorNuevo));
        if (cambiadoEnUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante del cambio va en UTC.", nameof(cambiadoEnUtc));

        ConfiguracionInboundTenantId = configuracionInboundTenantId;
        VersionAnterior = versionAnterior;
        VersionNueva = versionNueva;
        Ajuste = ajuste;
        ValorAnterior = valorAnterior;
        ValorNuevo = valorNuevo;
        CambiadoPorUsuarioId = cambiadoPorUsuarioId;
        CambiadoEnUtc = cambiadoEnUtc;
    }

    /// <summary>El código de una cadena en el historial: «C-1» a «C-10», como en el plan.</summary>
    public static string CodigoDe(CadenaInbound cadena) =>
        Enum.IsDefined(cadena)
            ? $"C-{(int)cadena}"
            : throw new ArgumentOutOfRangeException(nameof(cadena), cadena, "Cadena de Inbound desconocida.");
}
