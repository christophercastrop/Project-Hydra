using CaeManager.Application.Inbound.Puestos.Commands.HabilitarPuesto;
using CaeManager.Application.Inbound.Puestos.Queries;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.Configuracion.Puestos;

/// <summary>
/// Puestos de un Cliente empresarial. Todo lo que enseña, también los documentos que ofrece el formulario, sale de
/// <see cref="ObtenerPuestosQuery"/>. La autoridad es la de la Query y la de cada Command.
/// </summary>
public partial class PuestosDeTrabajo
{
    private const string Propios = "propios";
    private const string DelCatalogo = "comunes";

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    // Las lecturas y los guardados comparten el DbContext del circuito: van de uno en uno.
    private readonly SerieDeLecturas _serie = new();
    private PuestosDto _datos = PuestosDto.Vacio;
    private IReadOnlyList<PuestoDto> _visibles = [];
    private IReadOnlyList<OpcionSelect> _opcionesCliente = [];
    private IReadOnlyList<OpcionSelect> _opcionesPuesto = [];
    private IReadOnlyList<OpcionFranjaEstado> _opcionesOrigen = [];
    private IReadOnlyDictionary<string, int> _recuentos = new Dictionary<string, int>();

    private bool _cargando = true;
    private bool _errorCarga;
    private bool _puedeGestionar;
    private string _puestoBuscado = string.Empty;
    private string? _origen;

    private bool _drawerVisible;
    private PuestoDto? _editado;

    // Mientras se guarda, la casilla enseña lo pulsado; si falla, vuelve a lo guardado.
    private (Guid PuestoId, bool Habilitado)? _cambiando;

    private bool PuedeCrear => !_cargando && !_errorCarga && _puedeGestionar && _datos.ClienteEmpresarialId is not null;

    private bool HayFiltrosActivos => _puestoBuscado.Length > 0 || SeleccionEstados.Separar(_origen).Count > 0;

    private string NombreDelCliente =>
        _datos.Clientes.FirstOrDefault(c => c.Id == _datos.ClienteEmpresarialId)?.Nombre ?? string.Empty;

    protected override async Task OnInitializedAsync()
    {
        _opcionesOrigen =
        [
            new OpcionFranjaEstado(Textos["FiltroPropios"], TonoBadge.Neutro, Propios),
            new OpcionFranjaEstado(Textos["FiltroComunes"], TonoBadge.Neutro, DelCatalogo),
        ];
        await CargarAsync(null);
    }

    private async Task CargarAsync(Guid? clienteEmpresarialId)
    {
        _cargando = true;
        _errorCarga = false;
        try
        {
            await LeerAsync(clienteEmpresarialId);
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private async Task LeerAsync(Guid? clienteEmpresarialId)
    {
        using (await _serie.TomarAsync(CancellationToken.None))
        {
            _datos = await Mediator.Send(new ObtenerPuestosQuery(clienteEmpresarialId));
            _puedeGestionar = _datos.PuedeGestionar && await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
        }

        _opcionesCliente = _datos.Clientes.Select(c => new OpcionSelect(c.Id.ToString(), c.Nombre)).ToList();
        _opcionesPuesto =
        [
            new OpcionSelect(string.Empty, Textos["BuscadorTodos"]),
            .. _datos.Puestos.Select(p => new OpcionSelect(p.Id.ToString(), p.Nombre, SubtituloDe(p))),
        ];
        _recuentos = new Dictionary<string, int>
        {
            [Propios] = _datos.Puestos.Count(p => p.EsPropio),
            [DelCatalogo] = _datos.Puestos.Count(p => !p.EsPropio),
        };
        Recalcular();
    }

    /// <summary>Relee tras un guardado sin cambiar la tabla por el esqueleto. Si la relectura falla, enseña el error de carga.</summary>
    private async Task ReleerAsync()
    {
        try
        {
            await LeerAsync(_datos.ClienteEmpresarialId);
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
    }

    private void Recalcular()
    {
        var origenes = SeleccionEstados.Separar(_origen);
        _visibles = _datos.Puestos
            .Where(p => _puestoBuscado.Length == 0 || p.Id.ToString() == _puestoBuscado)
            .Where(p => origenes.Count == 0 || origenes.Contains(p.EsPropio ? Propios : DelCatalogo))
            .ToList();
    }

    private string SubtituloDe(PuestoDto puesto)
    {
        var origen = Textos[puesto.EsPropio ? "OrigenPropio" : "OrigenComun"].Value;
        return puesto.CodigoCno is { } cno ? $"{origen} · {Textos["Ocupacion", cno].Value}" : origen;
    }

    private async Task CambiarClienteAsync(string valor)
    {
        if (!Guid.TryParse(valor, out var id) || id == _datos.ClienteEmpresarialId)
            return;
        _puestoBuscado = string.Empty;
        _origen = null;
        await CargarAsync(id);
    }

    private void Buscar(string valor)
    {
        _puestoBuscado = valor ?? string.Empty;
        Recalcular();
    }

    private void CambiarOrigen(string? valor)
    {
        _origen = valor;
        Recalcular();
    }

    private void LimpiarFiltros()
    {
        _puestoBuscado = string.Empty;
        _origen = null;
        Recalcular();
    }

    private void AbrirAlta()
    {
        _editado = null;
        _drawerVisible = true;
    }

    private void AbrirEdicion(PuestoDto puesto)
    {
        _editado = puesto;
        _drawerVisible = true;
    }

    private async Task GuardadoAsync()
    {
        _drawerVisible = false;
        ToastService.Mostrar(Textos[_editado is null ? "ToastCreado" : "ToastGuardado"], TonoToast.Exito);
        // El puesto nuevo tiene que verse aunque hubiera un filtro que lo ocultara; editar no cambia lo filtrado.
        if (_editado is null)
            LimpiarFiltros();
        await ReleerAsync();
    }

    private bool EstaHabilitado(PuestoDto puesto) =>
        _cambiando is { } cambio && cambio.PuestoId == puesto.Id ? cambio.Habilitado : puesto.Habilitado;

    private async Task CambiarHabilitadoAsync(PuestoDto puesto, bool habilitado)
    {
        if (_cambiando is not null || _datos.ClienteEmpresarialId is not { } clienteEmpresarialId)
            return;
        _cambiando = (puesto.Id, habilitado);
        try
        {
            string? error;
            using (await _serie.TomarAsync(CancellationToken.None))
            {
                var resultado = await Mediator.Send(new HabilitarPuestoCommand(clienteEmpresarialId, puesto.Id, habilitado, puesto.VersionHabilitacion));
                error = resultado.EsExitoso ? null : resultado.Error.Mensaje;
            }

            if (error is null)
                ToastService.Mostrar(Textos[habilitado ? "ToastHabilitado" : "ToastDeshabilitado", puesto.Nombre], TonoToast.Exito);
            else
                ToastService.Mostrar(error, TonoToast.Error);
            // También tras un rechazo: si lo cambió otra persona, enseña lo guardado y su versión.
            await ReleerAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorGuardar"], TonoToast.Error);
        }
        finally
        {
            _cambiando = null;
        }
    }
}
