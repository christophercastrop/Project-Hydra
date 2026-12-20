using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Vista rápida de un contrato de acceso. Solo lee: no envía ningún Command ni abre formularios. Ofrece las acciones de la ficha con las
/// mismas condiciones (<see cref="ContratoAccesoUi"/>, <see cref="InvitacionAltaUi"/>), como enlaces a ella; la autoridad es la de cada
/// Query. Cada lectura empieza vacía: los datos de la anterior no vuelven a la pantalla si la nueva falla o no trae el contrato. Si se
/// retira la selección de Tenant (<see cref="IAvisoSeleccionRetirada"/>) o cambia la identidad, lo leído y lo que esté en curso se descarta.
/// </summary>
public partial class ContratoAccesoWorkspacePanel
{
    private const string PestanaInformacion = "informacion";
    private const string PestanaTrabajadores = "trabajadores";
    private const string PestanaDocumentacion = "documentacion";
    private const string PestanaHistorial = "historial";

    [Parameter, EditorRequired] public Guid EntidadId { get; set; }
    [Parameter] public string PestanaActiva { get; set; } = PestanaInformacion;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IActividadDeContratoAcceso Actividad { get; set; } = default!;
    [Inject] private ITenantActual Tenant { get; set; } = default!;

    private readonly SerieDeLecturas _serie = new();
    private Guid? _idCargado;
    private Task<AuthenticationState>? _identidadCargada;
    // Cambia con cada lectura, al retirarse la selección y al cerrar el panel: una respuesta anterior no toca lo que se enseña.
    private int _lectura;
    // La lectura de la que salen los datos a la vista. Si ya no es la última, esos datos no piden nada más.
    private int _lecturaMostrada;

    private ContratoAccesoFila? _fila;
    private IReadOnlyDictionary<Guid, string>? _nombresPorParticipacion;
    private ActividadDeContrato? _actividad;
    private IReadOnlyList<AsignacionContratoAccesoDto>? _asignaciones;
    private bool _asignacionesPedidas;
    private IReadOnlyList<PestanaDefinicion> _pestanas = [];
    private bool _puedeEscribir;
    private bool _noEncontrado;
    private bool _errorCarga;
    private EstadoInvitacionAltaTecDto? _invitacion;
    private bool _errorInvitacion;

    private string Empresa => _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;

    private string PestanaVisible => _pestanas.Any(p => p.Id == PestanaActiva) ? PestanaActiva : PestanaInformacion;

    private bool PuedeInvitar => _puedeEscribir && _fila is { } f && ContratoAccesoUi.AdmiteVinculo(f.Contrato) && InvitacionAltaUi.PuedeEnviar(_invitacion);

    private bool HayMasAcciones => _puedeEscribir && _fila is { Contrato: var c }
        && (ContratoAccesoUi.PuedeEditarFinONotas(c) || ContratoAccesoUi.PuedeRenovar(c));

    /// <summary>Confirmados y máximo. Sin lectura de actividad dice «Sin dato», nunca cero.</summary>
    private string TrabajadoresDelContrato => Textos["TrabajadoresDeCupo",
        _actividad is { } a ? a.TrabajadoresAsignados.ToString() : Textos["VistaSinDato"].Value,
        ContratoAccesoUi.TextoCupo(_fila?.Contrato.CupoTrabajadores, Textos)];

    private string RutaFicha(string? consulta = null) =>
        consulta is null ? $"/inbound/contratos/{EntidadId}" : $"/inbound/contratos/{EntidadId}?{consulta}";

    protected override void OnInitialized()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado += AlRetirarSeleccion;
    }

    protected override async Task OnParametersSetAsync()
    {
        // La identidad llega como una tarea nueva cada vez que cambia: también se relee si el cambio pilla una lectura a medias.
        if (_idCargado != EntidadId || !ReferenceEquals(_identidadCargada, EstadoAutenticacion))
        {
            _idCargado = EntidadId;
            _identidadCargada = EstadoAutenticacion;
            await CargarAsync();
            return;
        }

        await AsegurarAsignacionesAsync();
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
        _fila = null;
        _nombresPorParticipacion = null;
        _actividad = null;
        _asignaciones = null;
        _asignacionesPedidas = false;
        _invitacion = null;
        _errorInvitacion = false;
        _pestanas = [];
        _puedeEscribir = false;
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
            var contrato = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(id) { IncluirActividades = true });
            if (lectura != _lectura) return;
            if (contrato is null)
            {
                // Fuera de alcance o inexistente: la Query no distingue una cosa de la otra y el panel tampoco.
                _noEncontrado = true;
                return;
            }

            var (fila, nombres) = await Resolutor.ResolverFichaAsync(contrato);
            if (lectura != _lectura) return;
            var actividad = await Actividad.ObtenerAsync([id]);
            if (lectura != _lectura) return;
            var puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
            if (lectura != _lectura) return;
            var conHistorial = await PuedeVerHistorialAsync(id, contrato.Participaciones.Select(p => p.Estado));
            if (lectura != _lectura) return;

            EstadoInvitacionAltaTecDto? invitacion = null;
            var errorInvitacion = false;
            if (puedeEscribir && ContratoAccesoUi.AdmiteVinculo(contrato))
            {
                try
                {
                    invitacion = await Mediator.Send(new ObtenerEstadoInvitacionAltaTecQuery(id));
                }
                catch (Exception)
                {
                    errorInvitacion = true;
                }

                if (lectura != _lectura) return;
            }

            _lecturaMostrada = lectura;
            _fila = fila;
            _nombresPorParticipacion = nombres;
            _actividad = actividad.GetValueOrDefault(id);
            _puedeEscribir = puedeEscribir;
            _invitacion = invitacion;
            _errorInvitacion = errorInvitacion;
            _pestanas = Pestanas(puedeEscribir, conHistorial);
        }
        catch (Exception)
        {
            if (lectura == _lectura) _errorCarga = true;
            return;
        }

        await AsegurarAsignacionesAsync();
    }

    private List<PestanaDefinicion> Pestanas(bool puedeEscribir, bool conHistorial)
    {
        List<PestanaDefinicion> pestanas = [new(PestanaInformacion, Textos["VistaPestanaInformacion"])];
        if (puedeEscribir) pestanas.Add(new(PestanaTrabajadores, Textos["PestanaTrabajadores"]));
        pestanas.Add(new(PestanaDocumentacion, Textos["VistaPestanaDocumentacion"]));
        if (conHistorial) pestanas.Add(new(PestanaHistorial, Textos["VistaPestanaHistorial"]));
        return pestanas;
    }

    // Sin permiso, sin participaciones que consultar o sin respuesta, la pestaña no se ofrece: nunca se enseña vacía ni con error.
    private async Task<bool> PuedeVerHistorialAsync(Guid id, IEnumerable<EstadoParticipacionContrato> participaciones)
    {
        if (!participaciones.Any(e => e is EstadoParticipacionContrato.Activa or EstadoParticipacionContrato.Retirada)) return false;
        try
        {
            return await Mediator.Send(new PuedeConsultarHistorialContratoQuery(id));
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Cada lectura de las asignaciones deja traza en la Empresa contratista: solo se piden para elegir Trabajador en el historial.
    private async Task AsegurarAsignacionesAsync()
    {
        if (_asignacionesPedidas || PestanaVisible != PestanaHistorial || !_puedeEscribir || _fila is not { Contrato.Vinculado: true } fila) return;
        var lectura = _lecturaMostrada;
        if (lectura != _lectura) return;
        _asignacionesPedidas = true;
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lectura) return;
            var asignaciones = await Mediator.Send(new ObtenerAsignacionesContratoAccesoQuery(fila.Contrato.Id));
            if (lectura == _lectura) _asignaciones = asignaciones;
        }
        catch (Exception)
        {
            // La lista solo ayuda a elegir: sin ella el historial sigue admitiendo el identificador.
        }
    }

    public void Dispose()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado -= AlRetirarSeleccion;
        Interlocked.Increment(ref _lectura);
    }
}
