using CaeManager.Application.Common;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Trabajadores;

/// <summary>
/// La búsqueda de Trabajadores por texto, la misma en el listado y en el buscador global (Ctrl/Cmd+K).
/// Solo filtra: el alcance de cartera y el Tenant los aplica quien consulta.
/// </summary>
public static class BusquedaDeTrabajadores
{
    /// <summary>
    /// Trabajadores cuyo nombre completo contiene todas las palabras de <paramref name="termino"/>
    /// (<see cref="TextoDeBusqueda.Palabras"/>), cada una en el nombre o en los apellidos y en cualquier orden:
    /// «maria lopez» y «lopez maria» encuentran a «María López». Un término sin palabras no filtra.
    ///
    /// Se compara cada columna por su lado, sin unirlas, que es como están hechos sus índices de búsqueda.
    /// </summary>
    /// <param name="trabajadores">Consulta de partida, que el filtro solo estrecha.</param>
    /// <param name="termino">Lo que ha escrito la persona. Los comodines son texto.</param>
    /// <param name="conAlias">También vale que el alias contenga el término entero.</param>
    /// <param name="conDocumento">
    /// También vale que el documento de identidad contenga el término entero. Solo para quien puede leerlo.
    /// </param>
    public static IQueryable<Trabajador> QueCoincidenCon(
        this IQueryable<Trabajador> trabajadores, string termino, bool conAlias, bool conDocumento)
    {
        // «Todas las palabras, o el alias, o el documento», repartido palabra a palabra: (A y B) o C = (A o C) y (B o C).
        foreach (var palabra in TextoDeBusqueda.Palabras(termino))
        {
            trabajadores = trabajadores.Where(t =>
                TextoDeBusqueda.Contiene(t.Nombre, palabra) ||
                TextoDeBusqueda.Contiene(t.Apellidos, palabra) ||
                (conDocumento && TextoDeBusqueda.Contiene(t.Dni, termino)) ||
                (conAlias && t.Alias != null && TextoDeBusqueda.Contiene(t.Alias, termino)));
        }

        return trabajadores;
    }
}