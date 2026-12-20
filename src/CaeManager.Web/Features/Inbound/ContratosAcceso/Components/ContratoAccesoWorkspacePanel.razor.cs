using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Vista rápida de un contrato de acceso. Ofrece las mismas acciones que la ficha con las mismas condiciones
/// (<see cref="ContratoAccesoUi"/>, <see cref="InvitacionAltaUi"/>); la autoridad es la de cada Query y cada Command.
/// Las acciones sobre un contrato viven aquí y no en el listado: tras cada una, salga bien o no, el panel avisa con
/// <see cref="ContextWorkspaceService.NotificarEntidadGuardada"/> y el listado solo vuelve a leer. Nunca al revés.
/// «Renovar» de una fila llega como petición de un solo uso (<see cref="ContextWorkspaceService.AbrirEnEdicionAsync"/>).
/// </summary>
public partial class ContratoAccesoWorkspacePanel
{
    private const string PestanaInformacion = "informacion";
    private const string PestanaTrabajadores = "trabajadores";
    private const string PestanaDocumentacion = "documentacion";
    private const string PestanaHistorial = "historial";

    private enum Dialogo { Ninguno, Vincular, Condiciones, FinYNotas, Renovar, Alta, Invitar }

    [Parameter, EditorRequired] public Guid EntidadId { get; set; }
    [Parameter] public string PestanaActiva { get; set; } = PestanaInformacion;
    [Parameter] public EventCallback<string> PestanaActivaChanged { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IActividadDeContratoAcceso Actividad { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private readonly SerieDeLecturas _serie = new();
    private Guid? _idCargado;
    // La visita cambia al pasar a otro contrato y al cerrar el panel; la lectura, además, con cada recarga completa.
    private int _visita;
    private int _lectura;

    private ContratoAccesoFila? _fila;
    private IReadOnlyDictionary<Guid, string>? _nombresPorParticipacion;
    private ActividadDeContrato? _actividad;
    private IReadOnlyList<AsignacionContratoAccesoDto>? _asignaciones;
    private bool _asignacionesPedidas;
    private IReadOnlyList<PestanaDefinicion> _pestanas = [];
    private bool _puedeEscribir;
    private bool _noEncontrado;
    private bool _errorCarga;
    private Dialogo _dialogo;
    // El menú se cierra al elegir: al cerrar el diálogo que abrió, la opción ya no existe y el foco vuelve a su botón.
    private MenuAcciones? _menu;
    private bool _enfocarMenu;

    private EstadoInvitacionAltaTecDto? _invitacion;
    private string? _avisoInvitacion;
    private bool _invitando;

    // Dos estados que el servidor no da y que solo duran mientras el panel sigue en este contrato.
    private string? _cifSinCoincidencia;
    private bool _recienVinculado;

    private string Empresa => _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;

    private string PestanaVisible => _pestanas.Any(p => p.Id == PestanaActiva) ? PestanaActiva : PestanaInformacion;

    // «Sin coincidencia» habla del CIF que se buscó: si el contrato se relee con otro, deja de valer.
    private bool SinCoincidencia => _cifSinCoincidencia is { } cif && cif == _fila?.EmpresaCif;

    private bool PuedeInvitar => _puedeEscribir && _fila is { } f && ContratoAccesoUi.AdmiteVinculo(f.Contrato) && InvitacionAltaUi.PuedeEnviar(_invitacion);

    private string BotonInvitacion => Textos[InvitacionAltaUi.ClaveBoton(_invitacion)];

    private string? EstadoInvitacion => InvitacionAltaUi.ClaveEstado(_invitacion, PuedeInvitar) is { } clave ? Textos[clave].Value
        : InvitacionAltaUi.FaltaContacto(_invitacion) ? Textos["InvSinContacto"].Value : null;

    private bool HayMasAcciones => _puedeEscribir && _fila is { Contrato: var c }
        && (ContratoAccesoUi.PuedeEditarFinONotas(c) || ContratoAccesoUi.PuedeRenovar(c) || c.Estado == EstadoContratoAcceso.Finalizado);

    /// <summary>Confirmados y máximo. Sin lectura de actividad dice «Sin dato», nunca cero.</summary>
    private string TrabajadoresDelContrato => Textos["TrabajadoresDeCupo",
        _actividad is { } a ? a.TrabajadoresAsignados.ToString() : Textos["VistaSinDato"].Value,
        ContratoAccesoUi.TextoCupo(_fila?.Contrato.CupoTrabajadores, Textos)];

    private string RutaFicha(string? pestana = null) =>
        pestana is null ? $"/inbound/contratos/{EntidadId}" : $"/inbound/contratos/{EntidadId}?pestana={pestana}";

    // La razón social suele acabar en punto («S.L.») y la frase también.
    private static string SinPuntoDoble(string texto) => texto.Replace("..", ".", StringComparison.Ordinal);

    protected override void OnInitialized() => WorkspaceService.OnEdicionSolicitada += AlSolicitarRenovacion;

    protected override async Task OnParametersSetAsync()
    {
        if (_idCargado != EntidadId)
        {
            Reiniciar();
            await CargarAsync();
            return;
        }

        var visita = _visita;
        if (_puedeEscribir && !await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion))
        {
            if (visita != _visita) return;
            Reiniciar();
            await CargarAsync();
            return;
        }

        await AsegurarAsignacionesAsync();
    }

    private void Reiniciar()
    {
        _idCargado = EntidadId;
        _visita++;
        _fila = null;
        _puedeEscribir = false;
        _pestanas = [];
        _dialogo = Dialogo.Ninguno;
        _invitacion = null;
        _avisoInvitacion = null;
        _invitando = false;
        _cifSinCoincidencia = null;
        _recienVinculado = false;
    }

    private async Task CargarAsync(string? codigoFalloEnvio = null)
    {
        var lectura = ++_lectura;
        var id = EntidadId;
        if (_dialogo == Dialogo.Invitar) _dialogo = Dialogo.Ninguno;
        _invitando = false;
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
                ContratoNoDisponible();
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
            string? avisoInvitacion = null;
            if (puedeEscribir && ContratoAccesoUi.AdmiteVinculo(contrato))
            {
                try
                {
                    invitacion = await Mediator.Send(new ObtenerEstadoInvitacionAltaTecQuery(id));
                    if (InvitacionAltaUi.ClaveAvisoTrasFallo(codigoFalloEnvio, invitacion) is { } clave)
                        avisoInvitacion = Textos[clave];
                }
                catch (Exception)
                {
                    avisoInvitacion = Textos["InvErrorLectura"];
                }

                if (lectura != _lectura) return;
            }

            _fila = fila;
            _nombresPorParticipacion = nombres;
            _actividad = actividad.GetValueOrDefault(id);
            _puedeEscribir = puedeEscribir;
            _invitacion = invitacion;
            _avisoInvitacion = avisoInvitacion;
            _asignaciones = null;
            _asignacionesPedidas = false;
            _pestanas = Pestanas(puedeEscribir, conHistorial);
            if (!puedeEscribir || !AdmiteElDialogo(contrato)) CerrarEdicionQueYaNoProcede();
            AtenderRenovacionSolicitada();
        }
        catch (Exception)
        {
            if (lectura != _lectura) return;
            _errorCarga = true;
            // Reintentar no enseña los datos de la lectura anterior. Con un formulario abierto se conserva lo escrito.
            if (_dialogo == Dialogo.Ninguno) _fila = null;
            // Una petición de renovar no sobrevive a la carga fallida: un reintento no abre nada que nadie pida.
            WorkspaceService.ConsumirEdicionSolicitada(EntidadWorkspace.ContratoAcceso, id);
            return;
        }

        await AsegurarAsignacionesAsync();
    }

    /// <summary>
    /// Fuera de alcance o inexistente: la Query no distingue una cosa de la otra y el panel tampoco. La primera lectura sin contrato
    /// basta: se vacía la ficha, se cierra el formulario y se avisa al listado, sin una segunda consulta que pueda fallar.
    /// </summary>
    private void ContratoNoDisponible()
    {
        _lectura++;
        _fila = null;
        _dialogo = Dialogo.Ninguno;
        _errorCarga = false;
        _noEncontrado = true;
        WorkspaceService.ConsumirEdicionSolicitada(EntidadWorkspace.ContratoAcceso, EntidadId);
        AvisarAlListado(EntidadId);
    }

    // El vínculo y la invitación deciden su cierre con sus propios mensajes; el alta no depende del estado de este contrato.
    private bool AdmiteElDialogo(ContratoAccesoDto contrato) => _dialogo switch
    {
        Dialogo.Condiciones => ContratoAccesoUi.PuedeEditarCondiciones(contrato),
        Dialogo.FinYNotas => ContratoAccesoUi.PuedeEditarFinONotas(contrato),
        Dialogo.Renovar => ContratoAccesoUi.PuedeRenovar(contrato),
        _ => true,
    };

    private void CerrarEdicionQueYaNoProcede()
    {
        if (_dialogo is not (Dialogo.Condiciones or Dialogo.FinYNotas or Dialogo.Renovar)) return;
        CerrarDialogo();
        ToastService.Mostrar(Textos["EdicionNoDisponible"], TonoToast.Advertencia);
    }

    private void AlSolicitarRenovacion() => _ = InvokeAsync(() =>
    {
        AtenderRenovacionSolicitada();
        StateHasChanged();
    });

    // Antes de tener el contrato no se consume: la atiende el final de la carga, con el estado que acaba de leer.
    private void AtenderRenovacionSolicitada()
    {
        if (_fila is not { } fila || fila.Contrato.Id != EntidadId
            || !WorkspaceService.ConsumirEdicionSolicitada(EntidadWorkspace.ContratoAcceso, EntidadId)) return;
        if (_puedeEscribir && ContratoAccesoUi.PuedeRenovar(fila.Contrato)) Abrir(Dialogo.Renovar);
        // La fila ofrecía renovar un contrato que ya no lo admite: el listado también tiene que releerlo.
        else AvisarAlListado(EntidadId);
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
        _asignacionesPedidas = true;
        var lectura = _lectura;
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

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_enfocarMenu || _dialogo != Dialogo.Ninguno) return;
        _enfocarMenu = false;
        if (!HayMasAcciones || _menu is null) return;
        try
        {
            await _menu.EnfocarDisparadorAsync();
        }
        catch (Exception)
        {
            // Como en Modal, el panel se puede seguir usando aunque falle la gestión del foco.
        }
    }

    private void CerrarDialogo()
    {
        _enfocarMenu |= _dialogo is Dialogo.FinYNotas or Dialogo.Renovar or Dialogo.Alta;
        _dialogo = Dialogo.Ninguno;
    }

    private void Abrir(Dialogo dialogo)
    {
        if (_dialogo != Dialogo.Ninguno || (dialogo == Dialogo.Invitar && !PuedeInvitar)) return;
        _dialogo = dialogo;
    }

    /// <summary>
    /// Relee el contrato tras un error sin desmontar el formulario, que conserva lo escrito y recibe la versión vigente.
    /// Verdadero si hay lectura nueva, falso si el contrato ya no se ve y nulo si no se pudo saber.
    /// </summary>
    private async Task<bool?> ReleerContratoAsync(Action<ContratoAccesoDto>? alRecibir = null)
    {
        var lectura = _lectura;
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lectura) return null;
            var contrato = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(EntidadId) { IncluirActividades = true });
            if (lectura != _lectura) return null;
            if (contrato is null) return false;
            alRecibir?.Invoke(contrato);
            var ficha = await Resolutor.ResolverFichaAsync(contrato);
            if (lectura != _lectura) return null;
            (_fila, _nombresPorParticipacion) = ficha;
            return true;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Relee el contrato con un formulario abierto, que conserva lo escrito. Se cierra si el contrato ya no se ve o ya no admite esa edición.
    /// </summary>
    private async Task RefrescarContratoAsync()
    {
        var lectura = _lectura;
        // El cierre lo decide el contrato recibido, aunque después falle la lectura de los nombres.
        ContratoAccesoDto? recibido = null;
        var leido = await ReleerContratoAsync(c => recibido = c);
        if (lectura != _lectura) return;
        if (leido == false)
        {
            ContratoNoDisponible();
            return;
        }

        AvisarAlListado(EntidadId);
        if (recibido is null || AdmiteElDialogo(recibido)) return;
        CerrarEdicionQueYaNoProcede();
        await CargarAsync();
    }

    // Guardar el fin y las notas no ha salido: aquí se relee el contrato entero y el listado también.
    private Task RecargarTrasConflictoAsync()
    {
        AvisarAlListado(EntidadId);
        return CargarAsync();
    }

    /// <summary>Tras un vínculo que no salió: si el contrato ya no lo admite, cierra el diálogo y enseña lo que hay ahora.</summary>
    private async Task RefrescarVinculoAsync()
    {
        var lectura = _lectura;
        // La invitación solo se vuelve a ofrecer con una lectura nueva.
        _invitacion = null;
        _avisoInvitacion = null;
        // El cierre lo decide el contrato recibido, aunque después falle la lectura de los nombres.
        ContratoAccesoDto? recibido = null;
        var leido = await ReleerContratoAsync(c => recibido = c);
        if (lectura != _lectura) return;
        if (leido == false)
        {
            ContratoNoDisponible();
            return;
        }

        AvisarAlListado(EntidadId);
        if (recibido is { } contrato && !ContratoAccesoUi.AdmiteVinculo(contrato))
        {
            _dialogo = Dialogo.Ninguno;
            ToastService.Mostrar(Textos["VincYaNoProcede"], TonoToast.Advertencia);
            await CargarAsync();
            return;
        }

        EstadoInvitacionAltaTecDto? invitacion = null;
        var fallo = leido is null;
        if (!fallo)
        {
            try
            {
                invitacion = await Mediator.Send(new ObtenerEstadoInvitacionAltaTecQuery(EntidadId));
            }
            catch (Exception)
            {
                fallo = true;
            }
        }

        if (lectura != _lectura) return;
        _invitacion = invitacion;
        _avisoInvitacion = fallo ? Textos["InvErrorLectura"].Value : null;
    }

    private async Task VinculadoAsync(int visita, ContratoAccesoFila vinculada)
    {
        // El contrato cambió aunque el panel ya enseñe otro: el listado se entera siempre.
        AvisarAlListado(vinculada.Contrato.Id);
        if (visita != _visita) return;
        _dialogo = Dialogo.Ninguno;
        _cifSinCoincidencia = null;
        _recienVinculado = true;
        var clave = vinculada.Contrato.Estado == EstadoContratoAcceso.PendienteDeConfirmar ? "ToastVinculado" : "ToastVinculadoSinConfirmar";
        ToastService.Mostrar(SinPuntoDoble(Textos[clave, vinculada.CentroNombre ?? Textos["CentroNoDisponible"].Value, Empresa]), TonoToast.Exito);
        await CargarAsync();
    }

    private async Task GuardadoAsync(int visita, Guid contratoId, string aviso)
    {
        AvisarAlListado(contratoId);
        ToastService.Mostrar(aviso, TonoToast.Exito);
        if (visita != _visita) return;
        CerrarDialogo();
        await CargarAsync();
    }

    private void AltaTerminada(int visita, Guid contratoId, int cantidad)
    {
        AvisarAlListado(contratoId);
        ToastService.Mostrar(cantidad == 1 ? Textos["ToastAlta"] : Textos["ToastAltaAgrupada", cantidad], TonoToast.Exito);
        if (visita == _visita) CerrarDialogo();
    }

    private async Task InvitarAsync()
    {
        if (_invitando || _fila is not { } fila) return;
        var lectura = _lectura;
        _invitando = true;
        Result resultado;
        try
        {
            var puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
            if (lectura != _lectura) return;
            if (!puedeEscribir || !PuedeInvitar)
            {
                _invitacion = null;
                return;
            }

            var versionFallida = InvitacionAltaUi.EsReintento(_invitacion) ? _invitacion?.Version : null;
            resultado = await Mediator.Send(new InvitarAlAltaTecCommand(fila.Contrato.Id, fila.Contrato.Version, versionFallida));
        }
        catch (Exception)
        {
            // Puede haberse enviado: no se vuelve a ofrecer hasta tener una lectura nueva.
            AvisarAlListado(fila.Contrato.Id);
            if (lectura != _lectura) return;
            _invitacion = null;
            _avisoInvitacion = Textos["VistaInvReabrir"];
            return;
        }
        finally
        {
            if (lectura == _lectura)
            {
                _invitando = false;
                _dialogo = Dialogo.Ninguno;
            }
        }

        AvisarAlListado(fila.Contrato.Id);
        if (lectura != _lectura) return;
        if (resultado.EsFallido && InvitacionAltaUi.ClaveCierre(resultado.Error.Codigo) is { } cierre)
        {
            _invitacion = null;
            _avisoInvitacion = Textos[cierre];
            return;
        }

        // El cotejo nunca se describe por su resultado. La relectura decide si cabe un reintento y con qué versión.
        await CargarAsync(resultado.EsFallido ? resultado.Error.Codigo : null);
    }

    private void AvisarAlListado(Guid contratoId) =>
        WorkspaceService.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, contratoId);

    public void Dispose()
    {
        WorkspaceService.OnEdicionSolicitada -= AlSolicitarRenovacion;
        _visita++;
        _lectura++;
    }
}
