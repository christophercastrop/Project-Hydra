using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests.DocumentosIa;

/// <summary>
/// Devuelve como mucho <paramref name="porVuelta"/> páginas de las que se le piden, como el de verdad cuando pesan.
/// <see cref="VecesLlamado"/> cuenta páginas convertidas, no peticiones, y <see cref="UltimosIndicesRasterizados"/> las
/// acumula en orden: con eso se afirma qué páginas se convirtieron y que ninguna se convirtió dos veces.
/// </summary>
public class RasterizadorPaginasFalso(bool fallido = false, int porVuelta = int.MaxValue) : IRasterizadorPaginasPdfService
{
    private readonly List<int> _indices = [];

    /// <summary>Índices de página que, la primera vez que encabezan una petición, no encuentran turno.</summary>
    public HashSet<int> SinTurnoLaPrimeraVez { get; } = [];

    /// <summary>Con valor, desde esta página no vuelve a haber turno.</summary>
    public int? SinTurnoDesde { get; init; }

    /// <summary>Con valor, convertir esta página agota el proceso.</summary>
    public int? AgotaElProceso { get; init; }

    public int VecesLlamado { get; private set; }
    public IReadOnlyList<int> UltimosIndicesRasterizados => _indices;

    public Task<IReadOnlyList<Result<byte[]>>> RasterizarAsync(
        byte[] contenidoPdf, IReadOnlyList<int> indicesPagina, int? anchoPixeles = null, CancellationToken cancellationToken = default)
    {
        if (SinTurnoLaPrimeraVez.Remove(indicesPagina[0]) || indicesPagina[0] >= SinTurnoDesde)
            throw new PresupuestoMemoriaAgotadoException();

        // Como el de verdad: si el proceso muere se pierde la vuelta entera, y con ella las páginas que ya llevara.
        var vuelta = indicesPagina.Take(porVuelta).ToList();
        return Task.FromResult<IReadOnlyList<Result<byte[]>>>(AgotaElProceso is { } fatal && vuelta.Contains(fatal)
            ? [Result.Fallo<byte[]>(Error.Crear(ErroresLecturaPdf.LimiteSuperado, "error de prueba"))]
            : [.. vuelta.Select(Rasterizar)]);
    }

    private Result<byte[]> Rasterizar(int indicePagina)
    {
        VecesLlamado++;
        _indices.Add(indicePagina);

        if (fallido)
            return Result.Fallo<byte[]>(Error.Crear("Rasterizador.FalloConversion", "error de prueba"));

        return Result.Exito(new byte[] { 0x89, 0x50 });
    }
}
