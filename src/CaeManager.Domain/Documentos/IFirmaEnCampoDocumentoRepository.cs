namespace CaeManager.Domain.Documentos;

public interface IFirmaEnCampoDocumentoRepository
{
    void Agregar(FirmaEnCampoDocumento firma);

    /// <summary>
    /// Pregunta a la base, no al contexto, si la firma con este Id está guardada en el Tenant propietario. Sin Tenant
    /// propietario resuelto no se puede comprobar y responde que sí: quien decide con esto si borra un archivo no lo borra.
    /// </summary>
    Task<bool> PodriaExistirAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FirmaEnCampoDocumento>> ObtenerPorDocumentoAsync(
        Guid documentoId, CancellationToken cancellationToken = default);
}
