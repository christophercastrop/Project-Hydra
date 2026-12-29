using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;

/// <summary>
/// Detalle de un contrato de acceso (tarjeta 11 de Inbound). Una lectura (<see cref="ObtenerContratoAccesoPorIdQuery"/>) y las
/// acciones de B-05 permiten editar fin y notas, renovar, fijar condiciones, suspender, reanudar, finalizar, eliminar, vincular
/// con la Empresa contratista e invitarla al alta. Cada acción lleva la <c>Version</c> leída para detectar cambios concurrentes.
/// Los botones se ofrecen según el estado efectivo del contrato. La autoridad es la de cada Command.
/// </summary>
public partial class ContratoAccesoDetalle
{
    private enum AccionContrato
    {
        Ninguna,
        Invitar,
        Finalizar,
        Suspender,
        Reanudar,
        Eliminar,
    }

    [Parameter] public Guid Id { get; set; }

    /// <summary>Viene del botón «Editar» del listado: abre la edición de condiciones al cargar.</summary>
    [SupplyParameterFromQuery(Name = "editar")] public bool? Editar { get; set; }
    [SupplyParameterFromQuery(Name = "pestana")] public string? Pestana { get; set; }

    [CascadingParameter] private Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IServiceProvider ServiciosDelCircuito { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IActividadDeContratoAcceso Actividad { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private ContratoAccesoFila? _fila;
    private IReadOnlyDictionary<Guid, string>? _nombresPorParticipacion;
    private ActividadDeContrato? _actividad;
    private IReadOnlyList<AsignacionContratoAccesoDto>? _asignaciones;
    private bool _asignacionesReleidas;
    private bool _errorAsignaciones;
    private ResultadoAsignaciones? _resultadoAsignaciones;
    // El resultado de la decisión se conserva. El total solo describe la lectura visible.
    private ResultadoAsignaciones? ResultadoPanel =>
        _resultadoAsignaciones?.ConfirmadasEnBloque is { } cantidad && _asignacionesReleidas
            ? _resultadoAsignaciones with { Avisos = [Textos["AsigBloqueConTotal", cantidad, TotalConfirmadas]] }
            : _resultadoAsignaciones;
    private int _revisionTrabajadores;
    private int Pendientes => _asignaciones?.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) ?? 0;
    private int Rechazadas => _asignaciones?.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.Rechazada) ?? 0;
    private int TotalConfirmadas => _asignaciones?.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada) ?? 0;
    private readonly SerieDeLecturas _serie = new();
    private int _lecturaFicha;
    private string? _horaAsignaciones;
    private IReadOnlyList<PestanaDefinicion> _pestanas = [];
    private string _pestanaActiva = PestanaTrabajadores;
    private bool _cargando = true;
    private bool _noEncontrado;
    private bool _errorCarga;
    private bool _renovando;
    private bool _vinculando;
    private bool _sinDocumentosDeTrabajador;
    private bool _incluirAlAbrir;
    private bool _puedeIncluir;
    private bool _puedeEscribir;
    private EstadoInvitacionAltaTecDto? _invitacion;
    private string? _avisoInvitacion;
    private bool _envioSinEstado;
    private bool _editandoCondiciones;
    private bool _editandoFinYNotas;
    private bool _dandoDeAlta;
    private bool _editarYaAbierto;
    private DateOnly _fechaCierreMostrada;
    private AccionContrato _accion = AccionContrato.Ninguna;
    private PanelParticipacionesContrato? _participaciones;
    private Guid? _participacionHistorial;
    private PanelActividadesContrato? _actividades;
    private bool _enProgreso;
    private string? _errorAccion;
    private Guid _idCargado;
    // La visita sobrevive a las relecturas del mismo contrato, pero no a salir de su ficha y volver.
    private int _visita;

    private const string PestanaSolicitudes = "Solicitudes";
    private const string PestanaTrabajadores = "Trabajadores";
    private const string PestanaParticipaciones = "Participaciones";
    private const string PestanaActividades = "Actividades";
    private const string PestanaEmpresas = "Empresas";
    private const string PestanaRequerimientos = "Requerimientos";

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
        [new BreadcrumbElemento(Textos["TituloPagina"]), new BreadcrumbElemento(_fila?.CentroNombre ?? "…")];

    private EstadoContratoAcceso? Estado => _fila?.Contrato.Estado;

    private bool DialogoCabeceraAbierto => _accion != AccionContrato.Ninguna || _renovando || _vinculando || _editandoCondiciones || _editandoFinYNotas || _dandoDeAlta;
    private bool PuedeAbrirDialogo => !DialogoCabeceraAbierto && _participaciones?.DialogoAbierto != true && _actividades?.DialogoAbierto != true;

    private bool Vinculado => _fila?.Contrato.Vinculado == true;

    // Vincular con la Empresa contratista mientras el contrato no esté cerrado. Renovar y Finalizar siguen por estado, vinculado o no: el alta
    // crea contratos Activos sin vincular y quitarlos dejaría un contrato ya empezado sin salida. La autoridad es la de
    // VincularTenantContratistaCommand; la pantalla solo ofrece el botón a quien escribe.
    private bool PuedeVincular =>
        _fila is { } f && ContratoAccesoUi.AdmiteVinculo(f.Contrato);

    // La búsqueda es por CIF: con DNI o NIE el contrato sigue sin vincular, pero no se ofrece buscar. La invitación al alta no cambia.
    private bool PuedeBuscarCuenta => PuedeVincular && !ContratoAccesoUi.EsPersonaFisica(_fila?.EmpresaCif);

    private bool PuedeInvitar => PuedeVincular && _puedeEscribir && InvitacionAltaUi.PuedeEnviar(_invitacion);

    private string BotonInvitacion => Textos[InvitacionAltaUi.ClaveBoton(_invitacion)];
    private string? MotivoSinInvitacion =>
        PuedeVincular && InvitacionAltaUi.ClaveMotivo(_invitacion) is { } clave ? Textos[clave].Value : null;
    private bool MostrarInvitacion => _puedeEscribir
        && (_avisoInvitacion is not null || PuedeInvitar || MotivoSinInvitacion is not null || EstadoInvitacion is not null);

    private string? EstadoInvitacion => InvitacionAltaUi.ClaveEstado(_invitacion, PuedeInvitar) is { } clave ? Textos[clave].Value : null;

    // El diálogo de vincular solo tiene un hueco para lo que se sabe de la invitación.
    private string? EstadoYMotivoInvitacion => (EstadoInvitacion, MotivoSinInvitacion) switch
    {
        ({ } estado, { } motivo) => $"{estado} {motivo}",
        var (estado, motivo) => estado ?? motivo,
    };

    private bool PuedeRenovar => _fila is { } f && ContratoAccesoUi.PuedeRenovar(f.Contrato);

    private bool PuedeEditarFinONotas => _puedeEscribir && _fila is { } f && ContratoAccesoUi.PuedeEditarFinONotas(f.Contrato);

    private string ClaveEditarFinYNotas => ContratoAccesoUi.ClaveEditarFinYNotas(_fila!.Contrato);

    private bool PuedeEditarCondiciones => _fila is { } f && ContratoAccesoUi.PuedeEditarCondiciones(f.Contrato);

    // Finalizar desde Activo o Suspendido y con el contrato ya empezado (el cierre no puede ser anterior al inicio): ContratoAccesoUi.PuedeFinalizar.
    private bool PuedeFinalizar => _fila is { } f && ContratoAccesoUi.PuedeFinalizar(f.Contrato.Estado, f.Contrato.FechaInicio, DiaDeNegocio.Hoy());

    private bool PuedeSuspender => _puedeEscribir && _fila is { } f && ContratoAccesoUi.PuedeSuspender(f.Contrato);

    private bool PuedeReanudar => _puedeEscribir && _fila is { } f && ContratoAccesoUi.PuedeReanudar(f.Contrato);

    // Tras un cambio simultáneo la ficha se relee con el diálogo abierto: si el contrato ya no admite la acción, no se confirma.
    private bool AccionDisponible => _accion switch
    {
        AccionContrato.Suspender => PuedeSuspender,
        AccionContrato.Reanudar => PuedeReanudar,
        _ => true,
    };

    // Un Finalizado no se reabre: se da de alta otro con la misma Empresa contratista y el mismo Centro ya elegidos.
    private bool PuedeDarDeAltaDeNuevo => _puedeEscribir && _fila is { } f && f.Contrato.Estado == EstadoContratoAcceso.Finalizado;

    private Task AbrirContratoNuevoAsync(Guid contratoId)
    {
        _dandoDeAlta = false;
        ToastService.Mostrar(Textos["ToastAlta"], TonoToast.Exito);
        Navegacion.NavigateTo($"/inbound/contratos/{contratoId}");
        return Task.CompletedTask;
    }

    private Task ContratosNuevosAsync(int cantidad)
    {
        _dandoDeAlta = false;
        ToastService.Mostrar(Textos["ToastAltaAgrupada", cantidad], TonoToast.Exito);
        Navegacion.NavigateTo("/inbound/contratos");
        return Task.CompletedTask;
    }

    // DN1 (DECISION_LOG): un contrato solo se elimina si está Cancelado o no ha empezado.
    private bool PuedeEliminar => _fila is { } f && ContratoAccesoUi.PuedeEliminar(f.Contrato.Estado, f.Contrato.FechaInicio, DiaDeNegocio.Hoy());

    // El aviso de «solo se vincula una vez» manda a la salida que esta pantalla ofrece de verdad en el estado del contrato; con el
    // contrato en estado final no se enseña (no hay nada que corregir), y quien no puede escribir no ve los botones de esa salida: a esa persona
    // solo se le dice que se vincula una vez.
    private string? TextoCorregirVinculo => _fila is { } f
        ? ContratoAccesoUi.SalidaParaCorregir(f.Contrato.Estado, f.Contrato.FechaInicio, DiaDeNegocio.Hoy()) switch
        {
            SalidaDeCorreccion.Cerrado => null,
            _ when !_puedeEscribir => Textos["VincAvisoUnaVez"].Value,
            SalidaDeCorreccion.Finalizar => Textos["VincAvisoCorregir"].Value,
            SalidaDeCorreccion.Eliminar => Textos["VincAvisoCorregirEliminar"].Value,
            SalidaDeCorreccion.Soporte => Textos["VincAvisoCorregirSoporte"].Value,
            _ => Textos["VincAvisoUnaVez"].Value,
        }
        : null;

    private string IconoPestana => _pestanaActiva switch
    {
        PestanaTrabajadores => "trabajadores",
        PestanaEmpresas => "empresas",
        PestanaRequerimientos => "documentos",
        _ => "documentos",
    };

    private string TituloVacioPestana => _pestanaActiva switch
    {
        PestanaTrabajadores => Textos["VacioTrabajadoresTitulo"],
        PestanaEmpresas => Textos["VacioEmpresasTitulo"],
        _ => Textos["VacioSolicitudesTitulo"],
    };

    private string DescripcionVacioPestana => _pestanaActiva switch
    {
        PestanaTrabajadores => Textos["VacioTrabajadoresDescripcion"],
        PestanaEmpresas => Textos["VacioEmpresasDescripcion"],
        _ => Textos["VacioSolicitudesDescripcion"],
    };

    /// <summary>La Empresa contratista del contrato, para el pie de «No aplica» en la pestaña «Requerimientos».</summary>
    private string EmpresaDelContrato => _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;

    private string TituloAccion => _accion switch
    {
        AccionContrato.Invitar => BotonInvitacion,
        AccionContrato.Finalizar => Textos["FinalizarTitulo"],
        AccionContrato.Suspender => Textos["BotonSuspender"],
        AccionContrato.Reanudar => Textos["BotonReanudar"],
        _ => Textos["EliminarTitulo"],
    };

    private string MensajeAccion
    {
        get
        {
            var empresa = _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;
            return _accion switch
            {
                AccionContrato.Invitar => Textos["InvConfirmacion", empresa],
                // Un Suspendido ya no da acceso y finalizarlo no se lo devuelve (ContratoAcceso.Finalizar): no «deja» de darlo.
                AccionContrato.Finalizar => Textos[Estado == EstadoContratoAcceso.Suspendido ? "FinalizarMensajeSuspendido" : "FinalizarMensaje",
                    empresa, ContratoAccesoUi.Fecha(_fechaCierreMostrada)],
                // Si el contrato ya no da acceso, no se anuncia una pérdida que no hay.
                AccionContrato.Suspender => Textos[_fila?.Contrato is { } c && ContratoAccesoUi.DariaAcceso(c, DiaDeNegocio.Hoy())
                    ? "SuspenderMensaje" : "SuspenderMensajeSinAcceso", empresa],
                AccionContrato.Reanudar => MensajeReanudar(empresa),
                _ => Textos["EliminarMensaje", empresa],
            };
        }
    }

    // Reanudar devuelve el estado, no la vigencia, el vínculo ni la Participación: solo promete acceso si el contrato puede darlo.
    private string MensajeReanudar(string empresa)
    {
        if (_fila?.Contrato is not { } contrato)
            return Textos["ReanudarMensaje", empresa];
        var hoy = DiaDeNegocio.Hoy();
        var participa = ContratoAccesoUi.PrincipalParticipa(contrato, contrato.FechaInicio > hoy ? contrato.FechaInicio : hoy);
        if (contrato.FechaFin is { } fin && fin < hoy)
        {
            var clave = (participa, contrato.Vinculado) switch
            {
                (true, true) => "ReanudarMensajeVencido",
                (true, false) => "ReanudarMensajeVencidoSinVincular",
                (false, true) => "ReanudarMensajeVencidoSinParticipacion",
                (false, false) => "ReanudarMensajeVencidoSinParticipacionSinVincular",
            };
            return Textos[clave, empresa, ContratoAccesoUi.Fecha(fin)];
        }
        if (!participa)
            return Textos[contrato.Vinculado ? "ReanudarMensajeSinParticipacion" : "ReanudarMensajeSinParticipacionSinVincular", empresa];
        if (!contrato.Vinculado)
            return Textos["ReanudarMensajeSinVincular", empresa];
        return contrato.FechaInicio > hoy
            ? Textos["ReanudarMensajeSinEmpezar", empresa, ContratoAccesoUi.Fecha(contrato.FechaInicio)]
            : Textos["ReanudarMensaje", empresa];
    }

    /// <summary>Lo que cambia y lo que no al suspender o reanudar, según lo que hacen hoy la portería, las credenciales y la lectura.</summary>
    private IReadOnlyList<string> ConsecuenciasAccion
    {
        get
        {
            // Si tras releer la ficha la acción ya no procede, tampoco se describe lo que haría.
            if (_accion is not (AccionContrato.Suspender or AccionContrato.Reanudar) || !AccionDisponible || _fila?.Contrato is not { } contrato)
                return [];

            var suspende = _accion == AccionContrato.Suspender;
            var empresa = EmpresaDelContrato;
            var hoy = DiaDeNegocio.Hoy();
            var lista = new List<string>();
            if (ContratoAccesoUi.EmpresasParticipantes(contrato) is > 1 and var participantes)
                lista.Add(Textos["SuspensionAfectaAVarias", participantes]);
            if (contrato.ContratoGeneralId is not null)
                lista.Add(Textos[suspende ? "SuspenderDelGeneral" : "ReanudarDelGeneral", empresa]);
            if (suspende)
                lista.Add(Textos["SuspenderSalida"]);
            if (contrato.Vinculado && suspende)
                lista.Add(Textos["SuspenderCredenciales"]);
            // La portería y la lectura de documentos exigen además vigencia del contrato y de la Participación.
            if (ContratoAccesoUi.DariaAcceso(contrato, hoy))
                lista.Add(Textos[suspende ? "SuspenderDocumentacion" : "ReanudarCredenciales"]);
            if (suspende)
                lista.Add(Textos["SuspenderFechaFin"]);
            // Una Empresa contratista retirada ya no ve el contrato en su cuenta.
            lista.Add(suspende && contrato.Vinculado && ContratoAccesoUi.PrincipalSigueEnElContrato(contrato, hoy)
                ? Textos["SuspenderSinAvisoVinculada", empresa, Textos["EstadoSuspendido"].Value]
                : Textos["SuspensionSinAviso", empresa]);
            return lista;
        }
    }

    private string TextoConfirmarAccion => _accion switch
    {
        AccionContrato.Invitar => BotonInvitacion,
        AccionContrato.Finalizar => Textos["BotonFinalizar"],
        AccionContrato.Suspender => Textos["BotonSuspender"],
        AccionContrato.Reanudar => Textos["BotonReanudar"],
        _ => Textos["BotonEliminar"],
    };

    protected override async Task OnParametersSetAsync()
    {
        if (_pestanas.Count == 0)
        {
            _pestanas =
            [
                new PestanaDefinicion(PestanaSolicitudes, Textos["PestanaSolicitudes"]) { Proximamente = true },
                new PestanaDefinicion(PestanaTrabajadores, Textos["PestanaTrabajadores"]),
                new PestanaDefinicion(PestanaParticipaciones, TextosParticipaciones["Pestana"]),
                new PestanaDefinicion(PestanaActividades, TextosActividades["Pestana"]),
                new PestanaDefinicion(PestanaEmpresas, Textos["PestanaEmpresas"]) { Proximamente = true },
                new PestanaDefinicion(PestanaRequerimientos, Textos["PestanaRequerimientos"]),
            ];
        }

        var visita = _visita;
        if (_idCargado != Id || (_puedeEscribir && !await PuedeEscribirAsync()))
        {
            if (visita != _visita) return;
            ReiniciarFicha();
            await CargarAsync();
        }
    }

    // Desmontar también los diálogos que viven fuera del esqueleto antes de esperar la nueva ficha.
    private void ReiniciarFicha()
    {
        if (_idCargado != Id)
        {
            _editarYaAbierto = false;
            _pestanaActiva = _pestanas.FirstOrDefault(p => string.Equals(p.Id, Pestana, StringComparison.OrdinalIgnoreCase))?.Id
                ?? PestanaTrabajadores;
        }
        _incluirAlAbrir = _sinDocumentosDeTrabajador = _puedeIncluir = false;
        _idCargado = Id;
        _visita++;
        _fila = null;
        _puedeEscribir = false;
        _participaciones = null;
        _actividades = null;
        _participacionHistorial = null;
        _renovando = false;
        _vinculando = false;
        _editandoCondiciones = false;
        _editandoFinYNotas = false;
        _dandoDeAlta = false;
        _accion = AccionContrato.Ninguna;
        _enProgreso = false;
        _errorAccion = null;
        _resultadoAsignaciones = null;
        ReiniciarInvitacion();
    }

    private void ReiniciarInvitacion()
    {
        _invitacion = null;
        _avisoInvitacion = null;
        _envioSinEstado = false;
    }

    private Task CargarAsync() => CargarFichaAsync(Id, mostrarEsqueleto: true);

    private Task ReleerFichaAsync(Guid contratoId) => CargarFichaAsync(contratoId, mostrarEsqueleto: true);

    private Task ActualizarActividadesAsync(Guid contratoId)
    {
        if (Id != contratoId) return Task.CompletedTask;
        // El panel se monta con la ficha releída, también si hubo que reintentar la lectura.
        _pestanaActiva = PestanaRequerimientos;
        return ReleerFichaAsync(contratoId);
    }

    // El panel de Trabajadores se desmonta al cambiar de pestaña: qué contratos tienen una decisión sin respuesta lo guarda la ficha.
    private readonly HashSet<Guid> _decisionesEnCurso = [];

    private void AnotarDecisionEnCurso((Guid ContratoId, bool Pendiente) envio)
    {
        if (envio.Pendiente) _decisionesEnCurso.Add(envio.ContratoId);
        else _decisionesEnCurso.Remove(envio.ContratoId);
    }

    // La ficha conserva el resultado aunque falle la relectura y se desmonte el panel.
    private Task TrasDecidirAsync(ResultadoAsignaciones resultado)
    {
        if (resultado.ContratoId != Id) return Task.CompletedTask;
        _resultadoAsignaciones = resultado;
        return ActualizarTrabajadoresAsync(resultado.ContratoId);
    }

    private async Task ActualizarTrabajadoresAsync(Guid contratoId)
    {
        await CargarFichaAsync(contratoId, mostrarEsqueleto: false);
        ServiciosDelCircuito.GetService<CaeManager.Web.Components.Layout.RefrescoContadoresMenu>()?.Solicitar();
    }

    private async Task CargarFichaAsync(Guid contratoId, bool mostrarEsqueleto, string? codigoFalloEnvio = null)
    {
        if (Id != contratoId) return;
        var lectura = ++_lecturaFicha;
        if (_accion == AccionContrato.Invitar)
        {
            _accion = AccionContrato.Ninguna;
            _enProgreso = false;
        }
        ReiniciarInvitacion();
        // Mientras se relee la ficha, las filas visibles pueden ser anteriores a la decisión.
        _asignacionesReleidas = false;
        _cargando = mostrarEsqueleto;
        _noEncontrado = false;
        _errorCarga = false;
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lecturaFicha) return;
            var contrato = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(contratoId) { IncluirActividades = true });
            if (lectura != _lecturaFicha) return;
            if (contrato is null)
            {
                // Fuera de alcance o inexistente: la Query devuelve null y la página no distingue una cosa de la otra.
                MostrarNoEncontrado();
                return;
            }

            var (fila, nombresPorParticipacion) = await Resolutor.ResolverFichaAsync(contrato);
            if (lectura != _lecturaFicha) return;

            var actividades = await Actividad.ObtenerAsync([contrato.Id]);
            var puedeEscribir = await PuedeEscribirAsync();
            if (lectura != _lecturaFicha) return;
            if (puedeEscribir)
            {
                try
                {
                    var invitacion = await Mediator.Send(new ObtenerEstadoInvitacionAltaTecQuery(contrato.Id));
                    if (lectura != _lecturaFicha) return;
                    _invitacion = invitacion;
                    _envioSinEstado = invitacion is null && codigoFalloEnvio is not null;
                    _avisoInvitacion = codigoFalloEnvio switch
                    {
                        null => null,
                        _ when _envioSinEstado => Textos["InvNoDisponible"].Value,
                        "InvitacionAltaTec.YaSolicitada" => null,
                        _ when FalloCorreoSinEnvio.Acreditado(codigoFalloEnvio) => null,
                        _ => Textos["InvErrorEnvio"].Value,
                    };
                }
                catch (Exception)
                {
                    if (lectura != _lecturaFicha) return;
                    _avisoInvitacion = Textos["InvErrorLectura"];
                }
            }
            IReadOnlyList<AsignacionContratoAccesoDto>? asignaciones = null;
            var errorAsignaciones = false;
            // La consulta de asignaciones exige GestionarInbound, también para leer las filas.
            if (puedeEscribir && contrato.Vinculado)
            {
                try
                {
                    asignaciones = await Mediator.Send(new ObtenerAsignacionesContratoAccesoQuery(contrato.Id));
                }
                catch (Exception)
                {
                    errorAsignaciones = true;
                }
            }

            if (lectura != _lecturaFicha) return;
            if (_pestanaActiva != PestanaRequerimientos)
            {
                var aviso = await LeerAvisoAsync(contrato, puedeEscribir);
                if (lectura != _lecturaFicha) return;
                (_sinDocumentosDeTrabajador, _puedeIncluir) = aviso;
            }
            _fila = fila;
            _nombresPorParticipacion = nombresPorParticipacion;
            _actividad = actividades.TryGetValue(contrato.Id, out var actividad) ? actividad : null;
            _puedeEscribir = puedeEscribir;
            if (_editandoFinYNotas && !PuedeEditarFinONotas)
            {
                _editandoFinYNotas = false;
                ToastService.Mostrar(Textos["EdicionNoDisponible"], TonoToast.Advertencia);
            }
            _asignaciones = asignaciones;
            _asignacionesReleidas = asignaciones is { Count: > 0 };
            _errorAsignaciones = errorAsignaciones;
            _horaAsignaciones = DiaDeNegocio.AhoraEnHoraPeninsular().ToString("HH:mm");
            _revisionTrabajadores++;
            _pestanas = _pestanas.Select(p => p.Id != PestanaTrabajadores ? p : p with
            {
                Contador = Pendientes > 0 ? new ContadorPestana(Pendientes, Textos["AsigPorDecidir"]) : null,
            }).ToArray();

            // ?editar=true solo abre la edición a quien puede escribir: la autoridad es la del Command, pero la pantalla no ofrece lo que no puede ejecutar.
            if (Editar == true && !_editarYaAbierto && PuedeEditarCondiciones && _puedeEscribir && PuedeAbrirDialogo)
            {
                _editarYaAbierto = true;
                _editandoCondiciones = true;
            }
        }
        catch (Exception)
        {
            if (lectura == _lecturaFicha) _errorCarga = true;
        }
        finally
        {
            if (lectura == _lecturaFicha) _cargando = false;
        }
    }

    // Los Commands de vincular piden GestionarInbound (lado de gestión y rol con escritura, IAutorizacionInbound). La pantalla no tiene
    // forma de preguntar esa capacidad sin una Query nueva, y las demás pantallas de Inbound resuelven la visibilidad con SoloConEscritura:
    // quien ve esta ficha ya pasó LeerInbound (la Query devuelve null sin ella), así que el rol con escritura es lo que le falta a GestionarInbound.
    // Es un filtro de presentación: la barrera es la del Command.
    private Task<bool> PuedeEscribirAsync() => SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);

    /// <summary>
    /// Vuelve a leer el contrato sin remontar la ficha ni sus formularios. El cajón de condiciones necesita recibir esa lectura
    /// para actualizar los campos y su versión juntos antes de habilitar otro guardado tras un conflicto.
    /// </summary>
    private async Task RefrescarTrasFalloAsync()
    {
        if (await ReleerContratoAsync() == false) MostrarNoEncontrado();
    }

    /// <summary>
    /// El contrato ya no se ve: no queda nada de la ficha anterior ni acción que repetir sobre él. Tampoco el resultado de la última
    /// decisión, que nombra a Trabajadores. Un fallo de lectura no pasa por aquí: ese resultado se conserva.
    /// </summary>
    private void MostrarNoEncontrado()
    {
        _noEncontrado = true;
        _fila = null;
        _nombresPorParticipacion = null;
        _asignaciones = null;
        _resultadoAsignaciones = null;
        ReiniciarInvitacion();
        _accion = AccionContrato.Ninguna;
        _renovando = _vinculando = _editandoCondiciones = _editandoFinYNotas = _dandoDeAlta = false;
    }

    /// <summary>
    /// Tras un vínculo que no salió: si el contrato ya no lo admite, cierra el diálogo. La invitación solo se vuelve a ofrecer con
    /// una lectura nueva; si falla, la ficha lo dice en vez de recomendarla con datos anteriores.
    /// </summary>
    private async Task RefrescarVinculoAsync()
    {
        var lectura = _lecturaFicha;
        ReiniciarInvitacion();
        // El cierre lo decide el contrato recibido, aunque después falle la lectura de los nombres.
        ContratoAccesoDto? recibido = null;
        var leido = await ReleerContratoAsync(c => recibido = c);
        if (lectura != _lecturaFicha) return;
        if (leido == false || (recibido is { } contrato && !ContratoAccesoUi.AdmiteVinculo(contrato)))
        {
            _vinculando = false;
            ToastService.Mostrar(Textos["VincYaNoProcede"], TonoToast.Advertencia);
            if (leido == false) MostrarNoEncontrado();
            else await CargarAsync();
            return;
        }

        EstadoInvitacionAltaTecDto? invitacion = null;
        var fallo = leido is null;
        if (!fallo && _puedeEscribir)
        {
            try
            {
                invitacion = await Mediator.Send(new ObtenerEstadoInvitacionAltaTecQuery(Id));
            }
            catch (Exception)
            {
                fallo = true;
            }
        }

        if (lectura != _lecturaFicha) return;
        _invitacion = invitacion;
        _avisoInvitacion = fallo ? Textos["InvErrorLectura"].Value : null;
    }

    /// <summary>Verdadero si la ficha tiene la lectura nueva, falso si el contrato ya no se ve y nulo si no se pudo saber.</summary>
    private async Task<bool?> ReleerContratoAsync(Action<ContratoAccesoDto>? alRecibir = null)
    {
        var lectura = _lecturaFicha;
        try
        {
            using var turno = await _serie.TomarAsync(CancellationToken.None);
            if (lectura != _lecturaFicha) return null;
            var contrato = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(Id) { IncluirActividades = true });
            if (lectura != _lecturaFicha) return null;
            if (contrato is null) return false;
            alRecibir?.Invoke(contrato);
            var ficha = await Resolutor.ResolverFichaAsync(contrato);
            if (lectura != _lecturaFicha) return null;
            (_fila, _nombresPorParticipacion) = ficha;
            return true;
        }
        catch (Exception)
        {
            // Se conserva la lectura anterior. Si hubo un conflicto, el cajón mantiene el guardado bloqueado.
            return null;
        }
    }

    // NivelHoy ya resuelve las capas, los «No aplica» generales y las inclusiones vigentes.
    private static bool SinDocumentosDeTrabajador(RequisitosNoAplicaContratoDto? datos) =>
        datos is { ContratoCerrado: false }
        && !datos.Requisitos.Any(r => r.Entidad == EntidadRequisito.Trabajador && r.NivelHoy is not null)
        && !datos.Inclusiones.Any(i => i.Entidad == EntidadRequisito.Trabajador && i.NivelHoy is not null);

    private async Task<(bool Avisar, bool PuedeIncluir)> LeerAvisoAsync(ContratoAccesoDto contrato, bool puedeEscribir)
    {
        if (!contrato.EstaAbierto) return default;
        var avisar = false;
        try
        {
            var datos = await Mediator.Send(new ObtenerRequisitosNoAplicaContratoQuery(contrato.Id));
            avisar = datos?.ContratoAccesoId == contrato.Id && SinDocumentosDeTrabajador(datos);
            if (!avisar || !puedeEscribir) return (avisar, false);
            var tipos = await Mediator.Send(new ObtenerTiposDocumentoParaIncluirQuery(contrato.Id));
            return (true, tipos?.Any(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador) == true);
        }
        catch (Exception)
        {
            // Si falla la lectura auxiliar, la ficha sigue disponible y nunca ofrece la acción.
            return (avisar, false);
        }
    }

    private void ActualizarAviso((Guid Id, RequisitosNoAplicaContratoDto? Datos, bool Gestiona) lectura)
    {
        if (lectura.Id != Id || _pestanaActiva != PestanaRequerimientos) return;
        _incluirAlAbrir = false;
        _sinDocumentosDeTrabajador = lectura.Datos?.ContratoAccesoId == Id && SinDocumentosDeTrabajador(lectura.Datos);
        _puedeIncluir = lectura.Gestiona;
    }

    private void CambiarPestana(string id)
    {
        if (_actividades?.DialogoAbierto == true) return;
        _incluirAlAbrir = false;
        _pestanaActiva = id;
    }

    private void IrAIncluir()
    {
        if (!_puedeEscribir || !_puedeIncluir || !PuedeAbrirDialogo) return;
        CambiarPestana(PestanaRequerimientos);
        _incluirAlAbrir = _pestanaActiva == PestanaRequerimientos;
    }

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            Navegacion.NavigateTo("/inbound/contratos");
    }

    private async Task RenovadoAsync(DateOnly nuevaFecha)
    {
        _renovando = false;
        ToastService.Mostrar(Textos["ToastRenovado", ContratoAccesoUi.Fecha(nuevaFecha)], TonoToast.Exito);
        await CargarAsync();
    }

    private void AccionPrincipal()
    {
        if (!PuedeAbrirDialogo) return;
        if (PuedeBuscarCuenta)
            _vinculando = true;
        else
            _renovando = true;
    }

    private string EstadoVinculo => !Vinculado
        ? Textos["VincSinVincular"]
        : Estado == EstadoContratoAcceso.PendienteDeConfirmar ? Textos["VincPendiente"] : Textos["VincVinculado"];

    private string TextoVinculo
    {
        get
        {
            var empresa = _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;
            if (Vinculado)
                return Estado == EstadoContratoAcceso.PendienteDeConfirmar ? Textos["VincTextoPendiente", empresa] : Textos["VincTextoVinculado", empresa];
            // Un contrato cerrado ya no se vincula: no habla de una acción que no existe.
            if (!PuedeVincular)
                return Textos["VincTextoNoVinculado", empresa];
            if (!PuedeBuscarCuenta)
                return PuedeInvitar ? Textos["PasoPersonaFisicaTexto", empresa] : Textos["PasoPersonaFisicaSinInvitar"];
            // Quien no puede escribir no ve el botón: la línea explica por qué (maqueta de Vincular, tablero 6).
            if (!_puedeEscribir)
                return Textos["VincTextoSinPermiso", empresa];
            // «No puede confirmarlo» solo vale para un contrato Pendiente de confirmar: uno Activo, Suspendido o cerrado no tiene nada que confirmar.
            return Estado == EstadoContratoAcceso.PendienteDeConfirmar ? Textos["VincTextoSinVincular", empresa] : Textos["VincTextoSinVincularNeutro", empresa];
        }
    }

    private async Task VinculadoAsync()
    {
        _vinculando = false;
        var clave = Estado == EstadoContratoAcceso.PendienteDeConfirmar ? "ToastVinculado" : "ToastVinculadoSinConfirmar";
        // La razón social suele acabar en punto («S.L.») y la frase también: no se enseña «S.L..» (la maqueta, tablero 4, lleva un solo punto).
        var texto = Textos[clave, _fila?.CentroNombre ?? Textos["CentroNoDisponible"].Value, _fila?.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value].Value
            .Replace("..", ".", StringComparison.Ordinal);
        ToastService.Mostrar(texto, TonoToast.Exito);
        await CargarAsync();
    }
    private Task RecargarEdicionAsync(Guid contratoId) => CargarFichaAsync(contratoId, mostrarEsqueleto: false);

    private async Task FinYNotasGuardadosAsync(Guid contratoId)
    {
        if (Id != contratoId) return;
        _editandoFinYNotas = false;
        ToastService.Mostrar(Textos["CambiosGuardados"], TonoToast.Exito);
        await CargarAsync();
    }

    private async Task CondicionesGuardadasAsync()
    {
        _editandoCondiciones = false;
        ToastService.Mostrar(Textos["ToastCondiciones"], TonoToast.Exito);
        await CargarAsync();
    }

    private void PedirAccion(AccionContrato accion)
    {
        if (!PuedeAbrirDialogo || (accion == AccionContrato.Invitar && !PuedeInvitar)) return;
        _errorAccion = null;
        if (accion == AccionContrato.Finalizar)
            _fechaCierreMostrada = DiaDeNegocio.Hoy();
        _accion = accion;
    }

    private void CerrarAccion(bool visible)
    {
        if (!visible && !_enProgreso)
            _accion = AccionContrato.Ninguna;
    }

    private async Task InvitarAsync(Guid contratoId, Guid version)
    {
        var lectura = _lecturaFicha;
        _enProgreso = true;
        Result resultado;
        try
        {
            var puedeEscribir = await PuedeEscribirAsync();
            if (lectura != _lecturaFicha) return;
            if (!puedeEscribir || !PuedeInvitar)
            {
                _invitacion = null;
                return;
            }

            var versionFallida = InvitacionAltaUi.EsReintento(_invitacion) ? _invitacion?.Version : null;
            resultado = await Mediator.Send(new InvitarAlAltaTecCommand(contratoId, version, versionFallida));
        }
        catch (Exception)
        {
            if (lectura != _lecturaFicha) return;
            _invitacion = null;
            _avisoInvitacion = Textos["InvActualizarEstado"];
            return;
        }
        finally
        {
            if (lectura == _lecturaFicha)
            {
                _enProgreso = false;
                _accion = AccionContrato.Ninguna;
            }
        }

        if (lectura != _lecturaFicha) return;
        if (resultado.EsFallido && resultado.Error.Codigo is "AutorizacionInbound.SinCapacidad" or "ContratoAcceso.NoEncontrado"
            or "Autorizacion.SoloLectura" or "Autorizacion.SesionPrivilegiadaSoloLectura" or "InvitacionAltaTec.NoDisponible"
            or "InvitacionAltaTec.ResultadoIncierto")
        {
            _invitacion = null;
            _avisoInvitacion = resultado.Error.Codigo == "InvitacionAltaTec.ResultadoIncierto" ? Textos["InvIncierta"] : Textos["InvNoDisponible"];
            return;
        }

        // El cotejo nunca se describe por su resultado. La relectura decide si cabe un reintento y con qué versión.
        await CargarFichaAsync(contratoId, mostrarEsqueleto: true, codigoFalloEnvio: resultado.EsFallido ? resultado.Error.Codigo : null);
    }

    private async Task ConfirmarAccionAsync()
    {
        if (_enProgreso || _accion == AccionContrato.Ninguna || !AccionDisponible || _fila is not { } fila || fila.Contrato.Id != Id)
            return;

        if (_accion == AccionContrato.Finalizar)
        {
            var hoy = DiaDeNegocio.Hoy();
            if (_fechaCierreMostrada != hoy)
            {
                _fechaCierreMostrada = hoy;
                _errorAccion = Textos["CierreCambioDia"];
                return;
            }
        }

        var contrato = fila.Contrato;
        if (_accion == AccionContrato.Invitar)
        {
            await InvitarAsync(contrato.Id, contrato.Version);
            return;
        }

        var visita = _visita;
        _enProgreso = true;
        _errorAccion = null;
        try
        {
            Result resultado = _accion switch
            {
                AccionContrato.Finalizar => await Mediator.Send(new CerrarContratoAccesoCommand(contrato.Id, _fechaCierreMostrada, contrato.Version)),
                AccionContrato.Suspender => await Mediator.Send(
                    new CambiarSuspensionContratoAccesoCommand(contrato.Id, AccionSuspensionContrato.Suspender, contrato.Version)),
                AccionContrato.Reanudar => await Mediator.Send(
                    new CambiarSuspensionContratoAccesoCommand(contrato.Id, AccionSuspensionContrato.Reanudar, contrato.Version)),
                _ => await Mediator.Send(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version)),
            };

            if (visita != _visita) return;
            if (!resultado.EsExitoso)
            {
                _errorAccion = resultado.Error.Mensaje;
                await RefrescarTrasFalloAsync();
                return;
            }

            var hecha = _accion;
            _accion = AccionContrato.Ninguna;
            if (hecha == AccionContrato.Eliminar)
            {
                ToastService.Mostrar(Textos["ToastEliminado"], TonoToast.Exito);
                Navegacion.NavigateTo("/inbound/contratos");
                return;
            }

            ToastService.Mostrar(Textos[hecha switch
            {
                AccionContrato.Suspender => "ToastSuspendido",
                AccionContrato.Reanudar => "ToastReanudado",
                _ => "ToastFinalizado",
            }], TonoToast.Exito);
            await CargarAsync();
        }
        catch (Exception)
        {
            if (visita == _visita) _errorAccion = Textos["ErrorAccion"];
        }
        finally
        {
            if (visita == _visita) _enProgreso = false;
        }
    }
}
