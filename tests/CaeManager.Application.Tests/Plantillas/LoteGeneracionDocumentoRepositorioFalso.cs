using CaeManager.Domain.Plantillas;

namespace CaeManager.Application.Tests.Plantillas;

public class LoteGeneracionDocumentoRepositorioFalso : ILoteGeneracionDocumentoRepository
{
    public List<LoteGeneracionDocumento> Lista { get; } = [];

    public void Agregar(LoteGeneracionDocumento lote) => Lista.Add(lote);

    public Task<LoteGeneracionDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Lista.FirstOrDefault(l => l.Id == id));

    public int Bloqueos { get; private set; }

    // Lo que otro circuito confirma mientras este espera el bloqueo del lote.
    public Action? MientrasEsperaElBloqueo { get; set; }

    public Task<LoteGeneracionDocumento?> BloquearYObtenerActualAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Bloqueos++;
        MientrasEsperaElBloqueo?.Invoke();
        return ObtenerPorIdAsync(id, cancellationToken);
    }
}

public class ItemGeneracionDocumentoRepositorioFalso : IItemGeneracionDocumentoRepository
{
    public List<ItemGeneracionDocumento> Lista { get; } = [];

    public void Agregar(ItemGeneracionDocumento item) => Lista.Add(item);

    public Task<ItemGeneracionDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Lista.FirstOrDefault(i => i.Id == id));

    public Task<ItemGeneracionDocumento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerPorIdAsync(id, cancellationToken);
}
