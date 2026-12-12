using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.InformacionCentro;

/// <summary>Tipo de un documento de Información del Centro (tarjetas 15 y 34; RD 171/2004, arts. 7 y 8).</summary>
public enum TipoInformacionCentro
{
    InformacionRiesgos,
    MedidasEmergencia,
    InstruccionesTitular,
}

/// <summary>Cómo acusa la Empresa contratista la versión vigente (CA-8): la firma, con nombre y cargo, o acusa su lectura.</summary>
public enum ModalidadAcuseInformacion
{
    Firmado,
    Leido,
}

/// <summary>
/// Documento de Información del Centro (B-29): lo que el Tenant TCE entrega, sobre uno de sus Centros, a las Empresas
/// contratistas con Participación vigente en un contrato de acceso de ese Centro. Su Tenant propietario es el Tenant TCE.
///
/// <para>
/// <b>Versiones.</b> El contenido vive en <see cref="VersionInformacionCentro"/>: un PDF del almacenamiento del Tenant TCE con
/// su huella SHA-256. Publicar una versión nueva sustituye la vigente y, como el acuse es por versión, reabre los acuses de
/// todas las Empresas contratistas (CA-8). Cada versión abre un plazo de <see cref="PlazoAcuseDias"/> días para el acuse
/// (D-14, 2026-11-14). Siempre hay exactamente una versión publicada: lo garantiza este agregado; el índice único parcial de
/// la tabla solo repite que no haya dos.
/// </para>
///
/// <para>
/// El acuse (<see cref="AcuseInformacionCentro"/>) no lo escribe este agregado: lo escribe el Tenant TEC mediante una función
/// <c>SECURITY DEFINER</c> que comprueba la Participación vigente. La prueba es del Tenant TCE, como en <c>EvidenciaInbound</c>.
/// </para>
/// </summary>
public class DocumentoInformacionCentro : EntidadBase
{
    public const int LongitudMaximaNombre = 200;

    /// <summary>D-14 (DECISION_LOG, 2026-11-14): plazo del nuevo acuse.</summary>
    public const int PlazoAcuseDias = 7;

    private readonly List<VersionInformacionCentro> _versiones = [];

    public Guid CentroId { get; private set; }
    public string Nombre { get; private set; } = string.Empty;
    public TipoInformacionCentro Tipo { get; private set; }
    public ModalidadAcuseInformacion Modalidad { get; private set; }
    public Guid CreadoPorUsuarioId { get; private set; }

    public IReadOnlyList<VersionInformacionCentro> Versiones => _versiones.AsReadOnly();

    /// <summary>La única versión publicada.</summary>
    public VersionInformacionCentro VersionVigente =>
        _versiones.Single(v => v.Estado == EstadoVersionInformacionCentro.Publicada);

    private DocumentoInformacionCentro()
    {
    }

    /// <summary>Añade un documento al Centro y publica su primera versión.</summary>
    /// <remarks>Se conserva <paramref name="hoy"/> por compatibilidad. El plazo se calcula al publicar, a partir de <paramref name="ahoraUtc"/>.</remarks>
    public static DocumentoInformacionCentro Publicar(
        Guid centroId,
        string nombre,
        TipoInformacionCentro tipo,
        ModalidadAcuseInformacion modalidad,
        VersionInformacionCentro.ArchivoPublicado archivo,
        Guid usuarioId,
        DateTime ahoraUtc,
        DateOnly hoy)
    {
        if (centroId == Guid.Empty)
            throw new ArgumentException("Indica el Centro del documento.", nameof(centroId));
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Indica quién publica el documento.", nameof(usuarioId));
        if (!Enum.IsDefined(tipo))
            throw new ArgumentOutOfRangeException(nameof(tipo));
        if (!Enum.IsDefined(modalidad))
            throw new ArgumentOutOfRangeException(nameof(modalidad));

        var nombreLimpio = nombre?.Trim() ?? string.Empty;
        if (nombreLimpio.Length is 0 or > LongitudMaximaNombre)
            throw new ArgumentException($"El nombre es obligatorio y no puede pasar de {LongitudMaximaNombre} caracteres.", nameof(nombre));

        var documento = new DocumentoInformacionCentro
        {
            CentroId = centroId,
            Nombre = nombreLimpio,
            Tipo = tipo,
            Modalidad = modalidad,
            CreadoPorUsuarioId = usuarioId,
            CreadoEnUtc = ahoraUtc,
        };
        documento._versiones.Add(VersionInformacionCentro.Crear(
            documento.Id, 1, archivo, cambio: null, usuarioId, ahoraUtc));
        return documento;
    }

    /// <summary>
    /// Publica una versión nueva: la vigente pasa a sustituida y los acuses de todas las Empresas contratistas se reabren,
    /// porque el acuse es de una versión. Exige decir qué cambió (tarjeta 15, historial de versiones).
    /// </summary>
    /// <remarks>Se conserva <paramref name="hoy"/> por compatibilidad. El plazo se calcula al publicar, a partir de <paramref name="ahoraUtc"/>.</remarks>
    public VersionInformacionCentro PublicarVersion(
        VersionInformacionCentro.ArchivoPublicado archivo, string cambio, Guid usuarioId, DateTime ahoraUtc, DateOnly hoy)
    {
        if (EstaEliminado)
            throw new InvalidOperationException("El documento está eliminado.");
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Indica quién publica la versión.", nameof(usuarioId));
        if (string.IsNullOrWhiteSpace(cambio))
            throw new ArgumentException("Indica qué cambia en la versión nueva.", nameof(cambio));

        var vigente = VersionVigente;
        var nueva = VersionInformacionCentro.Crear(
            Id, vigente.Numero + 1, archivo, cambio, usuarioId, ahoraUtc);
        vigente.Sustituir(ahoraUtc);
        _versiones.Add(nueva);
        RenovarVersion();
        return nueva;
    }
}
