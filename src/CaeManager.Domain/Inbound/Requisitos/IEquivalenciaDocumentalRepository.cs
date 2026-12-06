namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Equivalencias entre documentos del Tenant actual (IN-07). Sin <c>Eliminar</c>: una equivalencia se retira, no se borra, y
/// el runtime solo tiene INSERT y UPDATE de <c>Activa</c> y <c>Version</c> sobre la tabla.
/// </summary>
public interface IEquivalenciaDocumentalRepository
{
    /// <summary>La equivalencia del Tenant actual, con tracking y releída de la base aunque el contexto ya la rastreara.</summary>
    Task<EquivalenciaDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Si ya hay una equivalencia activa del Tenant actual de ese tipo de documento para ese requisito.</summary>
    Task<bool> ExisteActivaAsync(Guid tipoDocumentoId, Guid requisitoId, CancellationToken cancellationToken = default);

    void Agregar(EquivalenciaDocumental equivalencia);

    /// <summary>
    /// Guarda el alta. Devuelve <c>false</c>, sin guardar nada, si el índice único de una activa por tipo y requisito la
    /// rechaza porque otra alta se cruzó entre la comprobación y el guardado; cualquier otro error se propaga.
    /// </summary>
    Task<bool> GuardarAltaAsync(CancellationToken cancellationToken = default);
}
