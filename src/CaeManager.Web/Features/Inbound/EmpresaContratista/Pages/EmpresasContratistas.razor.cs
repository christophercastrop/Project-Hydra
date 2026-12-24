namespace CaeManager.Web.Features.Inbound.EmpresaContratista.Pages;

/// <summary>Estado de los filtros del listado. Vive aquí para que la lista distinga «sin Empresas» de «ninguna coincide».</summary>
public partial class EmpresasContratistas
{
    private string _busqueda = string.Empty;
    private string _centro = string.Empty;
    private string? _estado;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || _centro.Length > 0 || !string.IsNullOrWhiteSpace(_estado);

    private void LimpiarFiltros()
    {
        _busqueda = _centro = string.Empty;
        _estado = null;
    }
}
