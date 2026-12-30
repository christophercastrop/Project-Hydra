using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Vista rápida de un contrato de acceso. Sus únicos Commands son los del vínculo (vincular, con <c>DialogoVincularContrato</c>, y enviar
/// la invitación al alta cuando no se ha podido vincular); el resto de acciones de la ficha son enlaces a ella, con las mismas condiciones
/// (<see cref="ContratoAccesoUi"/>, <see cref="InvitacionAltaUi"/>). La autoridad es la de cada Query y cada Command. Cada lectura de otro
/// contrato o de otra identidad empieza vacía, y la que sigue a una acción sobre el mismo contrato se vacía si falla o ya no lo trae. Si
/// se retira la selección de Tenant (<see cref="IAvisoSeleccionRetirada"/>) o cambia la identidad, lo leído y lo que esté en curso se descarta,
/// incluidas las respuestas tardías de una orden de la visita anterior. Si solo falla la relectura, el resultado de la orden se conserva.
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
    [Inject] private ILineaInboundVigente Linea { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IActividadDeContratoAcceso Actividad { get; set; } = default!;
    [Inject] private ITenantActual Tenant { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private ContextWorkspaceService Workspace { get; set; } = default!;

    private readonly SerieDeLecturas _serie = new();
    private Guid? _idCargado;
    private Task<AuthenticationState>? _identidadCargada;
    // Cambia con cada lectura, al retirarse la selección y al cerrar el panel: una respuesta anterior no toca lo que se enseña.
    private int _lectura;
    // Cambia con cada visita (otro contrato u otra identidad), al retirarse la selección y al cerrar el panel. Los avisos de los diálogos
    // la capturan al pintarse: los de una visita anterior no hacen nada.
    private int _visita;
    // La lectura de la que salen los datos a la vista. Si ya no es la última, esos datos no piden nada más.
    private int _lecturaMostrada;

    private ContratoAccesoFila? _fila;
    private IReadOnlyDictionary<Guid, string>? _nombresPorParticipacion;
    private ActividadDeContrato? _actividad;
    private IReadOnlyList<AsignacionContratoAccesoDto>? _asignaciones;
    private bool _asignacionesPedidas;
    private bool _asignacionesFallidas;
    private IReadOnlyList<PestanaDefinicion> _pestanas = [];
    private bool _puedeEscribir;
    private bool _noEncontrado;
    private bool _errorCarga;
    private EstadoInvitacionAltaTecDto? _invitacion;
    private bool _errorInvitacion;
    private bool _vinculando;
    private bool _invitando;
    private bool _confirmandoInvitacion;
    private bool _recienVinculado;
    private bool _enfocarResultado;
    // El CIF con el que no se pudo vincular. Si la ficha pasa a tener otro, el resultado deja de enseñarse.
    private string? _cifSinCoincidencia;
    private string? _avisoInvitacion;
    private ElementReference _resultado;

    private bool SinCoincidenciaALaVista => _puedeEscribir && _cifSinCoincidencia is { } cif && _fila?.EmpresaCif == cif;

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
        var retirada = Interlocked.Increment(ref _visita);
        Interlocked.Increment(ref _lectura);
        _ = InvokeAsync(() =>
        {
            if (retirada != _visita) return;
            Vaciar();
            _noEncontrado = true;
            StateHasChanged();
        });
    }

    /// <summary>Visita nueva: fuera los datos y lo que hubiera dejado una orden.</summary>
    private void Vaciar()
    {
        Interlocked.Increment(ref _visita);
        VaciarDatos();
        _invitando = false;
        _recienVinculado = false;
        _enfocarResultado = false;
        _cifSinCoincidencia = null;
    }

    private void VaciarDatos()
    {
        _fila = null;
        _nombresPorParticipacion = null;
        _actividad = null;
        _asignaciones = null;
        _asignacionesPedidas = false;
        _asignacionesFallidas = false;
        _invitacion = null;
        _errorInvitacion = false;
        _pestanas = [];
        _puedeEscribir = false;
        _noEncontrado = false;
        _errorCarga = false;
        _vinculando = false;
        _confirmandoInvitacion = false;
        _avisoInvitacion = null;
    }

    private Task CargarAsync() => CargarAsync(conservar: false);

    /// <summary>
    /// Con <paramref name="conservar"/> (relectura del mismo contrato tras una acción) lo que se ve sigue en pantalla hasta que llega lo
    /// nuevo, para no desmontar el diálogo a mitad de la orden. Si no llega, los datos se quitan igual, pero la visita y el resultado de
    /// la orden siguen, para enseñarlos al reintentar.
    /// </summary>
    private async Task CargarAsync(bool conservar)
    {
        var lectura = Interlocked.Increment(ref _lectura);
        var id = EntidadId;
        if (!conservar) Vaciar();
        _noEncontrado = false;
        _errorCarga = false;
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lectura) return;
            var contrato = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(id) { IncluirActividades = true });
            if (lectura != _lectura) return;
            if (contrato is null)
            {
                // Fuera de alcance o inexistente: la Query no distingue una cosa de la otra y el panel tampoco.
                VaciarDatos();
                _noEncontrado = true;
                return;
            }

            var (fila, nombres) = await Resolutor.ResolverFichaAsync(contrato);
            if (lectura != _lectura) return;
            var actividad = await Actividad.ObtenerAsync([id]);
            if (lectura != _lectura) return;
            var puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)
                && !await Linea.ConfiguracionRetiradaAsync();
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
            _avisoInvitacion = null;
            _errorInvitacion = errorInvitacion;
            _pestanas = Pestanas(puedeEscribir, conHistorial);
        }
        catch (Exception)
        {
            if (lectura == _lectura)
            {
                VaciarDatos();
                _errorCarga = true;
            }

            return;
        }

        await AsegurarAsignacionesAsync();
    }

    // ------------------------------------------------------------ Vínculo

    private void AbrirVinculo()
    {
        if (_invitando || !_puedeEscribir) return;
        _vinculando = true;
    }

    private Task ReleerAsync() => CargarAsync(conservar: true);

    // El aviso de un diálogo pintado en una visita anterior no hace nada.
    private Task SiSigueAqui(int visita, Func<Task> accion) => visita == _visita ? accion() : Task.CompletedTask;

    private void PedirInvitacion()
    {
        if (_invitando || !PuedeInvitar) return;
        _confirmandoInvitacion = true;
    }

    private async Task VinculadoAsync()
    {
        Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, EntidadId);
        _vinculando = false;
        _cifSinCoincidencia = null;
        _avisoInvitacion = null;
        _recienVinculado = true;
        _enfocarResultado = true;
        await CargarAsync(conservar: true);
    }

    private void SinCoincidencia(string cif)
    {
        _cifSinCoincidencia = cif;
        _enfocarResultado = true;
    }

    // Tras un resultado que no vincula se relee: la Version vigente, y si el contrato ya no admite vínculo el diálogo se cierra.
    private async Task RefrescarVinculoAsync()
    {
        var visita = _visita;
        await CargarAsync(conservar: true);
        if (visita != _visita) return;
        if (_fila is { } fila && !ContratoAccesoUi.AdmiteVinculo(fila.Contrato))
        {
            _vinculando = false;
            Toasts.Mostrar(Textos["VincYaNoProcede"], TonoToast.Advertencia);
        }
    }

    private async Task InvitarAsync()
    {
        if (_invitando || !PuedeInvitar || _fila is not { } fila) return;
        var lectura = _lectura;
        var visita = _visita;
        _invitando = true;
        _avisoInvitacion = null;
        Result resultado;
        try
        {
            var puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)
                && !await Linea.ConfiguracionRetiradaAsync();
            if (lectura != _lectura) return;
            if (!puedeEscribir)
            {
                _invitacion = null;
                return;
            }

            var versionFallida = InvitacionAltaUi.EsReintento(_invitacion) ? _invitacion?.Version : null;
            resultado = await Mediator.Send(new InvitarAlAltaTecCommand(fila.Contrato.Id, fila.Contrato.Version, versionFallida));
        }
        catch (Exception)
        {
            if (lectura != _lectura) return;
            // Puede haber salido: no se ofrece repetirla hasta volver a leer el contrato.
            _invitacion = null;
            _avisoInvitacion = Textos["VistaActualizarEstado"];
            return;
        }
        finally
        {
            // La orden de una visita anterior no toca la confirmación que se haya abierto en la de ahora.
            if (visita == _visita)
            {
                _invitando = false;
                _confirmandoInvitacion = false;
            }
        }

        if (lectura != _lectura) return;
        if (resultado.EsFallido && resultado.Error.Codigo is "AutorizacionInbound.SinCapacidad" or "ContratoAcceso.NoEncontrado"
            or "Autorizacion.SoloLectura" or "Autorizacion.SesionPrivilegiadaSoloLectura" or "InvitacionAltaTec.NoDisponible"
            or "InvitacionAltaTec.ResultadoIncierto")
        {
            _invitacion = null;
            _avisoInvitacion = Textos[resultado.Error.Codigo == "InvitacionAltaTec.ResultadoIncierto" ? "InvIncierta" : "InvNoDisponible"];
            return;
        }

        // El cotejo nunca se describe por su resultado. La relectura decide si cabe un reintento y con qué versión.
        var codigo = resultado.EsFallido ? resultado.Error.Codigo : null;
        await CargarAsync(conservar: true);
        if (_fila is null) return;
        if (_invitacion is null && !_errorInvitacion && codigo is not null)
            _avisoInvitacion = Textos["InvNoDisponible"];
        else if (codigo is not (null or "InvitacionAltaTec.YaSolicitada") && !FalloCorreoSinEnvio.Acreditado(codigo))
            _avisoInvitacion = Textos["InvErrorEnvio"];
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // El diálogo se cierra al terminar: el foco va al resultado, no al botón que ya no está.
        if (!_enfocarResultado || _vinculando || _resultado.Context is null) return;
        if (!_recienVinculado && !SinCoincidenciaALaVista) return;
        _enfocarResultado = false;
        try
        {
            await _resultado.FocusAsync();
        }
        catch (Exception)
        {
            // Sin foco el resultado se sigue anunciando (role="status").
        }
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
        // Tras un fallo se reintenta al volver a entrar en la pestaña, no en cada repintado.
        if (_asignacionesFallidas && PestanaVisible != PestanaHistorial) _asignacionesPedidas = _asignacionesFallidas = false;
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
            // Si la pestaña ya no está a la vista, la próxima entrada la vuelve a pedir.
            if (lectura == _lectura) _asignacionesPedidas = _asignacionesFallidas = PestanaVisible == PestanaHistorial;
        }
    }

    public void Dispose()
    {
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado -= AlRetirarSeleccion;
        Interlocked.Increment(ref _lectura);
        Interlocked.Increment(ref _visita);
    }
}
