namespace CaeManager.Web.Features.Inbound.TenantTec.Pages;

public partial class MisIngresos
{
    /// <summary>Separa «nada coincide con los filtros» de «no hay registros».</summary>
    private bool HayFiltrosActivos => _busqueda.Trim().Length > 0 || _centro.Length > 0;
}
