using CaeManager.Application.Common;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.Validacion.Components;

/// <summary>
/// Vista rápida de un documento por validar. Solo lee, y solo la cola (<see cref="IServicioValidacionInbound.ObtenerColaAsync"/>): no pide
/// el documento ni su archivo, porque abrir el original deja traza en la Empresa contratista y anota la descarga que exige el veredicto, y
/// esto no es una apertura para validar. Listar la cola también deja traza: se lee una sola vez por documento abierto. Cada lectura empieza
/// vacía y, si se retira la selección de Tenant (<see cref="IAvisoSeleccionRetirada"/>) o cambia la identidad, lo leído se descarta.
/// </summary>
public partial class DocumentoPorValidarWorkspacePanel
{
    [Parameter, EditorRequired] public Guid EntidadId { get; set; }
    [Parameter] public string PestanaActiva { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IServicioValidacionInbound Servicio { get; set; } = default!;
    [Inject] private ITenantActual Tenant { get; set; } = default!;

    private readonly SerieDeLecturas _serie = new();
    private Guid? _idCargado;
    private Task<AuthenticationState>? _identidadCargada;
    // Cambia con cada lectura, al retirarse la selección y al cerrar el panel: una respuesta anterior no toca lo que se enseña.
    private int _lectura;

    private DocumentoPorValidar? _documento;
    private bool _noEncontrado;
    private bool _errorCarga;

    protected override void OnInitialized()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado += AlRetirarSeleccion;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_idCargado == EntidadId && ReferenceEquals(_identidadCargada, EstadoAutenticacion)) return;

        _idCargado = EntidadId;
        _identidadCargada = EstadoAutenticacion;
        await CargarAsync();
    }

    // Llega en el hilo de quien retira la selección: la lectura en curso se invalida aquí mismo, sin esperar al turno del componente.
    private void AlRetirarSeleccion(Guid tenantId)
    {
        var retirada = Interlocked.Increment(ref _lectura);
        _ = InvokeAsync(() =>
        {
            if (retirada != _lectura) return;
            Vaciar();
            _noEncontrado = true;
            StateHasChanged();
        });
    }

    private void Vaciar()
    {
        _documento = null;
        _noEncontrado = false;
        _errorCarga = false;
    }

    private async Task CargarAsync()
    {
        var lectura = Interlocked.Increment(ref _lectura);
        var id = EntidadId;
        Vaciar();
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lectura) return;
            var respuesta = await Servicio.ObtenerColaAsync(new(Localizar: id));
            if (lectura != _lectura) return;

            if (!respuesta.Disponible)
            {
                _noEncontrado = true;
                return;
            }

            if (respuesta.Valor is not { } cola)
            {
                _errorCarga = true;
                return;
            }

            _documento = cola.Resumen(id);
            _noEncontrado = _documento is null;
        }
        catch (Exception)
        {
            if (lectura == _lectura) _errorCarga = true;
        }
    }

    public void Dispose()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado -= AlRetirarSeleccion;
        Interlocked.Increment(ref _lectura);
    }
}
