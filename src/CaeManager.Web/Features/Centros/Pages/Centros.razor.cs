using Microsoft.Extensions.Logging;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerEmpresasDeCentrosVisibles;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Visitas.Queries.ObtenerProximaVisitaPorCentro;
using CaeManager.Domain.Centros;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Centros.Components;
using CaeManager.Web.Features.Clientes.Components;
using CaeManager.Web.Features.Empresas.Components;
using FluentValidation;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Centros.Pages;

public partial class Centros : CaeManager.Web.Components.PaginaInteractiva
{
    /// <summary>Quien mira no alcanza nada en este Tenant (<see cref="CaeManager.Web.Features.IncorporacionCartera.Components.VacioSegunAlcance"/>):
    /// sin «+ Nuevo» en cabecera, para no duplicar lo que quizá ya existe fuera de su cartera.</summary>
    private bool _alcanceCero;

    // QuickGrid no soporta filas expandibles (Centro 360, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md
    // § 0.1): cada Centro es una tarjeta con SeccionColapsable anidada, así
    // que la paginación se gestiona a mano en vez de con QuickGrid+Paginator
    // — la Query sigue paginando en servidor, solo cambia el control visual
    // (mismo PaginadorSimple que Usuarios.razor).
    private const int TamanoPaginaMinimo = 20;
    private int _tamanoPagina = TamanoPaginaMinimo;

    private string _busqueda = string.Empty;
    private string _estadoFiltro = string.Empty;

    /// <summary>Centros por estado para la franja, sin el filtro de estado aplicado. <c>null</c> hasta la primera carga.</summary>
    private IReadOnlyDictionary<string, int>? _recuentosPorEstado;

    /// <summary>Pastilla «Cliente»: Id del Cliente empresarial o vacío. Viaja en la URL como <c>cliente</c>.</summary>
    private string _clienteFiltro = string.Empty;

    /// <summary>«Empresa» de «Más filtros»: Id de la Empresa o vacío. Viaja en la URL como <c>empresa</c>.</summary>
    private string _empresaFiltro = string.Empty;

    private IReadOnlyList<OpcionEstado> _opcionesCliente = [];
    private IReadOnlyList<OpcionEstado> _opcionesEmpresa = [];

    /// <summary>
    /// Las opciones de las pastillas ya se pidieron (con éxito o no). Hasta entonces un filtro llegado
    /// por la URL no tiene nombre que pintar en su chip, y «—» diría que no existe.
    /// </summary>
    private bool _opcionesFiltroCargadas;

    /// <summary>Agrupación «Por Cliente»: de serie, no (como en la maqueta); se pide con «agrupar=cliente» en la URL.</summary>
    private bool _agruparPorCliente;

    /// <summary>
    /// Total y Centros por estado de cada Cliente empresarial, contando todas las páginas: lo da la consulta
    /// (<c>ResultadoPaginado.ResumenPorGrupo</c>) con los mismos filtros y alcance que la lista. Es lo que
    /// pinta la cabecera de grupo, que no puede deducirse de las filas de la página.
    /// </summary>
    private IReadOnlyDictionary<string, ResumenDeGrupo>? _resumenPorGrupo;
    private Guid? _centroIdFiltro;
    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;
    private int _pagina = 1;

    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)_tamanoPagina));

    private IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>> _visitasPorCentro = new Dictionary<Guid, IReadOnlyList<VisitaResumenDto>>();

    private IReadOnlyList<ClienteSelectorDto> _clientesDisponibles = [];
    private IReadOnlyList<EmpresaSelectorDto> _empresasDisponibles = [];

    private bool _drawerVisible;
    private string _clienteId = string.Empty;
    private string _empresaId = string.Empty;
    // Cliente/Empresa llegaron ya fijados desde el encadenado de otra
    // pantalla (Fase A2) — se muestran en solo lectura hasta que el usuario
    // pulse "cambiar".
    private bool _padresFijadosPorCadena;
    private string _clienteNombreSoloLectura = string.Empty;
    private string _empresaNombreSoloLectura = string.Empty;
    private string _nombre = string.Empty;
    private string _codigoCentro = string.Empty;
    private string _direccion = string.Empty;
    private string _contacto = string.Empty;
    private string _contratoVigenteHasta = string.Empty;

    /// <summary>El campo tiene un texto que no es una fecha entera (entrega «»): Guardar no crea el Centro «sin fecha».</summary>
    private bool _contratoVigenteHastaNoValido;
    private bool _guardando;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    private readonly HashSet<Guid> _seleccionados = [];

    /// <summary>
    /// Suelta la selección del lote y cierra su confirmación cuando las filas marcadas dejan de ser las de la
    /// pregunta vigente: al pedir otra lista y al fallar su lectura. El lote solo actúa sobre lo que se ve.
    /// </summary>
    private void SoltarSeleccionDeLote()
    {
        _seleccionados.Clear();
        _confirmarEliminarLoteVisible = false;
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

    private CaeManager.Web.Components.Seleccion.AccionDeListado? _accionDeSeleccion;

    /// <summary>La acción registrada sobre lo marcado: si la lista se recarga mientras se prepara, no se abre.</summary>
    private Task AbrirAccionDeSeleccionAsync()
    {
        var carga = _cargasIniciadas;
        return _accionDeSeleccion?.AbrirAsync(_seleccionados, () => !_desechado && carga == _cargasIniciadas) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Los checkboxes de fila solo se pintan con esto activo (§ 0.9) — son
    /// ruido permanente para una acción ocasional.
    /// </summary>
    private bool _seleccionMultiple;

    /// <summary>
    /// Qué filas tienen el acordeón abierto. La expansión la lleva la página
    /// y no cada <c>SeccionColapsable</c> con su estado interno, porque
    /// "Expandir/Colapsar todos" necesita poder decidirlo desde fuera.
    /// </summary>
    private readonly HashSet<Guid> _expandidos = [];
    private List<CentroListaDto> _elementosPagina = [];
    private Guid? _idEnfocado;
    private bool _eliminandoLote;
    // La baja de un Centro se hace solo desde la selección múltiple (patrón de listados: la fila
    // no lleva menú «⋯»): ☑ de la cabecera o tecla «x», «Eliminar seleccionados» y su «Deshacer».
    private bool _confirmarEliminarLoteVisible;

    // Crear inline desde el propio selector (Fase A4): si el Cliente o la
    // Empresa que hace falta no existen todavía, no hay que abandonar el
    // Drawer para ir a darlos de alta.
    private bool _formularioRapidoClienteVisible;
    private string _nombreParaCrearCliente = string.Empty;
    private bool _formularioRapidoEmpresaVisible;
    private string _nombreParaCrearEmpresa = string.Empty;

    private FormularioRapidoCliente? _formularioRapidoCliente;
    private FormularioRapidoEmpresa? _formularioRapidoEmpresa;

    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// El drawer de alta de Centro comparado con cómo se abrió (con lo que trajo la URL ya
    /// puesto). Lo lee el kit DrawerFormulario (S12, lote 2b): su aviso y el de la página
    /// se coordinan, así que salir con cambios en el drawer y en un modal rápido pregunta
    /// una sola vez (P1-E2b). Lee _drawerVisible en vivo: el kit recibe el Visible nuevo
    /// un render después.
    /// </summary>
    private bool HayCambiosCentro =>
        _drawerVisible && (_instantanea.Difiere(ValoresFormulario()) || _contratoVigenteHastaNoValido);

    /// <summary>
    /// Algo escrito en el modal de crear Cliente o Empresa abierto encima del drawer. Los
    /// modales rápidos llevan el aviso de su kit (ModalFormulario); este de la página los cubre también y se coordinan.
    /// </summary>
    private bool HayCambiosFormulariosRapidos =>
        (_formularioRapidoClienteVisible && _formularioRapidoCliente?.HayCambiosSinGuardar == true)
        || (_formularioRapidoEmpresaVisible && _formularioRapidoEmpresa?.HayCambiosSinGuardar == true);

    private const int IndiceClienteEnValores = 0;
    private const int IndiceEmpresaEnValores = 1;

    private object?[] ValoresFormulario() =>
        [_clienteId, _empresaId, _nombre, _codigoCentro, _direccion, _contacto, _contratoVigenteHasta];

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    /// <summary>
    /// Lo escrito en un modal rápido solo repinta el modal. Este manejador existe para que
    /// su EventCallback repinte también la página, y el aviso del navegador al recargar o
    /// cerrar la pestaña, que se decide en el render, vea los cambios del modal.
    /// </summary>
    private void AlCambiarFormularioRapido()
    {
    }

    private void CerrarFormulariosDescartando()
    {
        _drawerVisible = false;
        _formularioRapidoClienteVisible = false;
        _formularioRapidoEmpresaVisible = false;
    }

    private IReadOnlyList<OpcionBuscable> ClientesComoOpciones =>
        _clientesDisponibles.Select(c => new OpcionBuscable(c.Id.ToString(), c.RazonSocial)).ToList();

    private IReadOnlyList<OpcionBuscable> EmpresasComoOpciones =>
        _empresasDisponibles.Select(e => new OpcionBuscable(e.Id.ToString(), e.RazonSocial)).ToList();

    private Guid? ClienteIdParaFormularioRapido => Guid.TryParse(_clienteId, out var id) ? id : null;

    [SupplyParameterFromQuery(Name = "q")]
    public string? TerminoBusquedaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "estado")]
    public string? EstadoInicial { get; set; }

    [SupplyParameterFromQuery(Name = "cliente")]
    public string? ClienteFiltroInicial { get; set; }

    [SupplyParameterFromQuery(Name = "empresa")]
    public string? EmpresaFiltroInicial { get; set; }

    /// <summary>
    /// Agrupación de la lista, como la lee <see cref="Agrupacion"/>: ausente, la de fábrica (sin agrupar);
    /// <c>cliente</c>, por Cliente empresarial; <c>no</c> u otro valor, sin agrupar.
    /// </summary>
    [SupplyParameterFromQuery(Name = AgrupacionDeLista.Parametro)]
    public string? AgruparInicial { get; set; }

    /// <summary>Orden pedido: <c>cumplimiento</c> o <c>empresa</c>, con sufijo <c>-desc</c> para invertirlo. Sin él, de peor a mejor estado.</summary>
    [SupplyParameterFromQuery(Name = "orden")]
    public string? OrdenInicial { get; set; }

    /// <summary>Clave en la URL de la única agrupación que ofrece Centros: por Cliente empresarial.</summary>
    private const string AgruparPorClienteClave = "cliente";

    /// <summary>Centros nace sin agrupar (maqueta) y no ofrece otra agrupación que «Por Cliente».</summary>
    private static readonly AgrupacionDeLista Agrupacion = new(null, AgruparPorClienteClave);

    /// <summary>La pastilla «Agrupar»: «Sin agrupar» (valor vacío, el «todos» de la pastilla) y «Por Cliente».</summary>
    private IReadOnlyList<OpcionEstado> OpcionesAgrupacion => [new OpcionEstado(AgruparPorClienteClave, Textos["AgruparPorCliente"].Value)];

    private string ValorAgrupacion => ClaveDeAgrupacion ?? string.Empty;

    /// <summary>Texto de la pastilla «Agrupar» (maqueta): «Agrupar: no» o «Agrupar: por cliente», siempre con su estado.</summary>
    private string TextoPastillaAgrupar => Textos[_agruparPorCliente ? "AgruparEstadoPorCliente" : "AgruparEstadoNo"].Value;

    /// <summary>Cambia la agrupación y la escribe en la URL en una sola navegación (<see cref="AgrupacionDeLista.ParaUrl"/>).</summary>
    private Task CambiarAgrupacionAsync(string? valor)
    {
        var clave = string.IsNullOrEmpty(valor) ? null : valor;
        AplicarAgrupacion(clave == AgruparPorClienteClave);
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            [AgrupacionDeLista.Parametro] = Agrupacion.ParaUrl(clave),
        });
        return Task.CompletedTask;
    }

    private bool AgrupaPorClienteSegunLaUrl => AgrupaPorCliente(AgruparInicial);

    /// <summary>
    /// Único lector del valor de <c>agrupar</c>, venga de la URL o de un filtro guardado: los dos pasan por
    /// <see cref="AgrupacionDeLista.Leer"/>.
    /// </summary>
    private static bool AgrupaPorCliente(string? valorDeAgrupar) => Agrupacion.Leer(valorDeAgrupar) == AgruparPorClienteClave;

    /// <summary>La agrupación vigente como clave de <see cref="AgrupacionDeLista"/>: <c>null</c> es «sin agrupar».</summary>
    private string? ClaveDeAgrupacion => _agruparPorCliente ? AgruparPorClienteClave : null;

    private const string OrdenCumplimientoEnUrl = "cumplimiento";
    private const string OrdenCumplimientoDescendenteEnUrl = "cumplimiento-desc";
    private const string OrdenEmpresaEnUrl = "empresa";
    private const string OrdenEmpresaDescendenteEnUrl = "empresa-desc";

    private (string? OrdenarPor, bool Descendente) OrdenDesdeUrl() => OrdenDesde(OrdenInicial);

    private static (string? OrdenarPor, bool Descendente) OrdenDesde(string? valor) => valor switch
    {
        OrdenCumplimientoEnUrl => (nameof(CentroListaDto.CumplimientoPorcentaje), false),
        OrdenCumplimientoDescendenteEnUrl => (nameof(CentroListaDto.CumplimientoPorcentaje), true),
        OrdenEmpresaEnUrl => (nameof(CentroListaDto.EmpresaRazonSocial), false),
        OrdenEmpresaDescendenteEnUrl => (nameof(CentroListaDto.EmpresaRazonSocial), true),
        _ => (null, false),
    };

    /// <summary>El orden vigente como valor de <c>orden</c> en la URL (lo contrario de <see cref="OrdenDesde"/>); <c>null</c> es el orden de serie.</summary>
    private string? OrdenEnUrl() => _ordenarPor switch
    {
        null => null,
        nameof(CentroListaDto.EmpresaRazonSocial) => _ordenDescendente ? OrdenEmpresaDescendenteEnUrl : OrdenEmpresaEnUrl,
        _ => _ordenDescendente ? OrdenCumplimientoDescendenteEnUrl : OrdenCumplimientoEnUrl,
    };

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;

    /// <summary>Estado 4a del mockup del selector: hay que elegir una empresa de la cartera antes de ver la lista.</summary>
    private bool _sinEmpresaSeleccionada;

    /// <summary>La empresa activa aún no se ha resuelto: se pinta una carga en vez de la lista.</summary>
    private bool _resolviendoEmpresa = true;

    /// <summary>
    /// Ciclo de vida de la página: se cancela al retirarla, para que la resolución de la empresa activa
    /// no trabaje para nadie ni repinte un componente ya desechado. Su <c>Token</c> se lee SIEMPRE antes
    /// del primer <c>await</c> (leerlo después, con un <see cref="Dispose"/> intermedio, lanzaría
    /// <see cref="ObjectDisposedException"/> donde nadie lo recoge).
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    public void Dispose()
    {
        if (_desechado)
            return;

        _desechado = true;
        WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;
        _repintado?.Dispose();
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    /// <summary>Escucha los cambios del estado materializado de los Tenants leídos (diseño § 13.11).</summary>
    private CaeManager.Web.Components.RepintadoPorCambioDeEstado? _repintado;

    /// <summary>Cuenta las cargas de <see cref="CargarAsync"/>: un repintado que se cruza con una carga no pisa su respuesta.</summary>
    private int _cargasIniciadas;

    /// <summary>
    /// Llegó un aviso con una carga en vuelo, que puede haber leído antes del cambio: al terminar se relee una vez más.
    /// </summary>
    private bool _releerTrasCarga;

    /// <summary>
    /// Un aviso de cambio de estado: se relee la misma página (con el alcance del usuario, como cualquier lectura) y se pinta
    /// sin el esqueleto de carga, conservando la selección y las filas desplegadas que siguen en la página. Con una carga en
    /// vuelo se apunta y se relee al terminarla. Si falla, la lista que ya se veía se queda (el fallo lo registra
    /// <see cref="CaeManager.Web.Components.RepintadoPorCambioDeEstado"/>).
    /// </summary>
    private async Task RepintarPorCambioDeEstadoAsync()
    {
        if (_desechado || _resolviendoEmpresa || _sinEmpresaSeleccionada)
            return;
        if (_cargando)
        {
            _releerTrasCarga = true;
            return;
        }

        var carga = _cargasIniciadas;
        var resultado = await Mediator.Send(ConsultaDePaginaActual(), _ciclo.Token);
        if (_desechado || carga != _cargasIniciadas)
            return;

        var elementos = resultado.Elementos.ToList();
        var enPagina = elementos.Select(c => c.Id).ToHashSet();
        // Las próximas visitas van por página: solo se vuelven a pedir si la página ya no tiene los mismos Centros.
        IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>> visitas = _visitasPorCentro;
        if (!enPagina.SetEquals(_elementosPagina.Select(c => c.Id)))
            visitas = elementos.Count == 0
                ? new Dictionary<Guid, IReadOnlyList<VisitaResumenDto>>()
                : await Mediator.Send(new ObtenerProximaVisitaPorCentroQuery(elementos.Select(c => c.Id).ToList()), _ciclo.Token);
        if (_desechado || carga != _cargasIniciadas)
            return;

        _totalElementos = resultado.TotalElementos;
        _recuentosPorEstado = resultado.RecuentosPorEstado;
        _resumenPorGrupo = resultado.ResumenPorGrupo;
        _elementosPagina = elementos;
        _visitasPorCentro = visitas;
        _seleccionados.IntersectWith(enPagina);
        _expandidos.IntersectWith(enPagina);
        if (_idEnfocado is { } enfocado && !enPagina.Contains(enfocado))
            _idEnfocado = null;
        StateHasChanged();
    }

    // Reutilizan las mismas reglas que ya corren en el servidor al guardar
    // (misma validación, sin duplicarla) — solo se les pide que validen un
    // único campo, no el Command completo, porque el resto del formulario
    // puede seguir a medio rellenar mientras el usuario todavía está en él.
    [Inject] private IValidator<CrearCentroCommand> ValidadorCrear { get; set; } = default!;

    /// <summary>Comando del palette "Crear centro «nombre»" (P3-31): abre el Drawer con el nombre precargado.</summary>
    [SupplyParameterFromQuery] public string? Accion { get; set; }
    [SupplyParameterFromQuery] public string? Nombre { get; set; }

    /// <summary>
    /// Encadenado desde "Continuar con el centro" en /empresas, o desde el
    /// asistente de alta guiada (Fase A2/A3): el Cliente y la Empresa llegan
    /// ya elegidos, en solo lectura, para no repetir la búsqueda.
    /// </summary>
    [SupplyParameterFromQuery] public Guid? ClienteId { get; set; }
    [SupplyParameterFromQuery] public Guid? EmpresaId { get; set; }

    /// <summary>
    /// Drill-down desde el desplegable de Centros con actividad de una
    /// Empresa (Centro 360, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.11) — filtro exacto por
    /// Id, no reutiliza <c>q</c> (texto libre) porque un nombre parecido
    /// entre Centros distintos haría el prefiltro ambiguo.
    /// </summary>
    [SupplyParameterFromQuery] public Guid? CentroId { get; set; }

    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;
        _repintado ??= EscucharCambiosDeEstado(RepintarPorCambioDeEstadoAsync);

        // Hasta resolver la empresa activa no se monta la lista ni sus acciones: con la consulta en
        // vuelo el render saldría con «hay empresa» y lanzaría la carga (y la exportación) del origen.
        var token = _ciclo.Token;
        try
        {
            var contexto = await ContextoEmpresaActiva.ResolverAsync(Mediator, TenantActual, token);
            if (_desechado)
                return;

            _sinEmpresaSeleccionada = contexto.SinSeleccion;
        }
        finally
        {
            if (!_desechado)
                _resolviendoEmpresa = false;
        }

        // La página se retiró mientras se resolvía la empresa (p. ej. una dependencia que ignora el
        // token): ni carga ni estado nuevo sobre un componente desechado.
        if (_desechado)
            return;

        // Sin empresa elegida no se piden los datos de la organización de origen ni se abre el alta.
        if (_sinEmpresaSeleccionada)
            return;

        _busqueda = TerminoBusquedaInicial ?? string.Empty;
        _estadoFiltro = EstadoCentroUi.SeleccionValida(EstadoInicial);
        _clienteFiltro = IdDesdeUrl(ClienteFiltroInicial);
        _empresaFiltro = IdDesdeUrl(EmpresaFiltroInicial);
        _centroIdFiltro = CentroId;
        (_ordenarPor, _ordenDescendente) = OrdenDesdeUrl();
        _agruparPorCliente = AgrupaPorClienteSegunLaUrl;
        _puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
        await CargarAsync();

        if (Accion == "crear")
        {
            await AbrirCrearAsync();
            if (!string.IsNullOrWhiteSpace(Nombre))
                _nombre = Nombre;

            // Referencia de partida con lo que trae la URL. Se toma aquí, antes del siguiente
            // await: el drawer ya está abierto y editable mientras cargan las Empresas, y lo
            // que se teclee en esa espera sí es un cambio. Después solo se le añaden Cliente
            // y Empresa prefijados.
            var alAbrir = ValoresFormulario();

            if (ClienteId is not null && _clientesDisponibles.Any(c => c.Id == ClienteId))
            {
                _clienteId = ClienteId.Value.ToString();
                alAbrir[IndiceClienteEnValores] = _clienteId;
                _clienteNombreSoloLectura = _clientesDisponibles.First(c => c.Id == ClienteId).RazonSocial;
                var empresasDelCliente = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(ClienteId));

                // El drawer ya es editable mientras cargan: si se eligió otro Cliente empresarial, su propia carga puso la
                // lista y decide la Empresa, y esta respuesta tardía no pisa ni elige nada.
                if (_clienteId == ClienteId.Value.ToString())
                {
                    _empresasDisponibles = empresasDelCliente;

                    if (EmpresaId is not null && _empresasDisponibles.Any(e => e.Id == EmpresaId))
                    {
                        _empresaId = EmpresaId.Value.ToString();
                        alAbrir[IndiceEmpresaEnValores] = _empresaId;
                        _empresaNombreSoloLectura = _empresasDisponibles.First(e => e.Id == EmpresaId).RazonSocial;
                        _padresFijadosPorCadena = true;
                    }
                    else if (ElegirEmpresaUnicaDelCliente())
                    {
                        // Sin Empresa en la URL, la única del Cliente empresarial la elige la pantalla: tampoco es un cambio.
                        alAbrir[IndiceEmpresaEnValores] = _empresaId;
                    }
                }
            }

            _instantanea.Fijar(alAbrir);
        }

        // Las opciones de las pastillas «Cliente» y «Empresa», al final: la lista y el
        // alta encadenada no esperan por ellas.
        await CargarOpcionesDeFiltroAsync();
    }

    /// <summary>
    /// Se re-ejecuta en cada navegación dentro de la propia página (recargar,
    /// compartir la URL, volver atrás) — no solo en el primer render — para
    /// que el filtro de la URL sea la fuente de verdad, no solo su semilla
    /// inicial (P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md). El primer paso
    /// (justo después de OnInitializedAsync) siempre coincide con lo que ya
    /// se cargó ahí, así que esto no duplica la primera consulta.
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        // Mientras se resuelve la empresa, o con el 4a, la lista no se carga (ni por cambio de URL).
        if (_resolviendoEmpresa || _sinEmpresaSeleccionada)
            return;

        var deLaUrl = TerminoBusquedaInicial ?? string.Empty;
        var estadoDeLaUrl = EstadoCentroUi.SeleccionValida(EstadoInicial);
        var clienteDeLaUrl = IdDesdeUrl(ClienteFiltroInicial);
        var empresaDeLaUrl = IdDesdeUrl(EmpresaFiltroInicial);
        var (ordenarPorDeLaUrl, descendenteDeLaUrl) = OrdenDesdeUrl();

        // La agrupación no cambia qué se lista (el resumen por grupo viaja siempre con la página): se aplica
        // sin volver a pedir la lista.
        AplicarAgrupacion(AgrupaPorClienteSegunLaUrl);

        if (deLaUrl == _busqueda && estadoDeLaUrl == _estadoFiltro && clienteDeLaUrl == _clienteFiltro
            && empresaDeLaUrl == _empresaFiltro && CentroId == _centroIdFiltro
            && ordenarPorDeLaUrl == _ordenarPor && descendenteDeLaUrl == _ordenDescendente)
            return;

        _ordenarPor = ordenarPorDeLaUrl;
        _ordenDescendente = descendenteDeLaUrl;
        _busqueda = deLaUrl;
        _estadoFiltro = estadoDeLaUrl;
        _clienteFiltro = clienteDeLaUrl;
        _empresaFiltro = empresaDeLaUrl;
        _centroIdFiltro = CentroId;
        await CargarAsync(resetPagina: true);
    }

    /// <summary>
    /// Un Id de la URL solo filtra si es un Guid: la coordenada viene de fuera. No se exige que esté
    /// entre las opciones —la consulta ya acota al alcance de quien mira, así que uno ajeno devuelve
    /// una lista vacía, no datos de otro—; se normaliza para compararlo con el valor de la opción.
    /// </summary>
    private static string IdDesdeUrl(string? valor) =>
        Guid.TryParse(valor, out var id) ? id.ToString() : string.Empty;

    private static Guid? IdDeFiltro(string valor) => Guid.TryParse(valor, out var id) ? id : null;

    /// <summary>
    /// Opciones de las pastillas «Cliente» y «Empresa», las dos por el alcance de
    /// <b>visibilidad</b>, el mismo que la lista: los Clientes empresariales visibles y las Empresas de
    /// los Centros visibles. No el selector de Empresas del alta, que acota por alcance de gestión y para
    /// un usuario de portal (rol Cliente) va vacío aunque vea Centros con su Empresa. Cada una con su
    /// propio try/catch: si una falla, la otra pastilla sigue ofreciendo sus opciones, y la lista se
    /// pinta igual.
    /// </summary>
    private async Task CargarOpcionesDeFiltroAsync()
    {
        var fallo = false;
        try
        {
            var clientes = await Mediator.Send(new ObtenerClientesParaSelectorQuery());
            _opcionesCliente = clientes.Select(c => new OpcionEstado(c.Id.ToString(), c.RazonSocial)).ToList();
        }
        catch (Exception ex)
        {
            // Sin aviso, el filtro vacío se leería como «no hay Clientes empresariales».
            _opcionesCliente = [];
            fallo = true;
            Logger.LogWarning("No se pudieron cargar las opciones del filtro de Cliente empresarial: {TipoExcepcion}.", ex.GetType().Name);
        }

        try
        {
            var empresas = await Mediator.Send(new ObtenerEmpresasDeCentrosVisiblesQuery());
            _opcionesEmpresa = empresas.Select(e => new OpcionEstado(e.Id.ToString(), e.RazonSocial)).ToList();
        }
        catch (Exception ex)
        {
            _opcionesEmpresa = [];
            fallo = true;
            Logger.LogWarning("No se pudieron cargar las opciones del filtro de Empresa: {TipoExcepcion}.", ex.GetType().Name);
        }

        if (fallo)
            ToastService.Mostrar(Textos["ToastFiltrosNoCargados"].Value, TonoToast.Error);

        _opcionesFiltroCargadas = true;
    }

    /// <summary>
    /// Nombre de la opción elegida para su chip: «…» mientras las opciones aún no han llegado y «—» si,
    /// ya cargadas, el Id no está entre ellas (un Id de la URL fuera del alcance de quien mira).
    /// </summary>
    private string TextoOpcion(IReadOnlyList<OpcionEstado> opciones, string valor) =>
        opciones.FirstOrDefault(o => o.Valor == valor)?.Texto ?? (_opcionesFiltroCargadas ? "—" : "…");

    /// <summary>La consulta de la página que se está viendo: filtros, orden y paginación actuales.</summary>
    private ObtenerCentrosQuery ConsultaDePaginaActual() => new(
        Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
        ClienteId: IdDeFiltro(_clienteFiltro),
        Estado: null,
        // Sin orden pedido, de peor a mejor estado (maqueta: Bloqueo, Vencido, … Sin incidencias). El orden por Estado
        // ya lo resuelve la consulta (Gravedad, descendente = lo más grave primero), así que la vista sigue sin «orden» en la URL.
        OrdenarPor: _ordenarPor ?? nameof(CentroListaDto.Estado),
        Descendente: _ordenarPor is null || _ordenDescendente,
        Pagina: _pagina,
        TamanoPagina: _tamanoPagina,
        CentroId: _centroIdFiltro,
        EmpresaId: IdDeFiltro(_empresaFiltro),
        Estados: SeleccionEstados.Separar<EstadoCentro>(_estadoFiltro) is { Count: > 0 } estados ? estados : null,
        ConRecuentosPorEstado: true,
        ConResumenPorGrupo: true);

    private async Task CargarAsync(bool resetPagina = false)
    {
        if (resetPagina)
            _pagina = 1;

        // Dos cargas solapadas (dos cambios de filtro seguidos): solo la última escribe y suelta el esqueleto, para que la
        // anterior, más lenta, no pise su respuesta ni deje sin apuntar un aviso que llegue mientras la última sigue en vuelo.
        var carga = ++_cargasIniciadas;
        _cargando = true;
        _errorCarga = false;
        SoltarSeleccionDeLote();
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(ConsultaDePaginaActual());
            if (carga != _cargasIniciadas)
                return;

            _totalElementos = resultado.TotalElementos;
            _recuentosPorEstado = resultado.RecuentosPorEstado;
            _resumenPorGrupo = resultado.ResumenPorGrupo;
            _elementosPagina = resultado.Elementos.ToList();
            SoltarSeleccionDeLote();
            _expandidos.Clear();
            _idEnfocado = null;

            // Batch por página (no por fila) — mismo criterio que el badge de
            // cumplimiento: evita N+1 aunque solo se pinte cuando hay visita.
            var visitas = _elementosPagina.Count == 0
                ? new Dictionary<Guid, IReadOnlyList<VisitaResumenDto>>()
                : await Mediator.Send(new ObtenerProximaVisitaPorCentroQuery(_elementosPagina.Select(c => c.Id).ToList()));
            if (carga == _cargasIniciadas)
                _visitasPorCentro = visitas;
        }
        catch (Exception) when (carga != _cargasIniciadas)
        {
            // Una carga superada que falla no tapa con el error la respuesta de la vigente.
        }
        catch (Exception)
        {
            _errorCarga = true;
            OlvidarListaFallida();
        }
        finally
        {
            if (carga == _cargasIniciadas)
                FinDeCarga();
        }
    }

    /// <summary>Acaba la carga vigente: fuera el esqueleto, y si llegó un aviso mientras tanto, se relee.</summary>
    private void FinDeCarga()
    {
        _cargando = false;
        StateHasChanged();
        // Un aviso llegado durante la carga: puede que esta leyera antes del cambio.
        if (_releerTrasCarga && !_desechado)
        {
            _releerTrasCarga = false;
            _repintado?.PedirRelectura();
        }
    }

    private Task CambiarPaginaAsync(int pagina)
    {
        _pagina = pagina;
        return CargarAsync();
    }

    /// <summary>
    /// Tras guardar un documento in situ desde el acordeón (Gestionar, item 3
    /// del backlog Centro 360) hace falta refrescar el estado/recuentos de
    /// ESA fila — pero CargarAsync() completo colapsaría el acordeón que el
    /// usuario acaba de usar (limpia _expandidos). Un CentroId filtrado
    /// devuelve solo esa fila y se sustituye en sitio, sin tocar expansión ni
    /// selección ni paginación. Si la fila cambió de estado, el resumen de su
    /// grupo se corrige en la misma cifra (<see cref="CorregirResumenDeGrupo"/>).
    /// </summary>
    private async Task RefrescarCentroAsync(Guid centroId)
    {
        var resultado = await Mediator.Send(new ObtenerCentrosQuery(Busqueda: null, ClienteId: null, CentroId: centroId));
        var actualizado = resultado.Elementos.FirstOrDefault();
        if (actualizado is null || _desechado) return;

        var indice = _elementosPagina.FindIndex(c => c.Id == centroId);
        if (indice >= 0)
        {
            CorregirResumenDeGrupo(_elementosPagina[indice], actualizado);
            _elementosPagina[indice] = actualizado;
        }

        StateHasChanged();
    }

    // ── La fila se refresca tras guardar en la vista rápida ─────────────────────────────────────
    // El panel vive en MainLayout y guarda sin pasar por esta página: avisa por
    // ContextWorkspaceService.OnEntidadGuardada. Se vuelve a pedir SOLO esa fila y se sustituye
    // en sitio con RefrescarCentroAsync: filtros, orden, página, selección, fila enfocada,
    // acordeones y desplazamiento no se tocan, y la fila permanece aunque el cambio la saque del
    // filtro activo, hasta la siguiente carga. La consulta por id no lleva ConRecuentosPorEstado
    // y no le hace falta: los dos caminos del handler calculan el estado y el cumplimiento de la
    // fila con el mismo servicio, así que sale igual que en la carga de página.

    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo == EntidadWorkspace.Centro)
            _ = InvokeAsync(() => RefrescarFilaAsync(id));
    }

    private async Task RefrescarFilaAsync(Guid id)
    {
        // Con una carga en vuelo no se sustituye nada: la sustitución caería sobre una página que
        // está a punto de cambiar. Hueco conocido: si esa carga leyó antes de que el guardado
        // fuera firme, la fila conserva el dato anterior hasta la siguiente carga.
        if (_desechado || _cargando || !_elementosPagina.Any(c => c.Id == id))
            return;

        try
        {
            await RefrescarCentroAsync(id);
        }
        catch (Exception)
        {
            // El guardado ya es firme: que falle la relectura no es un error que enseñar. La
            // fila conserva el dato anterior hasta la siguiente carga, como antes de este aviso.
        }
    }

    /// <summary>
    /// El resumen de un grupo es del grupo entero y vino con la página: al refrescar UNA fila en sitio no se
    /// vuelve a pedir, así que el Centro que cambió de estado se pasa de una cifra a la otra. El total no cambia.
    /// </summary>
    private void CorregirResumenDeGrupo(CentroListaDto anterior, CentroListaDto actualizado)
    {
        var clave = ClaveDeGrupo(ClienteEmpresarialDe(actualizado));
        if (anterior.Estado == actualizado.Estado || _resumenPorGrupo is null || !_resumenPorGrupo.TryGetValue(clave, out var resumen))
            return;

        var (antes, ahora) = (anterior.Estado.ToString(), actualizado.Estado.ToString());
        var porEstado = new Dictionary<string, int>(resumen.PorEstado);
        porEstado[antes] = Math.Max(0, porEstado.GetValueOrDefault(antes) - 1);
        porEstado[ahora] = porEstado.GetValueOrDefault(ahora) + 1;
        _resumenPorGrupo = new Dictionary<string, ResumenDeGrupo>(_resumenPorGrupo) { [clave] = resumen with { PorEstado = porEstado } };
    }

    private DrawerAsignacionMasiva _drawerAsignacion = default!;

    [CascadingParameter] private Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>
    /// El rol efectivo puede escribir (misma pregunta que <see cref="SoloConEscritura"/>). Decide si
    /// las incidencias de las ventanas del motivo («N vencidos», «M por vencer») se ofrecen como pulsables: a quien
    /// solo consulta no se le ofrece un formulario que el comando le va a denegar.
    /// </summary>
    private bool _puedeEscribir;

    [Inject] private Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Recursos.TextosComunes> Comunes { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;
    private ILogger Logger => LoggerFactory.CreateLogger(GetType());

    private CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental _correccion = default!;

    /// <summary>
    /// Una causa de Empresa se atribuye a la Empresa del Centro salvo que nombre otra
    /// (<see cref="IncidenciaCentroDto.OtraEmpresaId"/>, que hoy solo llevan los vencidos). Las de Trabajador llevan su <c>TrabajadorId</c>.
    /// Devuelve la Empresa solo cuando la incidencia es de una Empresa.
    /// </summary>
    private static Guid? EmpresaDeIncidencia(CentroListaDto centro, IncidenciaCentroDto incidencia) =>
        incidencia.Ambito == AmbitoCausa.Empresa ? incidencia.OtraEmpresaId ?? centro.EmpresaId : null;

    private bool EsCorregible(CentroListaDto centro, IncidenciaCentroDto incidencia) =>
        _puedeEscribir && CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental.EsCorregible(
            incidencia.DocumentoId, incidencia.TipoDocumentoId, incidencia.TrabajadorId, EmpresaDeIncidencia(centro, incidencia));

    private bool HayCorregibles(CentroListaDto centro, IReadOnlyList<IncidenciaCentroDto> incidencias) =>
        incidencias.Any(i => EsCorregible(centro, i));

    private string? PieDeIncidencias(CentroListaDto centro, IReadOnlyList<IncidenciaCentroDto> incidencias) =>
        HayCorregibles(centro, incidencias) ? Comunes["VentanaIncidenciasPie"].Value : null;

    private Task CorregirIncidenciaAsync(CentroListaDto centro, IncidenciaCentroDto incidencia) =>
        _correccion.AbrirAsync(
            incidencia.DocumentoId, incidencia.TipoDocumentoId, incidencia.TrabajadorId, EmpresaDeIncidencia(centro, incidencia));

    /// <summary>
    /// Tras corregir una incidencia desde la ventana de contexto. Un documento de Empresa cuenta en
    /// todos sus Centros y un Trabajador puede estar asignado a varios, así que no basta con
    /// refrescar la fila pulsada (<see cref="RefrescarCentroAsync"/>): se vuelve a pedir la página
    /// tal como está —mismos filtros, orden y página— y se sustituye en sitio. La selección se
    /// conserva; los acordeones se cierran porque su contenido ya no es el de antes de corregir.
    /// </summary>
    private async Task RefrescarTrasCorreccionAsync()
    {
        ResultadoPaginado<CentroListaDto> resultado;
        try
        {
            resultado = await Mediator.Send(ConsultaDePaginaActual());
        }
        catch (Exception)
        {
            // El documento ya se guardó: que falle la relectura no es un error del formulario.
            // CargarAsync enseña el estado de error de la lista, con su reintento.
            await CargarAsync();
            return;
        }

        _totalElementos = resultado.TotalElementos;
        _recuentosPorEstado = resultado.RecuentosPorEstado;
        _resumenPorGrupo = resultado.ResumenPorGrupo;
        _elementosPagina = resultado.Elementos.ToList();
        _seleccionados.IntersectWith(_elementosPagina.Select(c => c.Id));
        _expandidos.Clear();
        StateHasChanged();
    }

    /// <summary>
    /// Item 4 del backlog Centro 360: "Asignar a centros seleccionados…" en
    /// la barra de lote. A diferencia de RefrescarCentroAsync (una sola
    /// fila), el usuario puede añadir más centros dentro del propio drawer
    /// (la matriz no se recorta) — no hay un conjunto de filas afectadas
    /// conocido de antemano, así que se recarga la página completa, mismo
    /// criterio que ya usa "Eliminar seleccionados" en esta misma barra.
    /// </summary>
    private Task ManejarAsignacionMasivaGuardadaAsync()
    {
        _seleccionados.Clear();
        return CargarAsync();
    }

    // H5 (Project-Hydra-Negocio/tecnico/docs/ux-audit/05-trabajadores-vehiculos.md): selector de tamaño de página, compartido por PaginadorSimple.razor.
    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        return CargarAsync(resetPagina: true);
    }

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await CargarAsync(resetPagina: true);
    }

    private async Task CambiarEstadoAsync(string? valor)
    {
        _estadoFiltro = valor ?? string.Empty;
        NavigationManager.ActualizarFiltroEnUrl("estado", valor);
        await CargarAsync(resetPagina: true);
    }

    private async Task CambiarClienteFiltroAsync(string valor)
    {
        _clienteFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl("cliente", valor);
        await CargarAsync(resetPagina: true);
    }

    private async Task CambiarEmpresaFiltroAsync(string valor)
    {
        _empresaFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl("empresa", valor);
        await CargarAsync(resetPagina: true);
    }

    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || !string.IsNullOrWhiteSpace(_clienteFiltro) || !string.IsNullOrWhiteSpace(_empresaFiltro);

    /// <summary>
    /// «Limpiar todo»: quita los cuatro filtros <b>también de la URL</b>, en una sola llamada (cada
    /// <c>NavigateTo</c> lee la URL vigente y varias seguidas se pisan; ver el helper). Si la URL
    /// conservara alguno, <c>OnParametersSetAsync</c> —que re-sincroniza desde ella— lo devolvería.
    /// </summary>
    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _clienteFiltro = string.Empty;
        _empresaFiltro = string.Empty;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = null,
            ["estado"] = null,
            ["cliente"] = null,
            ["empresa"] = null,
        });
        await CargarAsync(resetPagina: true);
    }

    // ---- Filtros guardados (pieza compartida FiltrosGuardadosDeListado) ----

    private const string PantallaDeFiltrosGuardados =
        CaeManager.Application.Configuracion.Commands.GuardarFiltro.PantallasConFiltrosGuardados.Centros;

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL: lo que guarda y aplica un filtro guardado.
    /// Fuera quedan <c>accion</c>, las precargas del alta encadenada (<c>Nombre</c>, <c>ClienteId</c>,
    /// <c>EmpresaId</c>) y <c>CentroId</c>, que señala un Centro concreto y no es una vista.
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "estado", "cliente", "empresa", "agrupar", "orden"];

    private readonly ConexionFiltrosGuardados _filtrosGuardados = new();
    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// Un filtro guardado define la vista entera: lo que no trae se quita (sin <c>agrupar</c> vuelve la
    /// agrupación de fábrica; sin <c>orden</c>, el de catálogo). Cada valor pasa por la misma validación
    /// que el de la URL, y la URL se escribe en una sola navegación antes de recargar; así
    /// <see cref="OnParametersSetAsync"/> la encuentra igual que los campos y no repite la consulta.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _busqueda = vista.GetValueOrDefault("q") ?? string.Empty;
        _estadoFiltro = EstadoCentroUi.SeleccionValida(vista.GetValueOrDefault("estado"));
        _clienteFiltro = IdDesdeUrl(vista.GetValueOrDefault("cliente"));
        _empresaFiltro = IdDesdeUrl(vista.GetValueOrDefault("empresa"));
        (_ordenarPor, _ordenDescendente) = OrdenDesde(vista.GetValueOrDefault("orden"));
        AplicarAgrupacion(AgrupaPorCliente(vista.GetValueOrDefault(AgrupacionDeLista.Parametro)));

        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["estado"] = _estadoFiltro,
            ["cliente"] = _clienteFiltro,
            ["empresa"] = _empresaFiltro,
            [AgrupacionDeLista.Parametro] = Agrupacion.ParaUrl(ClaveDeAgrupacion),
            ["orden"] = OrdenEnUrl(),
        });
        await CargarAsync(resetPagina: true);
    }

    // --- Agrupación por Cliente empresarial y filas tintadas (rediseño de listados, fase 1) ---

    /// <summary>
    /// Un grupo: los Centros de un Cliente empresarial que hay en la página (<paramref name="Centros"/>) y el
    /// resumen del grupo ENTERO, en todas las páginas (<paramref name="Total"/> y <paramref name="PorEstado"/>,
    /// Centros por nombre de <see cref="EstadoCentro"/>).
    /// </summary>
    private sealed record GrupoCentros(
        Guid ClienteEmpresarialId, string Nombre, IReadOnlyList<CentroListaDto> Centros,
        int Total, IReadOnlyDictionary<string, int> PorEstado)
    {
        /// <summary>El nivel del peor Centro del grupo entero, con el criterio que tiñe la fila (<see cref="NivelProblema"/>).</summary>
        public int Peor => Enum.GetValues<EstadoCentro>()
            .Where(estado => PorEstado.GetValueOrDefault(estado.ToString()) > 0)
            .Select(NivelProblema)
            .DefaultIfEmpty(0)
            .Max();

    }

    /// <summary>
    /// El Cliente empresarial de la fila: único punto de la agrupación que lee el campo heredado del
    /// DTO (deuda terminológica: es el Id de la Empresa en posición Cliente empresarial).
    /// </summary>
    private static Guid ClienteEmpresarialDe(CentroListaDto centro) => centro.ClienteId;

    /// <summary>La clave del grupo en <c>ResultadoPaginado.ResumenPorGrupo</c>: el Id del Cliente empresarial, como lo escribe la consulta.</summary>
    private static string ClaveDeGrupo(Guid clienteEmpresarialId) => clienteEmpresarialId.ToString();

    /// <summary>
    /// Grupos con alguna fila en la página, cada uno con el resumen de su grupo entero. Con el orden de serie,
    /// primero el de peor estado —el del grupo entero, no el de las filas que cayeron en esta página— (como la
    /// maqueta aprobada) y, a igual estado, en el orden en que aparece su primer Centro. Con un orden pedido
    /// (cumplimiento), en el orden en que aparece su primer Centro: el grupo de la primera fila pedida va primero
    /// y dentro de cada grupo se respeta ese orden, así que la agrupación no lo contradice (GroupBy conserva la
    /// primera aparición y OrderByDescending es estable).
    /// </summary>
    private IReadOnlyList<GrupoCentros> Grupos
    {
        get
        {
            var grupos = _elementosPagina
                .GroupBy(ClienteEmpresarialDe)
                .Select(g => CrearGrupo(g.Key, g.ToList()));
            return (_ordenarPor is null ? grupos.OrderByDescending(g => g.Peor) : grupos).ToList();
        }
    }

    /// <summary>
    /// El resumen lo da la consulta. Si no trajera el de este grupo (la página lo pide siempre, así que no
    /// debería ocurrir), la cabecera describe lo único que tiene: las filas de la página.
    /// </summary>
    private GrupoCentros CrearGrupo(Guid clienteEmpresarialId, IReadOnlyList<CentroListaDto> centros)
    {
        var nombre = centros[0].ClienteRazonSocial;
        return _resumenPorGrupo is not null && _resumenPorGrupo.TryGetValue(ClaveDeGrupo(clienteEmpresarialId), out var resumen)
            ? new GrupoCentros(clienteEmpresarialId, nombre, centros, resumen.Total, resumen.PorEstado)
            : new GrupoCentros(clienteEmpresarialId, nombre, centros, centros.Count,
                centros.GroupBy(c => c.Estado.ToString()).ToDictionary(porEstado => porEstado.Key, porEstado => porEstado.Count()));
    }

    /// <summary>
    /// El recuento del título de grupo cuenta las filas de esta página: con más de una página no es el total del
    /// grupo y lo dice, para que no se lea como tal.
    /// </summary>
    private string RecuentoDeGrupo(int cantidad) =>
        Textos[TotalPaginas > 1 ? "RecuentoGrupoEnPagina" : "RecuentoGrupo", cantidad].Value;

    /// <summary>
    /// Las filas de la página con el título del grupo en la primera de cada uno cuando se agrupa «Por Cliente»
    /// (los grupos en el orden de <see cref="Grupos"/>, y dentro de cada uno el de la consulta). <c>Cantidad</c> es
    /// cuántas filas tiene el grupo EN ESTA PÁGINA. Sin agrupar, ninguna fila lleva título.
    /// </summary>
    private IEnumerable<(CentroListaDto? Centro, GrupoCentros? Grupo, int Cantidad)> FilasConGrupo()
    {
        if (!_agruparPorCliente)
        {
            foreach (var centro in _elementosPagina)
                yield return (centro, null, 0);
            yield break;
        }

        foreach (var grupo in Grupos)
        {
            // Un grupo cerrado es solo su título (Centro nulo): la maqueta pliega las filas del grupo.
            if (!GrupoAbierto(grupo))
            {
                yield return (null, grupo, grupo.Centros.Count);
                continue;
            }

            for (var i = 0; i < grupo.Centros.Count; i++)
                yield return i == 0 ? (grupo.Centros[i], grupo, grupo.Centros.Count) : (grupo.Centros[i], null, 0);
        }
    }

    /// <summary>
    /// Grupos «Por Cliente» desplegados. Como en la maqueta, nacen todos cerrados (<c>gAbiertos</c> vacío): el título de un
    /// grupo cerrado resume cuántos Centros tiene y cuántos con incidencia. Vive en la página, no en la URL.
    /// </summary>
    private readonly HashSet<Guid> _gruposAbiertos = [];

    private bool GrupoAbierto(GrupoCentros grupo) => _gruposAbiertos.Contains(grupo.ClienteEmpresarialId);

    private void AlternarGrupo(Guid clienteEmpresarialId)
    {
        if (!_gruposAbiertos.Add(clienteEmpresarialId))
        {
            _gruposAbiertos.Remove(clienteEmpresarialId);
            // Plegar un grupo deselecciona sus filas: la barra de acciones en lote no apunta a lo que ya no se ve.
            foreach (var centro in _elementosPagina.Where(c => ClienteEmpresarialDe(c) == clienteEmpresarialId))
                _seleccionados.Remove(centro.Id);
        }
        _idEnfocado = null;
    }

    /// <summary>
    /// Centros del grupo ENTERO con incidencia: los que tiñen la fila de rojo (<see cref="NivelProblema"/> 2, el
    /// «rojo» de la maqueta). Sale del resumen del grupo, no de las filas de esta página.
    /// </summary>
    private static int CentrosConIncidencia(GrupoCentros grupo) =>
        Enum.GetValues<EstadoCentro>()
            .Where(estado => NivelProblema(estado) == 2)
            .Sum(estado => grupo.PorEstado.GetValueOrDefault(estado.ToString()));

    private string TextoCentrosConIncidencia(int cantidad) =>
        Textos[cantidad == 1 ? "GrupoConIncidencia" : "GrupoConIncidencias", cantidad].Value;

    /// <summary>
    /// «Empresa» solo es columna si hay de dónde elegir: con una única Empresa en los Centros visibles (las opciones del filtro,
    /// que cubren todo el listado y no solo la página) las filas dirían todas lo mismo, y encima recortado. Hasta que
    /// llegan las opciones no se pinta (así una sola Empresa no ve aparecer y desaparecer la columna al cargar); si la lectura
    /// falló, quedan cero opciones y se enseña, para no esconder el dato por un fallo. El Cliente sigue en la segunda línea de «Centro».
    /// </summary>
    internal bool MostrarColumnaEmpresa => _opcionesFiltroCargadas && _opcionesEmpresa.Count != 1;

    private string ClaseRejilla(string claseBase) =>
        $"{claseBase} rejilla-centros" + (_seleccionMultiple ? " rejilla-centros-seleccion" : string.Empty)
        + (MostrarColumnaEmpresa ? string.Empty : " rejilla-centros-sin-empresa");

    /// <summary>
    /// Rótulo del estado de la pastilla de la lista. Solo aquí «Bloqueo de la plataforma CAE» (<see cref="EstadoCentroUi"/>,
    /// que comparten Centro 360, el panel, Clientes y la exportación) se acorta a «Bloqueo CAE», como en la maqueta de la lista;
    /// el resto de rótulos y las demás pantallas no cambian.
    /// </summary>
    private string TextoEstadoEnLista(CentroListaDto centro) =>
        centro.Estado == EstadoCentro.Bloqueado
            ? Textos["EstadoBloqueoCaeLista"].Value
            : EstadoCentroUi.Texto(centro.Estado, centro.CumplimientoPorcentaje);

    /// <summary>
    /// La franja de estado de la lista con el mismo rótulo corto que la pastilla de la fila: cada botón filtra exactamente
    /// las filas que llevan su rótulo (contrato de <see cref="EstadoCentroUi.Franja"/>), así que franja y fila se acortan juntas.
    /// </summary>
    private IReadOnlyList<OpcionFranjaEstado> FranjaEstadoEnLista =>
        [.. EstadoCentroUi.Franja.Select(o => o.Valores.Contains(nameof(EstadoCentro.Bloqueado))
            ? o with { Texto = Textos["EstadoBloqueoCaeLista"].Value }
            : o)];

    /// <summary>Filas en el orden en que se pintan: agrupadas, las de cada grupo seguidas.</summary>
    private IEnumerable<CentroListaDto> FilasEnOrden(IReadOnlyList<GrupoCentros> grupos) =>
        _agruparPorCliente ? grupos.Where(GrupoAbierto).SelectMany(g => g.Centros) : _elementosPagina;

    private void AplicarAgrupacion(bool agrupar)
    {
        if (_agruparPorCliente == agrupar)
            return;

        _agruparPorCliente = agrupar;
        _idEnfocado = null;
        // Al agrupar, los grupos nacen cerrados: lo marcado antes y que ya no se ve se deselecciona.
        if (agrupar)
            _seleccionados.IntersectWith(FilasEnOrden(Grupos).Select(c => c.Id));
    }

    private string ClaseTarjeta(CentroListaDto centro) =>
        "tarjeta-fila-acordeon"
        + (centro.Id == _idEnfocado ? " fila-enfocada" : string.Empty)
        + ClaseTinte(NivelProblema(centro.Estado));

    private static string ClaseTinte(int nivel) => nivel switch
    {
        2 => " fila-tintada-peligro",
        1 => " fila-tintada-aviso",
        _ => string.Empty,
    };

    /// <summary>
    /// Fila con problema: 2 = bloqueo de la plataforma CAE, vencido o falta documentación
    /// (tinte de peligro, «con problema»); 1 = urgente (tinte de aviso, «por vencer»); 0 = el resto.
    /// Se lee del estado del Centro, el mismo que pinta su badge. La cabecera de grupo incluye además Próximo
    /// en el tinte de aviso, sin modificar el tinte de las filas.
    /// </summary>
    private static int NivelProblema(EstadoCentro estado) => estado switch
    {
        EstadoCentro.Bloqueado or EstadoCentro.Vencido or EstadoCentro.Faltante => 2,
        EstadoCentro.Urgente => 1,
        _ => 0,
    };

    // --- Patrón único de lista (Project-Hydra-Negocio/tecnico/CONTRATO-PATRON-PANTALLA-LISTA-2026-09-28.md) ---

    /// <summary>
    /// Un clic en la fila, su nombre o Enter sobre la fila enfocada: la vista rápida (pieza 6). En
    /// Centros es el panel del Context Workspace, que ya existe; el contrato prohíbe sumarle un drawer.
    /// A la página Centro 360 (/centros/{id}) se va con el icono 360 de la fila y con el del panel.
    /// </summary>
    private Task AbrirPanelAsync(Guid id)
    {
        var centro = _elementosPagina.FirstOrDefault(e => e.Id == id);
        return centro is null
            ? Task.CompletedTask
            : WorkspaceService.AbrirAsync(EntidadWorkspace.Centro, centro.Id, centro.Nombre, "informacion");
    }

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición (el lápiz de la cabecera
    /// del panel). Si el rol no puede escribir, el panel se abre y se queda en lectura.
    /// </summary>
    private Task AbrirPanelEnEdicionAsync(Guid id) =>
        WorkspaceService.AbrirEnEdicionAsync(EntidadWorkspace.Centro, id, NombreDe(id));

    // El Centro del panel puede no estar en la página (el filtro lo dejó fuera): su nombre es
    // entonces el del frame abierto.
    private string NombreDe(Guid id) =>
        _elementosPagina.FirstOrDefault(e => e.Id == id)?.Nombre
        ?? (WorkspaceService.FrameActual is { } frame && frame.EntidadId == id ? frame.TituloVisible : string.Empty);

    /// <summary>Centro cuyo panel está abierto arriba de la pila del Context Workspace, si lo hay.</summary>
    private Guid? CentroEnVistaRapida =>
        WorkspaceService.FrameActual is { Tipo: EntidadWorkspace.Centro } frame ? frame.EntidadId : null;

    private string EtiquetaFiltroBusqueda => Textos["ChipBusqueda", _busqueda].Value;


    private async Task AbrirCrearAsync()
    {
        _clientesDisponibles = await Mediator.Send(new ObtenerClientesParaSelectorQuery());

        _clienteId = string.Empty;
        _empresaId = string.Empty;
        _padresFijadosPorCadena = false;
        _nombre = string.Empty;
        _codigoCentro = string.Empty;
        _direccion = string.Empty;
        _contacto = string.Empty;
        _contratoVigenteHasta = string.Empty;
        _contratoVigenteHastaNoValido = false;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;

        // Sin Cliente elegido todavía no hay por qué acotar: se carga el
        // catálogo completo y CambiarClienteCreacionAsync lo recorta en
        // cuanto el usuario elige uno (Fase A3 — antes se cargaban siempre
        // todas las empresas de todos los clientes, aunque la Query ya sabía
        // filtrar por ClienteId).
        await CargarEmpresasDisponiblesAsync(null);

        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    /// <summary>
    /// Recarga el selector de Empresa acotado al Cliente elegido — o al
    /// catálogo completo si todavía no hay Cliente. Se llama al abrir el
    /// Drawer; el cambio de Cliente empresarial en modo creación y el
    /// encadenado por URL cargan por su cuenta para descartar respuestas tardías.
    /// </summary>
    private async Task CargarEmpresasDisponiblesAsync(Guid? clienteId)
    {
        _empresasDisponibles = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(clienteId));
    }

    /// <summary>
    /// Solo aplica en modo creación con los padres editables (no fijados por
    /// una cadena de otra pantalla): al cambiar el Cliente empresarial, el
    /// selector de Empresa se recorta a las suyas — si la Empresa que estaba
    /// elegida ya no pertenece al nuevo Cliente empresarial, se limpia en vez
    /// de dejar una combinación imposible, y si el nuevo tiene una sola
    /// Empresa, esa queda elegida (<see cref="ElegirEmpresaUnicaDelCliente"/>).
    /// </summary>
    private async Task CambiarClienteCreacionAsync(string valor)
    {
        _clienteId = valor;
        // Solo el aviso del Cliente: si al cambiar de Cliente la Empresa elegida se vacía (más abajo), su aviso sigue siendo verdad.
        if (_mensajeErrorFormulario == AvisoSeleccionaCliente)
            _mensajeErrorFormulario = null;

        var clienteId = Guid.TryParse(valor, out var id) ? id : (Guid?)null;
        var empresas = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(clienteId));

        // Otro Cliente empresarial elegido mientras cargaban estas Empresas: su propia llamada pone la lista y decide la
        // Empresa. Sin esto, una respuesta tardía dejaría las Empresas (y la única, elegida) de un Cliente empresarial que
        // ya no es el del alta.
        if (_clienteId != valor)
            return;

        _empresasDisponibles = empresas;

        if (!_empresasDisponibles.Any(e => e.Id.ToString() == _empresaId))
            _empresaId = string.Empty;

        if (clienteId is not null && ElegirEmpresaUnicaDelCliente())
            LimpiarAvisoDeSeleccionFaltante();
    }

    /// <summary>
    /// Con la lista de Empresas ya acotada a un Cliente empresarial: si tiene una sola y no hay ninguna elegida, queda
    /// elegida esa (el selector sigue editable para crear otra). Con varias no se elige ninguna. Devuelve si la eligió.
    /// </summary>
    private bool ElegirEmpresaUnicaDelCliente()
    {
        if (_empresaId.Length > 0 || _empresasDisponibles.Count != 1)
            return false;

        _empresaId = _empresasDisponibles[0].Id.ToString();
        return true;
    }

    private const string AvisoSeleccionaCliente = "Selecciona un Cliente.";
    private const string AvisoSeleccionaEmpresa = "Selecciona una empresa.";

    private void AlElegirEmpresa(string valor)
    {
        _empresaId = valor;
        LimpiarAvisoDeSeleccionFaltante();
    }

    /// <summary>
    /// El aviso «Selecciona un Cliente.» (o «Selecciona una empresa.») es de un intento anterior de guardar: al rellenar el
    /// campo deja de ser verdad (misma regla que Trabajadores, #1020). Un error de servidor sigue en pantalla.
    /// </summary>
    private void LimpiarAvisoDeSeleccionFaltante()
    {
        if (_mensajeErrorFormulario is AvisoSeleccionaCliente or AvisoSeleccionaEmpresa)
            _mensajeErrorFormulario = null;
    }

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        return Task.CompletedTask;
    }

    /// <summary>"Cambiar Cliente empresarial/empresa" en un Centro llegado ya fijado por una cadena (Fase A2) — vuelve a los selectores editables con el catálogo completo.</summary>
    private async Task DesvincularPadresFijadosAsync()
    {
        _padresFijadosPorCadena = false;
        _clienteId = string.Empty;
        _empresaId = string.Empty;
        await CargarEmpresasDisponiblesAsync(null);
    }

    private void AbrirCrearClienteInline(string texto)
    {
        _nombreParaCrearCliente = texto;
        _formularioRapidoClienteVisible = true;
    }

    /// <summary>Un Cliente recién creado no tiene ninguna Empresa todavía — CambiarClienteCreacionAsync ya deja el selector de Empresa vacío y listo para su propio "+ Crear".</summary>
    private async Task ManejarClienteCreadoAsync(ClienteCreadoDto creado)
    {
        _clientesDisponibles = [.. _clientesDisponibles, new ClienteSelectorDto(creado.Id, creado.RazonSocial)];
        await CambiarClienteCreacionAsync(creado.Id.ToString());
        ToastService.Mostrar("Cliente creado correctamente.", TonoToast.Exito);
    }

    private void AbrirCrearEmpresaInline(string texto)
    {
        _nombreParaCrearEmpresa = texto;
        _formularioRapidoEmpresaVisible = true;
    }

    private Task ManejarEmpresaCreadaAsync(EmpresaCreadaDto creada)
    {
        _empresasDisponibles = [.. _empresasDisponibles, new EmpresaSelectorDto(creada.Id, creada.RazonSocial)];
        _empresaId = creada.Id.ToString();
        LimpiarAvisoDeSeleccionFaltante();
        ToastService.Mostrar("Empresa creada correctamente.", TonoToast.Exito);
        return Task.CompletedTask;
    }

    // Al volver a ser una fecha entera (o quedar vacía), el aviso «no es una fecha» de un envío anterior ya no es cierto.
    private void AlCambiarContratoVigenteHastaNoValido(bool noValido)
    {
        _contratoVigenteHastaNoValido = noValido;
        if (!noValido && _mensajeErrorFormulario == Comunes["CampoFechaCorregirAntes"])
            _mensajeErrorFormulario = null;
    }

    private Task GuardarAsync() => GuardarAsync(crearOtro: false);

    /// <summary>
    /// "Añadir otro centro" (Fase A2): igual que
    /// <see cref="GuardarAsync()"/>, pero al crear con éxito no cierra el
    /// Drawer — limpia solo los campos propios del Centro y mantiene
    /// Cliente/Empresa fijados, para dar de alta varios centros seguidos sin
    /// repetir la búsqueda.
    /// </summary>
    private Task GuardarYCrearOtroAsync() => GuardarAsync(crearOtro: true);

    private async Task GuardarAsync(bool crearOtro)
    {
        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            var codigoCentro = string.IsNullOrWhiteSpace(_codigoCentro) ? null : _codigoCentro;
            var direccion = string.IsNullOrWhiteSpace(_direccion) ? null : _direccion;
            var contacto = string.IsNullOrWhiteSpace(_contacto) ? null : _contacto;
            // «Contrato vigente hasta» a medias o ilegible llega como «»: sin este bloqueo el Centro se crearía «sin fecha».
            if (_contratoVigenteHastaNoValido)
            {
                _mensajeErrorFormulario = Comunes["CampoFechaCorregirAntes"];
                return;
            }

            var contratoVigenteHasta = DateOnly.TryParse(_contratoVigenteHasta, out var fecha) ? fecha : (DateOnly?)null;

            if (!Guid.TryParse(_clienteId, out var clienteId))
            {
                _mensajeErrorFormulario = AvisoSeleccionaCliente;
                return;
            }

            if (!Guid.TryParse(_empresaId, out var empresaId))
            {
                _mensajeErrorFormulario = AvisoSeleccionaEmpresa;
                return;
            }

            var resultado = await Mediator.Send(
                new CrearCentroCommand(clienteId, empresaId, _nombre, codigoCentro, direccion, contacto, contratoVigenteHasta));

            if (resultado.EsFallido)
            {
                _mensajeErrorFormulario = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar("Centro creado correctamente.", TonoToast.Exito);

            // Un Centro nuevo puede traer una Empresa o un Cliente empresarial que las pastillas aún no ofrecen.
            await CargarOpcionesDeFiltroAsync();

            if (crearOtro)
            {
                _nombre = string.Empty;
                _codigoCentro = string.Empty;
                _direccion = string.Empty;
                _contacto = string.Empty;
                _contratoVigenteHasta = string.Empty;
                _erroresCampo = new Dictionary<string, string>();
                // El siguiente centro parte de aquí: Cliente y Empresa mantenidos no son un cambio.
                FijarInstantaneaFormulario();
                await CargarAsync();
                return;
            }

            _drawerVisible = false;
            await CargarAsync();
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _mensajeErrorFormulario = "No pudimos guardar los cambios. Intenta nuevamente en unos segundos.";
        }
        finally
        {
            _guardando = false;
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);

    /// <summary>
    /// Validación inline al salir del campo (Project-Hydra-Negocio/tecnico/docs/archive/design/UX_PATTERNS.md, P1-18 de
    /// Project-Hydra-Negocio/MATURITY_REVIEW.md) — hasta ahora el error de "nombre
    /// obligatorio" solo aparecía tras el viaje de ida y vuelta al servidor
    /// en Guardar. Valida solo <see cref="CrearCentroCommand.Nombre"/> con
    /// el mismo validador que ya corre al guardar — el resto del formulario
    /// puede seguir incompleto sin que este campo lo bloquee.
    /// </summary>
    private async Task ValidarNombreAsync()
    {
        const string campo = nameof(CrearCentroCommand.Nombre);

        var resultado = await ValidadorCrear.ValidateAsync(
            new CrearCentroCommand(Guid.Empty, Guid.Empty, _nombre, null, null, null, null),
            opciones => opciones.IncludeProperties(campo));

        if (resultado.IsValid)
            _erroresCampo.Remove(campo);
        else
            _erroresCampo[campo] = resultado.Errors[0].ErrorMessage;
    }

    private bool TodosSeleccionados =>
        FilasEnOrden(Grupos).ToList() is { Count: > 0 } visibles && visibles.All(e => _seleccionados.Contains(e.Id));

    /// <summary>
    /// Apagar el modo limpia la selección (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.9):
    /// dejar filas marcadas que ya no se ven dejaría la barra de acciones en
    /// lote apuntando a algo invisible.
    /// </summary>
    private void AlternarSeleccionMultiple(bool activa)
    {
        _seleccionMultiple = activa;
        if (!activa)
            _seleccionados.Clear();
    }

    /// <summary>
    /// El Centro tiene algo que desplegar (maqueta: «tieneHijos»): un estado con trabajo pendiente o algún recuento de
    /// vencidos o próximos. Un Centro vigente, sin datos o que no requiere gestión CAE no lleva chevron.
    /// </summary>
    private static bool TieneDesplegable(CentroListaDto centro) =>
        centro.Estado is not (EstadoCentro.Vigente or EstadoCentro.SinGestionCae)
        || centro.Recuentos.TotalVencidas > 0 || centro.Recuentos.TotalProximas > 0;

    private bool HayFilasDesplegables => _elementosPagina.Any(TieneDesplegable);

    /// <summary>Todo abierto: el desplegable de cada fila que lo tiene.</summary>
    private bool TodosExpandidos =>
        HayFilasDesplegables
        && _elementosPagina.Where(TieneDesplegable).All(e => _expandidos.Contains(e.Id));

    private void AlternarExpansion(Guid id)
    {
        if (!_expandidos.Add(id))
            _expandidos.Remove(id);
    }

    private void AlternarTodosExpandidos(bool expandir)
    {
        if (expandir)
        {
            foreach (var elemento in _elementosPagina.Where(TieneDesplegable))
                _expandidos.Add(elemento.Id);
        }
        else
        {
            _expandidos.Clear();
        }
    }

    private void AlternarSeleccionTodos(bool marcar)
    {
        if (marcar)
            // Solo las filas que se ven: con los grupos cerrados no se marca lo que nadie ha visto.
            foreach (var elemento in FilasEnOrden(Grupos)) _seleccionados.Add(elemento.Id);
        else
            _seleccionados.Clear();
    }

    private void AlternarSeleccion(Guid id, bool marcado)
    {
        if (marcado) _seleccionados.Add(id);
        else _seleccionados.Remove(id);
    }

    private async Task ConfirmarEliminarLoteAsync()
    {
        _eliminandoLote = true;

        try
        {
            var idsPedidos = _seleccionados.ToList();
            var resultado = await Mediator.Send(new EliminarCentrosCommand(idsPedidos));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            var dto = resultado.Valor;

            // FS-09: el aviso ofrece «Deshacer» sobre los que sí cayeron.
            IReadOnlyList<Guid> eliminados = dto.IdsEliminados ?? [];

            ToastService.Mostrar(
                dto.Errores.Count == 0
                    ? $"{dto.Eliminados} centro(s) eliminado(s)."
                    : $"{dto.Eliminados} eliminado(s). {dto.Errores.Count} no se pudieron borrar: {string.Join(" ", dto.Errores)}",
                dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia,
                eliminados.Count > 0 ? Textos["ToastAccionDeshacer"].Value : null,
                eliminados.Count > 0 ? () => DeshacerEliminarLoteAsync(eliminados) : null);

            // Se retiran solo las fichas de los que cayeron (IdsEliminados); un superviviente
            // conserva la suya y su edición sin guardar. Sin ids en el DTO se retiran todas las
            // pedidas: mejor pasarse de retirar que dejar abierta una ficha muerta.
            if (dto.Eliminados > 0)
                WorkspaceService.RetirarSiEstaAbierto(EntidadWorkspace.Centro, dto.IdsEliminados ?? idsPedidos);

            _seleccionados.Clear();
            _confirmarEliminarLoteVisible = false;
            await CargarAsync();
            await CargarOpcionesDeFiltroAsync();
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            // Pudo guardarse, y otra persona pudo restaurarlos después: se enseña lo que hay antes de volver a decidir.
            _seleccionados.Clear();
            _confirmarEliminarLoteVisible = false;
            ToastService.Mostrar(Textos["ToastCentrosEliminadosSinConfirmar"].Value, TonoToast.Advertencia);
            await CargarAsync();
            await CargarOpcionesDeFiltroAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar("No pudimos eliminar los centros seleccionados. Intenta nuevamente.", TonoToast.Error);
        }
        finally
        {
            _eliminandoLote = false;
        }
    }

    /// <summary>
    /// FS-09 (auditoría UX de flujos sin salida, 2026-09-24): «Deshacer» del aviso
    /// de una eliminación en lote. Restaura los que el lote sí eliminó; sin esto, la
    /// única salida era pedir a un Administrador del Tenant que los recuperase uno a
    /// uno desde Auditoría.
    /// </summary>
    private bool _restaurandoLote;

    private async Task DeshacerEliminarLoteAsync(IReadOnlyList<Guid> ids)
    {
        if (_restaurandoLote) return;
        _restaurandoLote = true;

        try
        {
            var r = await RestauracionEnLote.RestaurarAsync(ids, id => Mediator.Send(new RestaurarCentroCommand(id)));

            ToastService.Mostrar(
                r.Errores.Count == 0
                    ? Textos["ToastLoteRestaurados", r.Restaurados].Value
                    : Textos["ToastLoteRestauradosConErrores", r.Restaurados, r.Errores.Count, string.Join(" ", r.Errores)].Value,
                r.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            if (r.Restaurados > 0)
            {
                await CargarAsync();
                await CargarOpcionesDeFiltroAsync();
            }
        }
        finally
        {
            _restaurandoLote = false;
        }
    }

    private async Task ManejarAtajoAsync(string tecla)
    {
        // «e» no depende de que haya filas a la vista: sin fila enfocada edita la ficha que esté
        // abierta, aunque el filtro haya dejado la lista vacía.
        if (tecla == "e")
        {
            if ((_idEnfocado ?? CentroEnVistaRapida) is { } idEditar)
                await AbrirPanelEnEdicionAsync(idEditar);
            return;
        }

        // j/k recorren las filas, en el orden en que se pintan.
        var filas = FilasEnOrden(Grupos).ToList();
        if (filas.Count == 0) return;

        switch (tecla)
        {
            case "j":
                {
                    var indiceActual = _idEnfocado is null ? -1 : filas.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = filas[Math.Min(indiceActual + 1, filas.Count - 1)].Id;
                    break;
                }
            case "k":
                {
                    var indiceActual = _idEnfocado is null ? 0 : filas.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = filas[Math.Max(indiceActual - 1, 0)].Id;
                    break;
                }
            // x activa la selección múltiple (como en la maqueta): la casilla de la fila marcada está a la vista,
            // así que el lote nunca lleva un Centro oculto.
            case "x":
                if (_cargando || _errorCarga) break; // no hay una lista vigente a la vista sobre la que marcar
                if (_idEnfocado is { } idAlternar && filas.Any(e => e.Id == idAlternar))
                {
                    _seleccionMultiple = true;
                    AlternarSeleccion(idAlternar, !_seleccionados.Contains(idAlternar));
                }
                break;
            case "Enter":
                if (_idEnfocado is { } idAbrir && filas.Any(e => e.Id == idAbrir))
                {
                    // Enter abre la vista previa (el panel del centro), como el nombre de la fila.
                    await AbrirPanelAsync(idAbrir);
                }
                break;
        }

        StateHasChanged();
    }
    /// <summary>
    /// Orden de la lista. Por defecto null: de peor a mejor estado (Estado
    /// descendente). El orden por cumplimiento se pide expresamente (blueprint
    /// seccion 3.1, DDL-036) y existe para atacar los peores centros sin
    /// depender de que haya una visita proxima; tambien se ordena por Empresa.
    /// </summary>
    private string? _ordenarPor;
    private bool _ordenDescendente;

    private bool OrdenPorCumplimiento => _ordenarPor == nameof(CentroListaDto.CumplimientoPorcentaje);

    private bool OrdenPorEmpresa => _ordenarPor == nameof(CentroListaDto.EmpresaRazonSocial);

    /// <summary>La flecha del rótulo de una columna ordenable: vacía si no es la que ordena, «↑» ascendente y «↓» descendente.</summary>
    private string FlechaDeOrden(bool ordenaEstaColumna) => !ordenaEstaColumna ? string.Empty : _ordenDescendente ? "↓" : "↑";

    private async Task CambiarOrdenAsync(string? ordenarPor)
    {
        // Volver a pedir el mismo orden invierte el sentido: es el gesto que
        // el usuario ya conoce de cualquier cabecera de tabla.
        if (string.Equals(_ordenarPor, ordenarPor, StringComparison.Ordinal))
        {
            _ordenDescendente = !_ordenDescendente;
        }
        else
        {
            _ordenarPor = ordenarPor;
            _ordenDescendente = false;
        }

        // El orden viaja en la URL como los filtros: recargar o compartir el enlace lo conserva.
        NavigationManager.ActualizarFiltroEnUrl("orden", OrdenEnUrl());

        _pagina = 1;
        await CargarAsync();
    }

    /// <summary>
    /// Incidencias del ambito Empresa de un centro. Se derivan de los recuentos
    /// que la fila ya tiene: el bloque Empresa del acordeon no lanza ninguna
    /// consulta propia (OD-13, blueprint seccion 3.3). El bloque lleva el nombre de la Empresa del
    /// Centro, asi que los documentos de otra Empresa se quedan en la ventana del motivo («1 vencido»).
    /// </summary>
    private static IReadOnlyList<IncidenciaCentroDto> IncidenciasDeEmpresa(CentroListaDto centro) =>
        centro.Recuentos.Vencidas.Concat(centro.Recuentos.Proximas)
            .Where(i => i.Ambito == AmbitoCausa.Empresa && i.OtraEmpresaId is null)
            .ToList();

    /// <summary>
    /// Motivo bajo la pastilla de estado del Centro: cuántos documentos hay por
    /// causa (vencidos, pendientes, bloqueos de plataforma) y cuántos próximos a vencer (el
    /// reparto de <c>ObtenerCentrosQuery.Desglosar</c>, separado por causa el
    /// 2026-10-10: «2 vencidos · 1 pendiente · 3 por vencer»). Es lo que decían las
    /// columnas «Venc.» y «Próx.», retiradas el 2026-10-09; cada parte abre su
    /// ventana de contexto con las incidencias.
    /// </summary>
    private string MotivoVencidos(int cantidad) =>
        cantidad == 1 ? Textos["MotivoUnVencido"].Value : Textos["MotivoVencidos", cantidad].Value;

    /// <summary>Título de la ventana de contexto de cada causa («1 documento pendiente», «2 documentos con bloqueo de plataforma»).</summary>
    private string TituloPendientes(int cantidad) =>
        cantidad == 1 ? Textos["TituloUnPendiente"].Value : Textos["TituloPendientes", cantidad].Value;

    private string TituloBloqueos(int cantidad) =>
        cantidad == 1 ? Textos["TituloUnBloqueo"].Value : Textos["TituloBloqueos", cantidad].Value;

    private string MotivoPendientes(int cantidad) =>
        cantidad == 1 ? Textos["MotivoUnPendiente"].Value : Textos["MotivoPendientes", cantidad].Value;

    private string MotivoBloqueos(int cantidad) =>
        cantidad == 1 ? Textos["MotivoUnBloqueo"].Value : Textos["MotivoBloqueos", cantidad].Value;

    private string MotivoProximos(int cantidad) =>
        cantidad == 1 ? Textos["MotivoUnProximo"].Value : Textos["MotivoProximos", cantidad].Value;

    /// <summary>
    /// Nombre accesible del disparador del motivo. Empieza por el texto que se ve («2 vencidos») para que
    /// quien lo nombre de viva voz lo active (WCAG 2.5.3, el nombre contiene la etiqueta visible), y sigue
    /// con la frase completa y el reparto por ámbito de <see cref="DescribirRecuento"/>.
    /// </summary>
    private static string EtiquetaDeMotivo(string textoVisible, IReadOnlyList<IncidenciaCentroDto> incidencias, string calificativo) =>
        $"{textoVisible}. {DescribirRecuento(incidencias, calificativo)}";

    /// <summary>
    /// Nombre accesible de un badge de solo recuento. Es lo unico que oye un
    /// lector de pantalla, asi que dice el total Y el reparto por ambito: un
    /// numero desnudo deja el color como unico portador de significado, que es
    /// lo que 02 seccion 8 prohibe (DDL-033).
    /// </summary>
    private static string DescribirRecuento(IReadOnlyList<IncidenciaCentroDto> incidencias, string calificativo)
    {
        var deEmpresa = incidencias.Count(i => i.Ambito == AmbitoCausa.Empresa);
        var deTrabajadores = incidencias.Count - deEmpresa;
        var cabeza = incidencias.Count == 1
            ? $"1 documento {calificativo}"
            : $"{incidencias.Count} documentos {(calificativo.EndsWith('o') || calificativo.EndsWith('e') ? calificativo + "s" : calificativo)}";

        var partes = new List<string>();
        if (deEmpresa > 0) partes.Add(deEmpresa == 1 ? "1 de empresa" : $"{deEmpresa} de empresa");
        if (deTrabajadores > 0) partes.Add(deTrabajadores == 1 ? "1 de trabajadores" : $"{deTrabajadores} de trabajadores");

        return partes.Count == 0 ? cabeza : $"{cabeza}: {string.Join(" y ", partes)}";
    }

    /// <summary>
    /// Detalle visible de la ventana, agrupado por ambito. La agrupacion no es
    /// estetica: el blueprint seccion 3.2 exige que el desglose declare de
    /// quien es cada incidencia, porque el recuento agrega los dos ambitos
    /// (DDL-031, DDL-047).
    /// </summary>
    private RenderFragment DesgloseIncidencias(CentroListaDto centro, IReadOnlyList<IncidenciaCentroDto> incidencias) => builder =>
    {
        // Numeros de secuencia LITERALES, no una variable incrementada
        // (ASP0006): el analizador de Blazor lo senala porque el numero debe
        // ser constante para la misma posicion del codigo fuente, no
        // depender de cuantas iteraciones se ejecutaron antes. Reutilizar el
        // mismo literal en cada vuelta del foreach es el patron que la
        // documentacion de Blazor recomienda para bucles de longitud
        // variable — el diffing usa la posicion en el arbol, no un contador
        // unico por elemento.
        foreach (var grupo in new[] { AmbitoCausa.Empresa, AmbitoCausa.Trabajador })
        {
            var deEsteAmbito = incidencias.Where(i => i.Ambito == grupo).ToList();
            if (deEsteAmbito.Count == 0) continue;

            builder.OpenElement(0, "span");
            builder.AddAttribute(1, "class", "ventana-linea ventana-grupo");
            builder.AddContent(2, grupo == AmbitoCausa.Empresa ? "Empresa" : "Trabajadores");
            builder.CloseElement();

            foreach (var incidencia in deEsteAmbito)
            {
                // Pulsable solo si hay algo que abrir y el rol puede guardarlo: una incidencia sin
                // Documento ni Tipo, o vista por quien solo consulta, sigue siendo una línea de texto.
                if (EsCorregible(centro, incidencia))
                {
                    var descripcion = incidencia.Descripcion;
                    builder.OpenComponent<VentanaContextoElemento>(6);
                    builder.AddComponentParameter(7, nameof(VentanaContextoElemento.Ayuda), Comunes["VentanaIncidenciaAyuda"].Value);
                    builder.AddComponentParameter(8, nameof(VentanaContextoElemento.AlPulsar),
                        EventCallback.Factory.Create(this, () => CorregirIncidenciaAsync(centro, incidencia)));
                    builder.AddComponentParameter(9, nameof(VentanaContextoElemento.ChildContent),
                        (RenderFragment)(contenido => contenido.AddContent(10, descripcion)));
                    builder.CloseComponent();
                    continue;
                }

                builder.OpenElement(3, "span");
                builder.AddAttribute(4, "class", "ventana-linea");
                builder.AddContent(5, incidencia.Descripcion);
                builder.CloseElement();
            }
        }
    };

    /// <summary>Criterios del listado con los nombres que lee el endpoint de exportación.</summary>
    private Dictionary<string, string?> CriteriosExportar => new()
    {
        ["q"] = _busqueda,
        ["estado"] = _estadoFiltro,
        ["cliente"] = _clienteFiltro,
        ["empresa"] = _empresaFiltro,
        ["centro"] = _centroIdFiltro?.ToString(),
        // Sin orden pedido, el Excel sale en el de serie de la lista (Estado, lo más grave primero). Es plano: no lleva la agrupación.
        ["orden"] = _ordenarPor ?? nameof(CentroListaDto.Estado),
        ["desc"] = _ordenarPor is null || _ordenDescendente ? "true" : null,
    };
}
