using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests;

/// <summary>El 23 de diciembre en Madrid, todavía día 22 en UTC. El instante es inmutable.</summary>
internal static class RelojDePrueba
{
    public static TimeProvider Fijo { get; } = new RelojFijo();

    public static IDisposable FijarDia() => DiaDeNegocio.FijarRelojEnEsteFlujo(Fijo);

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 22, 23, 30, 0, TimeSpan.Zero);
    }
}
