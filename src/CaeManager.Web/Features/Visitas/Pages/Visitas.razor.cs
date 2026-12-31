using Microsoft.JSInterop;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Centros.Queries.ObtenerTrabajadoresAsignadosDeCentro;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.Commands.EditarVisita;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Visitas.Commands.CancelarVisitas;
using CaeManager.Application.Visitas.Commands.ReactivarVisita;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Visitas.Commands;
using CaeManager.Application.Visitas.Commands.EnviarPaqueteAcreditacionVisita;
using CaeManager.Application.Visitas.Commands.MarcarDocumentacionGestionada;
using CaeManager.Application.Visitas.Commands.QuitarMarcaDocumentacionGestionada;
using CaeManager.Application.Visitas.Commands.MarcarNotificadoCliente;
using CaeManager.Application.Visitas.Commands.AnadirTrabajadorAVisita;
using CaeManager.Application.Visitas.Commands.QuitarTrabajadorDeVisita;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ConvieneComprobarPaqueteDeVisita;
using CaeManager.Application.Visitas.Queries.ObtenerCandidatosTrabajadorVisita;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Application.Visitas.Queries.ObtenerAvisoVisita;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Application.Visitas.Queries.ObtenerPlanAltaVisita;
using CaeManager.Application.Visitas.Queries.ObtenerVisitaPorId;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Visitas;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Visitas.Pages;

public partial class Visitas : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    private int _pagina;
    private int _tamanoPagina = 20;

    /// <summary>Filas que se piden por página: agrupada, todas las filtradas, para que el tamaño de página no corte los grupos.</summary>
    private int TamanoPedido => AgrupacionDeLista.TamanoPedido(_agruparPor is not null, _tamanoPagina);

    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)TamanoPedido));

    private async Task CambiarPaginaAsync(int pagina)
    {
        _pagina = pagina - 1;
        await CargarListaAsync();
    }

    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        return RecargarAsync();
    }
    private string _busqueda = string.Empty;
    private bool _soloActivas = true;
    private bool _hayVisitasSinFiltroDeActivas;
    private bool _soloUrgentes;
    private string _filtroNotificado = string.Empty;
    private string _orden = string.Empty;
    private string _estadoFiltro = string.Empty;
    private IReadOnlyDictionary<string, int>? _recuentosPorEstado;
    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;

    private IReadOnlyList<CentroSelectorDto> _centrosDisponibles = [];
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];
    private IReadOnlyList<ElementoSeleccionable> _trabajadoresDisponiblesSelector => EtiquetasSelectorTrabajador.Construir(_trabajadoresDisponibles)
        .Select(e => new ElementoSeleccionable(e.Id, e.Texto))
        .ToList();

    private bool _drawerVisible;
    private Guid? _editandoId;
    private bool FaltaCentroAlta => _editandoId is null && _centrosDisponibles.Count == 0;
    // Version del registro tal como se abrio: vuelve en el Command para
    // detectar que otra persona guardo mientras el formulario estaba abierto.
    private Guid _versionEditando;
    private string _centroId = string.Empty;
    private string _centroNombreEnEdicion = string.Empty;
    private string _fechaInicio = string.Empty;
    private string _fechaFin = string.Empty;
    private string _horaEstimadaAcceso = string.Empty;
    private HashSet<Guid> _trabajadorIdsSeleccionados = [];
    private IReadOnlyList<Guid> _trabajadorIdsAlAbrirEdicion = [];
    private bool _notificadoCliente;
    private string _notas = string.Empty;
    // P1-E2: el formulario tal como quedó al abrir el drawer (ya prellenado). Es la
    // referencia de HayCambiosSinGuardar; null mientras no hay formulario abierto.
    private string? _instantaneaAlAbrir;
    private bool _guardando;
    private string? _mensajeErrorFormulario;

    /// <summary>Último motivo con que la defensa de «Guardar» frenó el alta (no un rechazo del servidor): se retira cuando la vista previa se resuelve.</summary>
    private string? _motivoDeBloqueoMostrado;
    private Dictionary<string, string> _erroresCampo = new();
    private string? _errorTrabajadores => ObtenerError("TrabajadorIds");

    // D-20 (2ª parte, decisión del propietario 2026-10-02): en Nueva visita, «relacionado» es el
    // Trabajador con Asignación activa al Centro elegido. null = sin filtro (sin Centro, o edición).
    private IReadOnlySet<Guid>? _trabajadoresRelacionados;
    private bool _soloRelacionados;
    private bool _avisoCentroSinAsignados;
    private int _cargaRelacionados;
    private SelectorMultiple? _selectorTrabajadores;

    // Vista previa del alta (decisión de Chris, 2026-11-19): qué Trabajadores quedarán asignados al Centro y qué Gestiones
    // nacerán, calculado por el servidor con la misma regla que aplicará el Command. Solo en alta. «Guardar» solo se habilita
    // con la vista previa calculada y sin impedimento (decisión del DECISION_LOG 2026-11-19: sin autoridad o con solape la
    // Visita entera se rechaza, así que la pantalla no deja intentarlo): mientras se calcula, si falla, si no se puede calcular
    // o si hay más Trabajadores que el tope, queda deshabilitado y el aviso dice por qué. El contador descarta las respuestas
    // viejas, como _cargaRelacionados.
    private enum EstadoPlanAlta
    {
        /// <summary>No hay nada que calcular (falta Centro, fecha de fin válida o Trabajadores) o aún no se ha pedido.</summary>
        SinPedir,
        Calculando,
        Lista,
        /// <summary>El servidor no devolvió vista previa (Centro fuera de alcance).</summary>
        NoCalculada,
        /// <summary>La consulta lanzó una excepción.</summary>
        Fallida,
        /// <summary>Más Trabajadores que el máximo de una Visita que asigna: ni se pide.</summary>
        SuperaTope,
    }

    private PlanAltaVisitaPreviaDto? _planAlta;
    private EstadoPlanAlta _estadoPlanAlta = EstadoPlanAlta.SinPedir;
    private int _cargaPlanAlta;

    private static int MaximoTrabajadoresVisitaQueAsigna => CrearAsignacionesCommandValidator.MaximoTrabajadoresPorLote;

    // Trabajadores que no se pueden asignar hoy porque una Asignación cerrada al Centro tiene un periodo que se solapa con
    // hoy. Mientras haya alguno, el servidor rechazaría la Visita entera: «Guardar» queda deshabilitado y el aviso lo dice y
    // nombra a quién. Tiene prioridad sobre el plan y sobre el aviso de permiso.
    private IReadOnlyList<AsignacionPrevistaDto>? PlanAltaSolapadas =>
        _planAlta is { Plan.Solapadas.Count: > 0 } previa ? previa.Plan.Solapadas : null;

    // El plan que se promete: sin solapadas y con algo que enseñar. Solo hace falta autoridad si hay alguien que asignar; sin
    // Asignaciones previstas el servidor no la exige, así que ahí PuedeAsignar se ignora (ni bloquea ni esconde las Gestiones).
    private PlanAltaVisitaDto? PlanAltaConAutoridad =>
        _planAlta is { Plan: { Solapadas.Count: 0 } plan } previa
        && (previa.PuedeAsignar || plan.Asignaciones.Count == 0)
        && (plan.Asignaciones.Count > 0 || plan.Gestiones.Count > 0) ? plan : null;

    /// <summary>Hay algo que enseñar en la región viva; sin aviso la región se encoge para no añadir un hueco de más al formulario.</summary>
    private bool HayVistaPreviaAlta =>
        PlanAltaSolapadas is not null || PlanAltaSinPermiso || PlanAltaConAutoridad is not null || PlanAltaCalculando
        || _estadoPlanAlta is EstadoPlanAlta.NoCalculada or EstadoPlanAlta.Fallida or EstadoPlanAlta.SuperaTope;

    /// <summary>
    /// Estado de la vista previa tal como lo conoce el servidor, para quien lo observa desde fuera (los E2E): con Blazor Server el
    /// navegador ve el botón «Guardar» habilitado hasta que llega el repintado, y un clic dado en ese intervalo lo descarta el
    /// servidor; esperar a «lista» es esperar a que el servidor ya haya calculado y repintado.
    /// </summary>
    private string EstadoVistaPreviaAlta => !PlanAltaNecesario
        ? "sin-datos"
        : _estadoPlanAlta switch
        {
            EstadoPlanAlta.Lista => "lista",
            EstadoPlanAlta.NoCalculada => "no-calculada",
            EstadoPlanAlta.Fallida => "fallida",
            EstadoPlanAlta.SuperaTope => "supera-tope",
            _ => "calculando",
        };

    private bool PlanAltaCalculando => PlanAltaNecesario && _estadoPlanAlta is EstadoPlanAlta.SinPedir or EstadoPlanAlta.Calculando;

    private bool PlanAltaSinPermiso => _planAlta is { PuedeAsignar: false, Plan: { Solapadas.Count: 0, Asignaciones.Count: > 0 } };

    private ElementReference _regionVistaPrevia;

    /// <summary>
    /// «Reintentar» desaparece al empezar a calcular: la pantalla pasa a «Calculando» (y se repinta) antes de mover el foco a la
    /// región de la vista previa, para que ni se vea la promesa vieja ni un usuario de teclado o de lector de pantalla pierda el foco.
    /// </summary>
    private async Task ReintentarPlanAltaAsync()
    {
        var carga = PrepararRecalculoPlanAlta();
        StateHasChanged();

        try
        {
            await _regionVistaPrevia.FocusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin foco programático (circuito caído, prerrenderizado) el reintento sigue igual.
        }

        await PedirPlanAltaAsync(carga);
    }

    /// <summary>Hay datos para pedir la vista previa: alta con Centro, fecha de fin válida y algún Trabajador.</summary>
    private bool PlanAltaNecesario =>
        _editandoId is null && _trabajadorIdsSeleccionados.Count > 0 && Guid.TryParse(_centroId, out _) && DateOnly.TryParse(_fechaFin, out _);

    /// <summary>
    /// Motivo por el que «Guardar» está deshabilitado en el alta, o null si se puede guardar. Sin datos para pedir la vista
    /// previa no se bloquea: las validaciones de siempre avisan de lo que falta.
    /// </summary>
    private string? MotivoGuardarDeshabilitadoAlta
    {
        get
        {
            if (FaltaCentroAlta)
                return Comunes["AltaMotivoVisita"].Value;
            if (!PlanAltaNecesario)
                return null;
            if (_estadoPlanAlta == EstadoPlanAlta.SuperaTope)
                return Textos["MotivoGuardarSuperaTope", MaximoTrabajadoresVisitaQueAsigna].Value;
            if (_estadoPlanAlta != EstadoPlanAlta.Lista)
            {
                var calculando = _estadoPlanAlta is EstadoPlanAlta.SinPedir or EstadoPlanAlta.Calculando;
                return calculando ? Textos["MotivoGuardarCalculando"].Value : Textos["MotivoGuardarSinVistaPrevia"].Value;
            }
            return PlanAltaSolapadas is not null || PlanAltaSinPermiso ? Textos["MotivoGuardarVistaPreviaBloquea"].Value : null;
        }
    }

    private void InvalidarPlanAlta()
    {
        _cargaPlanAlta++;
        _planAlta = null;
        _estadoPlanAlta = EstadoPlanAlta.SinPedir;
    }

    // Prellenado desde "Crear visita" de una sugerencia detectada por IA en
    // un correo (ver SugerenciaVisitaCorreo) — se manda de vuelta en
    // CrearVisitaCommand para que el handler marque la sugerencia resuelta.
    private Guid? _sugerenciaVisitaCorreoId;
    private string? _sugerenciaVisitaResumen;

    /// <summary>De quién es la conversación de la sugerencia.</summary>
    private Guid? _sugerenciaClienteEmpresarialId;

    /// <summary>El servidor respondió que el Centro elegido no es del Cliente empresarial de la conversación: guardar otra vez lo acepta.</summary>
    private bool _servidorDiceCentroDeOtroCliente;

    /// <summary>
    /// El Centro elegido no es del Cliente empresarial de la conversación de la que nace la Visita: el formulario lo dice y guardar crea la
    /// Visita sin esa conversación (<see cref="CrearVisitaCommand.SinSuConversacion"/>).
    /// </summary>
    private bool CentroDeOtroCliente => _editandoId is null && _sugerenciaVisitaCorreoId is not null
        && (_servidorDiceCentroDeOtroCliente
            || (Guid.TryParse(_centroId, out var centroId)
                && _centrosDisponibles.FirstOrDefault(c => c.Id == centroId) is { } centro
                && centro.ClienteEmpresarialId != _sugerenciaClienteEmpresarialId));

    [SupplyParameterFromQuery(Name = "sugerenciaId")]
    public string? SugerenciaVisitaIdInicial { get; set; }

    // Overrides opcionales del Action Center de Comunicaciones
    // (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.6): cuando el gestor corrigió Centro o
    // fechas en la revisión previa a confirmar, viajan aquí y prevalecen
    // sobre lo que trae la propia SugerenciaVisitaCorreo almacenada — la
    // corrección "se manda junto con la confirmación", sin persistirse antes.
    [SupplyParameterFromQuery(Name = "centroId")]
    public string? CentroIdOverride { get; set; }

    [SupplyParameterFromQuery(Name = "fechaInicio")]
    public string? FechaInicioOverride { get; set; }

    [SupplyParameterFromQuery(Name = "fechaFin")]
    public string? FechaFinOverride { get; set; }

    // FS-11: el motivo de la cancelación es opcional. Cancelar solo existe en la selección múltiple.
    private string _motivoCancelacion = string.Empty;

    private bool _confirmarReactivarVisible;
    private Guid _idAReactivar;
    // Versión de la Visita tal como la vio quien pulsó «Reactivar»: vuelve en el Command.
    private Guid _versionAReactivar;
    private string _centroAReactivar = string.Empty;
    private bool _reactivando;
    private string _motivoReactivacion = string.Empty;

    private bool _detalleVisible;
    private bool _cargandoDetalle;
    private DetalleVisitaDto? _detalle;

    /// <summary>
    /// Fila de la lista desde la que se abrió el detalle. Aporta lo que
    /// <see cref="DetalleVisitaDto"/> no trae —urgencia y origen— sin pedir
    /// nada nuevo al servidor; si el detalle se abriera sin fila, esos dos
    /// datos simplemente no se pintan.
    /// </summary>
    private VisitaListaDto? _filaDetalle;

    private bool _marcandoNotificadoDetalle;
    private bool _marcandoDocumentacionGestionada;
    private readonly HashSet<Guid> _marcandoNotificado = [];

    // Contadores de carga vigente. Cada carga que escribe estado tras un
    // await captura el suyo al empezar y descarta su respuesta si, al volver,
    // ya hay otra más reciente: sin esto, una respuesta lenta de un filtro
    // (o de una visita) anterior pisaba la del actual.
    private int _cargaLista;
    private int _cargaDetalle;
    private int _cargaFormulario;
    private int _cargaDocumentacion;

    private bool _cargandoDocumentacion;
    private bool _errorDocumentacion;
    private DocumentacionVisitaDto? _documentacion;

    // P1-X2: aviso copiable de una visita a un Centro sin gestión CAE.
    private bool _cargandoAviso;
    private AvisoVisitaDto? _aviso;
    private string? _errorAviso;

    // P1-X1: correo de solicitud de acceso de una visita a un Centro gestionado por correo.
    private bool _cargandoSolicitudCorreo;
    private SolicitudAccesoCorreoDto? _solicitudCorreo;
    private string? _errorSolicitudCorreo;

    // Enviar el paquete por correo desde la Visita: abre el compositor de Comunicaciones con el
    // contacto, el asunto y el ZIP ya puestos. Siempre lo envía el Gestor CAE desde el compositor.
    private bool _preparandoEnvioPaquete;
    private bool _composerPaqueteVisible;
    private AdjuntoParaEnviarDto? _adjuntoPaquete;
    // Lo que dejó fuera el ZIP adjunto, dicho por el propio ZIP: una lectura aparte podría no coincidir con él.
    private LoQueNoViaja? _fueraDelAdjunto;
    [Inject] private IJSRuntime InteropFirmas { get; set; } = default!;
    private (Guid Id, Guid Version, DateOnly DiaPreparacion, RevisionFirmas? Revision)? _visitaDelPaquete;
    private string? _avisoEnvioPaquete;

    private bool _visorVisible;
    private Guid _visorDocumentoId;
    private string _visorTitulo = string.Empty;

    private readonly HashSet<Guid> _seleccionados = [];

    /// <summary>
    /// Suelta la selección del lote y cierra su confirmación cuando las filas marcadas dejan de ser las de la
    /// pregunta vigente: al pedir otra lista y al fallar su lectura. El lote solo actúa sobre lo que se ve.
    /// </summary>
    private void SoltarSeleccionDeLote()
    {
        _seleccionados.Clear();
        // El diálogo abierto desde el panel cancela una sola Visita que la persona tiene delante: no es del lote.
        if (!_cancelarDesdePanel) _confirmarCancelarLoteVisible = false;
    }

    /// <summary>
    /// Tras una lectura fallida no queda lista: sin filas en memoria, los atajos de teclado no pueden enfocar ni marcar
    /// las de la pregunta anterior.
    /// </summary>
    private void OlvidarListaFallida()
    {
        _elementosPagina = [];
        _idEnfocado = null;
        SoltarSeleccionDeLote();
    }

    /// <summary>
    /// Los checkboxes de fila solo se pintan con esto activo (Centro 360,
    /// Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.9) — son ruido permanente para una acción
    /// ocasional. Apagarlo limpia la selección: dejar filas marcadas que ya
    /// no se ven dejaría la barra de acciones en lote apuntando a algo
    /// invisible.
    /// </summary>
    private bool _seleccionMultiple;

    private void AlternarSeleccionMultiple(bool activa)
    {
        _seleccionMultiple = activa;
        if (!activa)
            _seleccionados.Clear();
    }
    private List<VisitaListaDto> _elementosPagina = [];
    private Guid? _idEnfocado;
    private bool _cancelandoLote;
    private bool _confirmarCancelarLoteVisible;
    // Lo que cancela el diálogo: la selección de la barra de lote, o la única Visita del pie del panel.
    private List<Guid> _idsACancelar = [];
    private bool _cancelarDesdePanel;

    [SupplyParameterFromQuery(Name = "q")]
    public string? TerminoBusquedaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "notificado")]
    public string? NotificadoInicial { get; set; }

    /// <summary>
    /// «Solo activas» nace marcado: en la URL solo viaja cuando se desmarca
    /// (<c>?activas=false</c>), para que la dirección sin parámetros siga siendo
    /// la vista de fábrica.
    /// </summary>
    [SupplyParameterFromQuery(Name = "activas")]
    public bool? SoloActivasInicial { get; set; }

    [SupplyParameterFromQuery(Name = "urgentes")]
    public bool? SoloUrgentesInicial { get; set; }

    /// <summary>Orden pedido por la URL: <c>documentacion</c> = las Visitas con documentación por gestionar primero.</summary>
    [SupplyParameterFromQuery(Name = "orden")]
    public string? OrdenInicial { get; set; }

    /// <summary>
    /// Franja de estado: estados de la columna «Documentación» separados por coma
    /// (<c>?estado=PorGestionar,Gestionada</c>), con los nombres de <see cref="EstadoDocumentacionVisita"/>.
    /// </summary>
    [SupplyParameterFromQuery(Name = "estado")]
    public string? EstadoInicial { get; set; }

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    private const string ValorSi = "si";
    private const string ValorNo = "no";

    /// <summary>La única opción de las pastillas «Solo activas» y «Solo urgentes»; quitarla es «No».</summary>
    private IReadOnlyList<OpcionEstado> OpcionesSi => [new(ValorSi, Textos["OpcionSi"])];

    private IReadOnlyList<OpcionEstado> OpcionesNotificado =>
        [new(ValorSi, Textos["OpcionSi"]), new("no", Textos["OpcionNo"])];

    /// <summary>
    /// Los cuatro valores de la columna «Documentación», con el mismo rótulo que la celda y de lo que
    /// pide acción a lo que no.
    /// </summary>
    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstadoDocumentacion =>
    [
        new(Textos["BadgeDocumentacionPorGestionar"], TonoBadge.Peligro, nameof(EstadoDocumentacionVisita.PorGestionar)),
        new(Textos["BadgeDocumentacionGestionada"], TonoBadge.Exito, nameof(EstadoDocumentacionVisita.Gestionada)),
        new(Textos["BadgeSinGestionCae"], TonoBadge.Neutro, nameof(EstadoDocumentacionVisita.SinGestionCae)),
        new(Textos["BadgeCancelada"], TonoBadge.Neutro, nameof(EstadoDocumentacionVisita.Cancelada)),
    ];




    /// <summary>
    /// Abre el drawer prellenado si se llegó desde el botón "Crear visita" de
    /// una sugerencia de la Bandeja (?sugerenciaId=...), o desde "Programar
    /// visita" de Centro 360 (?centroId=...&centroNombre=..., sin sugerencia).
    /// </summary>
    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;
        if (Guid.TryParse(SugerenciaVisitaIdInicial, out var sugerenciaId))
            await AbrirCrearDesdeSugerenciaAsync(sugerenciaId);
        else if (Guid.TryParse(CentroIdOverride, out var centroIdInicial))
            await AbrirCrearParaCentroAsync(centroIdInicial);
    }

    public void Dispose() => WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;

    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid centroId)
    {
        if (tipo != EntidadWorkspace.Centro) return;
        // El cambio puede renovar versiones y mover Visitas entre estados, incluso fuera de esta página.
        _ = InvokeAsync(async () =>
        {
            var recarga = RecargarAsync();
            if (_cargando) StateHasChanged();
            await recarga;
            if (!_cargando && _detalleVisible && !_composerPaqueteVisible && _filaDetalle?.CentroId == centroId)
            {
                await AbrirDetalleAsync(_filaDetalle.Id, _pestanaDetalle);
                StateHasChanged();
            }
        });
    }

    /// <summary>
    /// Se re-ejecuta en cada navegación dentro de la propia página, no solo
    /// en el primer render — la URL como fuente de verdad de los filtros
    /// (P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        var vistaAnterior = VistaActual;
        FijarFiltros(TerminoBusquedaInicial, SoloActivasInicial, SoloUrgentesInicial, NotificadoInicial, OrdenInicial, EstadoInicial);
        _clienteFiltro = ClienteInicial ?? string.Empty;
        _empresaFiltro = EmpresaInicial ?? string.Empty;
        _ventanaFiltro = NormalizarVentana(VentanaInicial);
        _agruparPor = AgruparInicial == "cliente" ? "cliente" : null;
        if (!_listaIniciada)
        {
            _listaIniciada = true;
            await CargarListaAsync();
            await CargarOpcionesDisenoAsync();
        }
        else if (vistaAnterior != VistaActual)
            await RecargarAsync();
    }

    /// <summary>
    /// ÚNICO sitio que valida y asigna los campos de vista: lo usan la URL (<see cref="OnParametersSet"/>) y
    /// una vista guardada o recordada (<see cref="AplicarVistaGuardadaAsync"/>), porque un valor guardado no
    /// es autoridad. Define la vista entera: lo que no llega vuelve a su valor de fábrica.
    /// </summary>
    private void FijarFiltros(string? busqueda, bool? soloActivas, bool? soloUrgentes, string? notificado, string? orden, string? estado)
    {
        _busqueda = busqueda ?? string.Empty;
        _soloActivas = soloActivas ?? true;
        _soloUrgentes = soloUrgentes ?? false;
        // Solo «si» / «no»: otro valor ni filtra ni se queda marcado.
        _filtroNotificado = notificado is ValorSi or ValorNo ? notificado : string.Empty;
        _orden = orden == OrdenPorDocumentacion ? OrdenPorDocumentacion : string.Empty;
        // Solo nombres del enum: lo que la URL traiga y la franja no conozca no filtra ni se queda marcado.
        _estadoFiltro = SeleccionEstados.Unir(
            SeleccionEstados.Separar<EstadoDocumentacionVisita>(estado).Select(e => e.ToString())) ?? string.Empty;
    }

    /// <summary>Consulta paginada en servidor; solo la última carga puede cambiar la lista y sus estados.</summary>
    private async Task CargarListaAsync()
    {
        var carga = ++_cargaLista;
        _cargando = true;
        _errorCarga = false;
        SoltarSeleccionDeLote();

        var (ordenarPor, descendente) = (_ordenColumna, _ordenDescendente);
        // El orden de la URL manda sobre el de la cabecera: «por gestionar»
        // son los verdaderos (descendente).
        if (_orden == OrdenPorDocumentacion)
            (ordenarPor, descendente) = (nameof(VisitaListaDto.PorGestionar), true);
        (_ordenExportar, _descendenteExportar) = (ordenarPor, descendente);
        var consulta = new ObtenerVisitasQuery(
            Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
            SoloActivas: _soloActivas,
            NotificadoCliente: _filtroNotificado switch { "si" => true, "no" => false, _ => null },
            SoloUrgentes: _soloUrgentes,
            Pagina: _pagina + 1,
            TamanoPagina: TamanoPedido,
            OrdenarPor: ordenarPor,
            Descendente: descendente,
            EstadosDocumentacion: SeleccionEstados.Separar<EstadoDocumentacionVisita>(_estadoFiltro),
            ConRecuentosPorEstado: true, AgruparPorCliente: _agruparPor == "cliente",
            ClienteFiltro: _clienteFiltro, EmpresaFiltro: _empresaFiltro, VentanaDias: SeleccionFiltroVisitas.Ventana(_ventanaFiltro));

        try
        {
            var resultado = await Mediator.Send(consulta);
            var elementos = resultado.Elementos.ToList();

            if (carga != _cargaLista)
                return;

            // Con el filtro de fábrica, contar en el mismo ámbito sin cargar ni enriquecer filas.
            var hayVisitas = false;
            if (resultado.TotalElementos == 0 && consulta.SoloActivas && !HayFiltrosActivos)
            {
                var recuento = await Mediator.Send(consulta with
                {
                    SoloActivas = false,
                    Pagina = 1,
                    TamanoPagina = 0,
                    ConRecuentosPorEstado = false,
                    AgruparPorCliente = false
                });
                if (carga != _cargaLista) return;
                hayVisitas = recuento.TotalElementos > 0;
            }

            _hayVisitasSinFiltroDeActivas = hayVisitas;
            _totalElementos = resultado.TotalElementos;
            _recuentosPorEstado = resultado.RecuentosPorEstado;
            _elementosPagina = elementos;
            _preparaciones.Clear();
            _preparacionCargando.Clear();
            _preparacionErrores.Clear();
            _versionesPreparacion.Clear();
            _expandidas.Clear();
            SoltarSeleccionDeLote();
            _idEnfocado = null;
            return;
        }
        catch (Exception)
        {
            // Una carga superada puede acabar cancelada: eso no es un error
            // de la carga vigente y no puede pintar «No pudimos cargar».
            if (carga == _cargaLista)
            {
                _errorCarga = true;
                OlvidarListaFallida();
            }
        }
        finally
        {
            if (carga == _cargaLista)
            {
                _cargando = false;
                StateHasChanged();
            }
        }
    }

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await RecargarAsync();
    }

    /// <summary>
    /// Los dos conmutadores viajan en la URL como el resto de filtros: sin eso,
    /// recargar o compartir el enlace los perdía, y ahora además los pisaría
    /// <see cref="OnParametersSet"/> en la siguiente navegación dentro de la página.
    /// </summary>
    private async Task CambiarSoloActivasAsync(bool soloActivas)
    {
        _soloActivas = soloActivas;
        NavigationManager.ActualizarFiltroEnUrl("activas", _soloActivas ? null : "false");
        await RecargarAsync();
    }

    private async Task CambiarSoloUrgentesAsync(bool soloUrgentes)
    {
        _soloUrgentes = soloUrgentes;
        NavigationManager.ActualizarFiltroEnUrl("urgentes", _soloUrgentes ? "true" : null);
        await RecargarAsync();
    }

    private const string OrdenPorDocumentacion = "documentacion";

    private async Task OrdenarAsync(string valor)
    {
        _orden = valor == OrdenPorDocumentacion ? valor : string.Empty;
        _ordenColumna = null;
        _ordenDescendente = false;
        NavigationManager.ActualizarFiltroEnUrl("orden", _orden);
        await RecargarAsync();
    }

    private async Task CambiarEstadoAsync(string? valor)
    {
        _estadoFiltro = valor ?? string.Empty;
        NavigationManager.ActualizarFiltroEnUrl("estado", valor);
        await RecargarAsync();
    }

    private async Task FiltrarPorNotificadoAsync(string valor)
    {
        _filtroNotificado = valor;
        NavigationManager.ActualizarFiltroEnUrl("notificado", valor);
        await RecargarAsync();
    }

    /// <summary>
    /// Filtros que el USUARIO ha puesto, más allá del que viene de fábrica.
    ///
    /// <para>
    /// <c>_soloActivas</c> queda deliberadamente fuera: nace en <c>true</c>, así
    /// que incluirlo haría esta propiedad siempre cierta y dejaría inalcanzable
    /// el estado de «todavía no hay visitas». Su caso tiene su propio estado
    /// vacío, que además es el único que puede decir la verdad cuando hay
    /// visitas finalizadas detrás.
    /// </para>
    ///
    /// <para>
    /// Desmarcar «Solo activas» tampoco cuenta como filtrar: ensancha la lista,
    /// no la recorta, así que nunca puede ser la causa de que no salga nada.
    /// </para>
    /// </summary>
    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || _soloUrgentes
        || !string.IsNullOrWhiteSpace(_filtroNotificado) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || _clienteFiltro.Length > 0 || _empresaFiltro.Length > 0 || _ventanaFiltro.Length > 0;

    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _clienteFiltro = _empresaFiltro = _ventanaFiltro = string.Empty;
        _soloUrgentes = false;
        _filtroNotificado = string.Empty;
        _estadoFiltro = string.Empty;
        // "notificado" también viaja por la URL y OnParametersSet lo
        // re-sincroniza desde ella: dejarlo puesto lo devolvía en la siguiente
        // pasada de parámetros, y "Quitar los filtros" no lo quitaba. Mismo
        // defecto que Clientes y Documentos, encontrado al barrer las pantallas
        // hermanas. Todos en una sola llamada: varias seguidas se pisan.
        // "activas" no se toca: es el filtro de fábrica, no uno que haya puesto
        // el usuario (ver HayFiltrosActivos).
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["cliente"] = null,
            ["empresa"] = null,
            ["ventana"] = null,
            ["q"] = null,
            ["notificado"] = null,
            ["urgentes"] = null,
            ["estado"] = null,
        });
        await RecargarAsync();
    }

    // ---- Filtros guardados y vista recordada (piezas compartidas) ----

    private const string PantallaDeFiltrosGuardados =
        CaeManager.Application.Configuracion.Commands.GuardarFiltro.PantallasConFiltrosGuardados.Visitas;

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL: lo que guarda y aplica un filtro guardado, y lo que
    /// recuerda la vista recordada (<see cref="VistaRecordadaDeListado"/>), menos la búsqueda libre (<c>q</c>).
    /// Quedan fuera los de «Nueva visita» prellenada (<c>sugerenciaId</c>, <c>centroId</c>, <c>fechaInicio</c>,
    /// <c>fechaFin</c>): ni se guardan ni se tocan al aplicar una vista.
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "activas", "urgentes", "notificado", "orden", "estado", "cliente", "empresa", "ventana", "agrupar"];

    private readonly ConexionFiltrosGuardados _filtrosGuardados = new();
    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// Un filtro guardado o la vista recordada definen la vista entera: lo que no traen se quita. Cada valor
    /// pasa por la misma validación que el de la URL (<see cref="FijarFiltros"/>). La URL se escribe en una
    /// sola navegación y se recarga una vez aquí: <see cref="OnParametersSet"/> sincroniza los campos, pero
    /// no recarga.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _clienteFiltro = vista.GetValueOrDefault("cliente") ?? string.Empty;
        _empresaFiltro = vista.GetValueOrDefault("empresa") ?? string.Empty;
        _ventanaFiltro = NormalizarVentana(vista.GetValueOrDefault("ventana"));
        _agruparPor = vista.GetValueOrDefault("agrupar") == "cliente" ? "cliente" : null;
        FijarFiltros(
            vista.GetValueOrDefault("q"),
            bool.TryParse(vista.GetValueOrDefault("activas"), out var activas) ? activas : null,
            bool.TryParse(vista.GetValueOrDefault("urgentes"), out var urgentes) ? urgentes : null,
            vista.GetValueOrDefault("notificado"),
            vista.GetValueOrDefault("orden"),
            vista.GetValueOrDefault("estado"));
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["cliente"] = _clienteFiltro,
            ["empresa"] = _empresaFiltro,
            ["ventana"] = _ventanaFiltro,
            ["agrupar"] = _agruparPor,
            ["q"] = _busqueda,
            ["activas"] = _soloActivas ? null : "false",
            ["urgentes"] = _soloUrgentes ? "true" : null,
            ["notificado"] = _filtroNotificado,
            ["orden"] = _orden,
            ["estado"] = _estadoFiltro,
        });
        await RecargarAsync();
    }

    /// <summary>Desmarca el filtro de fábrica para que aparezcan las finalizadas.</summary>
    private async Task VerTambienFinalizadasAsync()
    {
        await CambiarSoloActivasAsync(false);
    }

    /// <summary>Vuelve a la primera página y consulta una sola vez.</summary>
    private async Task RecargarAsync()
    {
        _pagina = 0;
        await CargarListaAsync();

        StateHasChanged();
    }

    // ── La fila se refresca tras guardar su edición ─────────────────────────────────────────────
    // Editar una Visita no es motivo para perder el sitio: se vuelve a pedir SOLO esa fila y se
    // sustituye en sitio (mismo criterio que Trabajadores.RefrescarFilaAsync). Filtros, orden,
    // página, selección, fila enfocada y desplazamiento no se tocan, y la fila permanece aunque
    // el cambio la saque del filtro activo o del orden, hasta la siguiente carga. El alta sí
    // recarga: la fila nueva no tiene sitio en la página que se está viendo.

    /// <returns>
    /// <c>false</c> si la fila no se sustituyó (no está en la página, hay una carga en vuelo o la
    /// relectura falló): quien llama recarga la lista, que es lo que se hacía antes.
    /// </returns>
    private async Task<bool> RefrescarFilaAsync(Guid id)
    {
        if (_cargando || !_elementosPagina.Any(e => e.Id == id))
            return false;

        var carga = _cargaLista;
        try
        {
            // Sin los filtros de la página: la fila se pide por su id y permanece aunque ya no los cumpla.
            var resultado = await Mediator.Send(
                new ObtenerVisitasQuery(Busqueda: null, SoloActivas: false, NotificadoCliente: null, VisitaId: id));
            var indice = _elementosPagina.FindIndex(e => e.Id == id);
            if (_cargando || carga != _cargaLista || indice < 0
                || resultado.Elementos.FirstOrDefault() is not { } actualizada)
                return false;

            _elementosPagina[indice] = actualizada;
            _preparaciones.Remove(id);
            _preparacionCargando.Remove(id);
            _versionesPreparacion[id] = ++_versionPreparacion;
            if (_expandidas.Contains(id)) await CargarPreparacionAsync(id);
            StateHasChanged();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private Task AbrirCrearAsync() => PrepararCrearAsync();

    /// <returns>
    /// <c>false</c> si mientras se cargaban los selectores se abrió otro
    /// formulario (otra alta o una edición): entonces no se toca nada.
    /// </returns>
    private async Task<bool> PrepararCrearAsync()
    {
        var carga = ++_cargaFormulario;
        IReadOnlyList<CentroSelectorDto> centros;
        IReadOnlyList<TrabajadorSelectorDto> trabajadores;
        try
        {
            centros = await Mediator.Send(new ObtenerCentrosParaSelectorQuery());
            trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera));
        }
        catch (Exception)
        {
            if (carga == _cargaFormulario)
                ToastService.Mostrar(Comunes["AltaErrorOpciones"], TonoToast.Error);
            return false;
        }
        if (carga != _cargaFormulario)
            return false;

        _centrosDisponibles = centros;
        _trabajadoresDisponibles = trabajadores;
        _editandoId = null;
        _centroId = string.Empty;
        _centroNombreEnEdicion = string.Empty;
        _fechaInicio = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _fechaFin = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _horaEstimadaAcceso = string.Empty;
        _trabajadorIdsSeleccionados = [];
        ReiniciarRelacionados();
        _notificadoCliente = false;
        _notas = string.Empty;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _sugerenciaVisitaCorreoId = null;
        _sugerenciaVisitaResumen = null;
        _sugerenciaClienteEmpresarialId = null;
        _servidorDiceCentroDeOtroCliente = false;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
        return true;
    }

    /// <summary>Variante de AbrirCrearAsync que prellena Centro/fechas/notas con lo que detectó la IA en un correo — el Gestor sigue teniendo que elegir los trabajadores y confirmar el resto a mano.</summary>
    private async Task AbrirCrearDesdeSugerenciaAsync(Guid sugerenciaId)
    {
        var carga = ++_cargaFormulario;
        var sugerencia = await Mediator.Send(new ObtenerSugerenciaVisitaCorreoQuery(sugerenciaId));
        if (carga != _cargaFormulario)
            return;

        if (sugerencia is null)
        {
            ToastService.Mostrar(Textos["ToastSugerenciaNoEncontrada"], TonoToast.Error);
            return;
        }

        // Un enlace antiguo o una pestaña que se recarga: la Visita ya está, y rellenar el formulario no serviría de nada.
        if (await AbrirLaYaCreadaAsync(sugerencia.Id, carga, Textos["ToastVisitaYaCreada"]) || carga != _cargaFormulario)
            return;

        if (!await PrepararCrearAsync())
            return;

        _sugerenciaVisitaCorreoId = sugerencia.Id;
        _sugerenciaClienteEmpresarialId = sugerencia.ClienteEmpresarialId;
        _sugerenciaVisitaResumen = sugerencia.Resumen;

        _centroId = Guid.TryParse(CentroIdOverride, out var centroIdCorregido)
            && _centrosDisponibles.Any(c => c.Id == centroIdCorregido)
            ? centroIdCorregido.ToString()
            : sugerencia.CentroId?.ToString() ?? string.Empty;

        if (DateOnly.TryParse(FechaInicioOverride, out var fechaInicioCorregida))
            _fechaInicio = fechaInicioCorregida.ToString("yyyy-MM-dd");
        else if (sugerencia.FechaInicio is not null)
            _fechaInicio = sugerencia.FechaInicio.Value.ToString("yyyy-MM-dd");

        if (DateOnly.TryParse(FechaFinOverride, out var fechaFinCorregida))
            _fechaFin = fechaFinCorregida.ToString("yyyy-MM-dd");
        else if (sugerencia.FechaFin is not null)
            _fechaFin = sugerencia.FechaFin.Value.ToString("yyyy-MM-dd");

        // Lo prellenado desde el correo no lo ha escrito quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();

        // Después de fijar la línea base: la espera de los asignados no pisa un formulario abierto
        // entretanto (la respuesta tardía la descarta el contador de _cargaRelacionados).
        await RecalcularRelacionadosAsync();
    }

    /// <summary>
    /// Si de la sugerencia ya nació una Visita que quien mira alcanza, lo dice y la enseña en lugar del formulario. <c>false</c> si no la
    /// hay, no la alcanza o mientras tanto se abrió otro formulario.
    /// </summary>
    private async Task<bool> AbrirLaYaCreadaAsync(Guid sugerenciaId, int carga, string aviso)
    {
        var visita = await Mediator.Send(new ObtenerVisitaPorIdQuery(Visita.IdDeLaQueNaceDe(sugerenciaId)));
        if (visita is null || carga != _cargaFormulario)
            return false;

        // Puede ser la suya: la guardó, se cortó la conexión y no llegó a saber si el paquete documental salió.
        if (await Mediator.Send(new ConvieneComprobarPaqueteDeVisitaQuery(visita.Id)))
            aviso = $"{aviso} {Textos["AvisoCompruebaElPaquete"]}";
        if (carga != _cargaFormulario)
            return false;

        _drawerVisible = false;
        ToastService.Mostrar(aviso, TonoToast.Info);
        NavigationManager.NavigateTo($"/visitas/{visita.Id}");
        return true;
    }

    /// <summary>Variante de AbrirCrearAsync para "Programar visita" desde Centro 360: mismo drawer, con el Centro ya elegido en el CampoSelect — el Gestor solo pone fechas y trabajadores.</summary>
    private async Task AbrirCrearParaCentroAsync(Guid centroId)
    {
        if (await PrepararCrearAsync() && _centrosDisponibles.Any(c => c.Id == centroId))
        {
            _centroId = centroId.ToString();
            FijarInstantaneaFormulario();
            await RecalcularRelacionadosAsync();
        }
    }

    private async Task AbrirEditarAsync(Guid id)
    {
        var carga = ++_cargaFormulario;
        var trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera));
        var visita = await Mediator.Send(new ObtenerVisitaPorIdQuery(id));

        // Si mientras tanto se abrió otro formulario, esta respuesta ya no es
        // la que el usuario espera ver: rellenar el drawer con ella mezclaría
        // dos visitas en el mismo formulario.
        if (carga != _cargaFormulario)
            return;

        _sugerenciaVisitaCorreoId = null;
        _sugerenciaVisitaResumen = null;
        _trabajadoresDisponibles = trabajadores;

        if (visita is null)
        {
            ToastService.Mostrar(Textos["ToastVisitaNoEncontrada"], TonoToast.Error);
            await RecargarAsync();
            return;
        }

        _editandoId = visita.Id;
        _versionEditando = visita.Version;
        _centroId = visita.CentroId.ToString();
        _centroNombreEnEdicion = $"{visita.CentroNombre} ({visita.ClienteRazonSocial} — {visita.EmpresaRazonSocial})";
        _fechaInicio = visita.FechaInicio.ToString("yyyy-MM-dd");
        _fechaFin = visita.FechaFin.ToString("yyyy-MM-dd");
        _horaEstimadaAcceso = visita.HoraEstimadaAcceso?.ToString("HH:mm") ?? string.Empty;
        _trabajadorIdsAlAbrirEdicion = visita.TrabajadorIds;
        _trabajadorIdsSeleccionados = visita.TrabajadorIds.ToHashSet();
        ReiniciarRelacionados();
        _notificadoCliente = visita.NotificadoCliente;
        _notas = visita.Notas ?? string.Empty;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    /// <summary>
    /// Vista de solo lectura — quién entra y el estado de su documentación.
    /// A diferencia de la versión anterior (PestanaDocumentacion, sin
    /// filtrar por Centro), ObtenerDocumentacionVisitaQuery solo trae lo que
    /// aplica al Centro de esta visita, incluye "Faltante" y viene ordenada
    /// por severidad — ver el comentario de esa Query.
    /// </summary>
    private Task AbrirDetalleAsync(Guid id) => AbrirDetalleAsync(id, PestanaInformacion);

    private async Task AbrirDetalleAsync(Guid id, string pestana)
    {
        _pestanaDetalle = pestana;
        CerrarSelectorCandidatos();
        _confirmarQuitarTrabajadorVisible = false;
        _trabajadorAQuitar = null;
        // Abrir otra visita mientras la anterior aún carga: la respuesta que
        // llegue tarde no puede pintar la visita equivocada en el drawer.
        var carga = ++_cargaDetalle;
        ++_cargaDocumentacion;
        _filaDetalle = _elementosPagina.FirstOrDefault(e => e.Id == id);
        _detalleVisible = true;
        _cargandoDetalle = true;
        _detalle = null;
        _documentacion = null;
        _errorDocumentacion = false;
        _aviso = null;
        _errorAviso = null;
        _solicitudCorreo = null;
        _errorSolicitudCorreo = null;
        _avisoEnvioPaquete = null;
        _composerPaqueteVisible = false;
        _adjuntoPaquete = null;
        _fueraDelAdjunto = null;

        try
        {
            var detalle = await Mediator.Send(new ObtenerDetalleVisitaQuery(id));
            if (carga != _cargaDetalle)
                return;

            _detalle = detalle;
            if (detalle is null)
            {
                ToastService.Mostrar(Textos["ToastVisitaNoEncontrada"], TonoToast.Error);
                return;
            }

            if (detalle.EstaCancelada)
            {
                // FS-11: sin acciones operativas que cargar para una cancelada.
            }
            else if (detalle.CentroRequiereGestionCae)
            {
                if (detalle.CentroGestionadoPorCorreo)
                    await CargarSolicitudCorreoAsync(id, carga);
                if (carga == _cargaDetalle)
                    await CargarDocumentacionAsync(id);
            }
            else
                await CargarAvisoAsync(id, carga);
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
                ToastService.Mostrar(Textos["ToastErrorDetalle"], TonoToast.Error);
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargandoDetalle = false;
        }
    }

    private async Task CargarAvisoAsync(Guid visitaId, int carga)
    {
        _cargandoAviso = true;
        try
        {
            var resultado = await Mediator.Send(new ObtenerAvisoVisitaQuery(visitaId));
            if (carga != _cargaDetalle) return;

            if (resultado.EsFallido)
                _errorAviso = resultado.Error.Mensaje;
            else
                _aviso = resultado.Valor;
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
                _errorAviso = null;
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargandoAviso = false;
        }
    }

    private async Task CargarSolicitudCorreoAsync(Guid visitaId, int carga)
    {
        _cargandoSolicitudCorreo = true;
        try
        {
            var resultado = await Mediator.Send(new ObtenerSolicitudAccesoCorreoQuery(visitaId));
            if (carga != _cargaDetalle) return;

            if (resultado.EsFallido)
                _errorSolicitudCorreo = resultado.Error.Mensaje;
            else
                _solicitudCorreo = resultado.Valor;
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
                _errorSolicitudCorreo = null;
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargandoSolicitudCorreo = false;
        }
    }

    /// <summary>Lo que se pega en el correo: asunto en la primera línea y el cuerpo debajo; los destinatarios se muestran aparte.</summary>
    private static string TextoSolicitudParaCopiar(SolicitudAccesoCorreoDto solicitud) =>
        solicitud.Asunto + "\n\n" + solicitud.Cuerpo;

    /// <summary>
    /// Lo que el paquete no lleva, para decirlo donde se envía o se descarga: las personas que no admite, los documentos
    /// vencidos y los que solo están hechos para otro Cliente empresarial. Null si viaja todo.
    /// </summary>
    internal static string? AvisoFueraDelPaquete(
        SolicitudAccesoCorreoDto? solicitud, Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosVisitas> textos) =>
        AvisoFueraDelPaquete(new LoQueNoViaja(solicitud?.PersonasFueraDelPaquete ?? [], solicitud?.VencidosFueraDelPaquete ?? [], [], solicitud?.HechosParaOtroClienteFueraDelPaquete ?? [])
        {
            SinCoberturaHastaElFin = solicitud?.SinCoberturaHastaElFin ?? []
        }, textos);

    /// <summary>Lo mismo, dicho por el paquete ya armado: además, los documentos cuyo archivo no se pudo abrir.</summary>
    internal static string? AvisoFueraDelPaquete(
        LoQueNoViaja? fuera, Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosVisitas> textos)
    {
        List<string> avisos = [];
        if (fuera?.Personas is { Count: > 0 } personas)
            avisos.Add(textos["PaquetePersonasFuera", string.Join("; ", personas)].Value);
        if (fuera?.Vencidos is { Count: > 0 } vencidos)
            avisos.Add(textos["PaqueteVencidosFuera", Enumerar(vencidos)].Value);
        if (fuera?.SinCoberturaHastaElFin is { Count: > 0 } sinCobertura)
            avisos.Add(textos["PaqueteSinCobertura", Enumerar(sinCobertura)].Value);
        if (fuera?.SinArchivo is { Count: > 0 } sinArchivo)
            avisos.Add(textos["PaqueteSinArchivoFuera", Enumerar(sinArchivo)].Value);
        if (fuera?.HechosParaOtroCliente is { Count: > 0 } deOtro)
            avisos.Add(textos["PaqueteHechosParaOtroFuera", Enumerar(deOtro)].Value);
        return avisos.Count == 0 ? null : string.Join(" ", avisos);

        static string Enumerar(IEnumerable<DocumentoFueraDelPaquete> documentos) =>
            string.Join("; ", documentos.Select(d => $"{d.TipoDocumento} - {d.Titular}"));
    }

    private static string RutaPaqueteDocumental(Guid visitaId) => $"/visitas/{visitaId}/paquete-documental.zip";

    /// <summary>
    /// «Enviar por correo»: construye el paquete con la misma consulta que la descarga
    /// (<see cref="ObtenerPaqueteDocumentalVisitaQuery"/>: autoriza, aplica la selección de
    /// qué viaja y registra el acceso a documentos sensibles) y abre el compositor. Si el ZIP
    /// supera lo que admite un correo, no abre nada: avisa con la descarga como alternativa.
    /// </summary>
    private async Task AbrirEnviarPaquetePorCorreoAsync()
    {
        if (_detalle is not { } detalle || _solicitudCorreo is null || _preparandoEnvioPaquete)
            return;

        var carga = _cargaDetalle;
        _preparandoEnvioPaquete = true;
        _avisoEnvioPaquete = null;
        try
        {
            var resultado = await Mediator.Send(new ObtenerPaqueteDocumentalVisitaQuery(detalle.Id));
            if (carga != _cargaDetalle) return;

            if (resultado.EsFallido)
            {
                _avisoEnvioPaquete = resultado.Error.Mensaje;
                return;
            }

            var paquete = resultado.Valor;
            if (paquete.Contenido.LongLength > LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)
            {
                _avisoEnvioPaquete = Textos["PaqueteDemasiadoGrandeParaCorreo",
                    MegabytesParaMostrar(paquete.Contenido.LongLength),
                    MegabytesParaMostrar(LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)].Value;
                return;
            }

            // A quién nombra el correo puede haber cambiado desde que se abrió la ficha: se relee con el ZIP.
            var solicitud = await Mediator.Send(new ObtenerSolicitudAccesoCorreoQuery(detalle.Id));
            if (carga != _cargaDetalle) return;
            if (solicitud.EsFallido)
            {
                _avisoEnvioPaquete = solicitud.Error.Mensaje;
                return;
            }

            _solicitudCorreo = solicitud.Valor;
            _fueraDelAdjunto = paquete.Fuera;
            _adjuntoPaquete = new AdjuntoParaEnviarDto(paquete.NombreArchivo, "application/zip", paquete.Contenido);
            _visitaDelPaquete = (detalle.Id, detalle.Version, paquete.DiaPreparacion, paquete.Revision);
            _composerPaqueteVisible = true;
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
                _avisoEnvioPaquete = Textos["ErrorEnviarPaquetePorCorreo"].Value;
        }
        finally
        {
            _preparandoEnvioPaquete = false;
        }
    }

    /// <summary>Redondeo hacia arriba a un decimal: un ZIP de 3,01 MB no puede mostrarse como «3 MB» junto a un tope de 3 MB.</summary>
    private static string MegabytesParaMostrar(long bytes) =>
        (Math.Ceiling(bytes / (1024d * 1024d) * 10) / 10).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Lo que se pega en el correo: asunto en la primera línea y el cuerpo debajo.</summary>
    private static string TextoAvisoParaCopiar(AvisoVisitaDto aviso) =>
        aviso.Asunto + "\n\n" + aviso.Cuerpo;

    private Task ReintentarDocumentacionAsync() =>
        _detalle is { } detalle ? CargarDocumentacionAsync(detalle.Id) : Task.CompletedTask;

    private async Task CargarDocumentacionAsync(Guid visitaId)
    {
        var carga = ++_cargaDocumentacion;
        _cargandoDocumentacion = true;
        _errorDocumentacion = false;
        _documentacion = null;

        try
        {
            var documentacion = await Mediator.Send(new ObtenerDocumentacionVisitaQuery(visitaId));
            if (carga == _cargaDocumentacion)
                _documentacion = documentacion;
        }
        catch (Exception)
        {
            if (carga == _cargaDocumentacion)
                _errorDocumentacion = true;
        }
        finally
        {
            if (carga == _cargaDocumentacion)
                _cargandoDocumentacion = false;
        }
    }

    /// <summary>
    /// Todos los vinculados a la Visita, como el total de la fila. Un Trabajador eliminado no se puede comprobar: cuenta en el
    /// total y como pendiente.
    /// </summary>
    internal static int TotalTrabajadores(DocumentacionVisitaDto documentacion) =>
        documentacion.Trabajadores.Count + documentacion.TrabajadoresNoEncontrados;

    internal static string? AvisoSinArchivo(
        DocumentacionVisitaDto documentacion, Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosVisitas> textos) =>
        documentacion.RequiereGestionCae && documentacion.SinArchivo.ToList() is { Count: > 0 } faltas
            ? textos["ExpedienteSinArchivo", string.Join("; ", faltas)].Value
            : null;

    private string? AvisoEliminados(DocumentacionVisitaDto documentacion) => AvisoEliminados(documentacion, Textos);

    internal static string? AvisoEliminados(
        DocumentacionVisitaDto documentacion, Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosVisitas> textos) => documentacion.TrabajadoresNoEncontrados switch
        {
            0 => null,
            1 => textos["TrabajadorEliminadoUno"].Value,
            var eliminados => textos["TrabajadoresEliminadosVarios", eliminados].Value,
        };

    /// <summary>
    /// «Comprobación previa» del mockup, derivada solo de lo que ya trae
    /// <see cref="ObtenerDocumentacionVisitaQuery"/>: un trabajador tiene algo
    /// pendiente cuando no está listo hasta el último día de la Visita
    /// (<see cref="DocumentacionExigidaEnVisita.EstaListo"/>, la misma regla que la
    /// fila del listado). No dice
    /// «no puede entrar»: la pantalla no sabe qué decide el control de acceso
    /// del centro, solo el estado de los documentos.
    /// </summary>
    private string? ResumenComprobacion(DocumentacionVisitaDto documentacion)
    {
        var total = TotalTrabajadores(documentacion);
        if (total == 0)
            return null;

        var pendientes = total - documentacion.Trabajadores.Count(t => DocumentacionExigidaEnVisita.EstaListo(t.Documentacion));

        if (pendientes == 0)
            return total == 1
                ? Textos["ResumenSinPendientesUno"].Value
                : Textos["ResumenSinPendientesVarios", total].Value;

        return pendientes == 1
            ? Textos["ResumenPendientesUno", total].Value
            : Textos["ResumenPendientesVarios", pendientes, total].Value;
    }

    /// <summary>
    /// Primero quien no está listo, del peor estado al mejor; dentro del
    /// mismo estado se respeta el orden por apellidos que trae la query
    /// (OrderBy es estable). La query ordena por nombre; el mockup pide esto.
    /// </summary>
    private static IEnumerable<TrabajadorDocumentacionDto> TrabajadoresPorSeveridad(DocumentacionVisitaDto documentacion) =>
        documentacion.Trabajadores
            .OrderBy(t => DocumentacionExigidaEnVisita.EstaListo(t.Documentacion))
            .ThenBy(t => SeveridadEstadoDocumento.Rango(t.Documentacion.PeorEstado));

    private void MostrarErrorDeMarca(Error error)
    {
        if (error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
            ToastService.Mostrar(Textos["ConflictoMarcaVisita"], TonoToast.Error);
        else
            ToastService.MostrarError(error);
    }

    /// <summary>
    /// Cambia la marca desde el pie del detalle. Mismo comando que el
    /// interruptor de la fila; tras el éxito se recarga la lista para que la
    /// fila refleje lo mismo que el detalle.
    /// </summary>
    private async Task AlternarNotificadoDesdeDetalleAsync()
    {
        if (_cargando || _detalle is not { } detalle || _marcandoNotificadoDetalle)
            return;

        var notificado = !detalle.NotificadoCliente;
        _marcandoNotificadoDetalle = true;

        try
        {
            var resultado = await Mediator.Send(new MarcarNotificadoClienteCommand(detalle.Id, notificado, detalle.Version));
            if (resultado.EsFallido)
            {
                MostrarErrorDeMarca(resultado.Error);
                await RecargarAsync();
                if (_detalle?.Id == detalle.Id)
                    await AbrirDetalleAsync(detalle.Id);
                return;
            }

            // El panel se vuelve a leer, no se retoca en memoria: marcar «Avisada» renueva la
            // versión de la Visita, y con la anterior «Enviar por correo» y «Marcar documentación
            // gestionada» chocarían como si otra persona la hubiera cambiado. Si mientras tanto
            // se abrió otra visita, su detalle no se toca.
            await RecargarAsync();
            if (_detalle?.Id == detalle.Id)
                await AbrirDetalleAsync(detalle.Id, _pestanaDetalle);
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorNotificacion"], TonoToast.Error);
            await RecargarAsync();
            if (_detalle?.Id == detalle.Id)
                await AbrirDetalleAsync(detalle.Id);
        }
        finally
        {
            _marcandoNotificadoDetalle = false;
        }
    }

    /// <summary>
    /// El compositor no envía un mensaje suelto: envía el paquete de ESTA Visita, y el comando de
    /// Application la deja con la documentación gestionada. Viajan el Id y la versión de la Visita
    /// para la que se preparó el paquete, no los de la que esté abierta al pulsar «Enviar».
    /// </summary>
    private async Task<Result<Guid>> EnviarPaqueteDeLaVisitaAsync(EnviarMensajeNuevoCommand mensaje)
    {
        if (_cargando) return Result.Fallo<Guid>(Error.Crear("Visita.Cargando", Textos["PreparacionCargando"]));
        if (_visitaDelPaquete is not { } visita)
            return Result.Fallo<Guid>(AutorizacionCancelacionVisita.NoEncontrada);

        if (visita.Revision is { } revision && !await InteropFirmas.InvokeAsync<bool>("confirm",
                Textos["ConfirmarEnvioCopias", revision.Mensaje].Value))
            return Result.Fallo<Guid>(Error.Crear("Visita.EnvioCancelado", Textos["EnvioPaqueteCancelado"].Value));

        var resultado = await Mediator.Send(new EnviarPaqueteAcreditacionVisitaCommand(
            visita.Id, visita.Version, mensaje.ConexionIntegracionId, mensaje.Destinatarios, mensaje.Asunto, mensaje.CuerpoHtml,
            mensaje.Adjuntos ?? [])
        {
            FirmasConfirmadas = visita.Revision?.Referencia,
            AvisosMostrados = _fueraDelAdjunto,
            DiaPreparacion = visita.DiaPreparacion
        });

        // La Visita cambió desde que se preparó el paquete: fila y panel se vuelven a leer para
        // que el siguiente «Enviar por correo» prepare el paquete de la Visita como está ahora.
        if (resultado.EsFallido && resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
        {
            await RecargarAsync();
            if (_detalle?.Id == visita.Id)
                await AbrirDetalleAsync(visita.Id, _pestanaDetalle);
        }

        return resultado;
    }

    /// <summary>Enviado el paquete: la fila y el panel se vuelven a leer del servidor, que es quien sabe si quedó gestionada.</summary>
    private async Task AlEnviarPaqueteAsync()
    {
        var visita = _visitaDelPaquete;
        await RecargarAsync();
        if (visita is { } enviada && _detalle?.Id == enviada.Id)
            await AbrirDetalleAsync(enviada.Id, _pestanaDetalle);
    }

    /// <summary>
    /// Salida manual de «Por gestionar». Lleva la versión del panel: si alguien añadió o quitó un
    /// Trabajador mientras tanto, el servidor lo rechaza y aquí se vuelve a leer. Tanto si sale
    /// bien como si falla, fila y panel salen de lo guardado.
    /// </summary>
    private async Task MarcarDocumentacionGestionadaAsync()
    {
        if (_cargando || _detalle is not { } detalle || _marcandoDocumentacionGestionada)
            return;

        var marcada = false;
        _marcandoDocumentacionGestionada = true;
        try
        {
            var resultado = await Mediator.Send(new MarcarDocumentacionGestionadaCommand(detalle.Id, detalle.Version));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                marcada = true;
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorDocumentacionGestionada"], TonoToast.Error);
        }
        finally
        {
            _marcandoDocumentacionGestionada = false;
        }

        await RecargarTrasCambioEnPanelAsync(detalle.Id, _pestanaDetalle, marcada ? Textos["ToastDocumentacionGestionada"].Value : null,
            version => _detalle?.Id == detalle.Id ? QuitarMarcaAsync(detalle.Id, version) : Task.CompletedTask);
    }

    private async Task RecargarTrasCambioEnPanelAsync(Guid id, string pestana, string? mensaje, Func<Guid, Task>? deshacer)
    {
        if (mensaje is null || deshacer is null)
        {
            if (mensaje is not null)
                ToastService.Mostrar(mensaje, TonoToast.Exito);
            await RecargarAsync();
            if (_detalle?.Id == id)
                await AbrirDetalleAsync(id, pestana);
            return;
        }

        // Marcar la documentación y quitar un Trabajador no devuelven versión. Se bloquean las filas
        // desde la relectura del panel y «Deshacer» lleva esa versión durante la recarga de la lista.
        ++_cargaLista;
        _cargando = true;
        if (_detalle?.Id == id)
            await AbrirDetalleAsync(id, pestana);
        if (_detalle is { Id: var visitaId, Version: var version } && visitaId == id && version != Guid.Empty)
            ToastService.Mostrar(mensaje, TonoToast.Exito, Textos["ToastAccionDeshacer"].Value, () => deshacer(version));
        else
            ToastService.Mostrar(mensaje, TonoToast.Exito);
        await RecargarAsync();
    }

    private Task QuitarMarcaDocumentacionGestionadaAsync() =>
        _cargando || _detalle is not { } detalle ? Task.CompletedTask : QuitarMarcaAsync(detalle.Id, detalle.Version);

    private async Task QuitarMarcaAsync(Guid id, Guid version)
    {
        if (_marcandoDocumentacionGestionada)
            return;

        _marcandoDocumentacionGestionada = true;
        try
        {
            var resultado = await Mediator.Send(new QuitarMarcaDocumentacionGestionadaCommand(id, version));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                ToastService.Mostrar(Textos["ToastMarcaDocumentacionGestionadaQuitada"], TonoToast.Exito);
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorQuitarMarcaDocumentacionGestionada"], TonoToast.Error);
        }
        finally
        {
            _marcandoDocumentacionGestionada = false;
        }

        await RecargarAsync();
        if (_detalle?.Id == id)
            await AbrirDetalleAsync(id, _pestanaDetalle);
    }

    private string TextoDocumentacionGestionada(DetalleVisitaDto detalle) =>
        detalle.DocumentacionGestionadaEnUtc is { } gestionadaEn
            ? Textos["DetalleDocumentacionGestionadaEl", DiaDeNegocio.De(gestionadaEn)].Value
            : Textos["BadgeDocumentacionPorGestionar"].Value;

    // ---- Pestañas del panel y trabajadores de la Visita ----

    private const string PestanaInformacion = "informacion";
    private const string PestanaTrabajadores = "trabajadores";
    private const string PestanaDocumentacion = "documentacion";

    private string _pestanaDetalle = PestanaInformacion;

    private IReadOnlyList<PestanaDefinicion> PestanasDetalle =>
    [
        new(PestanaInformacion, Textos["PestanaInformacion"]),
        new(PestanaTrabajadores, Textos["EtiquetaTrabajadores"]),
        new(PestanaDocumentacion, Textos["ColumnaDocumentacion"]),
    ];

    private bool _selectorCandidatosVisible;
    private bool _cargandoCandidatos;
    private bool _cambiandoTrabajadores;
    private IReadOnlyList<ElementoSeleccionable> _candidatos = [];

    private bool _confirmarQuitarTrabajadorVisible;
    private TrabajadorVisitaDto? _trabajadorAQuitar;

    private void CambiarPestanaDetalle(string pestana)
    {
        _pestanaDetalle = pestana;
        if (pestana != PestanaTrabajadores)
            CerrarSelectorCandidatos();
    }

    private void CerrarSelectorCandidatos()
    {
        _selectorCandidatosVisible = false;
        _candidatos = [];
    }

    /// <summary>
    /// «Añadir trabajador»: nunca elige por el usuario. Con un único candidato posible lo añade
    /// directamente; con varios abre la lista con buscador; sin ninguno lo dice.
    /// Los candidatos los decide ObtenerCandidatosTrabajadorVisitaQuery (los del selector de
    /// «Editar visita» menos los que ya entran).
    /// </summary>
    private async Task AbrirAnadirTrabajadorAsync()
    {
        if (_detalle is not { } detalle || _cargandoCandidatos || _cambiandoTrabajadores)
            return;

        _cargandoCandidatos = true;
        try
        {
            var candidatos = await Mediator.Send(new ObtenerCandidatosTrabajadorVisitaQuery(detalle.Id));
            if (_detalle?.Id != detalle.Id)
                return;

            _candidatos = EtiquetasSelectorTrabajador.Construir(candidatos).Select(o => new ElementoSeleccionable(o.Id, o.Texto)).ToList();

            if (_candidatos.Count == 0)
                ToastService.Mostrar(Textos["ToastSinCandidatos"], TonoToast.Info);
            else if (_candidatos.Count == 1)
                await AnadirTrabajadorAsync(_candidatos[0]);
            else
                _selectorCandidatosVisible = true;
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorCandidatos"], TonoToast.Error);
        }
        finally
        {
            _cargandoCandidatos = false;
        }
    }

    private Task AnadirTrabajadorAsync(ElementoSeleccionable candidato) =>
        CambiarTrabajadoresAsync(
            detalle => new AnadirTrabajadorAVisitaCommand(detalle.Id, candidato.Id, detalle.Version),
            Textos["ToastTrabajadorAnadido", candidato.Nombre]);

    private void AbrirQuitarTrabajador(TrabajadorVisitaDto trabajador)
    {
        _trabajadorAQuitar = trabajador;
        _confirmarQuitarTrabajadorVisible = true;
    }

    private async Task ConfirmarQuitarTrabajadorAsync()
    {
        if (_trabajadorAQuitar is not { } trabajador)
            return;

        var visitaId = _detalle?.Id ?? Guid.Empty;
        await CambiarTrabajadoresAsync(
            detalle => new QuitarTrabajadorDeVisitaCommand(detalle.Id, trabajador.Id, detalle.Version),
            Textos["ToastTrabajadorQuitado", trabajador.NombreCompleto],
            version => DeshacerQuitarTrabajadorAsync(visitaId, trabajador.Id, version));

        _confirmarQuitarTrabajadorVisible = false;
        _trabajadorAQuitar = null;
    }

    /// <summary>
    /// «Deshacer» del aviso de quitar (maqueta «Flujos 06 Visitas», «Éxito · quitado»): vuelve a añadir al
    /// Trabajador con la versión que dejó la baja (como el Deshacer de cancelar con el recibo): si alguien cambió la
    /// Visita entretanto, el servidor lo rechaza y el aviso lo dice en vez de pisar ese cambio.
    /// </summary>
    private async Task DeshacerQuitarTrabajadorAsync(Guid visitaId, Guid trabajadorId, Guid versionTrasQuitar)
    {
        if (_cambiandoTrabajadores)
            return;

        if (visitaId == Guid.Empty || versionTrasQuitar == Guid.Empty)
        {
            ToastService.Mostrar(Textos["ToastErrorCambiarTrabajadores"], TonoToast.Error);
            return;
        }

        _cambiandoTrabajadores = true;
        try
        {
            var resultado = await Mediator.Send(new AnadirTrabajadorAVisitaCommand(visitaId, trabajadorId, versionTrasQuitar));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                ToastService.Mostrar(Textos["ToastTrabajadorDevuelto"], TonoToast.Exito);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorCambiarTrabajadores"], TonoToast.Error);
        }
        finally
        {
            _cambiandoTrabajadores = false;
        }

        await RecargarAsync();
        if (_detalle?.Id == visitaId)
            await AbrirDetalleAsync(visitaId, PestanaTrabajadores);

        // El aviso llama desde fuera del ciclo de la página: sin esto el panel no se repinta con el Trabajador devuelto.
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Envía la escritura y vuelve a leer el panel y la lista del servidor: el recuento de la fila,
    /// la documentación y la versión de la Visita salen de lo guardado, no de lo que la pantalla
    /// creía tener. Tanto si sale bien como si falla (otra persona la cambió, se canceló).
    /// </summary>
    private async Task CambiarTrabajadoresAsync(Func<DetalleVisitaDto, ICommand> comando, string mensajeExito, Func<Guid, Task>? deshacer = null)
    {
        if (_cargando || _detalle is not { } detalle || _cambiandoTrabajadores)
            return;

        var cambiado = false;
        _cambiandoTrabajadores = true;
        try
        {
            var resultado = await Mediator.Send(comando(detalle));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                cambiado = true;
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorCambiarTrabajadores"], TonoToast.Error);
        }
        finally
        {
            _cambiandoTrabajadores = false;
        }

        await RecargarTrasCambioEnPanelAsync(detalle.Id, PestanaTrabajadores, cambiado ? mensajeExito : null, deshacer);
    }

    private async Task EditarDesdeDetalleAsync()
    {
        if (_detalle is not { } detalle)
            return;

        _detalleVisible = false;
        await AbrirEditarAsync(detalle.Id);
    }

    /// <summary>Día de negocio (Europe/Madrid) de la carga de la página, para «hoy/mañana».</summary>
    private DateOnly Hoy => DiaDeNegocio.Hoy();

    private string TextoPlazo(VisitaListaDto v)
    {
        var (plazo, dias) = AntelacionVisitaUi.Plazo(v.FechaInicio, v.FechaFin, Hoy);
        return plazo switch
        {
            PlazoVisita.Hoy => Textos["PlazoHoy"].Value,
            PlazoVisita.Manana => Textos["PlazoManana"].Value,
            PlazoVisita.EnDias => Textos["PlazoEnDias", dias].Value,
            PlazoVisita.EnCurso => Textos["PlazoEnCurso"].Value,
            _ => Textos["PlazoFinalizada"].Value
        };
    }

    private string TituloTramo(VisitaListaDto v) =>
        Textos["DetalleAntelacionHoras", AntelacionVisitaUi.Horas(v.AntelacionNominalHoras), AntelacionVisitaUi.Horas(v.AntelacionEfectivaHoras)].Value;

    private static string TextoFechas(DateOnly inicio, DateOnly fin) =>
        inicio == fin ? inicio.ToString("dd/MM/yyyy") : $"{inicio:dd/MM/yyyy} – {fin:dd/MM/yyyy}";

    private string TextoOrigen(OrigenVisita origen) => origen switch
    {
        OrigenVisita.Correo => Textos["OrigenCorreo"].Value,
        OrigenVisita.WhatsApp => Textos["OrigenWhatsApp"].Value,
        OrigenVisita.Manual => Textos["OrigenManual"].Value,
        _ => Textos["OrigenPlataforma"].Value
    };


    /// <summary>
    /// Un Documento existente abre el visor inline. Un hueco "Faltante" lleva
    /// directo al alta manual con el propietario y el tipo ya elegidos — ver
    /// AbrirCrearParaFaltanteAsync/AbrirCrearParaFaltanteEmpresaAsync en
    /// Documentos.razor.cs. Un Documento sin ArchivoUrl (se puede dar de alta
    /// sin adjuntar archivo, ver CrearDocumentoCommand) tampoco tiene nada
    /// que previsualizar — va directo a editar en vez de abrir un visor vacío.
    /// </summary>
    private void AbrirDocumento(DocumentoVisitaItemDto item)
    {
        if (item.DocumentoId is { } documentoId)
        {
            if (item.ArchivoUrl is null)
            {
                NavigationManager.NavigateTo($"/documentos?documentoId={documentoId}");
                return;
            }

            _visorDocumentoId = documentoId;
            _visorTitulo = item.TipoDocumentoNombre;
            _visorVisible = true;
            return;
        }

        if (item.TrabajadorId is { } trabajadorId)
        {
            NavigationManager.NavigateTo($"/documentos?trabajadorId={trabajadorId}&tipoDocumentoId={item.TipoDocumentoId}");
            return;
        }

        NavigationManager.NavigateTo($"/documentos?empresaIdFaltante={_documentacion!.EmpresaId}&tipoDocumentoId={item.TipoDocumentoId}");
    }

    private async Task AlternarTrabajadorAsync(Guid trabajadorId, bool seleccionado)
    {
        _erroresCampo.Remove("TrabajadorIds");
        if (seleccionado)
            _trabajadorIdsSeleccionados.Add(trabajadorId);
        else
            _trabajadorIdsSeleccionados.Remove(trabajadorId);
        await RecalcularPlanAltaAsync();
    }

    private async Task AlCambiarFechaFinAsync(string fechaFin)
    {
        _fechaFin = fechaFin;
        await RecalcularPlanAltaAsync();
    }

    /// <summary>
    /// Pide al servidor la vista previa del alta: qué Trabajadores quedarán asignados al Centro y qué Gestiones nacerán.
    /// Solo en alta y con Centro, fecha de fin válida y al menos un Trabajador. Si la consulta falla o no devuelve nada
    /// (fuera de alcance), no hay vista previa y el formulario sigue siendo utilizable.
    /// </summary>
    private Task RecalcularPlanAltaAsync() => PedirPlanAltaAsync(PrepararRecalculoPlanAlta());

    /// <summary>
    /// Descarta la vista previa anterior (y con ella cualquier respuesta en vuelo) y deja el estado que toca ya, de forma
    /// síncrona: «Calculando» si hay que pedirla, «SuperaTope» si hay demasiados Trabajadores o «SinPedir» si no hay datos. Quien
    /// la llama repinta después de esto, nunca antes: así no hay un repintado que enseñe la promesa vieja con «Guardar» habilitado.
    /// </summary>
    private int PrepararRecalculoPlanAlta()
    {
        InvalidarPlanAlta();

        if (!PlanAltaNecesario)
        {
            RetirarMotivoDeBloqueoObsoleto();
            return _cargaPlanAlta;
        }

        _estadoPlanAlta = _trabajadorIdsSeleccionados.Count > MaximoTrabajadoresVisitaQueAsigna
            ? EstadoPlanAlta.SuperaTope
            : EstadoPlanAlta.Calculando;
        if (_estadoPlanAlta != EstadoPlanAlta.Calculando)
            RetirarMotivoDeBloqueoObsoleto();
        return _cargaPlanAlta;
    }

    /// <summary>Si el mensaje del formulario sigue siendo el motivo con que la defensa frenó «Guardar», ya no vale: la vista previa se resolvió.</summary>
    private void RetirarMotivoDeBloqueoObsoleto()
    {
        if (_motivoDeBloqueoMostrado is not null && _mensajeErrorFormulario == _motivoDeBloqueoMostrado)
            _mensajeErrorFormulario = null;
        _motivoDeBloqueoMostrado = null;
    }

    /// <summary>Pide la vista previa de la carga preparada; si entretanto se preparó otra o ya no hay nada que pedir, no hace nada.</summary>
    private async Task PedirPlanAltaAsync(int carga)
    {
        if (carga != _cargaPlanAlta || _estadoPlanAlta != EstadoPlanAlta.Calculando)
            return;

        var centroId = Guid.Parse(_centroId);
        var fechaFin = DateOnly.Parse(_fechaFin);

        PlanAltaVisitaPreviaDto? previa = null;
        var fallo = false;
        try
        {
            previa = await Mediator.Send(new ObtenerPlanAltaVisitaQuery(centroId, fechaFin, _trabajadorIdsSeleccionados.Order().ToList()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fallo = true;
        }

        if (carga != _cargaPlanAlta)
            return;

        _planAlta = previa;
        _estadoPlanAlta = fallo ? EstadoPlanAlta.Fallida : previa is null ? EstadoPlanAlta.NoCalculada : EstadoPlanAlta.Lista;
        RetirarMotivoDeBloqueoObsoleto();
    }

    /// <summary>
    /// P1-E2: único punto de verdad de «hay cambios» en el drawer de alta y edición de
    /// Visita. Lo lee DrawerFormulario, que lleva dentro el guardián de cerrar y de salir de la
    /// página; con el drawer cerrado (también tras guardar) nunca hay nada que perder.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        _drawerVisible && _instantaneaAlAbrir is not null && InstantaneaFormulario() != _instantaneaAlAbrir;

    /// <summary>
    /// Regla de Chris (2026-09-29, toda pérdida de edición pregunta): un diálogo de confirmación (reactivar, cancelar
    /// en lote) con un «Motivo» escrito pregunta antes de descartarlo. Solo cuenta con el diálogo abierto (cerrado,
    /// también tras confirmar, el texto que quede en el campo ya no se puede perder) y un motivo en blanco no es nada escrito.
    /// </summary>
    private static bool HayMotivoSinConfirmar(bool dialogoAbierto, string motivo) =>
        dialogoAbierto && !string.IsNullOrWhiteSpace(motivo);

    /// <summary>Lo lee <c>AvisoCambiosSinGuardar</c> al salir de la pantalla con algún diálogo de motivo a medias.</summary>
    private bool HayMotivoEnAlgunDialogo() =>
        HayMotivoSinConfirmar(_confirmarReactivarVisible, _motivoReactivacion)
        || HayMotivoSinConfirmar(_confirmarCancelarLoteVisible, _motivoCancelacion);

    private void CerrarDialogosDescartando()
    {
        _confirmarReactivarVisible = false;
        _confirmarCancelarLoteVisible = false;
    }

    private string InstantaneaFormulario() => string.Join('\u001f',
        _centroId, _fechaInicio, _fechaFin, _horaEstimadaAcceso,
        string.Join(',', _trabajadorIdsSeleccionados.Order()),
        _notificadoCliente, _notas);

    private void FijarInstantaneaFormulario() => _instantaneaAlAbrir = InstantaneaFormulario();

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        return Task.CompletedTask;
    }

    private void ReiniciarRelacionados()
    {
        _cargaRelacionados++;
        InvalidarPlanAlta();
        _trabajadoresRelacionados = null;
        _soloRelacionados = false;
        _avisoCentroSinAsignados = false;
    }

    private async Task AlCambiarCentroAsync(string centroId)
    {
        _centroId = centroId;
        _servidorDiceCentroDeOtroCliente = false;
        // La vista previa era de otro Centro: se descarta ya (y con ella cualquier respuesta en vuelo) para que, mientras se
        // recalculan los relacionados, el formulario no enseñe ni envíe una promesa que no es de este Centro.
        InvalidarPlanAlta();
        await RecalcularRelacionadosAsync();

        // Se repinta «Calculando» antes de esperar a la vista previa: el repintado del manejador solo llegaría al terminar, y
        // una vista previa que ya llegó mientras tardaban los relacionados seguiría a la vista con «Guardar» habilitado.
        var carga = PrepararRecalculoPlanAlta();
        StateHasChanged();
        await PedirPlanAltaAsync(carga);
    }

    /// <summary>
    /// Recalcula los Trabajadores «relacionados» con la Visita nueva: los de Asignación activa al
    /// Centro elegido (misma query y mismo alcance de Centro visible que la pestaña Trabajadores
    /// del Centro). Solo se mantienen los que además ofrece el selector, así que no amplía lo que
    /// el usuario puede ver. Sin Centro no hay filtro; con Centro sin asignados se avisa y el
    /// filtro se desmarca solo para no dejar la lista vacía sin explicación.
    /// </summary>
    private async Task RecalcularRelacionadosAsync()
    {
        var carga = ++_cargaRelacionados;
        _avisoCentroSinAsignados = false;

        if (_editandoId is not null || !Guid.TryParse(_centroId, out var centroId))
        {
            _trabajadoresRelacionados = null;
            _soloRelacionados = false;
            return;
        }

        IReadOnlyList<TrabajadorAsignadoDto> asignados;
        try
        {
            asignados = await Mediator.Send(new ObtenerTrabajadoresAsignadosDeCentroQuery(centroId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin la lista de asignados el selector sigue siendo utilizable, solo que sin filtro.
            if (carga == _cargaRelacionados)
            {
                _trabajadoresRelacionados = null;
                _soloRelacionados = false;
            }
            return;
        }

        if (carga != _cargaRelacionados)
            return;

        var ofrecidos = _trabajadoresDisponibles.Select(t => t.Id).ToHashSet();
        var relacionados = asignados.Select(a => a.TrabajadorId).Where(ofrecidos.Contains).ToHashSet();
        _trabajadoresRelacionados = relacionados;
        // El aviso es solo para un Centro sin asignados; si los tiene pero el selector no ofrece
        // a ninguno, la lista queda sin filtrar y sin un aviso que sería falso.
        _avisoCentroSinAsignados = asignados.Count == 0;
        _soloRelacionados = relacionados.Count > 0;
    }

    // El aviso también va junto al selector y en un toast por si el formulario está desplazado (D-20).
    private async Task AvisarSinTrabajadorAsync()
    {
        _erroresCampo["TrabajadorIds"] = Textos["ErrorSeleccionaTrabajador"];
        ToastService.Mostrar(Textos["ErrorSeleccionaTrabajador"], TonoToast.Error);
        if (_selectorTrabajadores is not null)
            await _selectorTrabajadores.EnfocarAsync();
    }

    private async Task GuardarAsync()
    {
        if (_cargando && _editandoId is not null) return;
        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();
        var recalcularPlanAlta = false;

        try
        {
            // En edición puede haber vínculos que el selector no muestra. El comando comprueba
            // el mínimo sobre los vínculos persistidos después de aplicar los cambios visibles.
            if (_editandoId is null && _trabajadorIdsSeleccionados.Count == 0)
            {
                await AvisarSinTrabajadorAsync();
                return;
            }

            if (!DateOnly.TryParse(_fechaInicio, out var fechaInicio) || !DateOnly.TryParse(_fechaFin, out var fechaFin))
            {
                _mensajeErrorFormulario = Textos["ErrorFechasNoValidas"];
                return;
            }

            var notas = string.IsNullOrWhiteSpace(_notas) ? null : _notas;
            TimeOnly? horaEstimada = TimeOnly.TryParse(_horaEstimadaAcceso, out var hora) ? hora : null;
            var trabajadorIds = _trabajadorIdsSeleccionados.ToList();
            string? mensajeError;
            // Se captura antes del await: es la Visita que se envía y la fila que se refresca después.
            var editandoId = _editandoId;
            var sinSuConversacion = CentroDeOtroCliente;

            if (editandoId is null)
            {
                if (!Guid.TryParse(_centroId, out var centroId))
                {
                    _mensajeErrorFormulario = Textos["ErrorSeleccionaCentro"];
                    return;
                }

                // Defensa por si el botón no frenó (un evento que llega a la pantalla sin pasar por la guarda del kit): sin vista
                // previa calculada y sin impedimento no se crea nada, y se dice el mismo motivo que el título del botón. Un clic
                // sobre el botón ya deshabilitado lo descarta el kit antes; ese intervalo lo cubre la espera de los E2E.
                if (MotivoGuardarDeshabilitadoAlta is { } motivoBloqueo)
                {
                    _mensajeErrorFormulario = motivoBloqueo;
                    _motivoDeBloqueoMostrado = motivoBloqueo;
                    return;
                }

                // Crear la Visita es la única confirmación: con la vista previa válida se pide siempre asignar y abrir las
                // Gestiones que ella mostró (el servidor aplica la misma regla bajo el candado).
                var resultado = await Mediator.Send(new CrearVisitaCommand(
                    centroId, fechaInicio, fechaFin, trabajadorIds, notas, _sugerenciaVisitaCorreoId, horaEstimada, AsignarYCrearGestiones: true,
                    SinSuConversacion: sinSuConversacion));
                if (resultado.EsFallido && resultado.Error.Codigo == CrearVisitaCommandHandler.CodigoYaCreadaDesdeLaSugerencia
                    && _sugerenciaVisitaCorreoId is { } sugerenciaId && await AbrirLaYaCreadaAsync(sugerenciaId, _cargaFormulario, Textos["ToastVisitaYaCreadaAlGuardar"]))
                    return;
                mensajeError = !resultado.EsFallido ? null : resultado.Error.Codigo switch
                {
                    CrearVisitaCommandHandler.CodigoCentroDeOtroCliente => Textos["ErrorCentroOtroCliente"],
                    CrearVisitaCommandHandler.CodigoYaCreadaDesdeLaSugerencia => Textos["ErrorVisitaYaCreada"],
                    CrearVisitaCommandHandler.CodigoConversacionCambiada => Textos["ErrorConversacionCambiada"],
                    _ => resultado.Error.Mensaje
                };
                if (resultado.EsFallido && resultado.Error.Codigo == CrearVisitaCommandHandler.CodigoCentroDeOtroCliente)
                    _servidorDiceCentroDeOtroCliente = true;
            }
            else
            {
                var resultado = await Mediator.Send(new EditarVisitaCommand(
                    editandoId.Value, fechaInicio, fechaFin, trabajadorIds, notas, _versionEditando, horaEstimada, _trabajadorIdsAlAbrirEdicion));
                if (resultado.EsFallido && resultado.Error.Codigo == QuitarTrabajadorDeVisitaCommandHandler.CodigoUltimoTrabajador)
                {
                    await AvisarSinTrabajadorAsync();
                    return;
                }

                mensajeError = resultado.EsFallido ? resultado.Error.Mensaje : null;
            }

            if (mensajeError is not null)
            {
                _mensajeErrorFormulario = mensajeError;
                // Un rechazo del servidor puede venir de que la vista previa se quedó vieja (autoridad perdida, solape nuevo):
                // se vuelve a pedir (tras soltar el botón y repintar, para no dejar el cajón bloqueado mientras tarda) para que la
                // pantalla diga lo que el servidor dice ahora.
                recalcularPlanAlta = editandoId is null;
            }
            else
            {
                ToastService.Mostrar(
                    editandoId is not null ? Textos["ToastActualizada"].Value
                    : sinSuConversacion ? Textos["ToastCreadaSinConversacion"].Value
                    : Textos["ToastCreada"].Value,
                    TonoToast.Exito);

                _drawerVisible = false;
                if (editandoId is not { } editada || !await RefrescarFilaAsync(editada))
                    await RecargarAsync();
            }
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);

            // Los errores de campo sin sitio propio en el formulario también deben verse.
            var sinCampo = _erroresCampo.Where(e => e.Key != "TrabajadorIds").Select(e => e.Value).FirstOrDefault();
            if (sinCampo is not null)
                _mensajeErrorFormulario = sinCampo;
            ToastService.Mostrar(_errorTrabajadores ?? sinCampo ?? Textos["ErrorGuardar"], TonoToast.Error);
        }
        catch (Exception)
        {
            _mensajeErrorFormulario = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardando = false;
        }

        if (recalcularPlanAlta)
        {
            // El repintado del manejador de eventos solo llega al terminar la tarea: se pide ya para que el mensaje del rechazo se
            // vea y el botón deje de girar mientras se recalcula. Antes se invalida la vista previa vieja y se pasa a «Calculando»:
            // si no, ese repintado enseñaría la promesa que el servidor acaba de rechazar con «Guardar» habilitado.
            var cargaPlanAlta = PrepararRecalculoPlanAlta();
            StateHasChanged();
            await PedirPlanAltaAsync(cargaPlanAlta);
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);

    private async Task AlternarNotificadoAsync(Guid id, bool notificado, Guid version)
    {
        if (_cargando || !_elementosPagina.Any(v => v.Id == id && v.Version == version) || !_marcandoNotificado.Add(id))
            return;

        try
        {
            var resultado = await Mediator.Send(new MarcarNotificadoClienteCommand(id, notificado, version));
            if (resultado.EsFallido)
            {
                MostrarErrorDeMarca(resultado.Error);
                await RecargarAsync();
                return;
            }

            await RecargarAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorNotificacion"], TonoToast.Error);
            await RecargarAsync();
        }
        finally
        {
            _marcandoNotificado.Remove(id);
        }
    }

    private void AbrirReactivar(Guid id, Guid version, string centroNombre)
    {
        if (_cargando) return;
        _idAReactivar = id;
        _versionAReactivar = version;
        _centroAReactivar = centroNombre;
        _motivoReactivacion = string.Empty;
        _confirmarReactivarVisible = true;
    }

    private async Task ConfirmarReactivarAsync()
    {
        if (_cargando) return;
        _reactivando = true;

        try
        {
            var resultado = await Mediator.Send(new ReactivarVisitaCommand(_idAReactivar, _versionAReactivar, _motivoReactivacion));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);

                // La Visita cambió desde que se vio: se cierra el diálogo y se recarga para que lo
                // que se ve (y la versión que se enviará la próxima vez) sea lo que hay, no una copia vieja.
                if (resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
                {
                    _confirmarReactivarVisible = false;
                    _detalleVisible = false;
                    await RecargarAsync();
                }
            }
            else
            {
                ToastService.Mostrar(Textos["ToastReactivada"], TonoToast.Exito);
                _confirmarReactivarVisible = false;
                _detalleVisible = false;
                await RecargarAsync();
            }
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorReactivar"], TonoToast.Error);
        }
        finally
        {
            _reactivando = false;
        }
    }

    /// <summary>
    /// «Deshacer» del aviso de cancelar (FS-11): reactiva, una a una y sin
    /// motivo, las Visitas que se acaban de cancelar. Cada reactivación pasa por
    /// ReactivarVisitaCommand, con la misma autorización y alcance que cancelar y con la
    /// versión del recibo de la cancelación: si alguien cambió la Visita entretanto, se rechaza
    /// y el aviso lo dice en vez de pisar ese cambio.
    /// </summary>
    private bool _deshaciendoCancelacion;

    private async Task DeshacerCancelarAsync(IReadOnlyList<VisitaCanceladaDto> recibos)
    {
        if (_deshaciendoCancelacion) return;
        _deshaciendoCancelacion = true;

        try
        {
            var r = await RestauracionEnLote.RestaurarAsync(
                recibos.Select(x => x.Id).ToList(),
                id => Mediator.Send(new ReactivarVisitaCommand(id, recibos.Single(x => x.Id == id).VersionResultante)));

            ToastService.Mostrar(
                r.Errores.Count == 0
                    ? (recibos.Count == 1 ? Textos["ToastReactivada"].Value : Textos["ToastLoteReactivadas", r.Restaurados].Value)
                    : Textos["ToastLoteReactivadasConErrores", r.Restaurados, r.Errores.Count, string.Join(" ", r.Errores)].Value,
                r.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            // También con errores: un rechazo por versión significa que la Visita cambió y la lista no lo sabe.
            if (r.Restaurados > 0 || r.Errores.Count > 0)
                await RecargarAsync();

            // Un panel abierto sobre una de ellas enseñaba «Visita cancelada» y «Reactivar»: se relee, como al cancelar.
            if (_detalle is not null && recibos.Any(x => x.Id == _detalle.Id))
                await AbrirDetalleAsync(_detalle.Id, _pestanaDetalle);
        }
        finally
        {
            _deshaciendoCancelacion = false;
        }
    }

    private bool TodosSeleccionados =>
        FilasPintadas.Count > 0 && FilasPintadas.All(e => _seleccionados.Contains(e.Id));

    private void AlternarSeleccionTodos(bool marcar)
    {
        if (marcar)
            foreach (var elemento in FilasPintadas) _seleccionados.Add(elemento.Id);
        else
            _seleccionados.Clear();
    }

    private void AlternarSeleccion(Guid id, bool marcado)
    {
        if (marcado) _seleccionados.Add(id);
        else _seleccionados.Remove(id);
    }

    private void AbrirCancelarLote()
    {
        _idsACancelar = _seleccionados.ToList();
        _cancelarDesdePanel = false;
        _motivoCancelacion = string.Empty;
        _confirmarCancelarLoteVisible = true;
    }

    private void AbrirCancelarDesdePanel(Guid id)
    {
        _idsACancelar = [id];
        _cancelarDesdePanel = true;
        _motivoCancelacion = string.Empty;
        _confirmarCancelarLoteVisible = true;
    }

    private async Task ConfirmarCancelarLoteAsync()
    {
        _cancelandoLote = true;
        var ids = _idsACancelar;

        try
        {
            var resultado = await Mediator.Send(new CancelarVisitasCommand(ids, _motivoCancelacion));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            var dto = resultado.Valor;
            var canceladas = dto.Recibos;

            // FS-11: el aviso ofrece «Deshacer» sobre las que sí se cancelaron. Una sola visita tiene su
            // propio texto, con el singular, para no decir «1 visitas».
            ToastService.Mostrar(
                dto.Errores.Count == 0
                    ? dto.Canceladas == 1 ? Textos["ToastCancelada"].Value : Textos["ToastLoteCanceladas", dto.Canceladas].Value
                    : Textos["ToastLoteParcial", dto.Canceladas, dto.Errores.Count, string.Join(" ", dto.Errores)].Value,
                dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia,
                canceladas.Count > 0 ? Textos["ToastAccionDeshacer"].Value : null,
                canceladas.Count > 0 ? () => DeshacerCancelarAsync(canceladas) : null);

            foreach (var id in ids)
                _seleccionados.Remove(id);
            _confirmarCancelarLoteVisible = false;
            await RecargarAsync();

            // Si el panel mostraba una de las canceladas, se relee para que enseñe «Visita cancelada» y no sus acciones.
            if (_detalle is not null && ids.Contains(_detalle.Id))
                await AbrirDetalleAsync(_detalle.Id, _pestanaDetalle);
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastErrorCancelarLote"], TonoToast.Error);
        }
        finally
        {
            _cancelandoLote = false;
        }
    }

    /// <summary>
    /// «fila-pulsable»: un clic en cualquier punto de la fila abre la vista rápida. QuickGrid no
    /// expone el clic de fila, así que lo atiende el módulo de atajos de lista, que pulsa el
    /// «nombre-abre-vista-rapida» de la fila (aquí, sus fechas).
    /// </summary>
    private string ObtenerClaseFila(VisitaListaDto item) =>
        (item.Id == _idEnfocado ? "fila-pulsable fila-enfocada" : "fila-pulsable")
        + (item.EstaCancelada || !item.CentroRequiereGestionCae ? string.Empty : EstadoDocumentoVisitaUi.TonoDeFila(EstadoDocumentalDe(item)) switch
        {
            TonoFila.Peligro => " visitas-fila-peligro",
            TonoFila.Advertencia => " visitas-fila-advertencia",
            _ => string.Empty
        });

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>
    /// Tecla «e»: el formulario de edición de la Visita enfocada, lo mismo que el lápiz de la cabecera
    /// del panel. No se le abre a quien no puede escribir (tampoco se le ofrece el lápiz) ni sobre una
    /// Visita cancelada, que no se edita: se reactiva. Con el panel abierto la tecla no llega: es un
    /// diálogo modal y el módulo de atajos de lista calla mientras haya uno.
    /// </summary>
    private async Task EditarFilaEnfocadaAsync()
    {
        // Con el formulario o el panel abiertos no se abre otro encima: desde el panel se edita con su lápiz.
        if (_drawerVisible || _detalleVisible) return;
        if (_elementosPagina.FirstOrDefault(e => e.Id == _idEnfocado) is not { EstaCancelada: false } fila) return;
        if (!await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)) return;

        await AbrirEditarAsync(fila.Id);
    }

    private async Task ManejarAtajoAsync(string tecla)
    {
        // El foco y el teclado solo recorren las filas pintadas (las de un grupo plegado no se ven).
        var pintadas = FilasPintadas;
        if (pintadas.Count == 0) return;

        if (tecla == "e")
        {
            await EditarFilaEnfocadaAsync();
            StateHasChanged();
            return;
        }

        switch (tecla)
        {
            case "j":
                {
                    var indiceActual = _idEnfocado is null ? -1 : pintadas.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = pintadas[Math.Min(indiceActual + 1, pintadas.Count - 1)].Id;
                    break;
                }
            case "k":
                {
                    var indiceActual = _idEnfocado is null ? 0 : pintadas.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = pintadas[Math.Max(indiceActual - 1, 0)].Id;
                    break;
                }
            case "x":
                if (_cargando || _errorCarga) break; // no hay una lista vigente a la vista sobre la que marcar
                // Cancelar solo existe en la selección múltiple: «x» la enciende, para que la fila
                // marcada lleve su casilla a la vista y no quede una selección que no se ve.
                if (_idEnfocado is { } idAlternar)
                {
                    _seleccionMultiple = true;
                    AlternarSeleccion(idAlternar, !_seleccionados.Contains(idAlternar));
                }
                break;
            case "Enter":
                if (_idEnfocado is { } idAbrir)
                    await AbrirDetalleAsync(idAbrir);
                break;
        }

        StateHasChanged();
    }

    // ---- Exportación de la vista filtrada ----

    private string? _ordenExportar;
    private bool _descendenteExportar;

    /// <summary>
    /// Los criterios de la vista con los nombres de parámetro de <c>/visitas/exportar.xlsx</c>: los
    /// mismos que <see cref="ProveerElementosAsync"/> pasa a la consulta del listado. <c>activas</c>
    /// viaja siempre que la vista sea la de activas (la de por defecto): sin él, el endpoint
    /// exporta también el historial, que es «Exportar todo».
    /// </summary>
    private Dictionary<string, string?> CriteriosExportar => new()
    {
        ["cliente"] = _clienteFiltro,
        ["empresa"] = _empresaFiltro,
        ["ventana"] = _ventanaFiltro,
        ["agrupar"] = _agruparPor,
        ["q"] = _busqueda,
        ["activas"] = _soloActivas ? "true" : null,
        ["notificado"] = _filtroNotificado,
        ["urgentes"] = _soloUrgentes ? "true" : null,
        ["estado"] = string.IsNullOrEmpty(_estadoFiltro) ? null : _estadoFiltro,
        ["orden"] = _ordenExportar,
        ["desc"] = _descendenteExportar ? "true" : null,
    };
}
