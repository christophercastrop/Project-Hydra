namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Punto de extensión del marco para lo que un módulo enseña al entrar, en cualquier página (por ejemplo, una ventana). El
/// módulo lo registra por DI y <see cref="ComponentesDeEntrada"/> lo monta una vez por circuito, sin que el Núcleo conozca
/// ningún tipo del módulo. Mismo mecanismo que <c>ComponenteDeInicio</c>, que solo vale para el Inicio.
/// </summary>
/// <remarks>No pasa por el <c>[Authorize]</c> de ninguna página: el componente decide con su propia Query si pinta algo y para quién.</remarks>
/// <param name="Componente">Tipo de un componente Blazor sin parámetros obligatorios.</param>
public sealed record ComponenteDeEntrada(Type Componente);
