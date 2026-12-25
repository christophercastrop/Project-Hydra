namespace CaeManager.Application.Common;

/// <summary>
/// Combina en un proceso aparte. El peso incluye los PDF de Word ya convertidos y las imágenes
/// aún comprimidas. Pide las entradas en orden y avisa una sola vez del origen al terminar
/// (índice del fallo o null si terminó de importar). Nunca devuelve resultados parciales.
/// El PDF combinado es un documento nuevo que no conserva firmas digitales: por eso dice, por cada entrada, si llevaba una.
/// </summary>
public interface ICombinadorPdfSubida
{
    Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken);
}

/// <summary>Si un archivo de la subida lleva una firma digital. Solo mira su estructura: no la valida.</summary>
public enum FirmaEnArchivoSubido
{
    SinFirma,
    ConFirma,

    /// <summary>El archivo se admite, pero no se ha podido recorrer entero.</summary>
    NoSeSabe,
}

/// <param name="Firmas">Una por entrada, en el orden en que se pidieron.</param>
public sealed record PdfCombinado(byte[] Contenido, IReadOnlyList<FirmaEnArchivoSubido> Firmas);
