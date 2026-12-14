using CaeManager.Application.Common;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Components.Layout;

public partial class ContadorAsignacionesPendientes : IDisposable
{
    [Inject] private IServiceProvider ServiciosDelCircuito { get; set; } = default!;
    [Parameter] public Guid? TenantDelMenu { get; set; }

    private ITenantActual? _tenant;
    private volatile bool _retirado;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }
    private Task<AuthenticationState>? _estadoEvaluado;
    private RefrescoContadoresMenu? _refresco;
    private int? _pendientes;

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(_estadoEvaluado, EstadoAutenticacion)) return;
        _estadoEvaluado = EstadoAutenticacion;
        _pendientes = null;
        _refresco?.Solicitar();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        // Solo una vez en el circuito. La campana ya tiene reloj y omite las pestañas ocultas.
        if (!firstRender || ServiciosDelCircuito.GetService<RefrescoContadoresMenu>() is not { } refresco)
            return;

        // El menú se pintó por HTTP. La selección puede haber caducado al abrir el circuito.
        _tenant = ServiciosDelCircuito.GetService<ITenantActual>();
        if (_tenant is IAvisoSeleccionRetirada aviso)
            aviso.TenantSeleccionadoRetirado += Retirar;
        if (!Vigente) return;
        _refresco = refresco;
        _refresco.Actualizado += Mostrar;
        _refresco.Solicitar();
    }

    private bool Vigente => !_retirado && TenantDelMenu is { } id && _tenant?.TenantId == id;

    private void Retirar(Guid tenantId)
    {
        if (tenantId != TenantDelMenu) return;
        _retirado = true;
        _ = InvokeAsync(() =>
        {
            Dispose();
            Mostrar(null);
        });
    }

    private void Mostrar(int? total)
    {
        if (!Vigente) total = null;
        if (_pendientes == total) return;
        _pendientes = total;
        StateHasChanged();
    }

    public void Dispose()
    {
        if (_tenant is IAvisoSeleccionRetirada aviso)
            aviso.TenantSeleccionadoRetirado -= Retirar;
        if (_refresco is not null)
            _refresco.Actualizado -= Mostrar;
        _refresco = null;
    }
}
