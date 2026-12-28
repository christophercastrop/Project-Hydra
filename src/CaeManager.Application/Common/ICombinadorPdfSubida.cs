namespace CaeManager.Application.Common;

/// <summary>
/// Combina en un proceso aparte. El peso incluye los PDF de Word ya convertidos y las imágenes
/// aún comprimidas. Pide las entradas en orden y avisa una sola vez del origen al terminar
/// (índice del fallo o null si terminó de importar). Nunca devuelve resultados parciales.
/// El PDF combinado es un documento nuevo que no conserva firmas digitales: por eso dice, por cada entrada, si llevaba una y,
/// si la entrada es una sola, si se puede guardar tal como llegó en vez del combinado.
/// </summary>
public interface ICombinadorPdfSubida
{
    Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken);
}

/// <summary>
/// Un PDF de la subida dice tener más páginas de las que se encuentran. No se adjunta: el combinado solo declararía las que
/// hay, y quien lo leyera después lo tomaría por el documento entero.
/// </summary>
public sealed class PdfConPaginasPerdidasException(int entrada) : Exception("Al PDF le faltan páginas.")
{
    /// <summary>Qué archivo de la subida es, en el orden en que se pidieron.</summary>
    public int Entrada { get; } = entrada;
}

/// <summary>
/// Si un archivo de la subida lleva una firma digital. Se mira en su estructura; solo <see cref="ConFirmaQueSeConserva"/>
/// supone haberla comprobado, y nunca dice que el firmante sea de confianza: eso lo dice <see cref="IVerificadorFirmaPdfService"/>.
/// </summary>
public enum FirmaEnArchivoSubido
{
    SinFirma,
    /// <summary>La lleva, y el PDF que se guarda no la conserva: hay varios archivos o no cumple lo que pide <see cref="ConFirmaQueSeConserva"/>.</summary>
    ConFirma,

    /// <summary>El archivo se admite, pero no se ha podido recorrer entero.</summary>
    NoSeSabe,

    /// <summary>
    /// Es el único archivo, todas sus firmas son íntegras, una cubre el archivo entero y no lleva contenido activo: se guarda
    /// con los bytes que llegaron.
    /// </summary>
    ConFirmaQueSeConserva,
}

/// <param name="Firmas">Una por entrada, en el orden en que se pidieron.</param>
public sealed record PdfCombinado(byte[] Contenido, IReadOnlyList<FirmaEnArchivoSubido> Firmas);
