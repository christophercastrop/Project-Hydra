namespace CaeManager.Web.Features.BusquedaGlobal;

/// <summary>
/// Punto de extensión de la paleta (Ctrl/Cmd+K): busca Trabajadores de Empresas contratistas con acceso a los Centros de quien
/// busca. Lo declara la paleta y lo registra el módulo que tiene esos datos, para que la paleta no dependa de él; sin
/// implementación registrada no hay grupo. La implementación decide el alcance: devuelve solo lo que quien busca puede ver hoy.
/// </summary>
public interface IBuscadorTrabajadoresConAcceso
{
    Task<TrabajadoresConAccesoEncontrados> BuscarAsync(string termino, CancellationToken cancellationToken);
}

/// <param name="HayMas">Hay más coincidencias de las que se enseñan.</param>
public sealed record TrabajadoresConAccesoEncontrados(IReadOnlyList<TrabajadorConAccesoEncontrado> Trabajadores, bool HayMas)
{
    /// <summary>Había demasiadas coincidencias para mirarlas todas: puede faltar alguien, también sin ninguna fila.</summary>
    public bool Incompleta { get; init; }

    /// <summary>Se escribió un documento de identidad y el perfil de quien busca solo permite buscar por nombre.</summary>
    public bool SoloPorNombre { get; init; }

    public static TrabajadoresConAccesoEncontrados Ninguno { get; } = new([], false);
}

/// <summary>Una fila por Trabajador y Centro. No lleva documento de identidad, requisito, causa ni fecha.</summary>
/// <param name="Estado">Si es apto para el acceso, con el mismo rótulo que enseña la ficha del Centro.</param>
public sealed record TrabajadorConAccesoEncontrado(
    Guid TrabajadorId, Guid CentroId, string Nombre, string EmpresaContratista, string Centro, string Estado);
