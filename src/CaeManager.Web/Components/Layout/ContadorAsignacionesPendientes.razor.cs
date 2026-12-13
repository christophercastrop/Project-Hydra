using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Components.Layout;

public partial class ContadorAsignacionesPendientes : IDisposable
{
    [Inject] private IServiceProvider ServiciosDelCircuito { get; set; } = default!;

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

        _refresco = refresco;
        _refresco.Actualizado += Mostrar;
        _refresco.Solicitar();
    }

    private void Mostrar(int? total)
    {
        if (_pendientes == total) return;
        _pendientes = total;
        StateHasChanged();
    }

    public void Dispose()
    {
        if (_refresco is not null)
            _refresco.Actualizado -= Mostrar;
    }
}
