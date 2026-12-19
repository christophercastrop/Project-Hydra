using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

/// <summary>Una revisión inmutable de las incompatibilidades definidas por el Tenant TCE para un Centro.</summary>
public sealed class MatrizConcurrenciaCentro : EntidadConTenant
{
    public const int MaximoPares = 500;
    public Guid CentroId { get; private set; }
    public int Revision { get; private set; }
    public Guid? AnteriorId { get; private set; }
    public Guid ConfiguradaPorUsuarioId { get; private set; }
    public DateTime ConfiguradaEnUtc { get; private set; }
    private Guid[] _actividadesPorPares = [];
    public Guid[] ActividadesPorPares { get => _actividadesPorPares.ToArray(); private set => _actividadesPorPares = value; }

    private MatrizConcurrenciaCentro() { }

    public static MatrizConcurrenciaCentro Configurar(Guid centroId, MatrizConcurrenciaCentro? anterior,
        IReadOnlyList<ParActividades> reglas, Guid actor, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(reglas);
        if (centroId == Guid.Empty || actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc ||
            anterior is not null && (anterior.CentroId != centroId || anterior.ConfiguradaEnUtc > ahoraUtc))
            throw new ArgumentException("Revisa el Centro, la revisión anterior y la fecha de configuración.");
        if (reglas.Count > MaximoPares || reglas.Any(p => p.Primera == Guid.Empty || p.Segunda == Guid.Empty))
            throw new ArgumentException("La matriz admite hasta 500 pares de Actividades identificadas.", nameof(reglas));
        var valores = reglas.Select(p => p.Normalizado()).Distinct().OrderBy(p => p.Primera).ThenBy(p => p.Segunda)
            .SelectMany(p => new[] { p.Primera, p.Segunda }).ToArray();
        if (anterior is null && valores.Length == 0 || anterior is not null && anterior._actividadesPorPares.SequenceEqual(valores))
            throw new InvalidOperationException("La matriz no ha cambiado.");

        return new()
        {
            CentroId = centroId,
            Revision = checked((anterior?.Revision ?? 0) + 1),
            AnteriorId = anterior?.Id,
            ConfiguradaPorUsuarioId = actor,
            ConfiguradaEnUtc = ahoraUtc,
            _actividadesPorPares = valores
        };
    }

    // Los pares históricos pueden mantenerse aunque una de sus Actividades se haya retirado del catálogo.
    public static Guid[] ActividadesDeParesNuevos(MatrizConcurrenciaCentro? anterior, IEnumerable<ParActividades> reglas) =>
        reglas.Select(p => p.Normalizado()).Except(anterior?.Pares() ?? [])
            .SelectMany(p => new[] { p.Primera, p.Segunda }).Distinct().ToArray();

    public IReadOnlyList<ParActividades> Pares()
    {
        var salida = new ParActividades[_actividadesPorPares.Length / 2];
        for (var i = 0; i < salida.Length; i++)
            salida[i] = new(_actividadesPorPares[2 * i], _actividadesPorPares[2 * i + 1]);
        return salida;
    }
}
