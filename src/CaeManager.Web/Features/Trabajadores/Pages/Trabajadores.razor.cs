using Microsoft.Extensions.Logging;
using CriterioDocumentoIdentidadTrabajador = CaeManager.Domain.Trabajadores.CriterioDocumentoIdentidadTrabajador;
using TipoDocumentoTrabajador = CaeManager.Domain.Trabajadores.TipoDocumentoTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerEmpleadoresDeTrabajadoresVisibles;
using System.Text.Json;
using CaeManager.Application.Alertas;
using CaeManager.Application.Common;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerDocumentosFaltantesParaAsignacion;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajadores;
using CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Configuracion.Commands.EliminarFiltroGuardado;
using CaeManager.Application.Configuracion.Commands.GuardarFiltro;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Empresas.Queries.ObtenerCatalogoTrabajadoresEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratasParaSelector;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Tenants.Queries.UsaRotulosPrimeraPersona;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.QuickGrid;
using CaeManager.Web.Features.Trabajadores.Recursos;
using CaeManager.Web.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Trabajadores.Pages;

public partial class Trabajadores : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>
    /// Se cancela al salir de la página: la resolución de la empresa activa que siga en vuelo deja de trabajar
    /// para nadie y su respuesta tardía no repinta un componente ya retirado.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    // ── La fila se refresca tras guardar en la vista rápida ─────────────────────────────────────
    // El panel vive en MainLayout y guarda sin pasar por esta página: avisa por
    // ContextWorkspaceService.OnEntidadGuardada. Se vuelve a pedir SOLO esa fila y se sustituye
    // en sitio (mismo criterio que Centros.RefrescarCentroAsync): filtros, orden, página,
    // selección, fila enfocada y desplazamiento no se tocan, y la fila permanece aunque el
    // cambio la saque del filtro activo, hasta la siguiente carga. Los recuentos de la franja
    // tampoco se recalculan hasta entonces.

    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo == EntidadWorkspace.Trabajador)
            _ = InvokeAsync(() => RefrescarFilaAsync(id));
    }

    private async Task RefrescarFilaAsync(Guid id)
    {
        // Con una carga en vuelo no se sustituye nada: la sustitución caería sobre una página que
        // está a punto de cambiar. Hueco conocido: si esa carga leyó antes de que el guardado
        // fuera firme, la fila conserva el dato anterior hasta la siguiente carga.
        if (_desechado || _cargando || !_elementosPagina.Any(e => e.Id == id))
            return;

        var carga = _cargaVigente;
        try
        {
            // Misma pregunta de estado que la carga de página (ConRecuentosPorEstado): sin ella el
            // handler toma el camino que deja sin estado a quien no tiene documentos, y la fila
            // pasaría de «Sin incidencias» a «Sin documentos» al refrescarla. Y el desglose se pide
            // igual que allí: sin él la fila refrescada perdería el motivo y «Registrados vigentes».
            var resultado = await Mediator.Send(
                new ObtenerTrabajadoresQuery(
                    Busqueda: null, ConDesgloseDocumental: true, ConRecuentosPorEstado: true, TrabajadorId: id),
                _ciclo.Token);
            var indice = _elementosPagina.FindIndex(e => e.Id == id);
            if (_desechado || _cargando || carga != _cargaVigente || indice < 0
                || resultado.Elementos.FirstOrDefault() is not { } actualizada)
                return;

            _elementosPagina[indice] = actualizada;
            StateHasChanged();
        }
        catch (Exception)
        {
            // El guardado ya es firme: que falle la relectura no es un error que enseñar. La
            // fila conserva el dato anterior hasta la siguiente carga, como antes de este aviso.
        }

    }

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

    /// <summary>
    /// Escucha los cambios del estado materializado de los Tenants leídos (diseño § 13.11) y relee la misma pregunta con
    /// el refresco que conserva la selección y las filas desplegadas.
    /// </summary>
    private CaeManager.Web.Components.RepintadoPorCambioDeEstado? _repintado;

    /// <summary>
    /// Llegó un aviso con una carga en vuelo, que puede haber leído antes del cambio: al terminar se relee una vez más.
    /// </summary>
    private bool _releerTrasCarga;

    /// <summary>
    /// Un aviso de cambio de estado: se relee la pregunta que hay en pantalla sin el esqueleto de carga, conservando la
    /// selección y las filas desplegadas. Sin Empresa elegida (o aún resolviéndola) no hay lista que releer; con una carga en
    /// vuelo se apunta y se relee al terminarla.
    /// </summary>
    private async Task RepintarPorCambioDeEstadoAsync()
    {
        if (_desechado || _resolviendoEmpresa || _sinEmpresaSeleccionada || _ultimaConsulta is null)
            return;
        if (_cargando)
        {
            _releerTrasCarga = true;
            return;
        }

        _consultaQueConservaSeleccion = _ultimaConsulta;
        await CargarListaAsync(silenciosa: true);
        StateHasChanged();
    }

    /// <summary>Quien mira no alcanza nada en este Tenant (<see cref="CaeManager.Web.Features.IncorporacionCartera.Components.VacioSegunAlcance"/>):
    /// sin «+ Nuevo» en cabecera, para no duplicar lo que quizá ya existe fuera de su cartera.</summary>
    private bool _alcanceCero;

    /// <summary>Tamaño de página por defecto y mínimo del selector: por debajo de él no hay paginador.</summary>
    private const int TamanoPaginaMinimo = 20;

    private int _pagina = 1;
    private int _tamanoPagina = TamanoPaginaMinimo;
    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)TamanoPedido));
    private bool _cargaPendiente = true;
    private bool _parametrosInicializados;
    private CancellationTokenSource? _peticionActiva;
    private readonly HashSet<Guid> _expandidos = [];

    /// <summary>Filas desplegadas a las que se pidió «Ver los N restantes»: el resto enseña solo los primeros documentos.</summary>
    private readonly HashSet<Guid> _incidenciasCompletas = [];
    private readonly HashSet<Guid> _cerradasAMano = [];

    private Task CambiarPaginaAsync(int pagina)
    {
        _pagina = pagina;
        _expandidos.Clear(); _incidenciasCompletas.Clear();
        _cerradasAMano.Clear();
        return CargarListaAsync();
    }

    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        return RecargarAsync();
    }

    private string _busqueda = string.Empty;
    private string _estadoFiltro = string.Empty;
    private string _filtroEmpresaId = string.Empty;
    private string _filtroSubcontrataId = string.Empty;

    /// <summary>Centro elegido en la pastilla «Centro» (<c>?centro=</c>): Trabajadores con una Asignación activa en él.</summary>
    private string _filtroCentroId = string.Empty;

    /// <summary>
    /// Delegación y Oficio elegidos en sus pastillas (<c>?delegacion=</c>, <c>?oficio=</c>): Id del catálogo de la Empresa.
    /// Cada Id es de una sola Empresa; se componen con el resto de filtros y solo estrechan.
    /// </summary>
    private string _filtroDelegacionEmpresaId = string.Empty;
    private string _filtroOficioId = string.Empty;

    /// <summary>Catálogo (Delegación y Oficio) de la Empresa a la que pertenecen las opciones de las pastillas.</summary>
    private CatalogoTrabajadoresEmpresaDto _catalogoFiltros = CatalogoTrabajadoresEmpresaDto.Vacio;

    /// <summary>Empresa de la que se cargó <see cref="_catalogoFiltros"/>. <c>null</c>: ninguna, y sin pastillas.</summary>
    private Guid? _catalogoDeEmpresaId;

    /// <summary>
    /// Opciones de la pastilla «Centro»: los Centros que el usuario ya puede ver (mismo alcance que comprueba la
    /// consulta del listado). Si fallan, la lista se pinta igual y la pastilla solo ofrece «Todos».
    /// </summary>
    private IReadOnlyList<CentroSelectorDto> _centrosFiltro = [];

    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;

    /// <summary>Filas por estado para la franja, sin el filtro de estado aplicado. <c>null</c> hasta la primera carga.</summary>
    private IReadOnlyDictionary<string, int>? _recuentosPorEstado;

    private IReadOnlyList<EmpresaSelectorDto> _empresasDisponibles = [];
    private IReadOnlyList<SubcontrataSelectorDto> _subcontratasDisponibles = [];

    /// <summary>
    /// Opciones de la pastilla «Empresa»: los empleadores de los Trabajadores visibles, por el mismo alcance que la
    /// lista. Distintas de <see cref="_empresasDisponibles"/>/<see cref="_subcontratasDisponibles"/>, que son las del
    /// alta (alcance de gestión y catálogo de Subcontratas) y no deben enseñarse como filtro a quien no gestiona.
    /// </summary>
    private EmpleadoresDeTrabajadoresDto _empleadoresFiltro = new([], []);
    private long _versionEmpleadores;

    // DDL-072 (misma fuente que el enlace «trabajadores» de CatalogoMenuLateral y _tituloPagina de
    // Empresas.razor.cs: UsaRotulosPrimeraPersonaQuery): "Mis trabajadores" solo si perfil Cliente
    // Directo y el usuario es del Tenant propietario; "Trabajadores" en cualquier otro caso.
    private string? _tituloPagina;

    private string TituloPagina => _tituloPagina ?? Textos["TituloPagina"];

    private bool _drawerVisible;
    private string _tipoEmpleador = "empresa";

    // DDL-076: en perfil Cliente Directo con una única Empresa, el selector
    // de Empresa no aparece — se resuelve en silencio. Reaparece si el
    // tenant tiene más de una razón social (excepción por dato, no por
    // configuración) o si el perfil es Consultora.
    private bool _resolverEmpresaEnSilencio;

    private string _empresaId = string.Empty;
    private string _subcontrataId = string.Empty;
    private string _dni = string.Empty;
    private string _nombre = string.Empty;
    private string _apellidos = string.Empty;
    private string _fechaNacimiento = string.Empty;

    /// <summary>La fecha de nacimiento del alta tiene un texto que no es una fecha entera (entrega «»): no se sale del paso ni se guarda.</summary>
    private bool _fechaNacimientoNoValida;
    private string _email = string.Empty;
    private string _telefono = string.Empty;
    private string _observaciones = string.Empty;
    private string _alias = string.Empty;
    private string _puesto = string.Empty;
    private string _oficioId = string.Empty;
    private string _delegacionId = string.Empty;

    /// <summary>La Empresa elegida en el alta, de la que salen el Oficio y la Delegación; <c>null</c> con una Subcontrata o sin elegir.</summary>
    private Guid? EmpresaElegidaParaCatalogo =>
        _tipoEmpleador == "empresa" && Guid.TryParse(_empresaId, out var id) ? id : null;
    private string _tipoContratacion = nameof(CaeManager.Domain.Trabajadores.TipoContratacion.CuentaAjena);
    private bool _guardando;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    // Un clic en la fila, su nombre o Enter sobre la fila enfocada abren la vista rápida: el
    // panel de 520 px del Context Workspace (mismo patrón que Empresas). A la página
    // Trabajador 360 (/trabajadores/{id}) se va con el icono 360 de la fila o con el del panel.
    private Task AbrirVistaRapidaAsync(Guid id) =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Trabajador, id, NombreDe(id), "informacion");

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición (el lápiz de la cabecera
    /// del panel). Si el rol no puede escribir, el panel se abre y se queda en lectura.
    /// </summary>
    private Task AbrirVistaRapidaEnEdicionAsync(Guid id) =>
        WorkspaceService.AbrirEnEdicionAsync(EntidadWorkspace.Trabajador, id, NombreDe(id));

    // El Trabajador del panel puede no estar en la página (el filtro lo dejó fuera): su nombre
    // es entonces el del frame abierto.
    private string NombreDe(Guid id) =>
        _elementosPagina.FirstOrDefault(t => t.Id == id) is { } trabajador
            ? NombreCompleto(trabajador)
            : WorkspaceService.FrameActual is { } frame && frame.EntidadId == id ? frame.TituloVisible : string.Empty;

    /// <summary>Trabajador cuyo panel está abierto arriba de la pila del Context Workspace, si lo hay.</summary>
    private Guid? TrabajadorEnVistaPrevia =>
        WorkspaceService.FrameActual is { Tipo: EntidadWorkspace.Trabajador } frame ? frame.EntidadId : null;

    [SupplyParameterFromQuery(Name = "q")]
    public string? TerminoBusquedaInicial { get; set; }

    /// <summary>
    /// Filtro de estado documental (ver ICalculoEstadoDocumentalService) — esta
    /// entidad no tiene estado propio en el modelo, se deriva de sus Documentos.
    /// </summary>
    [SupplyParameterFromQuery(Name = "estado")]
    public string? EstadoInicial { get; set; }

    /// <summary>
    /// Empleador elegido en el filtro: una Empresa (<c>?empresa=</c>) o una
    /// subcontrata (<c>?subcontrata=</c>), nunca las dos. Con ambas en la URL
    /// gana la subcontrata, como en <see cref="ValorFiltroEmpleador"/>.
    /// </summary>
    [SupplyParameterFromQuery(Name = "empresa")]
    public string? EmpresaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "subcontrata")]
    public string? SubcontrataInicial { get; set; }

    /// <summary>Orden de columna (<c>?orden=trabajador-desc</c>). Sin él, el de fábrica: por documentación.</summary>
    [SupplyParameterFromQuery(Name = "orden")]
    public string? OrdenInicial { get; set; }

    /// <summary>
    /// El orden de columna viaja en la URL y forma parte de la vista. La rejilla nace ordenada por
    /// documentación. la exportación de la vista filtrada sigue leyendo el orden de la última petición de la rejilla
    /// (<see cref="_ordenExportar"/>), venga de un clic en la cabecera o de la URL.
    /// </summary>
    private readonly OrdenDeRejilla _orden = new(
    [
        ("trabajador", nameof(TrabajadorListaDto.Apellidos)),
        ("empleador", nameof(TrabajadorListaDto.EmpleadorNombre)),
        ("documentacion", nameof(TrabajadorListaDto.EstadoDocumental)),
    ], claveDeFabrica: "documentacion");
    /// <summary>Centro elegido en el filtro (<c>?centro=</c>). Se compone con el empleador: no se excluyen.</summary>
    [SupplyParameterFromQuery(Name = "centro")]
    public string? CentroInicial { get; set; }

    [SupplyParameterFromQuery(Name = "delegacion")]
    public string? DelegacionEmpresaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "oficio")]
    public string? OficioInicial { get; set; }

    /// <summary>Agrupación de la URL (<c>?agrupar=empresa|delegacion|oficio</c>): «Por Empresa», «Por Delegación» y «Por Oficio».</summary>
    [SupplyParameterFromQuery(Name = "agrupar")]
    public string? AgruparInicial { get; set; }

    private const string ValorAgruparPorEmpresa = "empresa";
    private const string ValorAgruparPorDelegacionEmpresa = "delegacion";
    private const string ValorAgruparPorOficio = "oficio";

    /// <summary>
    /// Agrupación vigente (vacía: sin agrupar). Agrupada, la consulta ordena por el criterio del grupo (los de una misma
    /// Empresa, Delegación u Oficio, seguidos) y manda sobre el orden de columna, que no se toca ni se escribe en la URL:
    /// al quitar la agrupación vuelve el orden de antes.
    /// </summary>
    private string _agrupar = string.Empty;

    private bool Agrupado => _agrupar.Length > 0;

    /// <summary>Un valor de agrupación desconocido (URL, vista recordada) se ignora, como un estado que ya no existe.</summary>
    private static string AgrupacionValida(string? valor) =>
        valor is null ? string.Empty
        : string.Equals(valor, ValorAgruparPorEmpresa, StringComparison.OrdinalIgnoreCase) ? ValorAgruparPorEmpresa
        : string.Equals(valor, ValorAgruparPorDelegacionEmpresa, StringComparison.OrdinalIgnoreCase) ? ValorAgruparPorDelegacionEmpresa
        : string.Equals(valor, ValorAgruparPorOficio, StringComparison.OrdinalIgnoreCase) ? ValorAgruparPorOficio
        : string.Empty;

    private string AgruparDesdeUrl() => AgrupacionValida(AgruparInicial);

    /// <summary>Columna por la que la consulta ordena para dejar contiguo cada grupo de la agrupación vigente.</summary>
    private string OrdenDeLaAgrupacion => _agrupar switch
    {
        ValorAgruparPorDelegacionEmpresa => nameof(TrabajadorListaDto.DelegacionEmpresaNombre),
        ValorAgruparPorOficio => nameof(TrabajadorListaDto.OficioNombre),
        _ => nameof(TrabajadorListaDto.EmpleadorNombre),
    };

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosTrabajadores> Textos { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosComunes> Comunes { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;
    private ILogger Logger => LoggerFactory.CreateLogger(GetType());
    [Inject] private IValidator<CrearTrabajadorCommand> ValidadorCrear { get; set; } = default!;

    /// <summary>Comando del palette "Crear trabajador" / "Crear trabajador «nombre»" (P3-31): abre el Drawer, con el nombre precargado si viene del palette.</summary>
    [SupplyParameterFromQuery] public string? Accion { get; set; }
    [SupplyParameterFromQuery] public string? Nombre { get; set; }


    // --- P3-31: selección múltiple, atajos j/k, filtros guardados ---
    private readonly HashSet<Guid> _seleccionados = [];

    /// <summary>
    /// Suelta la selección del lote y cierra su confirmación cuando las filas marcadas dejan de ser las de la
    /// pregunta vigente: al pedir otra lista y al fallar su lectura. El lote solo actúa sobre lo que se ve.
    /// </summary>
    private void SoltarSeleccionDeLote()
    {
        _seleccionados.Clear();
        _confirmarEliminarLoteVisible = false;
        // «Asignar a centro» también actúa sobre lo marcado.
        _asignarCentroVisible = false;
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
        var carga = _cargaVigente;
        return _accionDeSeleccion?.AbrirAsync(_seleccionados, () => !_desechado && carga == _cargaVigente) ?? Task.CompletedTask;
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
    private List<TrabajadorListaDto> _elementosPagina = [];
    private Guid? _idEnfocado;
    private bool _eliminandoLote;
    private bool _confirmarEliminarLoteVisible;

    private IReadOnlyList<FiltroGuardadoDto> _filtrosGuardados = [];
    private FiltroGuardadoDto? _filtroGuardadoAEliminar;
    private bool _eliminandoFiltroGuardado;

    private void CambiarVisibilidadBorradoFiltroGuardado(bool visible)
    {
        if (!visible) _filtroGuardadoAEliminar = null;
    }
    private bool _mostrarGuardarFiltro;
    private string _nombreFiltroNuevo = string.Empty;
    private bool _guardandoFiltro;

    /// <summary>Error del servidor al guardar el filtro: se ve en el aviso fijo del ModalFormulario (D-20), no en un toast que desaparece.</summary>
    private string? _mensajeErrorFiltro;

    // --- Fase B: "Asignar a centro…" en lote desde /trabajadores ---
    private bool _asignarCentroVisible;
    private IReadOnlyList<CentroSelectorDto> _centrosDisponiblesParaAsignar = [];
    private string _centroIdParaAsignar = string.Empty;
    private string _fechaAltaParaAsignar = string.Empty;
    private IReadOnlyList<DocumentoFaltanteDto> _documentosFaltantesParaAsignar = [];
    private bool _asignandoLote;

    private IReadOnlyList<OpcionBuscable> OpcionesCentrosParaAsignar => _centrosDisponiblesParaAsignar
        .Select(c => new OpcionBuscable(c.Id.ToString(), $"{c.Nombre} ({c.ClienteRazonSocial})"))
        .ToList();

    /// <summary>
    /// Lo que guarda un filtro de esta pantalla. <c>Estado</c> (la franja de estado) y <c>CentroId</c> (la pastilla
    /// «Centro») y después <c>DelegacionEmpresaId</c> y <c>OficioId</c> (sus pastillas) llegaron después: son opcionales para que los filtros ya guardados sin ellos se sigan leyendo, y
    /// entonces se aplican sin estado y sin Centro.
    /// </summary>
    private record FiltrosTrabajadoresJson(
        string? Busqueda, string? EmpresaId, string? SubcontrataId, string? Estado = null, string? CentroId = null,
        string? DelegacionEmpresaId = null, string? OficioId = null);

    /// <summary>Estado 4a del mockup del selector: hay que elegir una empresa de la cartera antes de ver la lista.</summary>
    private bool _sinEmpresaSeleccionada;

    /// <summary>La empresa activa aún no se ha resuelto: se pinta una carga en vez de la lista.</summary>
    private bool _resolviendoEmpresa = true;

    [Inject] private ITenantActual TenantActual { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>
    /// El rol efectivo puede escribir (mismos roles que <c>SoloConEscritura</c>). Sin él no se ofrece
    /// la selección múltiple: solo alimenta la barra de lote (eliminar, asignar a centro), toda ella
    /// escritura, y las casillas no servirían para nada.
    /// </summary>
    private bool _puedeEscribir;

    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;
        _repintado ??= EscucharCambiosDeEstado(RepintarPorCambioDeEstadoAsync);

        if (EstadoAutenticacion is not null)
        {
            var usuario = (await EstadoAutenticacion).User;
            _puedeEscribir = Roles.ConEscrituraCsv.Split(',').Any(usuario.IsInRole);
        }

        // Hasta resolver la empresa activa no se monta la lista ni sus acciones: con la consulta en
        // vuelo el render saldría con «hay empresa» y lanzaría la carga (y la exportación) del origen.
        try
        {
            var contexto = await ContextoEmpresaActiva.ResolverAsync(Mediator, TenantActual, _ciclo.Token);
            _sinEmpresaSeleccionada = contexto.SinSeleccion;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La página se retiró con la resolución en vuelo: no queda nadie a quien pintar.
            return;
        }
        finally
        {
            _resolviendoEmpresa = false;
        }

        // Retirada la página, una resolución que vuelva sin lanzar (contexto «Ninguno») no es 4a: no hay
        // a quién pintarle la lista, y seguir pediría los datos de una página que ya no existe.
        if (_desechado)
            return;

        // Sin empresa elegida no se piden los datos de la organización de origen.
        if (_sinEmpresaSeleccionada)
            return;

        // Opciones de la pastilla «Empresa». Si fallan, la lista se pinta igual y la pastilla solo ofrece «Todas».
        await CargarEmpleadoresFiltroAsync();
        if (_desechado)
            return;

        await CargarCentrosFiltroAsync();
        if (_desechado)
            return;

        var primeraPersona = await Mediator.Send(new UsaRotulosPrimeraPersonaQuery());
        _tituloPagina = primeraPersona
            ? Textos["TituloPaginaClienteDirecto"].Value
            : Textos["TituloPagina"].Value;

        if (Accion == "crear")
        {
            await AbrirCrearAsync();
            if (!string.IsNullOrWhiteSpace(Nombre))
                _nombre = Nombre;
            // Lo que trae la URL no es un cambio de quien edita.
            FijarInstantaneaFormulario();
        }

        _filtrosGuardados = await Mediator.Send(new ObtenerFiltrosGuardadosQuery(PantallasConFiltrosGuardados.Trabajadores));
    }

    /// <summary>
    /// Se re-ejecuta en cada navegación dentro de la propia página (recargar,
    /// compartir la URL, volver atrás) — no solo en el primer render — para
    /// que el filtro de la URL sea la fuente de verdad, no solo su semilla
    /// inicial (P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
    ///
    /// <para>
    /// Si la URL trae un filtro distinto del que hay en pantalla y la rejilla
    /// ya existe, se recarga: antes solo se copiaba el valor, y volver atrás a
    /// <c>?q=Salas</c> dejaba el chip diciendo «Salas» sobre las filas de la
    /// búsqueda anterior. En el primer paso la rejilla todavía no existe y su
    /// primera carga ya lee los valores de aquí. Los cambios que hace la propia
    /// página (buscar, quitar un chip) escriben primero el campo y después la
    /// URL, así que al llegar aquí ya coinciden y no duplican la consulta.
    /// </para>
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        // Retirada la página con la resolución en vuelo, ComponentBase aún invoca esto: no se procesan
        // parámetros ni acciones de URL de un componente que ya no existe, ni en el estado 4a (una
        // ?accion=guardar-filtro no abre el diálogo contra el Tenant de origen).
        if (_desechado || _resolviendoEmpresa || _sinEmpresaSeleccionada)
            return;

        _parametrosInicializados = true;
        var deLaUrl = TerminoBusquedaInicial ?? string.Empty;
        var estadoDeLaUrl = EstadoDocumentoUi.SeleccionDocumentalValida(EstadoInicial, incluirFaltantes: true);

        var subcontrataDeLaUrl = IdDesdeUrl(SubcontrataInicial);
        var empresaDeLaUrl = subcontrataDeLaUrl.Length > 0 ? string.Empty : IdDesdeUrl(EmpresaInicial);

        var centroDeLaUrl = IdDesdeUrl(CentroInicial);

        var delegacionDeLaUrl = IdDesdeUrl(DelegacionEmpresaInicial);
        var oficioDeLaUrl = IdDesdeUrl(OficioInicial);

        var agruparDeLaUrl = AgruparDesdeUrl();

        var cambiaronLosFiltros = deLaUrl != _busqueda || estadoDeLaUrl != _estadoFiltro
            || empresaDeLaUrl != _filtroEmpresaId || subcontrataDeLaUrl != _filtroSubcontrataId
            || centroDeLaUrl != _filtroCentroId || agruparDeLaUrl != _agrupar
            || delegacionDeLaUrl != _filtroDelegacionEmpresaId || oficioDeLaUrl != _filtroOficioId;
        _agrupar = agruparDeLaUrl;
        _filtroDelegacionEmpresaId = delegacionDeLaUrl;
        _filtroOficioId = oficioDeLaUrl;
        _busqueda = deLaUrl;
        _estadoFiltro = estadoDeLaUrl;
        _filtroEmpresaId = empresaDeLaUrl;
        _filtroSubcontrataId = subcontrataDeLaUrl;
        _filtroCentroId = centroDeLaUrl;

        // Una navegación externa cambia la pregunta; los cambios propios ya han escrito los campos.
        var cambiaElOrden = _orden.Leer(OrdenInicial);
        if ((cambiaronLosFiltros || cambiaElOrden) && !_cargaPendiente)
            await RecargarAsync();

        // A diferencia de "accion=crear" (OnInitializedAsync, solo se
        // ejecuta al montar: siempre llega desde otra página), "guardar-filtro"
        // tiene que funcionar estando YA en /trabajadores — el propio Command
        // Palette navega a la misma ruta añadiendo el query string, sin
        // recrear el componente. OnParametersSet es el único hook que se
        // re-ejecuta en ese caso, y se ejecuta después de resincronizar los
        // filtros de arriba desde la URL, así que el modal parte de los
        // filtros ya vigentes en pantalla.
        if (Accion == "guardar-filtro")
        {
            _mensajeErrorFiltro = null;
            _mostrarGuardarFiltro = true;
        }
    }

    private async Task CambiarEstadoAsync(string? valor)
    {
        _estadoFiltro = valor ?? string.Empty;
        NavigationManager.ActualizarFiltroEnUrl("estado", valor);
        await RecargarAsync();
    }

    /// <summary>
    /// Número de la última carga pedida. Cada carga captura el suyo antes del
    /// <c>await</c> y, al volver, solo escribe estado si sigue siendo la
    /// vigente: si mientras tanto cambió un filtro, la búsqueda, la página o
    /// el orden, su respuesta es de otra pregunta. La generación protege filas, total,
    /// selección, foco y error; la cancelación enlaza retirada y nueva petición.
    /// </summary>
    private int _cargaVigente;

    /// <param name="silenciosa">
    /// El repintado por un cambio de estado: sin esqueleto de carga, y si falla la lista que ya se veía se queda (el fallo
    /// sube a <see cref="CaeManager.Web.Components.RepintadoPorCambioDeEstado"/>, que lo registra) en vez del estado de error.
    /// </param>
    private async Task CargarListaAsync(bool silenciosa = false)
    {
        if (_desechado || !_parametrosInicializados) return;
        _cargaPendiente = false;
        var carga = ++_cargaVigente;
        using var cancelacion = CancellationTokenSource.CreateLinkedTokenSource(_ciclo.Token);
        var anterior = _peticionActiva;
        _peticionActiva = cancelacion;
        anterior?.Cancel();
        var ordenarPor = Agrupado ? OrdenDeLaAgrupacion : _orden.Propiedad;
        var descendente = !Agrupado && _orden.Direccion == SortDirection.Descending;
        if (!Agrupado && _orden.Anotar(ordenarPor, descendente))
            NavigationManager.ActualizarFiltroEnUrl("orden", _orden.EnUrl);
        (_ordenExportar, _descendenteExportar) = (ordenarPor, descendente);
        var consulta = new ObtenerTrabajadoresQuery(
            Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
            EmpresaId: Guid.TryParse(_filtroEmpresaId, out var empresaId) ? empresaId : null,
            SubcontrataId: Guid.TryParse(_filtroSubcontrataId, out var subcontrataId) ? subcontrataId : null,
            Pagina: _pagina,
            TamanoPagina: TamanoPedido,
            CentroId: Guid.TryParse(_filtroCentroId, out var centroId) ? centroId : null,
            DelegacionEmpresaId: Guid.TryParse(_filtroDelegacionEmpresaId, out var delegacionId) ? delegacionId : null,
            OficioEmpresaId: Guid.TryParse(_filtroOficioId, out var oficioId) ? oficioId : null,
            // Esta página pinta el motivo del estado y «Registrados vigentes»: es quien pide el desglose.
            ConDesgloseDocumental: true,
            OrdenarPor: ordenarPor,
            Descendente: descendente,
            EstadoDocumental: string.IsNullOrWhiteSpace(_estadoFiltro) ? null : _estadoFiltro,
            ConRecuentosPorEstado: true);
        var conservarSeleccion = consulta == _consultaQueConservaSeleccion;
        _consultaQueConservaSeleccion = null;
        _ultimaConsulta = consulta;
        if (!silenciosa)
        {
            _cargando = true;
            _errorCarga = false;
            if (!conservarSeleccion) SoltarSeleccionDeLote();
            StateHasChanged();
        }
        try
        {
            // Las opciones de las pastillas «Delegación» y «Oficio» son las del catálogo de la Empresa en juego.
            await AsegurarCatalogoDeFiltrosAsync();
            if (_desechado || carga != _cargaVigente) return;
            var resultado = await Mediator.Send(consulta, cancelacion.Token);
            if (_desechado || carga != _cargaVigente) return;
            _errorCarga = false;
            _totalElementos = resultado.TotalElementos;
            _recuentosPorEstado = resultado.RecuentosPorEstado;
            if (_totalElementos > 0) _alcanceCero = false;
            // Las casillas conservan el foco solo si el refresco deja las mismas filas en el mismo orden.
            // Un cambio de grupo puede cambiar las filas visibles aunque los Id coincidan.
            if (silenciosa && conservarSeleccion
                && _elementosPagina.Select(t => t.Id).SequenceEqual(resultado.Elementos.Select(t => t.Id))
                && (!Agrupado || _elementosPagina.Select(ClaveDeGrupo).SequenceEqual(resultado.Elementos.Select(ClaveDeGrupo))))
            {
                _elementosPagina.Clear();
                _elementosPagina.AddRange(resultado.Elementos);
            }
            else
            {
                _elementosPagina = resultado.Elementos.ToList();
            }
            if (conservarSeleccion)
            {
                var pintadas = FilasPintadas;
                _seleccionados.IntersectWith(pintadas.Select(t => t.Id));
                if (_idEnfocado is { } enfocado && pintadas.All(t => t.Id != enfocado)) _idEnfocado = null;
            }
            else
            {
                SoltarSeleccionDeLote();
                _idEnfocado = null;
                _expandidos.Clear(); _incidenciasCompletas.Clear();
                _cerradasAMano.Clear();
            }
            _expandidos.IntersectWith(_elementosPagina.Where(t => t.Incidencias.Count > 0).Select(t => t.Id));
            _cerradasAMano.IntersectWith(_elementosPagina.Select(t => t.Id));
            if (_pagina > TotalPaginas)
            {
                _pagina = TotalPaginas;
                await CargarListaAsync(silenciosa);
            }
        }
        catch (Exception) when (_desechado || carga != _cargaVigente) { }
        catch (Exception) when (silenciosa) { throw; }
        catch (Exception) { _errorCarga = true; OlvidarListaFallida(); }
        finally
        {
            if (ReferenceEquals(_peticionActiva, cancelacion)) _peticionActiva = null;
            if (!_desechado && carga == _cargaVigente)
            {
                _cargando = false;
                StateHasChanged();
                // Un aviso llegado durante la carga: puede que esta leyera antes del cambio.
                if (_releerTrasCarga)
                {
                    _releerTrasCarga = false;
                    _repintado?.PedirRelectura();
                }
            }
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_cargaPendiente && _parametrosInicializados && !_resolviendoEmpresa && !_sinEmpresaSeleccionada && !_desechado)
            await CargarListaAsync();
    }

    private async Task OrdenarAsync(string propiedad)
    {
        var clave = propiedad switch
        {
            nameof(TrabajadorListaDto.Apellidos) => "trabajador",
            nameof(TrabajadorListaDto.EmpleadorNombre) => "empleador",
            _ => "documentacion"
        };
        var descendente = !Agrupado && _orden.Propiedad == propiedad && _orden.Direccion != SortDirection.Descending;
        _orden.Leer(clave + (descendente ? "-desc" : string.Empty));
        // Ordenar por una columna es dejar de agrupar: las dos cosas piden orden y la última pulsada manda. Una sola navegación.
        _agrupar = string.Empty;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["orden"] = _orden.EnUrl,
            ["agrupar"] = null,
        });
        await RecargarAsync();
    }

    private async Task CambiarAgrupacionAsync(string? valor)
    {
        _agrupar = AgrupacionValida(valor);
        // Al agrupar todo nace plegado: la selección y el foco previos apuntarían a filas que ya no se ven.
        _seleccionados.Clear(); _idEnfocado = null;
        NavigationManager.ActualizarFiltroEnUrl("agrupar", Agrupado ? _agrupar : null);
        await RecargarAsync();
    }

    private string ValorAgrupacion => _agrupar;

    private IReadOnlyList<OpcionEstado> OpcionesAgrupacion =>
    [
        new OpcionEstado(ValorAgruparPorEmpresa, Textos["AgruparPorEmpresa"].Value),
        new OpcionEstado(ValorAgruparPorDelegacionEmpresa, Textos["AgruparPorDelegacionEmpresa"].Value),
        new OpcionEstado(ValorAgruparPorOficio, Textos["AgruparPorOficio"].Value),
    ];

    /// <summary>
    /// Las filas de la página con el título del grupo en la primera de cada uno cuando se agrupa «Por Empresa»,
    /// «Por Delegación» o «Por Oficio» (el orden ya viene del servidor: los de un mismo grupo, seguidos y los que no
    /// tienen Delegación u Oficio, al final, bajo «Sin delegación» / «Sin oficio»). <c>Cantidad</c> es cuántas filas
    /// tiene el grupo EN ESTA PÁGINA. Sin agrupar, ninguna fila lleva título.
    /// </summary>
    private IEnumerable<FilaDeGrupo<TrabajadorListaDto>> FilasConGrupo() =>
        GruposDeLista.Agrupar(_elementosPagina, Agrupado, ClaveDeGrupo, (_, trabajador) => TituloDeGrupo(trabajador), EsFilaRoja, _gruposAbiertos);

    /// <summary>Los grupos abiertos de la vista: todos nacen plegados y se recuerdan hasta recargar.</summary>
    private readonly GruposAbiertos _gruposAbiertos = new();

    /// <summary>
    /// Las filas que se ven: sin agrupar, las de la página; agrupada, solo las de los grupos abiertos. La selección masiva,
    /// el foco y los atajos operan sobre estas, nunca sobre filas ocultas por un grupo plegado.
    /// </summary>
    private List<TrabajadorListaDto> FilasPintadas =>
        Agrupado ? _elementosPagina.Where(t => _gruposAbiertos.EstaAbierto(ClaveDeGrupo(t))).ToList() : _elementosPagina;

    /// <summary>Abre o pliega un grupo; al plegarlo, sus filas dejan de estar seleccionadas y enfocadas.</summary>
    private void AlternarGrupo(string clave)
    {
        _gruposAbiertos.Alternar(clave);
        var pintadas = FilasPintadas;
        _seleccionados.IntersectWith(pintadas.Select(t => t.Id));
        if (_idEnfocado is { } enfocado && pintadas.All(t => t.Id != enfocado)) _idEnfocado = null;
    }

    /// <summary>Fila en rojo: lo que bloquea el acceso, un obligatorio que falta o vence (el tinte de peligro de la fila). Un vencido que solo avisa y «Sin confirmar» no cuentan.</summary>
    private static bool EsFilaRoja(TrabajadorListaDto item) =>
        item.EstadoDocumental is EstadoDocumento.Faltante || item.EstadoDocumental is EstadoDocumento.Vencido && !item.VencidoSinBloqueo;

    /// <summary>Filas que se piden por página: agrupada, todas las filtradas, para que el tamaño de página no corte los grupos.</summary>
    private int TamanoPedido => AgrupacionDeLista.TamanoPedido(Agrupado, _tamanoPagina);

    /// <summary>Lo que identifica el grupo de una fila en la agrupación vigente (el Id del catálogo, no el nombre: dos Empresas pueden llamar igual a una Delegación).</summary>
    private string ClaveDeGrupo(TrabajadorListaDto t) => _agrupar switch
    {
        ValorAgruparPorDelegacionEmpresa => t.DelegacionEmpresaId?.ToString() ?? string.Empty,
        ValorAgruparPorOficio => t.OficioEmpresaId?.ToString() ?? string.Empty,
        _ => t.EmpleadorNombre,
    };

    /// <summary>
    /// Título del grupo. Delegación y Oficio son de cada Empresa: mientras la lista pueda mezclar Empresas, el título
    /// de un grupo con catálogo dice de cuál (<c>Madrid · Empresa</c>); con una sola Empresa en juego, solo el nombre.
    /// Quien no tiene Delegación u Oficio (también los Trabajadores de Subcontrata) cae en «Sin …», sin Empresa.
    /// </summary>
    private string TituloDeGrupo(TrabajadorListaDto t)
    {
        var nombre = _agrupar switch
        {
            ValorAgruparPorDelegacionEmpresa => t.DelegacionEmpresaNombre,
            ValorAgruparPorOficio => t.OficioNombre,
            _ => t.EmpleadorNombre,
        };
        if (_agrupar == ValorAgruparPorEmpresa)
            return t.EmpleadorNombre;
        if (nombre is null)
            return _agrupar == ValorAgruparPorDelegacionEmpresa ? Textos["SinDelegacionEmpresa"].Value : Textos["SinOficio"].Value;
        return EmpresaDelCatalogo is null ? Textos["GrupoDeCatalogoConEmpresa", nombre, t.EmpleadorNombre].Value : nombre;
    }

    /// <summary>Hay alguna fila con documentos que piden trabajo: solo entonces «Expandir todo» tiene algo que abrir.</summary>
    private bool HayFilasDesplegables => _elementosPagina.Any(t => t.Incidencias.Count > 0);

    /// <summary>
    /// El texto de vigencia de un documento de la fila desplegada, literal de la maqueta («Lista Trabajadores TALVEG»):
    /// la fecha absoluta y nada de «hace N días» (ese plazo relativo ya lo dice el motivo de la fila de arriba).
    /// «Desde el dd/MM/yyyy» si venció, «Caduca el dd/MM/yyyy» si está por vencer, la falta de fecha si está sin confirmar
    /// y vacío en cualquier otro caso.
    /// </summary>
    private static string DetalleDelDocumento(CaeManager.Application.Documentos.IncidenciaDocumentalDto incidencia) =>
        DetalleVigenciaDocumentoUi.DeTrabajador(incidencia);

    private bool TodosExpandidos => _elementosPagina.Any(t => t.Incidencias.Count > 0)
        && _elementosPagina.Where(t => t.Incidencias.Count > 0).All(EstaExpandido);

    private void AlternarExpansion(Guid id)
    {
        var trabajador = _elementosPagina.FirstOrDefault(t => t.Id == id);
        if (trabajador is not null && EstaExpandido(trabajador))
        {
            _expandidos.Remove(id); _incidenciasCompletas.Remove(id);
            _cerradasAMano.Add(id);
        }
        else
        {
            _cerradasAMano.Remove(id);
            _expandidos.Add(id);
        }
    }

    private void AlternarTodosExpandidos(bool expandir)
    {
        _expandidos.Clear(); _incidenciasCompletas.Clear();
        _cerradasAMano.Clear();
        var conIncidencias = _elementosPagina.Where(t => t.Incidencias.Count > 0).Select(t => t.Id);
        if (expandir) _expandidos.UnionWith(conIncidencias);
        else _cerradasAMano.UnionWith(conIncidencias);
    }

    private bool EstaExpandido(TrabajadorListaDto trabajador) => _expandidos.Contains(trabajador.Id)
        || (!_cerradasAMano.Contains(trabajador.Id) && trabajador.Incidencias.Any(i => CaeManager.Web.Features.Documentos.Components.SubcajaIncidenciasDocumentales.Coincide(i, _busqueda)));

    /// <summary>Con una búsqueda que coincide con algún documento de la fila se enseñan todos: no se esconde lo que se busca tras «Ver los N restantes».</summary>
    private bool IncidenciasCompletas(TrabajadorListaDto trabajador) => _incidenciasCompletas.Contains(trabajador.Id)
        || (!string.IsNullOrWhiteSpace(_busqueda) && trabajador.Incidencias.Any(i => CaeManager.Web.Features.Documentos.Components.SubcajaIncidenciasDocumentales.Coincide(i, _busqueda)));

    /// <summary>Un Id de la URL solo vale si es un Guid; cualquier otra cosa es «sin filtro».</summary>
    private static string IdDesdeUrl(string? valor) =>
        Guid.TryParse(valor, out var id) ? id.ToString() : string.Empty;

    /// <summary>
    /// Los dos parámetros del empleador en una sola navegación: son excluyentes,
    /// y dos navegaciones seguidas se pisarían (ver
    /// <see cref="NavigationManagerExtensions.ActualizarFiltrosEnUrl"/>).
    /// </summary>
    private void EscribirEmpleadorEnUrl(bool soltarCatalogo = false)
    {
        // Delegación y Oficio son del catálogo de UNA Empresa: al cambiar de empleador dejan de tener sentido.
        if (soltarCatalogo)
        {
            _filtroDelegacionEmpresaId = string.Empty;
            _filtroOficioId = string.Empty;
        }

        var parametros = new Dictionary<string, string?>
        {
            ["empresa"] = _filtroEmpresaId,
            ["subcontrata"] = _filtroSubcontrataId,
        };
        if (soltarCatalogo)
        {
            parametros["delegacion"] = null;
            parametros["oficio"] = null;
        }

        NavigationManager.ActualizarFiltrosEnUrl(parametros);
    }

    private async Task FiltrarPorEmpresaAsync(string valor)
    {
        var cambia = valor != _filtroEmpresaId || _filtroSubcontrataId.Length > 0;
        _filtroEmpresaId = valor;
        _filtroSubcontrataId = string.Empty;
        EscribirEmpleadorEnUrl(soltarCatalogo: cambia);
        await RecargarAsync();
    }

    private async Task FiltrarPorSubcontrataAsync(string valor)
    {
        var cambia = valor != _filtroSubcontrataId || _filtroEmpresaId.Length > 0;
        _filtroSubcontrataId = valor;
        _filtroEmpresaId = string.Empty;
        EscribirEmpleadorEnUrl(soltarCatalogo: cambia);
        await RecargarAsync();
    }

    // ── Delegación y Oficio: catálogo de la Empresa ─────────────────────────────────────────────

    /// <summary>
    /// La Empresa cuyo catálogo ofrecen las pastillas «Delegación» y «Oficio»: la de la pastilla «Empresa» o, sin ella,
    /// la única Empresa que emplea a Trabajadores visibles. Con varias, ninguna: cada Delegación y cada Oficio es de UNA
    /// Empresa, y mezclar los catálogos en un menú sin decir de cuál sería ambiguo; hasta elegir Empresa no hay pastillas
    /// (el valor que traiga una URL o un filtro guardado sí se aplica, y su chip se puede quitar). Con una subcontrata
    /// elegida tampoco hay pastillas: sus Trabajadores no tienen catálogo.
    /// </summary>
    private Guid? EmpresaDelCatalogo
    {
        get
        {
            if (_filtroSubcontrataId.Length > 0) return null;
            if (Guid.TryParse(_filtroEmpresaId, out var elegida)) return elegida;
            return _empleadoresFiltro.Empresas.Count == 1 ? _empleadoresFiltro.Empresas[0].Id : null;
        }
    }

    /// <summary>
    /// Carga el catálogo de la Empresa en juego si no es el que ya hay. Si falla, la lista se pinta igual y las
    /// pastillas no aparecen (como las opciones de «Centro»).
    /// </summary>
    private async Task AsegurarCatalogoDeFiltrosAsync()
    {
        var empresa = EmpresaDelCatalogo;
        if (empresa == _catalogoDeEmpresaId)
            return;

        // Mientras carga (o si falla) no hay catálogo: nunca se ofrecen las opciones de la Empresa anterior. La Empresa del
        // catálogo solo se anota tras una carga correcta, así que un fallo se reintenta en la siguiente carga de la lista.
        _catalogoDeEmpresaId = null;
        _catalogoFiltros = CatalogoTrabajadoresEmpresaDto.Vacio;
        if (empresa is not { } empresaId)
            return;

        try
        {
            var catalogo = await Mediator.Send(new ObtenerCatalogoTrabajadoresEmpresaQuery(empresaId), _ciclo.Token);
            if (!_desechado && EmpresaDelCatalogo == empresaId)
            {
                _catalogoFiltros = catalogo;
                _catalogoDeEmpresaId = empresaId;
            }
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La página retirada no conserva una respuesta del contexto anterior.
        }
        catch (Exception)
        {
            // Sin catálogo: la lista se pinta igual y la próxima carga lo vuelve a pedir.
        }
    }

    /// <summary>Hay Delegación u Oficio que ofrecer: sin ninguno la pastilla no tiene nada que decir.</summary>
    private bool OfrecerPastillaDeDelegacionEmpresa => _catalogoDeEmpresaId == EmpresaDelCatalogo && _catalogoFiltros.DelegacionesEmpresa.Count > 0;

    private bool OfrecerPastillaDeOficio => _catalogoDeEmpresaId == EmpresaDelCatalogo && _catalogoFiltros.Oficios.Count > 0;

    private IReadOnlyList<OpcionEstado> OpcionesFiltroDelegacionEmpresa =>
        _catalogoFiltros.DelegacionesEmpresa.Select(d => new OpcionEstado(d.Id.ToString(), d.Nombre)).ToList();

    private IReadOnlyList<OpcionEstado> OpcionesFiltroOficio =>
        _catalogoFiltros.Oficios.Select(o => new OpcionEstado(o.Id.ToString(), o.Nombre)).ToList();

    private async Task FiltrarPorDelegacionEmpresaAsync(string valor)
    {
        _filtroDelegacionEmpresaId = IdDesdeUrl(valor);
        NavigationManager.ActualizarFiltroEnUrl("delegacion", _filtroDelegacionEmpresaId);
        await RecargarAsync();
    }

    private async Task FiltrarPorOficioAsync(string valor)
    {
        _filtroOficioId = IdDesdeUrl(valor);
        NavigationManager.ActualizarFiltroEnUrl("oficio", _filtroOficioId);
        await RecargarAsync();
    }

    private Task QuitarFiltroDelegacionEmpresaAsync() => FiltrarPorDelegacionEmpresaAsync(string.Empty);

    private Task QuitarFiltroOficioAsync() => FiltrarPorOficioAsync(string.Empty);

    /// <summary>Rótulo del chip. Si el Id no está en el catálogo cargado (URL o filtro guardado de otra Empresa), «Delegación» a secas.</summary>
    private string EtiquetaFiltroDelegacionEmpresa =>
        _catalogoFiltros.DelegacionesEmpresa.FirstOrDefault(d => d.Id.ToString() == _filtroDelegacionEmpresaId) is { } d
            ? Textos["ChipDelegacionEmpresa", d.Nombre].Value
            : Textos["EtiquetaDelegacionEmpresa"].Value;

    private string EtiquetaFiltroOficio =>
        _catalogoFiltros.Oficios.FirstOrDefault(o => o.Id.ToString() == _filtroOficioId) is { } o
            ? Textos["ChipOficio", o.Nombre].Value
            : Textos["EtiquetaOficio"].Value;

    private async Task FiltrarPorCentroAsync(string valor)
    {
        _filtroCentroId = IdDesdeUrl(valor);
        NavigationManager.ActualizarFiltroEnUrl("centro", _filtroCentroId);
        await RecargarAsync();
    }

    private Task QuitarFiltroCentroAsync() => FiltrarPorCentroAsync(string.Empty);

    /// <summary>
    /// Opciones de la pastilla «Centro». Cada una dice de qué Cliente empresarial es el Centro: dos Clientes
    /// pueden tener un Centro con el mismo nombre.
    /// </summary>
    private IReadOnlyList<OpcionEstado> OpcionesFiltroCentro =>
        _centrosFiltro
            .Select(c => new OpcionEstado(c.Id.ToString(), Textos["ListaOpcionCentroDeCliente", c.Nombre, c.ClienteRazonSocial].Value))
            .ToList();

    /// <summary>
    /// Rótulo del chip de Centro. Si el Id filtrado no está entre los Centros cargados (fuera del alcance, dado de
    /// baja), «Centro» a secas, como <see cref="EtiquetaFiltroEmpresa"/>.
    /// </summary>
    private string EtiquetaFiltroCentro =>
        _centrosFiltro.FirstOrDefault(c => c.Id.ToString() == _filtroCentroId)?.Nombre ?? Textos["EtiquetaCentro"].Value;

    private async Task CargarCentrosFiltroAsync()
    {
        try
        {
            var centros = await Mediator.Send(new ObtenerCentrosParaSelectorQuery(), _ciclo.Token);
            if (!_desechado)
                _centrosFiltro = centros;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La página retirada no conserva una respuesta del contexto anterior.
        }
        catch (Exception ex)
        {
            if (!_desechado)
            {
                // Sin aviso, el filtro vacío se leería como «no hay Centros».
                _centrosFiltro = [];
                Logger.LogWarning("No se pudieron cargar las opciones del filtro de Centro: {TipoExcepcion}.", ex.GetType().Name);
                ToastService.Mostrar(Textos["ToastFiltrosNoCargados"].Value, TonoToast.Error);
            }
        }
    }

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await RecargarAsync();
    }

    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || !string.IsNullOrWhiteSpace(_filtroEmpresaId) || !string.IsNullOrWhiteSpace(_filtroSubcontrataId)
        || !string.IsNullOrWhiteSpace(_filtroCentroId)
        || !string.IsNullOrWhiteSpace(_filtroDelegacionEmpresaId) || !string.IsNullOrWhiteSpace(_filtroOficioId);

    // ── Corrección de una incidencia desde la subcaja del motivo ────────────────────────────────

    private CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental _correccion = default!;

    /// <summary>La consulta de la última carga de la rejilla: la pregunta que hay en pantalla.</summary>
    private ObtenerTrabajadoresQuery? _ultimaConsulta;

    /// <summary>
    /// Si la siguiente carga hace esta misma pregunta (mismos filtros, orden y página), conserva la selección y
    /// la fila enfocada en vez de limpiarlas. La fija <see cref="RefrescarTrasCorreccionAsync"/> y vale solo para
    /// ese refresco: la sueltan una carga con otra pregunta y toda recarga que pida la página
    /// (<see cref="RecargarAsync"/>: alta, baja, reintento tras un error), aunque repita la pregunta.
    ///
    /// Se consume al leerla: la tabla nativa pide una única página tras corregir.
    /// </summary>
    private ObtenerTrabajadoresQuery? _consultaQueConservaSeleccion;

    /// <summary>
    /// Abre, sin salir del listado, el formulario del documento de la incidencia pulsada. Solo llega aquí quien
    /// puede escribir (la subcaja no ofrece botones a los demás); quién puede guardar lo decide el comando.
    /// </summary>
    private Task CorregirIncidenciaAsync(TrabajadorListaDto trabajador, CaeManager.Application.Documentos.IncidenciaDocumentalDto incidencia) =>
        _correccion.AbrirAsync(incidencia.DocumentoId, incidencia.TipoDocumentoId, trabajador.Id, null);

    /// <summary>
    /// Tras corregir una incidencia: se vuelve a pedir la página tal como está (mismos filtros, orden y página)
    /// para que la fila, su motivo, «vigentes/registrados» y los recuentos de la franja digan lo de ahora. La
    /// selección y la fila enfocada se conservan (mismo criterio que Centros.RefrescarTrasCorreccionAsync).
    /// </summary>
    private async Task RefrescarTrasCorreccionAsync()
    {
        if (_desechado)
            return;

        _consultaQueConservaSeleccion = _ultimaConsulta;
        await CargarListaAsync();
        StateHasChanged();
    }

    /// <summary>
    /// Rótulo del chip de empresa. Si el id filtrado no está en el catálogo
    /// cargado —cartera que ya no lo alcanza, empresa dada de baja— se dice
    /// "Empresa" a secas en vez de pintar un GUID: el chip existe para que se
    /// pueda quitar el filtro, y para eso no hace falta saber su nombre.
    /// </summary>
    private string EtiquetaFiltroEmpresa =>
        _empleadoresFiltro.Empresas.FirstOrDefault(e => e.Id.ToString() == _filtroEmpresaId)?.RazonSocial ?? Textos["EtiquetaEmpresa"].Value;

    private string EtiquetaFiltroSubcontrata =>
        _empleadoresFiltro.Subcontratas.FirstOrDefault(s => s.Id.ToString() == _filtroSubcontrataId)?.RazonSocial ?? Textos["EtiquetaSubcontrata"].Value;

    /// <summary>Prefijos del valor de la pastilla «Empresa», que lleva dentro también las subcontratas.</summary>
    private const string PrefijoEmpresa = "empresa:";
    private const string PrefijoSubcontrata = "subcontrata:";

    /// <summary>
    /// Valor de la pastilla «Empresa»: el filtro de empresa o el de subcontrata (se excluyen), con su
    /// prefijo para que un mismo Id no pueda confundir los dos parámetros de la consulta.
    /// </summary>
    private string ValorFiltroEmpleador =>
        !string.IsNullOrWhiteSpace(_filtroSubcontrataId) ? PrefijoSubcontrata + _filtroSubcontrataId
        : !string.IsNullOrWhiteSpace(_filtroEmpresaId) ? PrefijoEmpresa + _filtroEmpresaId
        : string.Empty;

    /// <summary>
    /// Opciones de la pastilla «Empresa»: las empresas y, detrás, las subcontratas marcadas como tales; solo las que
    /// emplean a algún Trabajador visible (<see cref="_empleadoresFiltro"/>).
    /// </summary>
    private IReadOnlyList<OpcionEstado> OpcionesFiltroEmpleador =>
        _empleadoresFiltro.Empresas.Select(e => new OpcionEstado(PrefijoEmpresa + e.Id, e.RazonSocial))
            .Concat(_empleadoresFiltro.Subcontratas.Select(sc => new OpcionEstado(PrefijoSubcontrata + sc.Id, Textos["ListaOpcionSubcontrata", sc.RazonSocial].Value)))
            .ToList();

    private Task CambiarFiltroEmpleadorAsync(string valor) =>
        valor.StartsWith(PrefijoSubcontrata, StringComparison.Ordinal) ? FiltrarPorSubcontrataAsync(valor[PrefijoSubcontrata.Length..])
        : valor.StartsWith(PrefijoEmpresa, StringComparison.Ordinal) ? FiltrarPorEmpresaAsync(valor[PrefijoEmpresa.Length..])
        // «Todas»: FiltrarPorEmpresaAsync suelta también la subcontrata, en una sola recarga.
        : FiltrarPorEmpresaAsync(string.Empty);

    /// <summary>Los filtros guardados de esta pantalla, en su pastilla propia.</summary>
    private IReadOnlyList<OpcionEstado> OpcionesFiltrosGuardados =>
        _filtrosGuardados.Select(f => new OpcionEstado(f.Id.ToString(), f.Nombre)).ToList();

    /// <summary>«Guardar filtro» de «Más filtros»: abre el modal sin el error de un intento anterior.</summary>
    private void AbrirGuardarFiltro()
    {
        _mensajeErrorFiltro = null;
        _mostrarGuardarFiltro = true;
    }

    private Task QuitarFiltroBusquedaAsync() => BuscarAsync(string.Empty);

    private Task QuitarFiltroEmpresaAsync() => FiltrarPorEmpresaAsync(string.Empty);

    private Task QuitarFiltroSubcontrataAsync() => FiltrarPorSubcontrataAsync(string.Empty);

    /// <summary>
    /// Quita los siete filtros en una sola recarga. Encadenar los setters
    /// lanzaría siete consultas y las seis primeras devolverían listas que ya
    /// no se van a pintar. Los siete viven además en la URL y se
    /// limpian allí en UNA sola navegación (ver
    /// <see cref="NavigationManagerExtensions.ActualizarFiltrosEnUrl"/>): si no,
    /// <see cref="OnParametersSetAsync"/> los repondría desde la URL
    /// en la siguiente pasada de parámetros.
    /// </summary>
    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _filtroEmpresaId = string.Empty;
        _filtroSubcontrataId = string.Empty;
        _filtroCentroId = string.Empty;
        _filtroDelegacionEmpresaId = string.Empty;
        _filtroOficioId = string.Empty;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = null,
            ["estado"] = null,
            ["empresa"] = null,
            ["subcontrata"] = null,
            ["centro"] = null,
            ["delegacion"] = null,
            ["oficio"] = null,
        });
        await RecargarAsync();
    }

    /// <summary>Vuelve a la página 1 y pide la lista una vez; limpia selección y expansión.</summary>
    private async Task RecargarAsync()
    {
        _consultaQueConservaSeleccion = null;
        _pagina = 1;
        _expandidos.Clear(); _incidenciasCompletas.Clear();
        _cerradasAMano.Clear();
        await CargarListaAsync();
    }

    private async Task CargarEmpleadoresFiltroAsync()
    {
        var version = Interlocked.Increment(ref _versionEmpleadores);
        try
        {
            var empleadores = await Mediator.Send(new ObtenerEmpleadoresDeTrabajadoresVisiblesQuery(), _ciclo.Token);
            if (!_desechado && version == Volatile.Read(ref _versionEmpleadores))
                _empleadoresFiltro = empleadores;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La página retirada no conserva una respuesta del contexto anterior.
        }
        catch (Exception ex)
        {
            if (!_desechado && version == Volatile.Read(ref _versionEmpleadores))
            {
                // Sin aviso, el filtro vacío se leería como «no hay empleadores».
                _empleadoresFiltro = new EmpleadoresDeTrabajadoresDto([], []);
                Logger.LogWarning("No se pudieron cargar las opciones del filtro de empleador: {TipoExcepcion}.", ex.GetType().Name);
                ToastService.Mostrar(Textos["ToastFiltrosNoCargados"].Value, TonoToast.Error);
            }
        }
    }

    private async Task RecargarTrasEscrituraAsync()
    {
        // Altas, bajas, restauraciones y Asignaciones pueden cambiar los empleadores legibles.
        await CargarEmpleadoresFiltroAsync();
        if (!_desechado)
            await RecargarAsync();
    }

    private AvisoRequisitoAlta.Falta? FaltaEmpleador => _tipoEmpleador switch
    {
        "empresa" when _empresasDisponibles.Count == 0 => AvisoRequisitoAlta.Falta.Empresa,
        "subcontrata" when _subcontratasDisponibles.Count == 0 => AvisoRequisitoAlta.Falta.Subcontrata,
        _ => null
    };

    private string? MotivoFaltaEmpleador => FaltaEmpleador switch
    {
        AvisoRequisitoAlta.Falta.Empresa => Comunes["AltaMotivoTrabajador"].Value,
        AvisoRequisitoAlta.Falta.Subcontrata => Comunes["AltaMotivoSubcontrata"].Value,
        _ => null
    };

    private async Task AbrirCrearAsync()
    {
        try
        {
            var empresas = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery());
            var subcontratas = await Mediator.Send(new ObtenerSubcontratasParaSelectorQuery());
            var perfil = await Mediator.Send(new ObtenerPerfilVocabularioActualQuery());
            _empresasDisponibles = empresas;
            _subcontratasDisponibles = subcontratas;
            _resolverEmpresaEnSilencio = perfil == PerfilVocabularioTenant.ClienteDirecto && empresas.Count == 1;
        }
        catch (Exception)
        {
            ToastService.Mostrar(Comunes["AltaErrorOpciones"], TonoToast.Error);
            return;
        }

        // El filtro representa visibilidad de lectura; solo se prellena con un empleador
        // que siga disponible en el selector del alta recién cargado.
        if (_subcontratasDisponibles.Count > 0
            && (_empresasDisponibles.Count == 0 || !string.IsNullOrWhiteSpace(_filtroSubcontrataId)))
        {
            _tipoEmpleador = "subcontrata";
            _subcontrataId = _subcontratasDisponibles.FirstOrDefault(s => s.Id.ToString() == _filtroSubcontrataId)?.Id.ToString() ?? string.Empty;
            _empresaId = string.Empty;
        }
        else if (_resolverEmpresaEnSilencio)
        {
            _tipoEmpleador = "empresa";
            _empresaId = _empresasDisponibles[0].Id.ToString();
            _subcontrataId = string.Empty;
        }
        else
        {
            _tipoEmpleador = "empresa";
            _empresaId = _empresasDisponibles.FirstOrDefault(e => e.Id.ToString() == _filtroEmpresaId)?.Id.ToString() ?? string.Empty;
            _subcontrataId = string.Empty;
        }
        _dni = string.Empty;
        _nombre = string.Empty;
        _apellidos = string.Empty;
        _alias = string.Empty;
        _puesto = string.Empty;
        _oficioId = string.Empty;
        _delegacionId = string.Empty;
        _tipoContratacion = nameof(CaeManager.Domain.Trabajadores.TipoContratacion.CuentaAjena);
        _fechaNacimiento = string.Empty;
        _fechaNacimientoNoValida = false;
        _email = string.Empty;
        _telefono = string.Empty;
        _observaciones = string.Empty;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _pasoAlta = PasoAltaBasico;
        _pasosAltaVistos.Clear();
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    // Alta en pasos («Panel Formulario TALVEG»): Lo básico, Trabajo y Contacto ordenan los mismos campos de siempre; no hay
    // un comando por paso. «Guardar» (o «Guardar y terminar» desde un paso intermedio) envía el CrearTrabajadorCommand único con
    // todo lo escrito, y un error de campo del servidor lleva al paso donde está el campo.
    private const string PasoAltaBasico = "basico";
    private const string PasoAltaTrabajo = "trabajo";
    private const string PasoAltaContacto = "contacto";

    private string _pasoAlta = PasoAltaBasico;
    private readonly HashSet<string> _pasosAltaVistos = [];

    private IReadOnlyList<PasoDefinicion> PasosAlta =>
    [
        new(PasoAltaBasico, Textos["PasoAltaBasico"]),
        new(PasoAltaTrabajo, Textos["PasoAltaTrabajo"]),
        new(PasoAltaContacto, Textos["PasoAltaContacto"]),
    ];

    private int IndicePasoAlta => Math.Max(0, PasosAlta.ToList().FindIndex(p => p.Clave == _pasoAlta));

    /// <summary>
    /// «Siguiente» no avanza con campos del paso en error: valida los campos del paso con las reglas del comando (las mismas que
    /// «Guardar»; el empleador, en el primero) y el paso no se da por visto hasta que está bien.
    /// </summary>
    private async Task AltaSiguienteAsync()
    {
        var pasos = PasosAlta;
        var indice = IndicePasoAlta;
        if (indice >= pasos.Count - 1) return;

        LimpiarAvisoDeEmpleadorFaltante();
        if (_pasoAlta == PasoAltaBasico && AvisoDeEmpleadorFaltante() is { } aviso)
        {
            _mensajeErrorFormulario = aviso;
            return;
        }

        if (FechaNacimientoNoValidaEnPasoVisible())
        {
            _mensajeErrorFormulario = Comunes["CampoFechaCorregirAntes"];
            return;
        }

        if (!await PasoAltaEsValidoAsync(_pasoAlta)) return;

        _pasosAltaVistos.Add(_pasoAlta);
        _pasoAlta = pasos[indice + 1].Clave;
    }

    private string? AvisoDeEmpleadorFaltante() =>
        _tipoEmpleador == "empresa"
            ? (Guid.TryParse(_empresaId, out _) ? null : Textos["ErrorSeleccionaEmpresa"].Value)
            : (Guid.TryParse(_subcontrataId, out _) ? null : Textos["ErrorSeleccionaSubcontrata"].Value);

    private static string[] CamposDelPasoAlta(string paso) => paso switch
    {
        PasoAltaBasico =>
        [
            nameof(CrearTrabajadorCommand.Dni), nameof(CrearTrabajadorCommand.Nombre), nameof(CrearTrabajadorCommand.Apellidos),
            nameof(CrearTrabajadorCommand.Alias), nameof(CrearTrabajadorCommand.FechaNacimiento),
        ],
        PasoAltaTrabajo =>
        [
            nameof(CrearTrabajadorCommand.Puesto), nameof(CrearTrabajadorCommand.Observaciones), nameof(CrearTrabajadorCommand.TipoContratacion),
        ],
        _ => [nameof(CrearTrabajadorCommand.Email), nameof(CrearTrabajadorCommand.Telefono)],
    };

    /// <summary>Errores de los campos que se ven ahora: los de otro paso no bloquean Escape ni el clic fuera sin que nadie los vea.</summary>
    private bool HayErroresDelPasoVisible =>
        _erroresCampo.Keys.Any(campo => PasosAlta[Math.Min(OrdenPasoDeCampo(campo), PasosAlta.Count - 1)].Clave == _pasoAlta);

    private async Task<bool> PasoAltaEsValidoAsync(string paso)
    {
        var campos = CamposDelPasoAlta(paso);
        var resultado = await ValidadorCrear.ValidateAsync(ComandoParaValidar(), opciones => opciones.IncludeProperties(campos));
        foreach (var campo in campos) _erroresCampo.Remove(campo);
        foreach (var grupo in resultado.Errors.GroupBy(e => e.PropertyName))
            _erroresCampo[grupo.Key] = grupo.First().ErrorMessage;
        return resultado.IsValid;
    }

    private CrearTrabajadorCommand ComandoParaValidar() => new(
        null, null, _nombre, _apellidos, _dni, DateOnly.TryParse(_fechaNacimiento, out var fecha) ? fecha : null,
        string.IsNullOrWhiteSpace(_email) ? null : _email, string.IsNullOrWhiteSpace(_observaciones) ? null : _observaciones,
        string.IsNullOrWhiteSpace(_alias) ? null : _alias, string.IsNullOrWhiteSpace(_telefono) ? null : _telefono,
        PuestoEnTexto);

    // El Puesto en texto es solo del Trabajador de Subcontrata: con Empresa, el campo no se ve (lo sustituye el Oficio) y lo
    // escrito antes de cambiar de empleador ni se valida ni viaja en el alta.
    private string? PuestoEnTexto => _tipoEmpleador == "empresa" || string.IsNullOrWhiteSpace(_puesto) ? null : _puesto;

    private void AltaAtras()
    {
        var indice = IndicePasoAlta;
        if (indice > 0) _pasoAlta = PasosAlta[indice - 1].Clave;
    }

    private void AltaIrAPaso(string clave)
    {
        if (clave != _pasoAlta && FechaNacimientoNoValidaEnPasoVisible())
        {
            _mensajeErrorFormulario = Comunes["CampoFechaCorregirAntes"];
            return;
        }

        _pasoAlta = clave;
    }

    /// <summary>
    /// La fecha de nacimiento (paso Lo básico) tiene un texto que no es una fecha entera. Salir del paso destruiría el
    /// campo y con él el texto que la persona está corrigiendo, y dejaría la marca obsoleta, así que no se sale: la marca
    /// solo puede estar en el paso visible.
    /// </summary>
    private bool FechaNacimientoNoValidaEnPasoVisible() => _fechaNacimientoNoValida && _pasoAlta == PasoAltaBasico;

    // Al volver a ser una fecha entera (o quedar vacía), el aviso «no es una fecha» de un intento anterior ya no es cierto.
    private void AlCambiarFechaNacimientoNoValida(bool noValida)
    {
        _fechaNacimientoNoValida = noValida;
        if (!noValida && _mensajeErrorFormulario == Comunes["CampoFechaCorregirAntes"])
            _mensajeErrorFormulario = null;
    }

    /// <summary>El paso de cada campo del comando: el primero con error es el que se enseña tras un guardado que no pasó.</summary>
    private static int OrdenPasoDeCampo(string campo) => campo switch
    {
        "Puesto" or "TipoContratacion" or "Observaciones" => 1,
        "Email" or "Telefono" => 2,
        _ => 0,
    };

    private void IrAlPrimerPasoConError(IEnumerable<string> campos)
    {
        var pasos = PasosAlta;
        var primero = campos.Select(OrdenPasoDeCampo).DefaultIfEmpty(0).Min();
        _pasoAlta = pasos[Math.Min(primero, pasos.Count - 1)].Clave;
    }

    private readonly InstantaneaFormulario _instantanea = new();
    private readonly InstantaneaFormulario _instantaneaAsignarCentro = new();

    /// <summary>
    /// P1-E2b: «hay cambios» del drawer de alta de Trabajador, comparado con cómo se abrió; cerrado (también tras
    /// guardar) nunca hay nada que perder. Lo lee DrawerFormulario, que lleva dentro el guardián de cerrar y de navegar.
    /// </summary>
    private bool HayCambiosAlta =>
        _drawerVisible && (_instantanea.Difiere(ValoresFormulario()) || _fechaNacimientoNoValida);

    /// <summary>
    /// P1-E2b: «hay cambios» del modal de asignar a centro, con sus campos comparados con cómo se
    /// abrió. Lo lee ModalFormulario; cerrado nunca hay nada que perder. «Guardar filtro» (ModalFormulario) lleva el suyo
    /// en <see cref="HayCambiosFiltro"/>.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        _asignarCentroVisible && _instantaneaAsignarCentro.Difiere(ValoresAsignarCentro());

    /// <summary>«Guardar filtro» abre siempre con el nombre vacío: hay algo que perder en cuanto se ha escrito uno.</summary>
    private bool HayCambiosFiltro => _mostrarGuardarFiltro && !string.IsNullOrWhiteSpace(_nombreFiltroNuevo);

    private object?[] ValoresFormulario() =>
        [_tipoEmpleador, _empresaId, _subcontrataId, _dni, _nombre, _apellidos, _alias, _puesto, _oficioId, _delegacionId, _tipoContratacion, _fechaNacimiento, _email, _telefono, _observaciones];

    private object?[] ValoresAsignarCentro() => [_centroIdParaAsignar, _fechaAltaParaAsignar];

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    /// <summary>Cancelar descarta el nombre: reabrir el modal sin tocarlo no es un cambio.</summary>
    private void CerrarModalGuardarFiltro()
    {
        _mostrarGuardarFiltro = false;
        _nombreFiltroNuevo = string.Empty;
        _mensajeErrorFiltro = null;
    }

    private void SeleccionarTipoEmpresa() => CambiarTipoEmpleador("empresa");

    private void SeleccionarTipoSubcontrata() => CambiarTipoEmpleador("subcontrata");

    private void CambiarTipoEmpleador(string tipo)
    {
        _tipoEmpleador = tipo;
        // En modo silencioso la Empresa única no tiene selector: al volver a «Empresa» hay que restaurarla.
        _empresaId = tipo == "empresa" && _resolverEmpresaEnSilencio && _empresasDisponibles.Count == 1
            ? _empresasDisponibles[0].Id.ToString()
            : string.Empty;
        _subcontrataId = string.Empty;
        _oficioId = string.Empty;
        _delegacionId = string.Empty;
        LimpiarAvisoDeEmpleadorFaltante();
    }

    // D-05: el aviso «Selecciona una empresa/subcontrata.» era de un intento anterior de guardar;
    // al elegir el empleador deja de ser verdad y no puede quedarse en pantalla hasta el siguiente guardado.
    private void AlElegirEmpresa(string valor)
    {
        // El catálogo es de la Empresa: al cambiarla, el Oficio y la Delegación elegidos ya no valen.
        if (valor != _empresaId)
        {
            _oficioId = string.Empty;
            _delegacionId = string.Empty;
        }
        _empresaId = valor;
        LimpiarAvisoDeEmpleadorFaltante();
    }

    private void AlElegirSubcontrata(string valor)
    {
        _subcontrataId = valor;
        LimpiarAvisoDeEmpleadorFaltante();
    }

    /// <summary>Solo retira los avisos de empleador sin elegir: un error de servidor (DNI duplicado…) sigue en pantalla.</summary>
    private void LimpiarAvisoDeEmpleadorFaltante()
    {
        if (_mensajeErrorFormulario == Textos["ErrorSeleccionaEmpresa"]
            || _mensajeErrorFormulario == Textos["ErrorSeleccionaSubcontrata"])
            _mensajeErrorFormulario = null;
    }

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        return Task.CompletedTask;
    }

    private async Task GuardarAsync()
    {
        // Guarda de doble clic: un segundo «Guardar» antes de que vuelva el
        // primero daría de alta el mismo trabajador dos veces (o chocaría con
        // el DNI duplicado). El botón se deshabilita con Cargando, pero el
        // segundo clic puede llegar antes de ese render.
        if (_guardando) return;

        // Una fecha de nacimiento a medias o ilegible llega como «»: sin este bloqueo el Trabajador se daría de alta «sin fecha».
        if (_fechaNacimientoNoValida)
        {
            _pasoAlta = PasoAltaBasico;
            _mensajeErrorFormulario = Comunes["CampoFechaCorregirAntes"];
            return;
        }

        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            var email = string.IsNullOrWhiteSpace(_email) ? null : _email;
            var telefono = string.IsNullOrWhiteSpace(_telefono) ? null : _telefono;
            var observaciones = string.IsNullOrWhiteSpace(_observaciones) ? null : _observaciones;
            var alias = string.IsNullOrWhiteSpace(_alias) ? null : _alias;
            var puesto = PuestoEnTexto;
            var fechaNacimiento = DateOnly.TryParse(_fechaNacimiento, out var fecha) ? fecha : (DateOnly?)null;

            Guid? empresaId = null;
            Guid? subcontrataId = null;

            if (_tipoEmpleador == "empresa")
            {
                if (!Guid.TryParse(_empresaId, out var empresaIdValor))
                {
                    _mensajeErrorFormulario = Textos["ErrorSeleccionaEmpresa"];
                    _pasoAlta = PasoAltaBasico;
                    return;
                }
                empresaId = empresaIdValor;
            }
            else
            {
                if (!Guid.TryParse(_subcontrataId, out var subcontrataIdValor))
                {
                    _mensajeErrorFormulario = Textos["ErrorSeleccionaSubcontrata"];
                    _pasoAlta = PasoAltaBasico;
                    return;
                }
                subcontrataId = subcontrataIdValor;
            }

            // Con Empresa, el Puesto sale del Oficio elegido (lo copia el servidor) y su campo de texto no existe: lo que se
            // hubiera escrito antes de elegir la Empresa no se envía.
            var oficioEmpresaId = empresaId is not null && Guid.TryParse(_oficioId, out var oficio) ? oficio : (Guid?)null;
            var delegacionEmpresaId = empresaId is not null && Guid.TryParse(_delegacionId, out var delegacion) ? delegacion : (Guid?)null;
            if (empresaId is not null) puesto = null;

            var resultado = await Mediator.Send(
                new CrearTrabajadorCommand(empresaId, subcontrataId, _nombre, _apellidos, _dni, fechaNacimiento, email, observaciones, alias, telefono, puesto,
                    Enum.Parse<CaeManager.Domain.Trabajadores.TipoContratacion>(_tipoContratacion), oficioEmpresaId, delegacionEmpresaId));

            if (resultado.EsFallido)
            {
                _mensajeErrorFormulario = resultado.Error.Mensaje;
                // Un fallo de regla de negocio sin ValidationException (DNI duplicado, empresa o subcontrata que ya no existe) es de
                // lo que se escribió en el primer paso: se enseña ahí, no en el último.
                if (resultado.Error.Codigo is "Trabajador.DniDuplicado" or "Trabajador.EmpresaNoEncontrada" or "Trabajador.SubcontrataNoEncontrada")
                    _pasoAlta = PasoAltaBasico;
                return;
            }

            var nombreCompleto = $"{_nombre} {_apellidos}".Trim();
            ToastService.MostrarConEnlace(
                Textos["ToastCreado"],
                new ToastEnlace($"/trabajadores/{resultado.Valor}", string.Format(Textos["ToastVerFicha"], nombreCompleto), nombreCompleto));
            _drawerVisible = false;
            await RecargarTrasEscrituraAsync();
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
            IrAlPrimerPasoConError(_erroresCampo.Keys);
        }
        catch (Exception)
        {
            _mensajeErrorFormulario = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardando = false;
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);

    /// <summary>
    /// Validación inline al salir del campo (mismo patrón que Centros.razor,
    /// Project-Hydra-Negocio/tecnico/docs/archive/design/UX_PATTERNS.md, P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md). El
    /// empleador (empresa/subcontrata) no se valida aquí — IncludeProperties
    /// restringe la validación al campo que perdió el foco, así que null
    /// para ambos no afecta el resultado de estas reglas.
    /// </summary>
    private Task ValidarDniAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Dni));

    private Task ValidarNombreAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Nombre));

    private Task ValidarApellidosAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Apellidos));

    private Task ValidarAliasAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Alias));

    private Task ValidarPuestoAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Puesto));

    private Task ValidarEmailAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Email));

    private Task ValidarTelefonoAsync() => ValidarCampoAsync(nameof(CrearTrabajadorCommand.Telefono));

    private async Task ValidarCampoAsync(string campo)
    {
        var resultado = await ValidadorCrear.ValidateAsync(ComandoParaValidar(), opciones => opciones.IncludeProperties(campo));

        if (resultado.IsValid)
            _erroresCampo.Remove(campo);
        else
            _erroresCampo[campo] = resultado.Errors[0].ErrorMessage;
    }

    private string? PistaDni
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_dni)) return null;

            // Criterio único del documento del Trabajador (decisión de Chris, 2026-10-20): DNI, NIE o Pasaporte. Lo que no
            // es DNI ni NIE se avisa antes de guardar; un marcador («PENDIENTE», «SIN DNI») lo rechaza la validación.
            var resultado = CriterioDocumentoIdentidadTrabajador.Clasificar(_dni);
            return (resultado.EsValido, resultado.Tipo ?? CriterioDocumentoIdentidadTrabajador.TipoGuardado(_dni)) switch
            {
                (true, TipoDocumentoTrabajador.Dni) => Textos["PistaDniValido"].Value,
                (true, TipoDocumentoTrabajador.Nie) => Textos["PistaNieValido"].Value,
                (true, _) => Textos["PistaDocumentoExtranjero"].Value,
                (false, TipoDocumentoTrabajador.Dni) when resultado.Error!.Contains("letra") => Textos["PistaDniInvalido"].Value,
                (false, TipoDocumentoTrabajador.Nie) when resultado.Error!.Contains("letra") => Textos["PistaNieInvalido"].Value,
                _ => null,
            };
        }
    }

    private string ToneDni
    {
        get
        {
            var resultado = CriterioDocumentoIdentidadTrabajador.Clasificar(_dni);
            if (!resultado.EsValido) return "error";
            return resultado.SeGuardaComoPasaporte ? "info" : "exito";
        }
    }

    private static string NombreCompleto(TrabajadorListaDto trabajador) => $"{trabajador.Nombre} {trabajador.Apellidos}";

    /// <summary>
    /// Porcentaje al día para la barra de «Registrados vigentes», sobre los registrados más lo exigido que falta (el mismo
    /// denominador que la cifra); sin ninguno de los dos no hay universo y la barra pinta la raya.
    /// </summary>
    private static int? PorcentajeRegistradosVigentes(TrabajadorListaDto trabajador) =>
        trabajador.DocumentosEsperados <= 0 ? null : trabajador.DocumentosVigentes * 100 / trabajador.DocumentosEsperados;

    // --- P3-31: selección múltiple ---

    private bool TodosSeleccionados =>
        FilasPintadas.Count > 0 && FilasPintadas.All(e => _seleccionados.Contains(e.Id));

    private EventCallback<ChangeEventArgs> CambioSeleccion(Guid? id)
    {
        // El cambio puede llegar después de que termine el filtro, cuando ya se admite
        // la selección en la página nueva. Cambiar de consulta sustituye la lista completa.
        var pagina = _elementosPagina;
        return EventCallback.Factory.Create<ChangeEventArgs>(this, (ChangeEventArgs cambio) =>
        {
            if (!_seleccionMultiple || !ReferenceEquals(pagina, _elementosPagina)) return;
            if (id is null)
                AlternarSeleccionTodos((bool)cambio.Value!);
            else if (FilasPintadas.Any(f => f.Id == id.Value))
                AlternarSeleccion(id.Value, (bool)cambio.Value!);
        });
    }

    private void AlternarSeleccionTodos(bool marcar)
    {
        // El cambio puede haberse enviado antes de que el navegador recibiera el disabled.
        if (_cargando || _errorCarga) return;
        // Solo las filas pintadas: las de un grupo plegado no se ven y no se pueden seleccionar a ciegas.
        if (marcar)
            foreach (var elemento in FilasPintadas) _seleccionados.Add(elemento.Id);
        else
            _seleccionados.Clear();
    }

    private void AlternarSeleccion(Guid id, bool marcado)
    {
        if (_cargando || _errorCarga) return;
        if (marcado) _seleccionados.Add(id);
        else _seleccionados.Remove(id);
    }

    private async Task ConfirmarEliminarLoteAsync()
    {
        if (_eliminandoLote) return;
        _eliminandoLote = true;

        try
        {
            var idsPedidos = _seleccionados.ToList();
            var resultado = await Mediator.Send(new EliminarTrabajadoresCommand(idsPedidos));
            var dto = resultado.Valor;

            // FS-09: el aviso ofrece «Deshacer» sobre los que sí cayeron.
            IReadOnlyList<Guid> eliminados = dto.IdsEliminados ?? [];

            ToastService.Mostrar(
                dto.Errores.Count == 0
                    ? Textos["ToastLoteEliminados", dto.Eliminados]
                    : Textos["ToastLoteEliminadosConErrores", dto.Eliminados, dto.Errores.Count, string.Join(" ", dto.Errores)],
                dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia,
                eliminados.Count > 0 ? Textos["ToastAccionDeshacer"].Value : null,
                eliminados.Count > 0 ? () => DeshacerEliminarLoteAsync(eliminados) : null);

            // Se retiran solo las fichas de los que cayeron (IdsEliminados); un superviviente
            // conserva la suya y su edición sin guardar. Sin ids en el DTO se retiran todas las
            // pedidas: mejor pasarse de retirar que dejar abierta una ficha muerta.
            if (dto.Eliminados > 0)
                WorkspaceService.RetirarSiEstaAbierto(EntidadWorkspace.Trabajador, dto.IdsEliminados ?? idsPedidos);

            _seleccionados.Clear();
            _confirmarEliminarLoteVisible = false;
            await RecargarTrasEscrituraAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorEliminarLote"], TonoToast.Error);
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
            var r = await RestauracionEnLote.RestaurarAsync(ids, id => Mediator.Send(new RestaurarTrabajadorCommand(id)));

            ToastService.Mostrar(
                r.Errores.Count == 0 ? Textos["ToastLoteRestaurados", r.Restaurados].Value : Textos["ToastLoteRestauradosConErrores", r.Restaurados, r.Errores.Count, string.Join(" ", r.Errores)].Value,
                r.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            if (r.Restaurados > 0)
                await RecargarTrasEscrituraAsync();
        }
        finally
        {
            _restaurandoLote = false;
        }
    }

    // --- Fase B: "Asignar a centro…" en lote ---

    private async Task AbrirAsignarCentroAsync()
    {
        // Antes del await: una consulta de faltantes del diálogo anterior que
        // siga en vuelo ya no es de este.
        ++_faltantesVigente;
        _centrosDisponiblesParaAsignar = await Mediator.Send(new ObtenerCentrosParaSelectorQuery());
        _centroIdParaAsignar = string.Empty;
        _fechaAltaParaAsignar = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _documentosFaltantesParaAsignar = [];
        // Una recarga durante la espera puede haber soltado la selección.
        if (_seleccionados.Count == 0) return;
        _asignarCentroVisible = true;
        // La fecha de alta de hoy viene puesta: no es un cambio de quien edita.
        _instantaneaAsignarCentro.Fijar(ValoresAsignarCentro());
    }

    /// <summary>
    /// Única salida del diálogo (Cancelar, la X, Escape, clic fuera y el
    /// cierre tras asignar): invalida la consulta de faltantes en vuelo y
    /// suelta el aviso, que era del centro elegido en este diálogo.
    /// </summary>
    private void CerrarAsignarCentro()
    {
        ++_faltantesVigente;
        _asignarCentroVisible = false;
        _centroIdParaAsignar = string.Empty;
        _documentosFaltantesParaAsignar = [];
    }

    /// <summary>
    /// Carga vigente del aviso de documentos faltantes. Elegir un centro y
    /// después otro lanza dos consultas; si la del primero vuelve la última,
    /// sin esto el aviso hablaría del centro que ya no está elegido — y el
    /// botón diría «Asignar igualmente» (o «Asignar») por el centro equivocado.
    /// Abrir y cerrar el diálogo también la invalidan: cerrar con la consulta
    /// del centro A en vuelo y reabrir no puede pintar los faltantes de A en
    /// un diálogo nuevo que todavía no tiene centro.
    /// </summary>
    private int _faltantesVigente;

    private async Task CambiarCentroParaAsignarAsync(string valor)
    {
        var carga = ++_faltantesVigente;
        _centroIdParaAsignar = valor;

        if (!Guid.TryParse(valor, out var centroId))
        {
            _documentosFaltantesParaAsignar = [];
            return;
        }

        var faltantes = await Mediator.Send(
            new ObtenerDocumentosFaltantesParaAsignacionQuery(_seleccionados.ToList(), [centroId]));

        if (carga == _faltantesVigente)
            _documentosFaltantesParaAsignar = faltantes;
    }

    private async Task ConfirmarAsignarCentroAsync()
    {
        if (_asignandoLote) return;

        if (!Guid.TryParse(_centroIdParaAsignar, out var centroId))
        {
            ToastService.Mostrar(Textos["ErrorSeleccionaCentro"], TonoToast.Error);
            return;
        }

        if (!DateOnly.TryParse(_fechaAltaParaAsignar, out var fechaAlta))
        {
            ToastService.Mostrar(Textos["ErrorFechaAltaInvalida"], TonoToast.Error);
            return;
        }

        _asignandoLote = true;

        try
        {
            var resultado = await Mediator.Send(new CrearAsignacionesCommand(_seleccionados.ToList(), [centroId], fechaAlta));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            var dto = resultado.Valor;
            var resumen = dto.YaActivas > 0
                ? Textos["ToastAsignacionesCreadasConActivas", dto.Creadas, dto.YaActivas].Value
                : Textos["ToastAsignacionesCreadas", dto.Creadas].Value;
            ToastService.Mostrar(resumen, dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);
            // Sin esto, un rechazo con motivo (p. ej. Asignaciones que solapan
            // un periodo ya registrado, DEC-19) solo cambiaba el tono del
            // toast de arriba a Advertencia, sin decir nunca por qué —
            // mismo patrón que DrawerAsignacionMasiva.razor.cs.
            foreach (var error in dto.Errores)
                ToastService.Mostrar(error, TonoToast.Advertencia);

            _seleccionados.Clear();
            CerrarAsignarCentro();
            await RecargarTrasEscrituraAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorAsignarLote"], TonoToast.Error);
        }
        finally
        {
            _asignandoLote = false;
        }
    }

    // --- P3-31: atajos de teclado j/k/x/Enter ---

    /// <summary>
    /// La fila se tinta por su estado documental: Vencido en rojo, Urgente en ámbar (rediseño de
    /// listados, fase 1, mismos tokens que Clientes empresariales, Empresas y Centros). El foco de
    /// teclado (j/k) se suma al tinte, no lo sustituye (list-page.css combina las dos clases).
    /// </summary>
    private string ClaseTarjeta(TrabajadorListaDto item)
    {
        // Mismo criterio que Empresas y la maqueta: rojo para lo que falta o vence, ámbar para lo que está por vencer o en
        // tolerancia; «Sin confirmar» no tiñe. Un vencido que ningún Centro marca obligatorio es aviso (decisión del 2026-10-23).
        var tinte = item.EstadoDocumental switch
        {
            EstadoDocumento.Vencido when item.VencidoSinBloqueo => " fila-tintada-aviso",
            EstadoDocumento.Faltante or EstadoDocumento.Vencido => " fila-tintada-peligro",
            EstadoDocumento.Urgente or EstadoDocumento.Proximo or EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual => " fila-tintada-aviso",
            _ => string.Empty
        };
        return "tarjeta-fila-acordeon" + (item.Id == _idEnfocado ? " fila-enfocada" : string.Empty) + tinte;
    }

    /// <summary>La cabecera de columnas y cada fila comparten esta rejilla; con la selección múltiple entra una casilla delante.</summary>
    private string ClaseRejilla(string claseBase) =>
        $"{claseBase} rejilla-trabajadores" + (_seleccionMultiple ? " rejilla-trabajadores-seleccion" : string.Empty);

    private async Task ManejarAtajoAsync(string tecla)
    {
        // «e» no depende de que haya filas: sin fila enfocada edita la ficha que esté abierta,
        // aunque el filtro haya dejado la lista vacía.
        if (tecla == "e")
        {
            if ((_idEnfocado ?? TrabajadorEnVistaPrevia) is { } idEditar)
                await AbrirVistaRapidaEnEdicionAsync(idEditar);
            return;
        }

        // El foco y el teclado solo recorren las filas pintadas (las de un grupo plegado no se ven).
        var pintadas = FilasPintadas;
        if (pintadas.Count == 0) return;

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
                // Como en la maqueta, «x» enciende la selección múltiple: la casilla marcada queda a
                // la vista, y la barra de lote nunca apunta a una fila sin casilla. Sin escritura
                // (o sin alcance) no hay selección que ofrecer.
                if (_idEnfocado is { } idAlternar && _puedeEscribir && !_alcanceCero)
                {
                    _seleccionMultiple = true;
                    AlternarSeleccion(idAlternar, !_seleccionados.Contains(idAlternar));
                }
                break;
            case "Enter":
                if (_idEnfocado is { } idAbrir)
                    await AbrirVistaRapidaAsync(idAbrir);
                break;
        }

        StateHasChanged();
    }

    // --- P3-31: filtros guardados ---

    private async Task AplicarFiltroGuardadoAsync(string idTexto)
    {
        if (!Guid.TryParse(idTexto, out var id)) return;

        var filtro = _filtrosGuardados.FirstOrDefault(f => f.Id == id);
        if (filtro is null) return;

        var valores = JsonSerializer.Deserialize<FiltrosTrabajadoresJson>(filtro.ValoresJson);
        if (valores is null) return;

        _busqueda = valores.Busqueda ?? string.Empty;
        _filtroSubcontrataId = IdDesdeUrl(valores.SubcontrataId);
        _filtroEmpresaId = _filtroSubcontrataId.Length > 0 ? string.Empty : IdDesdeUrl(valores.EmpresaId);
        // Un filtro guardado define el conjunto entero: sin estado guardado, el estado se quita. Un valor que
        // ya no es una opción (catálogo cambiado) se ignora, como uno de la URL.
        _estadoFiltro = EstadoDocumentoUi.SeleccionDocumentalValida(valores.Estado, incluirFaltantes: true);
        _filtroCentroId = IdDesdeUrl(valores.CentroId);
        _filtroDelegacionEmpresaId = IdDesdeUrl(valores.DelegacionEmpresaId);
        _filtroOficioId = IdDesdeUrl(valores.OficioId);

        // Los siete filtros del filtro guardado se escriben también en la URL, en una sola navegación.
        // Si solo se aplicaran en memoria, la siguiente navegación dentro de la página haría que
        // OnParametersSetAsync los borrase leyendo una URL sin ellos.
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["estado"] = _estadoFiltro,
            ["empresa"] = _filtroEmpresaId,
            ["subcontrata"] = _filtroSubcontrataId,
            ["centro"] = _filtroCentroId,
            ["delegacion"] = _filtroDelegacionEmpresaId,
            ["oficio"] = _filtroOficioId,
        });
        await RecargarAsync();
    }

    // --- Vista recordada (pieza compartida VistaRecordadaDeListado) ---

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL: lo que recuerda y restaura la vista recordada
    /// (<see cref="VistaRecordadaDeListado"/>), menos la búsqueda libre (<c>q</c>), que es de la vista pero
    /// no se recuerda. Los filtros guardados de esta pantalla son anteriores a la pieza compartida y
    /// conservan su propio JSON, sin el orden de columna.
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "estado", "empresa", "subcontrata", "centro", "delegacion", "oficio", "orden", "agrupar"];

    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// La vista recordada (o la de inicio, al restablecer) define la vista entera: lo que no trae se quita.
    /// Cada valor pasa por la misma validación que el de la URL en <see cref="OnParametersSetAsync"/> (un Id
    /// que no es Guid o un estado que ya no existe se ignoran; con Empresa y subcontrata gana la
    /// subcontrata). La URL se escribe en una sola navegación y se recarga aquí.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _busqueda = vista.GetValueOrDefault("q") ?? string.Empty;
        _estadoFiltro = EstadoDocumentoUi.SeleccionDocumentalValida(vista.GetValueOrDefault("estado"), incluirFaltantes: true);
        _filtroSubcontrataId = IdDesdeUrl(vista.GetValueOrDefault("subcontrata"));
        _filtroEmpresaId = _filtroSubcontrataId.Length > 0 ? string.Empty : IdDesdeUrl(vista.GetValueOrDefault("empresa"));
        _filtroCentroId = IdDesdeUrl(vista.GetValueOrDefault("centro"));
        _filtroDelegacionEmpresaId = IdDesdeUrl(vista.GetValueOrDefault("delegacion"));
        _filtroOficioId = IdDesdeUrl(vista.GetValueOrDefault("oficio"));
        _orden.Leer(vista.GetValueOrDefault("orden"));
        // Una agrupación desconocida se ignora como un estado que ya no existe.
        _agrupar = AgrupacionValida(vista.GetValueOrDefault("agrupar"));
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["estado"] = _estadoFiltro,
            ["empresa"] = _filtroEmpresaId,
            ["subcontrata"] = _filtroSubcontrataId,
            ["centro"] = _filtroCentroId,
            ["delegacion"] = _filtroDelegacionEmpresaId,
            ["oficio"] = _filtroOficioId,
            ["orden"] = _orden.EnUrl,
            ["agrupar"] = Agrupado ? _agrupar : null,
        });

        await RecargarAsync();
    }

    private async Task GuardarFiltroActualAsync()
    {
        if (string.IsNullOrWhiteSpace(_nombreFiltroNuevo) || _guardandoFiltro) return;

        _guardandoFiltro = true;
        _mensajeErrorFiltro = null;

        try
        {
            var valoresJson = JsonSerializer.Serialize(new FiltrosTrabajadoresJson(
                string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
                string.IsNullOrWhiteSpace(_filtroEmpresaId) ? null : _filtroEmpresaId,
                string.IsNullOrWhiteSpace(_filtroSubcontrataId) ? null : _filtroSubcontrataId,
                string.IsNullOrWhiteSpace(_estadoFiltro) ? null : _estadoFiltro,
                string.IsNullOrWhiteSpace(_filtroCentroId) ? null : _filtroCentroId,
                string.IsNullOrWhiteSpace(_filtroDelegacionEmpresaId) ? null : _filtroDelegacionEmpresaId,
                string.IsNullOrWhiteSpace(_filtroOficioId) ? null : _filtroOficioId));

            var resultado = await Mediator.Send(
                new GuardarFiltroCommand(PantallasConFiltrosGuardados.Trabajadores, _nombreFiltroNuevo, valoresJson));

            if (resultado.EsFallido)
            {
                _mensajeErrorFiltro = resultado.Error.Mensaje;
                return;
            }

            _filtrosGuardados = await Mediator.Send(new ObtenerFiltrosGuardadosQuery(PantallasConFiltrosGuardados.Trabajadores));
            _mostrarGuardarFiltro = false;
            _nombreFiltroNuevo = string.Empty;
            ToastService.Mostrar(Textos["ToastFiltroGuardado"], TonoToast.Exito);
        }
        finally
        {
            _guardandoFiltro = false;
        }
    }

    private void PedirEliminarFiltroGuardado(string idTexto) =>
        _filtroGuardadoAEliminar = _filtrosGuardados.FirstOrDefault(f => f.Id.ToString() == idTexto);

    private async Task ConfirmarEliminarFiltroGuardadoAsync()
    {
        if (_eliminandoFiltroGuardado || _filtroGuardadoAEliminar is not { } filtro)
            return;

        _eliminandoFiltroGuardado = true;
        try
        {
            var resultado = await Mediator.Send(new EliminarFiltroGuardadoCommand(filtro.Id));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            // Ya está borrado: se cierra el diálogo y se quita de la lista sin releerla, para que
            // un fallo de la relectura no deje la confirmación abierta sobre un filtro que no existe.
            _filtroGuardadoAEliminar = null;
            _filtrosGuardados = _filtrosGuardados.Where(f => f.Id != filtro.Id).ToList();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["FiltroGuardadoBorrarError"], TonoToast.Error);
        }
        finally
        {
            _eliminandoFiltroGuardado = false;
        }
    }

    /// <summary>El orden de la última carga de la rejilla, para que la exportación de la vista filtrada salga en el mismo.</summary>
    private string? _ordenExportar;
    private bool _descendenteExportar;

    /// <summary>
    /// Los criterios de la exportación de la vista filtrada: los mismos que esta página pasa a la consulta del
    /// listado, con los nombres de parámetro del endpoint de exportación, que los lee igual.
    /// </summary>
    private Dictionary<string, string?> CriteriosExportar => new()
    {
        ["q"] = _busqueda,
        ["estado"] = _estadoFiltro,
        ["empresa"] = _filtroEmpresaId,
        ["subcontrata"] = _filtroSubcontrataId,
        ["centro"] = _filtroCentroId,
        ["delegacion"] = _filtroDelegacionEmpresaId,
        ["oficio"] = _filtroOficioId,
        ["orden"] = _ordenExportar,
        ["desc"] = _descendenteExportar ? "true" : null,
    };
}
