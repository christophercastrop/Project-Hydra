using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Features.Inbound.TenantTec.Components;

/// <summary>
/// Vista rápida de un contrato de acceso recibido. Solo lee, por <see cref="IContratosAccesoTenantTec.ObtenerAsync"/>: la autoridad es
/// la de su Query. Cada lectura empieza vacía: los datos de la anterior no vuelven a la pantalla si la nueva falla o no trae el
/// contrato. Si se retira la selección de Tenant (<see cref="IAvisoSeleccionRetirada"/>) o cambia la identidad, lo leído y lo que
/// esté en curso se descarta. Vuelve a leer cuando la lista o el aviso de Inicio avisan de que han decidido sobre los contratos
/// (<see cref="ContextWorkspaceService.OnEntidadGuardada"/>).
/// </summary>
public partial class ContratoRecibidoWorkspacePanel
{
    [Parameter, EditorRequired] public Guid EntidadId { get; set; }

    // El Context Workspace pasa la pestaña a todo panel registrado; este no tiene pestañas.
    [Parameter] public string PestanaActiva { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IContratosAccesoTenantTec Contratos { get; set; } = default!;
    [Inject] private ITenantActual Tenant { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private ILogger<ContratoRecibidoWorkspacePanel> Registro { get; set; } = default!;

    private sealed record Leido(ClienteContratosTec Cliente, ContratoAccesoTec Contrato, bool PuedeDecidir, DateOnly Hoy);

    private readonly SerieDeLecturas _serie = new();
    private Guid? _idCargado;
    private Task<AuthenticationState>? _identidadCargada;
    // Cambia con cada lectura, al retirarse la selección y al cerrar el panel: una respuesta anterior no toca lo que se enseña.
    private int _lectura;

    private Leido? _leido;
    private bool _noEncontrado;
    private bool _errorCarga;

    protected override void OnInitialized()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado += AlRetirarSeleccion;
        WorkspaceService.OnEntidadGuardada += AlGuardarse;
    }

    protected override async Task OnParametersSetAsync()
    {
        // La identidad llega como una tarea nueva cada vez que cambia: también se relee si el cambio pilla una lectura a medias.
        if (_idCargado == EntidadId && ReferenceEquals(_identidadCargada, EstadoAutenticacion)) return;

        _idCargado = EntidadId;
        _identidadCargada = EstadoAutenticacion;
        await CargarAsync();
    }

    private void AlGuardarse(EntidadWorkspace tipo, Guid id)
    {
        if (tipo != EntidadWorkspace.ContratoAccesoRecibido || id != EntidadId) return;
        _ = InvokeAsync(async () =>
        {
            // Si la selección ya se retiró, el panel está dando su aviso y no vuelve a pedir el contrato.
            if (_noEncontrado) return;
            var lectura = CargarAsync();
            StateHasChanged();
            await lectura;
            StateHasChanged();
        });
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
        _leido = null;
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
            var panorama = await Contratos.ObtenerAsync();
            if (lectura != _lectura) return;

            var hoy = DiaDeNegocio.Hoy();
            _leido = panorama?.Clientes
                .SelectMany(cliente => cliente.Contratos.Select(contrato => new Leido(cliente, contrato, panorama.TieneCuentaPropiaAdministradora, hoy)))
                .FirstOrDefault(l => l.Contrato.ContratoAccesoId == id);
            // Sin permiso, fuera de alcance o inexistente: el puerto no distingue una cosa de otra y el panel tampoco.
            _noEncontrado = _leido is null;
        }
        // También una cancelación: la lectura vigente que no llega dice que ha fallado, en vez de dejar el panel cargando.
        catch (Exception excepcion)
        {
            if (lectura != _lectura) return;
            Registro.LogError(excepcion, "No se ha podido cargar la Vista rápida de un contrato de acceso recibido.");
            _errorCarga = true;
        }
    }

    public void Dispose()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado -= AlRetirarSeleccion;
        WorkspaceService.OnEntidadGuardada -= AlGuardarse;
        Interlocked.Increment(ref _lectura);
    }
}
