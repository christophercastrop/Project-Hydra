using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Web.Tests;

/// <summary>Doble de páginas en imagen que responde página a página, fuera del hilo que pregunta, como el proceso aparte.</summary>
internal abstract class RasterizadorPorPaginas : IRasterizadorPaginasPdfService
{
    public Task<IReadOnlyList<Result<byte[]>>> RasterizarAsync(
        byte[] contenidoPdf, IReadOnlyList<int> indicesPagina, int? anchoPixeles = null, CancellationToken cancellationToken = default)
    {
        return Bloquea(anchoPixeles) ? Task.Run(Todas, CancellationToken.None) : Task.FromResult(Todas());

        IReadOnlyList<Result<byte[]>> Todas() => [.. indicesPagina.Select(indice => Pagina(indice, anchoPixeles))];
    }

    protected abstract Result<byte[]> Pagina(int indicePagina, int? anchoPixeles);

    protected virtual bool Bloquea(int? anchoPixeles) => false;
}
