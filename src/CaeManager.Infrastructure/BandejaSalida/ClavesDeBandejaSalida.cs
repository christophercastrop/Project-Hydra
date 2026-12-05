using CaeManager.Application.BandejaSalida;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.BandejaSalida;

/// <summary>
/// Lee las claves ya registradas por el <see cref="CaeManagerDbContext"/> del scope: el filtro global de EF y la RLS dejan solo
/// las del Tenant propietario del contexto (el del <c>AmbitoTenantExplicito</c> del servicio de fondo). Sin
/// <c>IgnoreQueryFilters</c> ni SQL crudo.
/// </summary>
public sealed class ClavesDeBandejaSalida(CaeManagerDbContext dbContext) : IClavesDeBandejaSalida
{
    /// <summary>Claves por consulta: acota el tamaño del <c>IN (...)</c>.</summary>
    private const int ClavesPorConsulta = 500;

    public async Task<IReadOnlySet<string>> YaRegistradasAsync(
        string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken)
    {
        var existentes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lote in claves.Chunk(ClavesPorConsulta))
        {
            var encontradas = await dbContext.EventosBandejaSalida.AsNoTracking()
                .Where(e => e.Tipo == tipo && lote.Contains(e.ClaveIdempotencia))
                .Select(e => e.ClaveIdempotencia)
                .ToListAsync(cancellationToken);
            existentes.UnionWith(encontradas);
        }

        return existentes;
    }
}
