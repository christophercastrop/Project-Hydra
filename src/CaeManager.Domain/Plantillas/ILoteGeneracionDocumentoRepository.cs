namespace CaeManager.Domain.Plantillas;

public interface ILoteGeneracionDocumentoRepository
{
    void Agregar(LoteGeneracionDocumento lote);

    Task<LoteGeneracionDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Bloquea el lote hasta que acabe la transacción abierta y lo devuelve con lo confirmado, aunque el contexto ya lo
    /// tuviera leído. Quien procesa un ítem lo pide antes de generar: dos circuitos con el mismo lote abierto pasan de uno
    /// en uno. Null si no se pudo bloquear.
    /// </summary>
    Task<LoteGeneracionDocumento?> BloquearYObtenerActualAsync(Guid id, CancellationToken cancellationToken = default);
}
