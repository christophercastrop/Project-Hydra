namespace CaeManager.Domain.Documentos;

public interface IRevisionIaDocumentoRepository
{
    /// <summary>La revisión, releída de la base si el contexto ya la rastreaba: decide lo que se lee ahora, no lo que leyó antes este circuito.</summary>
    Task<RevisionIaDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(RevisionIaDocumento revision);
}
