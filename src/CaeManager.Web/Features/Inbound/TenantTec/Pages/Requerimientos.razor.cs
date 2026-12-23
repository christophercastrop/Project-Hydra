namespace CaeManager.Web.Features.Inbound.TenantTec.Pages;

public partial class Requerimientos
{
    /// <summary>Separa «nada coincide con los filtros» de «no hay requerimientos».</summary>
    private bool HayFiltrosActivos => _busqueda.Length > 0 || _filtroEmpresa.Length > 0 || _filtroEntidad.Length > 0
        || _filtroCentro.Length > 0 || _filtroVigencia.Length > 0 || !string.IsNullOrEmpty(_estado);
}
