using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary>
/// <see cref="IRasterizadorPaginasPdfService"/> del proceso web: convierte en el proceso aparte, con
/// <see cref="PdfToPngRasterizadorPaginasPdfService"/>.
/// </summary>
public sealed class RasterizadorPaginasPdfEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IRasterizadorPaginasPdfService
{
    public async Task<IReadOnlyList<Result<byte[]>>> RasterizarAsync(byte[] contenidoPdf, IReadOnlyList<int> indicesPagina, int? anchoPixeles,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(indicesPagina.Count);
        // El proceso no convertiría más de una vuelta: el resto se vuelve a pedir.
        var pedidas = indicesPagina.Take(ProtocoloLecturaPdf.MaximoPaginas).ToList();
        var paginas = await lector.RasterizarAsync(contenidoPdf, pedidas, anchoPixeles, cancellationToken);
        return paginas.EsExitoso ? paginas.Valor : [Result.Fallo<byte[]>(paginas.Error)];
    }
}
