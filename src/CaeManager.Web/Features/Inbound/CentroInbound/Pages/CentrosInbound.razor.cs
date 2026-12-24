namespace CaeManager.Web.Features.Inbound.CentroInbound.Pages;

/// <summary>Estado de los filtros del listado. Vive aquí para que la lista distinga «sin Centros» de «ninguno coincide».</summary>
public partial class CentrosInbound
{
    private string _busqueda = string.Empty;
    private string _cliente = string.Empty;
    private string _empresa = string.Empty;
    private string? _estado;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || _cliente.Length > 0 || _empresa.Length > 0 || !string.IsNullOrWhiteSpace(_estado);

    private void LimpiarFiltros()
    {
        _busqueda = _cliente = _empresa = string.Empty;
        _estado = null;
    }
}
