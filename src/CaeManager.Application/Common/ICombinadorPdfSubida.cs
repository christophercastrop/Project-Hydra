namespace CaeManager.Application.Common;

/// <summary>
/// Combina en un proceso aparte. El peso incluye los PDF de Word ya convertidos y las imágenes
/// aún comprimidas. Pide las entradas en orden y avisa una sola vez del origen al terminar
/// (índice del fallo o null si terminó de importar). Nunca devuelve resultados parciales.
/// </summary>
public interface ICombinadorPdfSubida
{
    Task<byte[]> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken);
}
