using CaeManager.Application.Common;

namespace CaeManager.IntegrationTests;

/// <summary>
/// <see cref="MemoriasDeAutorizacion"/> para las lecturas que vuelven a decidir si Comunicaciones se acota a solo Inbound. Por
/// defecto no la acota; la prueba que lo mida pasa el <see cref="CriterioDeOutbound"/> real y el papel que lo consulta.
/// </summary>
public static class MemoriasDePrueba
{
    public static MemoriasDeAutorizacion Crear(ICriterioDeOutbound? criterio = null, PapelActivo papel = PapelActivo.SinPapel) =>
        new(new InvalidadorAlcanceInerte(), [], new CurrentUserServiceFalso(papel: papel), criterio ?? new SinAcotar());

    private sealed class SinAcotar : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}