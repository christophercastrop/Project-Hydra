using CaeManager.Web.Components.Layout;

namespace CaeManager.Web.Tests;

internal sealed class LineaContratosDePrueba(bool retirada = false) : ILineaInboundVigente
{
    public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> ConfiguracionRetiradaAsync(CancellationToken cancellationToken = default) => Task.FromResult(retirada);
}
