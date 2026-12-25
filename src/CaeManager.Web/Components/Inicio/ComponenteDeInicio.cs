namespace CaeManager.Web.Components.Inicio;

/// <summary>
/// Punto de extensión del Inicio (ADR-013, opción a; decisión de Chris del 2026-12-05): un módulo registra por DI un
/// componente que el Inicio pinta con <c>DynamicComponent</c>, sin que el Núcleo ni el Inicio conozcan ningún tipo del
/// módulo. En cada posición el Inicio los pinta de menor a mayor <paramref name="Orden"/>.
/// </summary>
/// <remarks>
/// Un componente embebido no pasa por el <c>[Authorize]</c> de la página: decide por sí mismo, con su propia Query, si pinta
/// algo y para quién (un usuario sin autoridad no ve nada), y no recibe parámetros. Si tiene trabajo que la cola del Inicio no
/// cuenta, lo declara en <see cref="PendientesDeInicio"/>, que le llega en cascada. Si lanza,
/// <see cref="ComponentesDeInicio"/> lo contiene y el resto del Inicio sigue pintado.
/// </remarks>
/// <param name="Componente">Tipo de un componente Blazor sin parámetros obligatorios.</param>
/// <param name="Orden">Posición entre los componentes registrados; a igual orden, el de registro.</param>
public sealed record ComponenteDeInicio(Type Componente, int Orden)
{
    /// <summary>Se muestra bajo la cabecera. Por defecto se muestra al final del Inicio.</summary>
    public bool AntesDelPanel { get; init; }
}
