using CaeManager.Application.Common;

namespace CaeManager.Application.Tests;

/// <summary><see cref="MemoriasDeAutorizacion"/> para los handlers que vuelven a autorizar antes de enviar.</summary>
public static class MemoriasDePrueba
{
    /// <param name="cierraPorSoloInbound">Lo que responde el Producto Contratado del Tenant activo cada vez que se pregunta; por defecto, no acota.</param>
    public static MemoriasDeAutorizacion Crear(
        IInvalidadorAlcance? invalidador = null, IEnumerable<IMemoPorContexto>? memos = null, Func<bool>? cierraPorSoloInbound = null) =>
        new(invalidador ?? new InvalidadorAlcanceInerte(), memos ?? [], new CurrentUserServiceFalso(), new Criterio(cierraPorSoloInbound));

    private sealed class Criterio(Func<bool>? cierra) : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) =>
            Task.FromResult(cierra?.Invoke() != true);

        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) =>
            Task.FromResult(cierra?.Invoke() == true);
    }
}