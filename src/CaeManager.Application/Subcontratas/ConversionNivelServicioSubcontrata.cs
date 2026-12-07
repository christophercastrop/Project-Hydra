using CaeManager.Domain.Subcontratas;

namespace CaeManager.Application.Subcontratas;

internal static class ConversionNivelServicioSubcontrata
{
    /// <summary>
    /// Reconoce solo el nombre exacto de un miembro definido, como el filtro del listado que compara el texto persistido.
    /// Los números, las variantes de mayúsculas y las listas con comas se proyectan como Gestionada, el valor por defecto de ADR-005.
    /// </summary>
    public static NivelServicioSubcontrata DesdeTextoPersistido(string texto)
    {
        return Enum.TryParse<NivelServicioSubcontrata>(texto, out var nivel)
            && Enum.IsDefined(nivel) && nivel.ToString() == texto
            ? nivel
            : NivelServicioSubcontrata.Gestionada;
    }
}
