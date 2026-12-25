namespace CaeManager.Domain.Plantillas;

public interface IItemGeneracionDocumentoRepository
{
    void Agregar(ItemGeneracionDocumento item);

    Task<ItemGeneracionDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>El ítem con lo confirmado en la base, aunque el contexto ya lo tuviera leído.</summary>
    Task<ItemGeneracionDocumento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default);
}
