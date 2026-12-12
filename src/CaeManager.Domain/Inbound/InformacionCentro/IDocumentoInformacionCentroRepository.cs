namespace CaeManager.Domain.Inbound.InformacionCentro;

/// <summary>
/// Escritura de la Información del Centro del Tenant TCE, su Tenant propietario. Sin borrado físico: el runtime no tiene
/// DELETE sobre las tablas, y una versión publicada no cambia (solo pasa a sustituida al publicar otra).
/// </summary>
public interface IDocumentoInformacionCentroRepository
{
    /// <summary>
    /// El documento con todas sus versiones tal como están en la base, o null si no existe o está eliminado. Si el contexto
    /// (uno por circuito en Blazor Server) ya tenía rastreado el documento o alguna de sus versiones, las relee: una vigente
    /// rastreada de antes de otra publicación seguiría publicada junto a la nueva (revisión Codex de la #543).
    /// </summary>
    Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si la versión está guardada en la base, leído allí y no en lo que el contexto tenga rastreado; null si la conexión no
    /// ve el Centro <paramref name="centroId"/> de la publicación, que existe: bajo RLS, una conexión sin contexto firmado no
    /// ve ninguna fila, y «no la veo» no es «no está». Lo usa la compensación de un alta que falló: con la estrategia de
    /// reintentos, un COMMIT confirmado cuya respuesta se perdió llega como un fallo del reintento, y el PDF de esa versión no
    /// se puede borrar.
    /// </summary>
    Task<bool?> VersionGuardadaAsync(Guid versionId, Guid centroId, CancellationToken cancellationToken = default);

    void Agregar(DocumentoInformacionCentro documento);
}
