namespace CaeManager.Domain.Plantillas;

public interface IPlantillaDocumentoVersionRepository
{
    void Agregar(PlantillaDocumentoVersion version);

    /// <summary>Incluye <see cref="PlantillaDocumentoVersion.Elementos"/> — es lo que necesita el editor visual y <c>EstablecerElementos</c>.</summary>
    Task<PlantillaDocumentoVersion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlantillaDocumentoVersion>> ObtenerPorPlantillaAsync(
        Guid plantillaDocumentoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pregunta a la base, no al contexto, si la versión con este Id está guardada en el Tenant propietario. Sin Tenant
    /// propietario resuelto no se puede comprobar y responde que sí: quien decide con esto si borra un archivo no lo borra.
    /// </summary>
    Task<bool> PodriaExistirAsync(Guid id, CancellationToken cancellationToken = default);
}
