using CaeManager.Web.Components;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Incidencias.Commands.CrearIncidencia;
using CaeManager.Application.Incidencias.Commands.EditarIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencias;
using CaeManager.Application.Incidencias.Commands.MarcarResueltaIncidencia;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidenciaPorId;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidencias;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Incidencias;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Incidencias.Recursos;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.QuickGrid;

namespace CaeManager.Web.Features.Incidencias.Pages;

public partial class Incidencias : CaeManager.Web.Components.PaginaInteractiva
{
    private readonly PaginationState _paginacion = new() { ItemsPerPage = 20 };

    // H2 (Project-Hydra-Negocio/tecnico/docs/ux-audit/02-clientes.md): paginador único en español, ver Clientes.razor.cs.
    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)_paginacion.ItemsPerPage));

    private Task CambiarPaginaAsync(int pagina) => _paginacion.SetCurrentPageIndexAsync(pagina - 1);

    // H5 (Project-Hydra-Negocio/tecnico/docs/ux-audit/05-trabajadores-vehiculos.md): selector de tamaño de página, compartido por PaginadorSimple.razor.
    // Una sola petición: SetCurrentPageIndexAsync ya avisa a QuickGrid aunque la
    // página no cambie, así que refrescar además la rejilla pedía lo mismo dos
    // veces (ver RecargarAsync).
    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _paginacion.ItemsPerPage = tamano;
        return _paginacion.SetCurrentPageIndexAsync(0);
    }

    private QuickGrid<IncidenciaListaDto>? _grid;

    private string _busqueda = string.Empty;
    private string _estadoFiltro = string.Empty;
    private string _tipoFiltro = string.Empty;
    private string _gravedadFiltro = string.Empty;
    private string _centroFiltro = string.Empty;

    /// <summary>Los Centros que ofrece el filtro: los visibles para quien mira (la consulta del selector los acota).</summary>
    private IReadOnlyList<CentroSelectorDto> _centrosDeFiltro = [];
    private Task<bool>? _cargaCentrosDeFiltro;

    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;

    /// <summary>
    /// Número de la carga de la lista en curso. Cada llamada al proveedor lo
    /// incrementa y, tras el <c>await</c>, solo escribe estado si sigue siendo
    /// la última: una respuesta lenta de un filtro anterior no puede pisar el
    /// total, la página ni el error de la consulta vigente. Lo que se protege
    /// son los campos que esta página escribe al lado de las filas —el total
    /// decide qué estado vacío se pinta y qué dice el recuento—; la guarda no
    /// depende de lo que QuickGrid haga con las filas de una carga superada.
    /// </summary>
    private int _generacionCarga;

    /// <summary>
    /// Mismo mecanismo para abrir el formulario: abrir «Editar» en una fila y,
    /// antes de que llegue su detalle, abrirlo en otra — o pulsar «Nueva
    /// incidencia» — no puede acabar con el formulario de la primera a la vista
    /// y guardando sobre ella.
    /// </summary>
    private int _generacionFormulario;

    private IReadOnlyList<CentroSelectorDto> _centrosDisponibles = [];
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];

    private bool _drawerVisible;
    private Guid? _editandoId;
    private bool FaltaCentroAlta => _editandoId is null && _centrosDisponibles.Count == 0;
    // Version del registro tal como se abrio: vuelve en el Command para
    // detectar que otra persona guardo mientras el formulario estaba abierto.
    private Guid _versionEditando;
    private string _centroId = string.Empty;
    private string _centroNombreEnEdicion = string.Empty;
    private bool _centroEliminadoEnEdicion;
    private string _trabajadorId = string.Empty;
    private string _tipo = nameof(TipoIncidencia.Accidente);
    private string _gravedad = nameof(GravedadIncidencia.Leve);
    private string _fechaOcurrencia = string.Empty;
    private string _descripcion = string.Empty;
    private bool _guardando;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    private bool _confirmarEliminarVisible;
    private Guid _idAEliminar;
    private string _centroAEliminar = string.Empty;
    private bool _eliminando;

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
    private List<IncidenciaListaDto> _elementosPagina = [];
    private Guid? _idEnfocado;

    /// <summary>Página, tamaño, búsqueda, filtros y orden de la última carga: ver <see cref="ProveerElementosAsync"/>.</summary>
    private (int, int, string, string, string, string, string, string?, bool)? _claveUltimaCarga;
    private bool _eliminandoLote;
    private bool _confirmarEliminarLoteVisible;

    /// <summary>
    /// Mensaje del conflicto de versión, con el género de «incidencia»
    /// (clave <c>ErrorConflictoVersion</c> de <see cref="TextosIncidencias"/>). El que
    /// trae <see cref="ConcurrenciaOptimista"/> es genérico y en masculino
    /// («mientras lo editabas») para cualquier entidad.
    /// </summary>
    private string MensajeConflictoVersion => Textos["ErrorConflictoVersion"];

    private static TonoBadge GravedadTono(GravedadIncidencia gravedad) => gravedad switch
    {
        GravedadIncidencia.Leve => TonoBadge.Advertencia,
        GravedadIncidencia.Grave => TonoBadge.Peligro,
        GravedadIncidencia.MuyGrave => TonoBadge.Peligro,
        _ => TonoBadge.Neutro
    };

    /// <summary>Código INC-xxxxxxxx para la primera columna: sale de los últimos 8 caracteres del Id (no es un dato guardado).</summary>
    private static string ReferenciaIncidencia(Guid id) => $"INC-{id.ToString("N")[^8..].ToUpperInvariant()}";

    private string ObtenerEtiquetaTipo(TipoIncidencia tipo) => tipo switch
    {
        TipoIncidencia.Accidente => Textos["TipoAccidente"].Value,
        TipoIncidencia.Incumplimiento => Textos["TipoIncumplimiento"].Value,
        _ => tipo.ToString()
    };

    private string ObtenerEtiquetaGravedad(GravedadIncidencia gravedad) => gravedad switch
    {
        GravedadIncidencia.Leve => Textos["GravedadLeve"].Value,
        GravedadIncidencia.Grave => Textos["GravedadGrave"].Value,
        GravedadIncidencia.MuyGrave => Textos["GravedadMuyGrave"].Value,
        _ => gravedad.ToString()
    };

    private GridItemsProvider<IncidenciaListaDto>? _proveedorElementos;

    /// <summary>
    /// Una Incidencia no tiene enum de estado: su estado es <c>Resuelta</c>.
    /// Esto sustituye al antiguo checkbox "Solo sin resolver", que solo dejaba
    /// filtrar en un sentido — no había forma de ver únicamente las resueltas.
    /// </summary>
    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstado =>
    [
        new(Textos["EstadoSinResolver"].Value, TonoBadge.Advertencia, "SinResolver"),
        new(Textos["EstadoResuelta"].Value, TonoBadge.Exito, "Resuelta")
    ];

    /// <summary>
    /// Esqueleto solo cuando no hay nada que enseñar todavía (primera carga, o
    /// recarga tras un cero). Con filas ya pintadas, una recarga las deja a la
    /// vista en vez de parpadear a un esqueleto en cada cambio de página.
    /// </summary>
    private bool MostrarEsqueleto => _cargando && _elementosPagina.Count == 0;

    private bool OcultarTabla => MostrarEsqueleto || (_totalElementos == 0 && !_cargando);

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "estado")]
    public string? EstadoInicial { get; set; }

    /// <summary>La búsqueda viaja en la URL (<c>?q=</c>) para que la vista recordada y los filtros guardados la restauren.</summary>
    [SupplyParameterFromQuery(Name = "q")]
    public string? TerminoBusquedaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "tipo")]
    public string? TipoInicial { get; set; }

    [SupplyParameterFromQuery(Name = "gravedad")]
    public string? GravedadInicial { get; set; }

    [SupplyParameterFromQuery(Name = "centro")]
    public string? CentroInicial { get; set; }

    private IReadOnlyList<OpcionEstado> OpcionesTipo =>
        Enum.GetValues<TipoIncidencia>().Select(t => new OpcionEstado(t.ToString(), ObtenerEtiquetaTipo(t))).ToList();

    private IReadOnlyList<OpcionEstado> OpcionesGravedad =>
        Enum.GetValues<GravedadIncidencia>().Select(g => new OpcionEstado(g.ToString(), ObtenerEtiquetaGravedad(g))).ToList();

    /// <summary>Con el mismo rótulo que el selector del alta: el nombre solo no distingue dos Centros homónimos.</summary>
    private IReadOnlyList<OpcionEstado> OpcionesCentro =>
        _centrosDeFiltro
            .OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new OpcionEstado(c.Id.ToString(), $"{c.Nombre} ({c.ClienteRazonSocial} — {c.EmpresaRazonSocial})"))
            .ToList();

    private string EtiquetaChipTipo => Textos["ChipTipo", OpcionesTipo.First(o => o.Valor == _tipoFiltro).Texto];

    private string EtiquetaChipGravedad => Textos["ChipGravedad", OpcionesGravedad.First(o => o.Valor == _gravedadFiltro).Texto];

    /// <summary>Un Centro de la URL que no está entre los visibles no tiene nombre que enseñar.</summary>
    private string EtiquetaChipCentro =>
        OpcionesCentro.FirstOrDefault(o => o.Valor == _centroFiltro) is { } opcion
            ? Textos["ChipCentro", opcion.Texto]
            : Textos["EtiquetaCentro"];

    /// <summary>El valor de la URL o de una vista guardada solo vale si nombra un miembro del enum.</summary>
    private static string ValorDeEnum<T>(string? valor) where T : struct, Enum =>
        Enum.GetNames<T>().Contains(valor) ? valor! : string.Empty;

    private static string ValorDeId(string? valor) => Guid.TryParse(valor, out var id) ? id.ToString() : string.Empty;

    // Delegado estable — ver Clientes.razor.cs (bucle de recargas de QuickGrid).
    protected override void OnInitialized() => _proveedorElementos = ProveerElementosAsync;

    /// <summary>La URL es la fuente de verdad del filtro (P1-18) — ver el resto de listados.</summary>
    protected override void OnParametersSet()
    {
        var deLaUrl = OpcionesEstado.Any(o => o.Valores.Contains(EstadoInicial)) ? EstadoInicial! : string.Empty;
        if (deLaUrl != _estadoFiltro)
            _estadoFiltro = deLaUrl;

        var busquedaDeLaUrl = TerminoBusquedaInicial ?? string.Empty;
        if (busquedaDeLaUrl != _busqueda)
            _busqueda = busquedaDeLaUrl;

        _tipoFiltro = ValorDeEnum<TipoIncidencia>(TipoInicial);
        _gravedadFiltro = ValorDeEnum<GravedadIncidencia>(GravedadInicial);
        _centroFiltro = ValorDeId(CentroInicial);
    }

    private async Task CambiarTipoFiltroAsync(string valor)
    {
        _tipoFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl("tipo", valor);
        await RecargarAsync();
    }

    private async Task CambiarGravedadFiltroAsync(string valor)
    {
        _gravedadFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl("gravedad", valor);
        await RecargarAsync();
    }

    private async Task CambiarCentroFiltroAsync(string valor)
    {
        _centroFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl("centro", valor);
        await RecargarAsync();
    }

    /// <summary>
    /// Se pide una vez y ANTES de la lista, no en paralelo: comparten el contexto de datos del circuito. Si falla, la lista
    /// carga igual y la siguiente carga lo vuelve a intentar.
    /// </summary>
    private async Task<bool> CargarCentrosDeFiltroAsync()
    {
        try
        {
            _centrosDeFiltro = await Mediator.Send(new ObtenerCentrosParaSelectorQuery());
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task CambiarEstadoAsync(string? valor)
    {
        // La franja admite varios botones marcados («SinResolver,Resuelta»): con los dos, ve todas, como «Todas».
        _estadoFiltro = valor is null || valor.Contains(',') ? string.Empty : valor;
        NavigationManager.ActualizarFiltroEnUrl("estado", _estadoFiltro);
        await RecargarAsync();
    }

    private async ValueTask<GridItemsProviderResult<IncidenciaListaDto>> ProveerElementosAsync(
        GridItemsProviderRequest<IncidenciaListaDto> request)
    {
        var generacion = ++_generacionCarga;
        _cargando = true;
        _errorCarga = false;

        try
        {
            // El olvido va aquí y no dentro de la carga: si fallara sin llegar a ceder, la asignación de abajo lo pisaría.
            var centros = _cargaCentrosDeFiltro ??= CargarCentrosDeFiltroAsync();
            if (!await centros && _cargaCentrosDeFiltro == centros) _cargaCentrosDeFiltro = null;

            var pagina = (request.StartIndex / _paginacion.ItemsPerPage) + 1;

            var (ordenarPor, descendente) = LecturaOrden.Leer(request);

            // La clave de la carga se captura ANTES del await, con los mismos valores que la consulta: leída después, un filtro
            // que cambió mientras llegaba la respuesta la dejaría con la pregunta nueva y las filas de la vieja.
            var clave = (pagina, _paginacion.ItemsPerPage, _busqueda, _estadoFiltro, _tipoFiltro, _gravedadFiltro, _centroFiltro, ordenarPor, descendente);
            if (!clave.Equals(_claveUltimaCarga)) SoltarSeleccionDeLote();

            // La consulta se construye con los filtros de ESTE instante: si
            // cambian mientras llega la respuesta, lo que se descarta es la
            // respuesta, no se reinterpreta con los filtros nuevos.
            var resultado = await Mediator.Send(new ObtenerIncidenciasQuery(
                Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
                SoloSinResolver: false,
                Resuelta: _estadoFiltro switch { "Resuelta" => true, "SinResolver" => false, _ => (bool?)null },
                Pagina: pagina,
                TamanoPagina: _paginacion.ItemsPerPage,
                OrdenarPor: ordenarPor,
                Descendente: descendente,
                Tipo: _tipoFiltro.Length > 0 ? Enum.Parse<TipoIncidencia>(_tipoFiltro) : null,
                Gravedad: _gravedadFiltro.Length > 0 ? Enum.Parse<GravedadIncidencia>(_gravedadFiltro) : null,
                CentroId: _centroFiltro.Length > 0 ? Guid.Parse(_centroFiltro) : null), request.CancellationToken);

            if (generacion != _generacionCarga)
                return GridItemsProviderResult.From(new List<IncidenciaListaDto>(), 0);

            _totalElementos = resultado.TotalElementos;

            var elementos = resultado.Elementos.ToList();

            // QuickGrid vuelve a pedir los datos por su cuenta en el primer re-render tras la primera carga (cambia el total de su
            // paginación): una petición idéntica con las mismas filas no es una lista nueva y no debe quitar la fila enfocada ni
            // la selección de quien ya está usando los atajos. Con otra página, filtro, orden o filas, sí se empieza de cero.
            var mismaLista = clave.Equals(_claveUltimaCarga) && elementos.Select(e => e.Id).SequenceEqual(_elementosPagina.Select(e => e.Id));
            _claveUltimaCarga = clave;
            _elementosPagina = elementos;
            if (!mismaLista)
            {
                SoltarSeleccionDeLote();
                _idEnfocado = null;
            }

            return GridItemsProviderResult.From(elementos, resultado.TotalElementos);
        }
        catch (Exception)
        {
            // Una carga ya superada que falla (o que QuickGrid canceló) no es
            // un error de la lista que se está mirando.
            if (generacion == _generacionCarga)
            {
                _errorCarga = true;
                OlvidarListaFallida();
            }
            return GridItemsProviderResult.From(new List<IncidenciaListaDto>(), 0);
        }
        finally
        {
            if (generacion == _generacionCarga)
                _cargando = false;
            StateHasChanged();
        }
    }

    // ---- Filtros guardados y vista recordada (piezas compartidas FiltrosGuardadosDeListado y VistaRecordadaDeListado) ----

    private const string PantallaDeFiltrosGuardados =
        CaeManager.Application.Configuracion.Commands.GuardarFiltro.PantallasConFiltrosGuardados.Incidencias;

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL: lo que guarda y aplica un filtro guardado, y lo que
    /// recuerda la vista recordada, junto con la búsqueda libre (<c>q</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "estado", "tipo", "gravedad", "centro"];

    private readonly ConexionFiltrosGuardados _filtrosGuardados = new();
    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// Un filtro guardado define la vista entera: lo que no trae se quita. El estado pasa por la misma
    /// validación que el de la URL (<see cref="OnParametersSet"/>) y la URL se escribe en una sola navegación.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _busqueda = vista.GetValueOrDefault("q") ?? string.Empty;
        var estado = vista.GetValueOrDefault("estado");
        _estadoFiltro = OpcionesEstado.Any(o => o.Valores.Contains(estado)) ? estado! : string.Empty;
        _tipoFiltro = ValorDeEnum<TipoIncidencia>(vista.GetValueOrDefault("tipo"));
        _gravedadFiltro = ValorDeEnum<GravedadIncidencia>(vista.GetValueOrDefault("gravedad"));
        _centroFiltro = ValorDeId(vista.GetValueOrDefault("centro"));
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["estado"] = _estadoFiltro,
            ["tipo"] = _tipoFiltro,
            ["gravedad"] = _gravedadFiltro,
            ["centro"] = _centroFiltro,
        });
        await RecargarAsync();
    }

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await RecargarAsync();
    }

    /// <summary>
    /// Los filtros de la barra. Separa "todavía no hay incidencias" de
    /// "ninguna con estos filtros": con "Sin resolver" puesto, la primera
    /// frase hace creer que nunca ha pasado nada en ningún centro.
    /// </summary>
    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || _tipoFiltro.Length > 0 || _gravedadFiltro.Length > 0 || _centroFiltro.Length > 0;

    /// <summary>
    /// Quita todos los filtros en una sola recarga. Viven además en la
    /// URL y se limpian allí: <see cref="OnParametersSet"/> re-sincroniza desde
    /// ella en cada navegación dentro de la página.
    /// </summary>
    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _tipoFiltro = string.Empty;
        _gravedadFiltro = string.Empty;
        _centroFiltro = string.Empty;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = null,
            ["estado"] = null,
            ["tipo"] = null,
            ["gravedad"] = null,
            ["centro"] = null,
        });
        await RecargarAsync();
    }

    /// <summary>
    /// Vuelve a la página 1 y pide la lista UNA vez.
    /// <see cref="PaginationState.SetCurrentPageIndexAsync"/> no lleva guarda de
    /// igualdad: avisa a QuickGrid cambie o no la página, y QuickGrid recarga al
    /// recibir el aviso. Llamar además a <c>RefreshDataAsync</c> pedía dos veces
    /// lo mismo. Ver <c>Clientes.razor.cs</c> para el detalle del componente.
    /// El error tiene su propio camino en <see cref="ReintentarAsync"/>.
    /// </summary>
    private async Task RecargarAsync()
    {
        if (_grid is not null && _paginacion.CurrentPageIndex == 0)
            await _grid.RefreshDataAsync();
        else
            await _paginacion.SetCurrentPageIndexAsync(0);

        StateHasChanged();
    }

    /// <summary>
    /// Con el error a la vista la tabla no está en el árbol: su QuickGrid se
    /// desmontó y refrescar la referencia vieja no garantiza nada. Se vuelve a
    /// montar una tabla nueva, que hace su propia primera carga.
    /// </summary>
    private async Task ReintentarAsync()
    {
        _errorCarga = false;
        _cargando = true;
        _elementosPagina = [];
        await _paginacion.SetCurrentPageIndexAsync(0);
        StateHasChanged();
    }

    private async Task AbrirCrearAsync()
    {
        var generacion = ++_generacionFormulario;

        IReadOnlyList<CentroSelectorDto> centros;
        IReadOnlyList<TrabajadorSelectorDto> trabajadores;
        try
        {
            centros = await Mediator.Send(new ObtenerCentrosParaSelectorQuery());
            trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.BaseGeneralDelTenant));
        }
        catch (Exception)
        {
            if (generacion == _generacionFormulario)
                ToastService.Mostrar(ComunesListados["AltaErrorOpciones"], TonoToast.Error);
            return;
        }
        if (generacion != _generacionFormulario) return;

        _centrosDisponibles = centros;
        _trabajadoresDisponibles = trabajadores;
        _editandoId = null;
        _centroId = string.Empty;
        _centroNombreEnEdicion = string.Empty;
        _centroEliminadoEnEdicion = false;
        _trabajadorId = string.Empty;
        _tipo = nameof(TipoIncidencia.Accidente);
        _gravedad = nameof(GravedadIncidencia.Leve);
        _fechaOcurrencia = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _descripcion = string.Empty;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _guardando = false;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    private async Task AbrirEditarAsync(Guid id)
    {
        var generacion = ++_generacionFormulario;

        var trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.BaseGeneralDelTenant));
        var incidencia = await Mediator.Send(new ObtenerIncidenciaPorIdQuery(id));
        if (generacion != _generacionFormulario) return;

        if (incidencia is null)
        {
            ToastService.Mostrar(Textos["ToastNoEncontrada"], TonoToast.Error);
            await RecargarAsync();
            return;
        }

        _trabajadoresDisponibles = trabajadores;
        _editandoId = incidencia.Id;
        _versionEditando = incidencia.Version;
        _centroId = incidencia.CentroId.ToString();
        _centroNombreEnEdicion = incidencia.CentroNombre;
        _centroEliminadoEnEdicion = incidencia.CentroEliminado;
        _trabajadorId = incidencia.TrabajadorId?.ToString() ?? string.Empty;
        _tipo = incidencia.Tipo.ToString();
        _gravedad = incidencia.Gravedad.ToString();
        _fechaOcurrencia = incidencia.FechaOcurrencia.ToString("yyyy-MM-dd");
        _descripcion = incidencia.Descripcion;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _guardando = false;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// P1-E2b: único punto de verdad de «hay cambios» en la página: el drawer de alta y
    /// edición de Incidencia comparado con cómo se abrió (la fecha de hoy del alta o los
    /// datos cargados de la edición no son cambios). Lo lee DrawerFormulario, que lleva dentro
    /// el guardián de cerrar y de navegar; cerrado (también tras guardar) nunca hay nada que perder.
    /// </summary>
    private bool HayCambiosSinGuardar => _drawerVisible && _instantanea.Difiere(ValoresFormulario());

    private object?[] ValoresFormulario() => [_centroId, _trabajadorId, _tipo, _gravedad, _fechaOcurrencia, _descripcion];

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        if (!visible)
            _generacionFormulario++;
        return Task.CompletedTask;
    }

    private string MensajeDeFallo(Error error) =>
        error.Codigo == ConcurrenciaOptimista.CodigoConflicto ? MensajeConflictoVersion : error.Mensaje;

    private async Task GuardarAsync()
    {
        var generacionFormulario = _generacionFormulario;
        var editandoId = _editandoId;
        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            if (!DateOnly.TryParse(_fechaOcurrencia, out var fechaOcurrencia))
            {
                _mensajeErrorFormulario = Textos["ErrorFechaInvalida"];
                return;
            }

            if (!Enum.TryParse<TipoIncidencia>(_tipo, out var tipo))
            {
                _mensajeErrorFormulario = Textos["ErrorTipoInvalido"];
                return;
            }

            if (!Enum.TryParse<GravedadIncidencia>(_gravedad, out var gravedad))
            {
                _mensajeErrorFormulario = Textos["ErrorGravedadInvalida"];
                return;
            }

            var trabajadorId = Guid.TryParse(_trabajadorId, out var tId) ? tId : (Guid?)null;
            string? mensajeError;

            if (editandoId is null)
            {
                if (!Guid.TryParse(_centroId, out var centroId))
                {
                    _mensajeErrorFormulario = Textos["ErrorSeleccionaCentro"];
                    return;
                }

                var resultado = await Mediator.Send(new CrearIncidenciaCommand(centroId, trabajadorId, tipo, gravedad, fechaOcurrencia, _descripcion));
                mensajeError = resultado.EsFallido ? MensajeDeFallo(resultado.Error) : null;
            }
            else
            {
                var resultado = await Mediator.Send(new EditarIncidenciaCommand(editandoId.Value, trabajadorId, tipo, gravedad, fechaOcurrencia, _descripcion, _versionEditando));
                mensajeError = resultado.EsFallido ? MensajeDeFallo(resultado.Error) : null;
            }

            if (mensajeError is not null)
            {
                if (generacionFormulario == _generacionFormulario)
                    _mensajeErrorFormulario = mensajeError;
                return;
            }

            ToastService.Mostrar(
                editandoId is null ? Textos["ToastCreada"].Value : Textos["ToastActualizada"].Value,
                TonoToast.Exito);

            if (generacionFormulario == _generacionFormulario)
                _drawerVisible = false;
            await RecargarAsync();
        }
        catch (ValidationException ex)
        {
            if (generacionFormulario == _generacionFormulario)
            {
                _erroresCampo = ex.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
            }
        }
        catch (Exception)
        {
            if (generacionFormulario == _generacionFormulario)
                _mensajeErrorFormulario = Textos["ErrorGuardar"];
        }
        finally
        {
            if (generacionFormulario == _generacionFormulario)
                _guardando = false;
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);

    private async Task CambiarResueltaAsync(Guid id, bool resuelta, bool ofrecerDeshacer = true)
    {
        try
        {
            var resultado = await Mediator.Send(new MarcarResueltaIncidenciaCommand(id, resuelta));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
            }
            else
            {
                // Maqueta «Flujos 10 Incidencias y Gestiones»: resolver y reabrir ofrecen Deshacer (la acción contraria).
                // El propio Deshacer no encadena otro aviso con Deshacer.
                var aviso = resuelta ? Textos["ToastMarcadaResuelta"].Value : Textos["ToastReabierta"].Value;
                if (ofrecerDeshacer)
                    ToastService.Mostrar(aviso, TonoToast.Exito, Textos["ToastAccionDeshacer"].Value,
                        () => CambiarResueltaAsync(id, !resuelta, ofrecerDeshacer: false));
                else
                    ToastService.Mostrar(aviso, TonoToast.Exito);
                await RecargarAsync();
            }
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorActualizarEstado"], TonoToast.Error);
        }
    }

    private void AbrirEliminar(Guid id, string centroNombre)
    {
        _idAEliminar = id;
        _centroAEliminar = centroNombre;
        _confirmarEliminarVisible = true;
    }

    private async Task ConfirmarEliminarAsync()
    {
        _eliminando = true;

        try
        {
            var resultado = await Mediator.Send(new EliminarIncidenciaCommand(_idAEliminar));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
            }
            else
            {
                ToastService.Mostrar(Textos["ToastEliminada"], TonoToast.Exito);
                _confirmarEliminarVisible = false;
                await RecargarAsync();
            }
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorEliminar"], TonoToast.Error);
        }
        finally
        {
            _eliminando = false;
        }
    }

    private bool TodosSeleccionados =>
        _elementosPagina.Count > 0 && _elementosPagina.All(e => _seleccionados.Contains(e.Id));

    private void AlternarSeleccionTodos(bool marcar)
    {
        if (marcar)
            foreach (var elemento in _elementosPagina) _seleccionados.Add(elemento.Id);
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
            var resultado = await Mediator.Send(new EliminarIncidenciasCommand(_seleccionados.ToList()));
            var dto = resultado.Valor;

            ToastService.Mostrar(
                dto.Errores.Count == 0
                    ? Textos["ToastLoteEliminadas", dto.Eliminados].Value
                    : Textos["ToastLoteEliminadasConErrores", dto.Eliminados, dto.Errores.Count, string.Join(" ", dto.Errores)].Value,
                dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            _seleccionados.Clear();
            _confirmarEliminarLoteVisible = false;
            await RecargarAsync();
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

    private string ObtenerClaseFila(IncidenciaListaDto item) => item.Id == _idEnfocado ? "fila-enfocada" : "";

    private async Task ManejarAtajoAsync(string tecla)
    {
        if (_elementosPagina.Count == 0) return;

        switch (tecla)
        {
            case "j":
                {
                    var indiceActual = _idEnfocado is null ? -1 : _elementosPagina.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = _elementosPagina[Math.Min(indiceActual + 1, _elementosPagina.Count - 1)].Id;
                    break;
                }
            case "k":
                {
                    var indiceActual = _idEnfocado is null ? 0 : _elementosPagina.FindIndex(e => e.Id == _idEnfocado);
                    _idEnfocado = _elementosPagina[Math.Max(indiceActual - 1, 0)].Id;
                    break;
                }
            case "x":
                if (_cargando || _errorCarga) break; // no hay una lista vigente a la vista sobre la que marcar
                if (_idEnfocado is { } idAlternar)
                {
                    // Marcar con los checkboxes ocultos dejaba una selección
                    // invisible —con «Eliminar seleccionados» a la vista— sobre
                    // filas que no se ven marcadas: la trampa que
                    // AlternarSeleccionMultiple evita al apagarse.
                    _seleccionMultiple = true;
                    AlternarSeleccion(idAlternar, !_seleccionados.Contains(idAlternar));
                }
                break;
            case "Enter":
                if (_idEnfocado is { } idAbrir)
                {
                    var elemento = _elementosPagina.FirstOrDefault(e => e.Id == idAbrir);
                    if (elemento is { CentroEliminado: false })
                        await WorkspaceService.AbrirAsync(EntidadWorkspace.Centro, elemento.CentroId, elemento.CentroNombre, "informacion");
                }
                break;
        }

        StateHasChanged();
    }
}
