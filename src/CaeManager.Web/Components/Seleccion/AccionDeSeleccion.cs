namespace CaeManager.Web.Components.Seleccion;

/// <summary>El listado en el que se marcaron las filas.</summary>
public enum ListadoConSeleccion
{
    Trabajadores = 1,
    Empresas = 2,
    Centros = 3,
    ClientesEmpresariales = 4,
}

/// <summary>
/// Punto de extensión de la barra de selección de un listado (ADR-013, mecanismo 10): el módulo que sabe hacer algo con las filas
/// marcadas registra por DI el rótulo del botón y el componente que lo hace. La página lo usa por <see cref="AccionDeListado"/>
/// y no conoce ningún tipo del módulo; sin registro no hay botón.
/// </summary>
/// <param name="Componente">
/// Componente Blazor que implementa <see cref="IAccionDeSeleccion"/> y recibe los parámetros <c>Listado</c>
/// (<see cref="ListadoConSeleccion"/>) y <c>OnTerminada</c> (<c>EventCallback&lt;IReadOnlyCollection&lt;Guid&gt;&gt;</c>: las filas que hay que soltar).
/// </param>
/// <param name="Rotulo">El texto del botón, en el idioma de quien mira.</param>
public sealed record AccionDeSeleccion(Type Componente, Func<string> Rotulo);

/// <summary>Lo que la página le pide al componente registrado.</summary>
public interface IAccionDeSeleccion
{
    /// <summary>Mientras prepara lo que va a mostrar: el botón de la página se muestra cargando.</summary>
    bool Preparando { get; }

    /// <param name="seleccionados">La selección viva de la página.</param>
    /// <param name="sigueVigente">Falso si la lista se ha recargado desde que se pulsó el botón.</param>
    Task AbrirAsync(IReadOnlyCollection<Guid> seleccionados, Func<bool> sigueVigente);
}
