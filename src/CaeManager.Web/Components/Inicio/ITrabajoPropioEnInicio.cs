namespace CaeManager.Web.Components.Inicio;

/// <summary>
/// Punto de extensión del Núcleo, pareja de <see cref="ComponenteDeInicio"/>: un módulo dice si quien mira ya tiene en el
/// Inicio un trabajo suyo que no depende de la cartera. Con trabajo propio, el Inicio no le dice que no tiene cartera ni
/// que no hay datos que mostrar. No concede ni amplía nada: solo decide ese aviso. La implementación comprueba lo mismo
/// que comprueba el componente que pinta ese trabajo.
/// </summary>
public interface ITrabajoPropioEnInicio
{
    Task<bool> LoTieneAsync(CancellationToken cancellationToken);
}
