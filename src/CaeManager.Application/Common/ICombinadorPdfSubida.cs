namespace CaeManager.Application.Common;

/// <summary>
/// Abre los PDF de una subida en un proceso aparte. Pide cada entrada por posición, en orden,
/// solo cuando ha incorporado la anterior. Nunca recibe nombres ni devuelve resultados parciales.
/// </summary>
public interface ICombinadorPdfSubida
{
    Task<byte[]> CombinarAsync(int cantidad, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken);
}
