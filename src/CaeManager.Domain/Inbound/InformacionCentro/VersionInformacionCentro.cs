using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.InformacionCentro;

public enum EstadoVersionInformacionCentro
{
    Publicada,
    Sustituida,
}

/// <summary>
/// Una versión publicada de un <see cref="DocumentoInformacionCentro"/>: el PDF en el almacenamiento del Tenant TCE, su huella
/// SHA-256, qué cambió respecto de la anterior y el plazo del acuse. Solo se crea desde el documento.
/// </summary>
public class VersionInformacionCentro : EntidadConTenant
{
    public const int LongitudMaximaArchivoUrl = 500;
    public const int LongitudMaximaNombreArchivo = 255;
    public const int LongitudHuellaSha256 = 64;
    public const int LongitudMaximaCambio = 1000;

    /// <summary>El PDF ya guardado en el almacenamiento del Tenant TCE, con su nombre original y su huella.</summary>
    public sealed record ArchivoPublicado(string ArchivoUrl, string NombreArchivo, string HuellaSha256);

    public Guid DocumentoId { get; private set; }
    public int Numero { get; private set; }
    public EstadoVersionInformacionCentro Estado { get; private set; }
    public string ArchivoUrl { get; private set; } = string.Empty;
    public string NombreArchivo { get; private set; } = string.Empty;
    public string HuellaSha256 { get; private set; } = string.Empty;

    /// <summary>Qué cambió respecto de la versión anterior. Null en la primera.</summary>
    public string? Cambio { get; private set; }

    public Guid PublicadaPorUsuarioId { get; private set; }
    public DateTime PublicadaEnUtc { get; private set; }

    /// <summary>Último día del plazo del acuse de esta versión (D-14).</summary>
    public DateOnly PlazoAcuseHasta { get; private set; }

    public DateTime? SustituidaEnUtc { get; private set; }

    private VersionInformacionCentro()
    {
    }

    internal static VersionInformacionCentro Crear(
        Guid documentoId, int numero, ArchivoPublicado archivo, string? cambio, Guid usuarioId, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(archivo);
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La publicación debe estar en UTC.", nameof(ahoraUtc));
        if (string.IsNullOrWhiteSpace(archivo.ArchivoUrl) || archivo.ArchivoUrl.Length > LongitudMaximaArchivoUrl)
            throw new ArgumentException("La referencia del archivo es obligatoria.", nameof(archivo));
        var nombreArchivo = archivo.NombreArchivo?.Trim() ?? string.Empty;
        if (nombreArchivo.Length is 0 or > LongitudMaximaNombreArchivo)
            throw new ArgumentException("El nombre del archivo es obligatorio.", nameof(archivo));
        if (!EsHuellaSha256(archivo.HuellaSha256))
            throw new ArgumentException("La huella debe ser un SHA-256 en hexadecimal minúsculo.", nameof(archivo));

        var cambioLimpio = string.IsNullOrWhiteSpace(cambio) ? null : cambio.Trim();
        if (cambioLimpio is { Length: > LongitudMaximaCambio })
            throw new ArgumentException($"Lo que cambia no puede pasar de {LongitudMaximaCambio} caracteres.", nameof(cambio));

        return new VersionInformacionCentro
        {
            DocumentoId = documentoId,
            Numero = numero,
            Estado = EstadoVersionInformacionCentro.Publicada,
            ArchivoUrl = archivo.ArchivoUrl,
            NombreArchivo = nombreArchivo,
            HuellaSha256 = archivo.HuellaSha256,
            Cambio = cambioLimpio,
            PublicadaPorUsuarioId = usuarioId,
            PublicadaEnUtc = ahoraUtc,
            PlazoAcuseHasta = DiaDeNegocio.De(ahoraUtc).AddDays(DocumentoInformacionCentro.PlazoAcuseDias),
        };
    }

    internal void Sustituir(DateTime ahoraUtc)
    {
        if (Estado != EstadoVersionInformacionCentro.Publicada)
            throw new InvalidOperationException("Solo se sustituye la versión publicada.");
        if (ahoraUtc < PublicadaEnUtc)
            throw new ArgumentException("La sustitución no puede ser anterior a la publicación.", nameof(ahoraUtc));

        Estado = EstadoVersionInformacionCentro.Sustituida;
        SustituidaEnUtc = ahoraUtc;
    }

    private static bool EsHuellaSha256(string? huella) =>
        huella is { Length: LongitudHuellaSha256 } && huella.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
