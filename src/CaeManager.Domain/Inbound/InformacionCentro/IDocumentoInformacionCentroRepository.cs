namespace CaeManager.Domain.Inbound.InformacionCentro;

/// <summary>
/// Escritura de la Información del Centro del Tenant TCE, su Tenant propietario. Sin borrado físico: el runtime no tiene
/// DELETE sobre las tablas, y una versión publicada no cambia (solo pasa a sustituida al publicar otra).
/// </summary>
public interface IDocumentoInformacionCentroRepository
{
    /// <summary>El documento con todas sus versiones, o null si no existe o está eliminado.</summary>
    Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(DocumentoInformacionCentro documento);
}
