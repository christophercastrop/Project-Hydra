using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresas;
using CaeManager.Application.Empresas.Commands.RestaurarEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Common;
using CaeManager.Web.Components.Layout;
using CaeManager.Application.Tenants.Queries.UsaRotulosPrimeraPersona;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Recursos;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Empresas.Pages;

public partial class Empresas : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>Quien mira no alcanza nada en este Tenant (<see cref="CaeManager.Web.Features.IncorporacionCartera.Components.VacioSegunAlcance"/>):
    /// sin «+ Nuevo» en cabecera, para no duplicar lo que quizá ya existe fuera de su cartera.</summary>
    private bool _alcanceCero;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>Falso para el rol Cliente (usuario de portal): no se le ofrece el filtro ni la agrupación por Cliente.</summary>
    private bool _operaDesdeGestion = true;

    /// <summary>
    /// El rol de quien mira puede escribir: las incidencias del motivo y de la fila desplegada son botones
    /// que abren su corrección. Mismo criterio que el listado de Vehículos. No es la autorización: quién
    /// puede guardar lo decide el comando.
    /// </summary>
    private bool _puedeEscribir;

    // QuickGrid no soporta filas expandibles (Centro 360, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md
    // § 0.11 — migra /empresas al mismo patrón de Centros.razor § 0.1): cada
    // Empresa es una tarjeta con acordeón de Centros con actividad, así que
    // la paginación se gestiona a mano en vez de con QuickGrid+Paginator.
    private const int TamanoPaginaMinimo = 20;
    private int _tamanoPagina = TamanoPaginaMinimo;

    private string _busqueda = string.Empty;
    private string _estadoFiltro = string.Empty;

    /// <summary>
    /// Filtro «Cliente»: solo las Empresas que prestan servicio a ese Cliente empresarial dentro del alcance de
    /// gestión de quien mira (<see cref="ObtenerEmpresasQuery.ClienteEmpresarialId"/>). Viaja en la URL como «cliente».
    /// </summary>
    private Guid? _clienteFiltro;

    /// <summary>Agrupar «Por Cliente» (<see cref="ObtenerEmpresasQuery.ConClientePrincipal"/>). Viaja en la URL como «agrupar=cliente».</summary>
    private bool _agruparPorCliente;

    /// <summary>
    /// Los Clientes entre los que elegir en el filtro: los de su alcance de lectura (la misma consulta del
    /// selector del alta). Vacía = la pantalla no ofrece ni el filtro ni la agrupación.
    /// </summary>
    private IReadOnlyList<ClienteSelectorDto> _clientesFiltro = [];
    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;

    /// <summary>Filas por estado para la franja, sin el filtro de estado aplicado. <c>null</c> hasta la primera carga.</summary>
    private IReadOnlyDictionary<string, int>? _recuentosPorEstado;
    private int _pagina = 1;

    /// <summary>
    /// Número de la última carga de la lista. Cada carga captura el suyo ANTES
    /// del <c>await</c> y, al volver, solo escribe estado si sigue siendo la
    /// vigente: si mientras tanto cambió un filtro, la página o el tamaño, su
    /// respuesta es de otra pregunta. Sin esto, una respuesta lenta del filtro
    /// anterior pisaba las filas, el total y el estado vacío del nuevo.
    /// </summary>
    private int _cargaVigente;

    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)TamanoPedido));

    private IReadOnlyList<ClienteSelectorDto> _clientesDisponibles = [];
    private IReadOnlyList<ElementoSeleccionable> _clientesDisponiblesSelector => _clientesDisponibles
        .Select(c => new ElementoSeleccionable(c.Id, c.RazonSocial))
        .ToList();

    private bool _drawerVisible;
    private string _razonSocial = string.Empty;
    private string _cif = string.Empty;
    private string _cnae = string.Empty;
    private string _convenioAplicable = string.Empty;
    private bool _esActividadAnexoI;
    private HashSet<Guid> _clienteIdsSeleccionados = [];
    private bool _guardando;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    // Un clic en la fila, su nombre o Enter sobre la fila enfocada abren la vista rápida: el
    // panel de 520 px del Context Workspace, el mismo que abren los botones 360 del resto de
    // pantallas. A la página Empresa 360 (/empresas/{id}) se va con el icono 360 de la fila.
    private Task AbrirVistaRapidaAsync(Guid id) =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Empresa, id, NombreDe(id), "informacion");

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición (el lápiz de la cabecera
    /// del panel). Si el rol no puede escribir, el panel se abre y se queda en lectura.
    /// </summary>
    private Task AbrirVistaRapidaEnEdicionAsync(Guid id) =>
        WorkspaceService.AbrirEnEdicionAsync(EntidadWorkspace.Empresa, id, NombreDe(id));

    // La Empresa del panel puede no estar en la página (el filtro la dejó fuera): su nombre
    // es entonces el del frame abierto.
    private string NombreDe(Guid id) =>
        _elementosPagina.FirstOrDefault(e => e.Id == id)?.RazonSocial
        ?? (WorkspaceService.FrameActual is { } frame && frame.EntidadId == id ? frame.TituloVisible : string.Empty);

    /// <summary>Empresa cuyo panel está abierto arriba de la pila del Context Workspace, si la hay.</summary>
    private Guid? EmpresaEnVistaPrevia =>
        WorkspaceService.FrameActual is { Tipo: EntidadWorkspace.Empresa } frame ? frame.EntidadId : null;

    private void AlCambiarWorkspace() => InvokeAsync(StateHasChanged);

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
        var carga = _cargaVigente;
        return _accionDeSeleccion?.AbrirAsync(_seleccionados, () => EsVigente(carga)) ?? Task.CompletedTask;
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

    /// <summary>
    /// Qué filas tienen el acordeón de documentos pendientes abierto — la expansión la
    /// lleva la página, no un estado interno por fila, para que
    /// "Expandir/Colapsar todos" pueda decidirlo desde fuera (§ 0.9). Lo que enseña el
    /// acordeón ya viene en la fila (<see cref="EmpresaListaDto.Incidencias"/>): abrirlo no cuesta consulta.
    /// </summary>
    private readonly HashSet<Guid> _expandidos = [];

    /// <summary>Filas desplegadas a las que se pidió «Ver los N restantes»: el resto enseña solo los primeros documentos.</summary>
    private readonly HashSet<Guid> _incidenciasCompletas = [];

    private List<EmpresaListaDto> _elementosPagina = [];
    private Guid? _idEnfocado;
    private bool _eliminandoLote;
    private bool _leyendoEfectoBaja;
    private bool _confirmarEliminarLoteVisible;

    // DDL-072: "Mi empresa" en perfil Cliente Directo, "Empresas" en perfil
    // Consultora — mismo mecanismo que el enlace «empresas» de CatalogoMenuLateral.
    private string _tituloPagina = "Empresas";

    [SupplyParameterFromQuery(Name = "q")]
    public string? TerminoBusquedaInicial { get; set; }

    /// <summary>
    /// Filtro de estado documental (ver ICalculoEstadoDocumentalService) — esta
    /// entidad no tiene estado propio en el modelo, se deriva de sus Documentos.
    /// </summary>
    [SupplyParameterFromQuery(Name = "estado")]
    public string? EstadoInicial { get; set; }

    /// <summary>Filtro «Cliente» de la URL (<c>?cliente=</c>): solo vale un Cliente de <see cref="_clientesFiltro"/>.</summary>
    [SupplyParameterFromQuery(Name = "cliente")]
    public string? ClienteFiltroInicial { get; set; }

    /// <summary>Agrupación de la URL (<c>?agrupar=cliente</c>).</summary>
    [SupplyParameterFromQuery(Name = "agrupar")]
    public string? AgruparInicial { get; set; }

    /// <summary>Estado 4a del mockup del selector: hay que elegir una empresa de la cartera antes de ver la lista.</summary>
    private bool _sinEmpresaSeleccionada;

    /// <summary>La empresa activa aún no se ha resuelto: se pinta una carga en vez de la lista.</summary>
    private bool _resolviendoEmpresa = true;

    [Inject] private IStringLocalizer<TextosComunes> Comunes { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IValidator<CrearEmpresaCommand> ValidadorCrear { get; set; } = default!;

    /// <summary>
    /// Acción pedida por URL: <c>crear</c> (palette "Crear empresa «nombre»",
    /// P3-31, y el atajo global «n») abre el Drawer de alta. Ver
    /// <see cref="OnParametersSetAsync"/>.
    /// </summary>
    [SupplyParameterFromQuery] public string? Accion { get; set; }
    [SupplyParameterFromQuery] public string? Nombre { get; set; }

    /// <summary>
    /// Última <see cref="Accion"/> ya atendida. La acción se ejecuta al CAMBIAR,
    /// no en cada pasada de parámetros: la URL la conserva mientras se trabaja
    /// (cada filtro que se escribe en la URL preserva los demás parámetros), y
    /// atenderla en cada pasada reabriría el Drawer al teclear en el buscador
    /// después de cerrarlo.
    /// </summary>
    private string? _accionAtendida;

    /// <summary>
    /// Encadenado desde "Continuar con la empresa" en /clientes (Fase A2): el
    /// Cliente recién creado llega premarcado en el selector, para no tener
    /// que volver a buscarlo.
    /// </summary>
    [SupplyParameterFromQuery] public Guid? ClienteId { get; set; }

    /// <summary>
    /// Escucha los cambios del estado materializado de los Tenants leídos (diseño § 13.11) y relee la misma pregunta con
    /// el refresco que conserva la selección, las filas desplegadas y la fila enfocada.
    /// </summary>
    private CaeManager.Web.Components.RepintadoPorCambioDeEstado? _repintado;

    /// <summary>
    /// Llegó un aviso con una carga en vuelo, que puede haber leído antes del cambio: al terminar se relee una vez más.
    /// </summary>
    private bool _releerTrasCarga;

    /// <summary>
    /// Un aviso de cambio de estado: se relee la pregunta que hay en pantalla sin el esqueleto de carga, conservando la
    /// selección, las filas desplegadas y la fila enfocada. Sin Empresa elegida (o aún resolviéndola) no hay lista que
    /// releer; con una carga en vuelo se apunta y se relee al terminarla.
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
        await CargarAsync(silenciosa: true);
    }

    protected override async Task OnInitializedAsync()
    {
        _repintado ??= EscucharCambiosDeEstado(RepintarPorCambioDeEstadoAsync);
        // La marca de fila sigue al panel del Context Workspace, que se abre y
        // se cierra fuera de esta página.
        WorkspaceService.OnCambio += AlCambiarWorkspace;
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;

        if (EstadoAutenticacion is not null)
        {
            var usuario = (await EstadoAutenticacion).User;
            if (_desechado) return;
            _puedeEscribir = Roles.ConEscrituraCsv.Split(',').Any(usuario.IsInRole);
            _operaDesdeGestion = !usuario.IsInRole(Roles.Cliente);
        }

        // Hasta resolver la empresa activa no se monta la lista ni sus acciones: con la consulta en
        // vuelo el render saldría con «hay empresa» y lanzaría la carga del Tenant de origen.
        try
        {
            var contexto = await ContextoEmpresaActiva.ResolverAsync(Mediator, TenantActual, _ciclo.Token);
            _sinEmpresaSeleccionada = contexto.SinSeleccion;

            // La página se retiró mientras se resolvía la empresa: nada más que pedir.
            if (_desechado)
                return;

            // Misma fuente que el enlace del menú lateral (DDL-072, decisión 2026-09-28): primera persona
            // solo para quien es del Tenant propietario en perfil Cliente Directo.
            var primeraPersona = await Mediator.Send(new UsaRotulosPrimeraPersonaQuery());
            _tituloPagina = primeraPersona ? "Mi empresa" : "Empresas";

            // Sin empresa elegida no se piden los datos de la organización de origen.
            if (_sinEmpresaSeleccionada)
                return;

            // Solo un selector cargado permite descartar un Cliente empresarial desconocido.
            await CargarClientesDelFiltroAsync();
        }
        finally
        {
            // Hasta leer el selector tampoco se ofrece la exportación de una vista sin filtrar.
            _resolviendoEmpresa = false;
        }

        // La URL pudo cambiar mientras se resolvían la Empresa y el selector.
        // La primera consulta y la exportación deben usar la misma vista completa.
        _busqueda = TerminoBusquedaInicial ?? string.Empty;
        _estadoFiltro = EstadoDesdeUrl();
        _clienteFiltro = ClienteDesdeUrl();
        _agruparPorCliente = AgruparDesdeUrl();
        if (FiltroPendiente)
        {
            _errorCarga = true;
            _cargando = false;
        }
        else
            await CargarAsync();
    }

    /// <summary>
    /// Se re-ejecuta en cada navegación dentro de la propia página (recargar,
    /// compartir la URL, volver atrás) — no solo en el primer render — para
    /// que el filtro de la URL sea la fuente de verdad, no solo su semilla
    /// inicial (P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
    ///
    /// <para>
    /// Un cambio que inicia la propia página (escribir en el buscador, elegir
    /// un estado, quitar un filtro) fija el campo ANTES de escribir la URL, así
    /// que al llegar aquí ya coincide y no se lanza una segunda consulta.
    /// </para>
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        if (_resolviendoEmpresa || _sinEmpresaSeleccionada)
            return;

        var deLaUrl = TerminoBusquedaInicial ?? string.Empty;
        var estadoDeLaUrl = EstadoDesdeUrl();
        var clienteDeLaUrl = ClienteDesdeUrl();
        var agruparDeLaUrl = AgruparDesdeUrl();

        if (deLaUrl != _busqueda || estadoDeLaUrl != _estadoFiltro
            || clienteDeLaUrl != _clienteFiltro || agruparDeLaUrl != _agruparPorCliente)
        {
            _busqueda = deLaUrl;
            _estadoFiltro = estadoDeLaUrl;
            _clienteFiltro = clienteDeLaUrl;
            _agruparPorCliente = agruparDeLaUrl;
            await CargarAsync(resetPagina: true);
        }

        // Aquí y no en OnInitializedAsync: ese solo corre al montar, y el atajo
        // global «n» navega a /empresas?accion=crear estando YA en /empresas,
        // sin recrear el componente. Antes «n» cambiaba la URL sin abrir nada.
        if (Accion != _accionAtendida)
        {
            _accionAtendida = Accion;
            if (Accion == "crear")
                await AbrirCrearDesdeUrlAsync();
        }
    }

    private string EstadoDesdeUrl() => EstadoDocumentoUi.SeleccionDocumentalValida(EstadoInicial, incluirFaltantes: true);

    private Guid? ClienteDesdeUrl() => ClienteDelFiltro(ClienteFiltroInicial);

    private Guid? ClienteDelFiltro(string? valor) =>
        Guid.TryParse(valor, out var id) && (_falloSelector || _clientesFiltro.Any(c => c.Id == id)) ? id : null;

    private bool AgruparDesdeUrl() =>
        (_clientesFiltro.Count > 0 || FiltroPendiente) && string.Equals(AgruparInicial, ValorAgruparPorCliente, StringComparison.OrdinalIgnoreCase);

    private const string ValorAgruparPorCliente = "cliente";

    // Un fallo no equivale a una lectura correcta sin opciones. Hasta validar el
    // criterio se conserva en la URL y en la descarga filtrada, y se permite quitarlo.
    private bool _falloSelector;
    private bool FiltroPendiente => _falloSelector && _clienteFiltro is not null;

    private async Task CargarClientesDelFiltroAsync()
    {
        var carga = _cargaVigente;
        // Solo quien opera desde el lado de gestión CAE: a un usuario de portal (rol Cliente) el servidor le
        // devuelve siempre «ninguna Empresa» por Cliente, así que ofrecerle el filtro sería prometer lo que no hay
        // (REC-153). Misma frontera que IAlcanceDatosService.OperaDesdeElLadoDeGestionAsync, leída del principal
        // como el resto de la página (el rol efectivo consulta el DbContext y esto corre en paralelo con el layout).
        if (!_operaDesdeGestion)
        {
            _clientesFiltro = [];
            return;
        }

        try
        {
            var clientes = await Mediator.Send(new ObtenerClientesParaSelectorQuery(), _ciclo.Token);
            if (!EsVigente(carga) || (FiltroPendiente && !clientes.Any(x => x.Id == _clienteFiltro)))
                return;

            _clientesFiltro = clientes;
            _falloSelector = false;
        }
        catch (Exception) when (!_desechado)
        {
            if (carga == _cargaVigente) _falloSelector = true;
        }
    }

    private async Task AbrirCrearDesdeUrlAsync()
    {
        await AbrirCrear();
        if (!string.IsNullOrWhiteSpace(Nombre))
            _razonSocial = Nombre;
        if (ClienteId is not null && _clientesDisponibles.Any(c => c.Id == ClienteId))
            _clienteIdsSeleccionados = [ClienteId.Value];
        // Lo que trae la URL lo puso la pantalla que abre, no quien edita.
        FijarInstantaneaFormulario();
    }

    /// <summary>
    /// Al cerrar lo que abrió una acción por URL se quita esa acción de la
    /// URL: si no, volver a pulsar «n» navegaría a la misma URL, la acción no
    /// cambiaría y no se abriría nada.
    /// </summary>
    private void QuitarAccionDeLaUrl()
    {
        if (!string.IsNullOrEmpty(Accion))
            NavigationManager.ActualizarFiltroEnUrl("accion", null);
    }

    /// <summary>
    /// Se cancela al salir de la página: las consultas en curso dejan de
    /// trabajar para nadie y ninguna respuesta tardía repinta un componente
    /// ya retirado. Mismo patrón que DeteccionTrabajadores.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    // ── La fila se refresca tras guardar en la vista rápida ─────────────────────────────────────
    // El panel vive en MainLayout y guarda sin pasar por esta página: avisa por
    // ContextWorkspaceService.OnEntidadGuardada. Se vuelve a pedir SOLO esa fila y se sustituye
    // en sitio (mismo criterio que Centros.RefrescarCentroAsync): filtros, orden, página,
    // selección, acordeones, fila enfocada y desplazamiento no se tocan, y la fila permanece
    // aunque el cambio la saque del filtro activo, hasta la siguiente carga.
    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo == EntidadWorkspace.Empresa)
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
            // pasaría de «Sin incidencias» a «Sin documentos» al refrescarla.
            // Y pide el desglose, como la carga de página: la fila pinta el motivo de su estado.
            var resultado = await Mediator.Send(
                new ObtenerEmpresasQuery(
                    Busqueda: null, ConRecuentosPorEstado: true, EmpresaId: id, ConDesgloseDocumental: true,
                    ClienteEmpresarialId: _clienteFiltro, ConClientePrincipal: _agruparPorCliente),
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
        WorkspaceService.OnCambio -= AlCambiarWorkspace;
        WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;
        _repintado?.Dispose();
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    /// <summary>La respuesta es de la pregunta vigente y la página sigue viva.</summary>
    private bool EsVigente(int carga) => !_desechado && carga == _cargaVigente;

    /// <summary>La consulta de la última carga de la lista: la pregunta que hay en pantalla.</summary>
    private ObtenerEmpresasQuery? _ultimaConsulta;

    /// <summary>
    /// Si la siguiente carga hace esta misma pregunta (mismos filtros, página y tamaño), conserva la
    /// selección, las filas desplegadas y la fila enfocada en vez de limpiarlas. La fija
    /// <see cref="RefrescarTrasCorreccionAsync"/> y vale solo para ese refresco: toda carga la suelta al
    /// leerla, repita o no la pregunta. Mismo patrón que <c>Vehiculos.razor.cs</c>; aquí se suelta al
    /// leerla porque esta lista no usa QuickGrid, que es quien allí repite la petición por su cuenta.
    /// </summary>
    private ObtenerEmpresasQuery? _consultaQueConservaSeleccion;

    /// <param name="silenciosa">
    /// El repintado por un cambio de estado: sin esqueleto de carga, y si falla la lista que ya se veía se queda (el fallo
    /// sube a <see cref="CaeManager.Web.Components.RepintadoPorCambioDeEstado"/>, que lo registra) en vez del estado de error.
    /// </param>
    private async Task CargarAsync(bool resetPagina = false, bool silenciosa = false)
    {
        if (resetPagina)
            _pagina = 1;

        if (_desechado)
            return;

        var carga = ++_cargaVigente;
        if (FiltroPendiente)
        {
            await CargarClientesDelFiltroAsync();
            if (!EsVigente(carga)) return;
            if (FiltroPendiente)
            {
                _errorCarga = true;
                _cargando = false;
                OlvidarListaFallida();
                return;
            }
        }

        // La consulta captura todos los criterios antes de pedir la lista.
        var consulta = new ObtenerEmpresasQuery(
            Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
            Pagina: _pagina,
            TamanoPagina: TamanoPedido,
            EstadoDocumental: string.IsNullOrWhiteSpace(_estadoFiltro) ? null : _estadoFiltro,
            ConRecuentosPorEstado: true,
            // Esta página pinta el motivo del estado: es quien pide el desglose.
            ConDesgloseDocumental: true,
            ClienteEmpresarialId: _clienteFiltro,
            // Agrupar es ordenar por el Cliente principal y pedir su nombre para el título del grupo.
            OrdenarPor: _agruparPorCliente ? nameof(EmpresaListaDto.ClientePrincipal) : null,
            ConClientePrincipal: _agruparPorCliente);

        // La misma pregunta que la carga anterior, pedida por el refresco tras corregir una incidencia,
        // conserva la selección, las filas desplegadas y la fila enfocada; cualquier otra carga las limpia.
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
            var resultado = await Mediator.Send(consulta, _ciclo.Token);
            if (!EsVigente(carga))
                return;

            _errorCarga = false;
            _totalElementos = resultado.TotalElementos;
            _recuentosPorEstado = resultado.RecuentosPorEstado;
            _elementosPagina = resultado.Elementos.ToList();
            if (conservarSeleccion)
            {
                // Lo que ya no está en la página (la corrección lo sacó del filtro) deja de estar
                // seleccionado y desplegado.
                var enPagina = _elementosPagina.Select(e => e.Id).ToHashSet();
                var pintadas = FilasPintadas.Select(e => e.Id).ToHashSet();
                _seleccionados.IntersectWith(pintadas);
                _expandidos.IntersectWith(enPagina);
                if (_idEnfocado is { } enfocado && !pintadas.Contains(enfocado))
                    _idEnfocado = null;
            }
            else
            {
                SoltarSeleccionDeLote();
                _expandidos.Clear(); _incidenciasCompletas.Clear();
                _idEnfocado = null;
            }
        }
        catch (Exception) when (!EsVigente(carga))
        {
            // Una carga superada que falla no es un error de la vigente: no
            // puede tapar su resultado con el estado de error.
        }
        catch (Exception) when (silenciosa)
        {
            throw;
        }
        catch (Exception)
        {
            _errorCarga = true;
            OlvidarListaFallida();
        }
        finally
        {
            if (EsVigente(carga))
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

    // ── Corrección de una incidencia desde la ventana del motivo o desde la fila desplegada ────────

    private CaeManager.Web.Features.Documentos.Components.CorreccionIncidenciaDocumental _correccion = default!;

    /// <summary>
    /// Abre, sin salir del listado, el formulario del documento de la incidencia pulsada, con la Empresa de
    /// la fila como propietaria. Una incidencia es siempre un documento que existe: el formulario lo abre en
    /// renovación. Solo llega aquí quien puede escribir (ni la ventana ni la fila desplegada ofrecen botones
    /// a los demás); quién puede guardar lo decide el comando.
    /// </summary>
    private Task CorregirIncidenciaAsync(Guid empresaId, CaeManager.Application.Documentos.IncidenciaDocumentalDto incidencia) =>
        _correccion.AbrirAsync(incidencia.DocumentoId, incidencia.TipoDocumentoId, null, empresaId);

    /// <summary>
    /// Tras corregir una incidencia: se vuelve a pedir la página tal como está (mismos filtros, página y
    /// tamaño) para que la fila, su motivo y los recuentos de la franja digan lo de ahora. La selección, las
    /// filas desplegadas y la fila enfocada se conservan.
    /// </summary>
    private async Task RefrescarTrasCorreccionAsync()
    {
        if (_desechado)
            return;

        _consultaQueConservaSeleccion = _ultimaConsulta;
        await CargarAsync();
    }

    // H5 (Project-Hydra-Negocio/tecnico/docs/ux-audit/05-trabajadores-vehiculos.md): selector de tamaño de página, compartido por PaginadorSimple.razor.
    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        return CargarAsync(resetPagina: true);
    }

    private Task CambiarPaginaAsync(int pagina)
    {
        _pagina = pagina;
        return CargarAsync();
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

    private async Task CambiarClienteAsync(string? valor)
    {
        _clienteFiltro = ClienteDelFiltro(valor);
        NavigationManager.ActualizarFiltroEnUrl("cliente", _clienteFiltro?.ToString());
        await CargarAsync(resetPagina: true);
    }

    private async Task CambiarAgrupacionAsync(string? valor)
    {
        _agruparPorCliente = valor == ValorAgruparPorCliente;
        // Al agrupar todo nace plegado: la selección y el foco previos apuntarían a filas que ya no se ven.
        _seleccionados.Clear(); _idEnfocado = null;
        NavigationManager.ActualizarFiltroEnUrl("agrupar", _agruparPorCliente ? ValorAgruparPorCliente : null);
        await CargarAsync(resetPagina: true);
    }

    private Task QuitarFiltroClienteAsync() => CambiarClienteAsync(null);

    private string ValorFiltroCliente => _clienteFiltro?.ToString() ?? string.Empty;

    private string ValorAgrupacion => _agruparPorCliente ? ValorAgruparPorCliente : string.Empty;

    private string NombreClienteFiltro =>
        _clientesFiltro.FirstOrDefault(c => c.Id == _clienteFiltro)?.RazonSocial ?? Comunes["LimiteErroresCompacto"].Value;

    private IReadOnlyList<OpcionEstado> OpcionesFiltroCliente =>
        _clientesFiltro.OrderBy(c => c.RazonSocial).Select(c => new OpcionEstado(c.Id.ToString(), c.RazonSocial)).ToList();

    /// <summary>
    /// El detalle de vigencia de un documento de la fila desplegada, literal de la maqueta («Empresas TALVEG.dc.html»):
    /// «Venció el dd/MM/yyyy» si venció, el plazo si está por vencer y la falta de fecha si está sin confirmar.
    /// </summary>
    private static string DetalleDelDocumento(CaeManager.Application.Documentos.IncidenciaDocumentalDto incidencia) =>
        DetalleVigenciaDocumentoUi.DeEmpresa(incidencia, CaeManager.Domain.Common.DiaDeNegocio.Hoy());

    private IReadOnlyList<OpcionEstado> OpcionesAgrupacion =>
        [new OpcionEstado(ValorAgruparPorCliente, Textos["AgruparPorCliente"].Value)];

    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro) || _clienteFiltro is not null;

    /// <summary>
    /// Las filas con la cabecera del grupo en la primera de cada uno cuando se agrupa «Por Cliente» (el orden ya viene
    /// del servidor: los de un mismo Cliente, seguidos). Agrupada, la pantalla pide todas las filas filtradas
    /// (<see cref="TamanoPedido"/>), así que cada grupo está entero. Los grupos nacen plegados. Sin agrupar, ninguna
    /// fila lleva cabecera.
    /// </summary>
    private IEnumerable<FilaDeGrupo<EmpresaListaDto>> FilasConGrupo() =>
        GruposDeLista.Agrupar(_elementosPagina, _agruparPorCliente, e => e.ClientePrincipal ?? string.Empty,
            (_, e) => e.ClientePrincipal ?? Textos["GrupoSinCliente"].Value, EsFilaRoja, _gruposAbiertos);

    /// <summary>Los grupos abiertos de la vista: todos nacen plegados y se recuerdan hasta recargar.</summary>
    private readonly GruposAbiertos _gruposAbiertos = new();

    /// <summary>
    /// Las filas que se ven: sin agrupar, las de la página; agrupada, solo las de los grupos abiertos. La selección masiva,
    /// el foco y los atajos operan sobre estas, nunca sobre filas ocultas por un grupo plegado.
    /// </summary>
    private List<EmpresaListaDto> FilasPintadas =>
        _agruparPorCliente ? _elementosPagina.Where(e => _gruposAbiertos.EstaAbierto(e.ClientePrincipal ?? string.Empty)).ToList() : _elementosPagina;

    /// <summary>Abre o pliega un grupo; al plegarlo, sus filas dejan de estar seleccionadas y enfocadas.</summary>
    private void AlternarGrupo(string clave)
    {
        _gruposAbiertos.Alternar(clave);
        var pintadas = FilasPintadas;
        _seleccionados.IntersectWith(pintadas.Select(e => e.Id));
        if (_idEnfocado is { } enfocado && pintadas.All(e => e.Id != enfocado)) _idEnfocado = null;
    }

    /// <summary>Fila en rojo: lo que falta o vence (el tinte de peligro de la fila).</summary>
    private static bool EsFilaRoja(EmpresaListaDto empresa) => ClaseTinte(empresa.EstadoDocumental, empresa.VencidoSinBloqueo).Contains("peligro", StringComparison.Ordinal);

    /// <summary>Filas que se piden por página: agrupada, todas las filtradas, para que el tamaño de página no corte los grupos.</summary>
    private int TamanoPedido => AgrupacionDeLista.TamanoPedido(_agruparPorCliente, _tamanoPagina);

    private Task QuitarFiltroBusquedaAsync() => BuscarAsync(string.Empty);

    /// <summary>
    /// Quita los dos filtros en una sola recarga y una sola navegación.
    /// Encadenar <see cref="BuscarAsync"/> y <see cref="CambiarEstadoAsync"/>
    /// lanzaría dos consultas; y escribir la URL con dos llamadas seguidas
    /// dejaba, entre la primera y la segunda, una URL con <c>estado</c> todavía
    /// puesto que <see cref="OnParametersSetAsync"/> leía como un cambio venido
    /// de fuera: reponía el filtro y lanzaba otra consulta.
    /// </summary>
    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _clienteFiltro = null;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?> { ["q"] = null, ["estado"] = null, ["cliente"] = null });
        await CargarAsync(resetPagina: true);
    }

    // ---- Filtros guardados (pieza compartida FiltrosGuardadosDeListado) ----

    private const string PantallaDeFiltrosGuardados =
        CaeManager.Application.Configuracion.Commands.GuardarFiltro.PantallasConFiltrosGuardados.Empresas;

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL: lo que guarda y aplica un filtro guardado.
    /// Fuera quedan <c>accion</c> y las precargas del alta (<c>Nombre</c>, <c>ClienteId</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "estado", "cliente", "agrupar"];

    private readonly ConexionFiltrosGuardados _filtrosGuardados = new();
    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// Un filtro guardado define la vista entera: lo que no trae se quita. Cada valor pasa por la misma
    /// validación que el de la URL (un estado que ya no existe se ignora), y la URL se escribe en una
    /// sola navegación antes de recargar; así <see cref="OnParametersSetAsync"/> la encuentra igual que los campos.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _busqueda = vista.GetValueOrDefault("q") ?? string.Empty;
        _estadoFiltro = EstadoDocumentoUi.SeleccionDocumentalValida(vista.GetValueOrDefault("estado"), incluirFaltantes: true);
        // Un Cliente que ya no está entre los visibles, o una agrupación desconocida, se ignoran como un estado que ya no existe.
        _clienteFiltro = ClienteDelFiltro(vista.GetValueOrDefault("cliente"));
        _agruparPorCliente = (_clientesFiltro.Count > 0 || FiltroPendiente) && vista.GetValueOrDefault("agrupar") == ValorAgruparPorCliente;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["estado"] = _estadoFiltro,
            ["cliente"] = _clienteFiltro?.ToString(),
            ["agrupar"] = _agruparPorCliente ? ValorAgruparPorCliente : null
        });
        await CargarAsync(resetPagina: true);
    }

    /// <summary>
    /// «N de M empresas». M es el total que devuelve la consulta, que con
    /// filtros ya viene filtrado — por eso la frase lo dice, y no promete
    /// cuántas hay sin filtro, que esta pantalla no sabe.
    /// </summary>
    private string TextoConteo =>
        $"{FilasPintadas.Count} de {_totalElementos} {(_totalElementos == 1 ? "empresa" : "empresas")}"
        + (HayFiltrosActivos ? " con estos filtros" : string.Empty);

    private string ClaseRejilla(string claseBase) =>
        $"{claseBase} rejilla-empresas" + (_seleccionMultiple ? " rejilla-empresas-seleccion" : string.Empty);

    /// <summary>
    /// La fila cuya vista previa (el panel del Context Workspace) está abierta
    /// se marca, para no perder de vista a qué fila corresponde el panel de la
    /// derecha.
    /// </summary>
    private string ClaseTarjeta(EmpresaListaDto empresa) =>
        "tarjeta-fila-acordeon"
        + (empresa.Id == _idEnfocado ? " fila-enfocada" : string.Empty)
        + (empresa.Id == EmpresaEnVistaPrevia ? " fila-empresa-en-vista-previa" : string.Empty)
        + ClaseTinte(empresa.EstadoDocumental, empresa.VencidoSinBloqueo);

    /// <summary>
    /// Fila con problema (rediseño de listados, fase 1): falta o vence un documento → tinte de
    /// peligro; urgente → de aviso. Mismo criterio que la lista de Clientes empresariales. Un vencido que ningún Centro
    /// marca obligatorio (<see cref="EmpresaListaDto.VencidoSinBloqueo"/>) es aviso, no peligro (decisión del 2026-10-23).
    /// </summary>
    private static string ClaseTinte(EstadoDocumento? estado, bool vencidoSinBloqueo) => estado switch
    {
        EstadoDocumento.Vencido when vencidoSinBloqueo => " fila-tintada-aviso",
        EstadoDocumento.Faltante or EstadoDocumento.Vencido => " fila-tintada-peligro",
        EstadoDocumento.Urgente or EstadoDocumento.Proximo or EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual => " fila-tintada-aviso",
        _ => string.Empty
    };

    /// <summary>
    /// Nombre accesible de la barra de cumplimiento. Antes se interpolaba el porcentaje sin
    /// mirar si existía, y una empresa sin cumplimiento calculable se anunciaba
    /// como «% de cumplimiento…» — un número que no hay. Null significa que no
    /// tiene actividad en ningún Centro o que ninguno tiene requisitos
    /// aplicables (ver <see cref="EmpresaListaDto"/>).
    /// </summary>
    private static string EtiquetaCumplimiento(int? porcentaje) =>
        porcentaje is { } p
            ? $"{p}% de los documentos exigidos a sus Trabajadores en sus Centros, al día"
            : "Sin actividad en ningún centro con requisitos aplicables";

    /// <summary>
    /// De dónde sale la columna «Estado documental»: es el PEOR estado de vigencia
    /// de los documentos de la Empresa. El mockup explica cada estado con
    /// plazos fijos («7 días», «30 días»), pero los umbrales de urgente y
    /// próximo son configurables (<c>CalculadoraEstadoDocumento</c>), así que
    /// no se escribe ningún número.
    /// </summary>
    private string TituloEstadoDocumental(EstadoDocumento? estado) =>
        estado switch
        {
            null => "Todavía no tiene ningún documento",
            EstadoDocumento.Faltante => Textos["EstadoDocumentalFaltanteTitulo"],
            _ => $"Peor estado de vigencia entre sus documentos: {EstadoDocumentoUi.Texto(estado.Value)}"
        };

    private async Task AbrirCrear()
    {
        _clientesDisponibles = await Mediator.Send(new ObtenerClientesParaSelectorQuery());

        _razonSocial = string.Empty;
        _cif = string.Empty;
        _cnae = string.Empty;
        _convenioAplicable = string.Empty;
        _esActividadAnexoI = false;
        _clienteIdsSeleccionados = [];
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// P1-E2b: único punto de verdad de «hay cambios» en el drawer de alta de Empresa. Lo
    /// lee el DrawerFormulario (X, Escape, «Cancelar» y salir de la página); con el drawer
    /// cerrado (también tras guardar) nunca hay nada que perder. Se lee en vivo, con
    /// <c>_drawerVisible</c> dentro: «Continuar con el centro» navega en el mismo manejador que
    /// cierra el drawer, antes de que el kit reciba el Visible nuevo.
    /// </summary>
    private bool HayCambiosSinGuardar => _drawerVisible && _instantanea.Difiere(ValoresFormulario());

    private object?[] ValoresFormulario() =>
        [_razonSocial, _cif, _cnae, _convenioAplicable, _esActividadAnexoI, _clienteIdsSeleccionados];

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    private void CerrarDrawerDescartando()
    {
        _drawerVisible = false;
        // Si la salida descartada vuelve a esta misma página con ?accion=crear (el
        // atajo «n»), esa acción tiene que volver a atenderse.
        _accionAtendida = null;
    }

    private void AlternarCliente(Guid clienteId, bool seleccionado)
    {
        if (seleccionado)
            _clienteIdsSeleccionados.Add(clienteId);
        else
            _clienteIdsSeleccionados.Remove(clienteId);
    }

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        if (!visible)
            QuitarAccionDeLaUrl();
        return Task.CompletedTask;
    }

    private Task GuardarAsync() => GuardarAsync(continuarACrearCentro: false);

    /// <summary>
    /// "Continuar con el centro" (Fase A2): al crear una Empresa nueva con
    /// éxito, navega directamente a <c>/centros?accion=crear</c> con Cliente
    /// y Empresa ya fijados, en vez de solo cerrar el Drawer.
    /// </summary>
    private Task GuardarYCrearCentroAsync() => GuardarAsync(continuarACrearCentro: true);

    private async Task GuardarAsync(bool continuarACrearCentro)
    {
        // Un segundo clic con el alta en vuelo crearía la misma Empresa dos veces.
        if (_guardando)
            return;

        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            var clienteIds = _clienteIdsSeleccionados.ToList();
            var cif = string.IsNullOrWhiteSpace(_cif) ? null : _cif;
            var cnae = string.IsNullOrWhiteSpace(_cnae) ? null : _cnae;
            var convenioAplicable = string.IsNullOrWhiteSpace(_convenioAplicable) ? null : _convenioAplicable;

            var comando = new CrearEmpresaCommand(_razonSocial, cif, clienteIds, cnae, convenioAplicable, _esActividadAnexoI);
            new CrearEmpresaCommandValidator().ValidateAndThrow(comando);
            var resultado = await Mediator.Send(comando);
            if (resultado.EsFallido)
            {
                _mensajeErrorFormulario = resultado.Error.Mensaje;
                return;
            }

            var empresaCreadaId = resultado.Valor;
            ToastService.Mostrar("Empresa creada correctamente.", TonoToast.Exito);

            if (continuarACrearCentro)
            {
                // Prioridad: el Cliente que trajo la cadena (si sigue
                // marcado) · si no, el único Cliente marcado en el selector ·
                // si hay varios o ninguno, no hay uno solo que prefijar.
                var clienteParaCentro = ClienteId is not null && clienteIds.Contains(ClienteId.Value)
                    ? ClienteId
                    : clienteIds.Count == 1 ? clienteIds[0] : (Guid?)null;

                var destino = clienteParaCentro is null
                    ? $"/centros?accion=crear&empresaId={empresaCreadaId}"
                    : $"/centros?accion=crear&clienteId={clienteParaCentro}&empresaId={empresaCreadaId}";
                // Guardado: la navegación que sigue es la del propio formulario y no pregunta.
                _drawerVisible = false;
                NavigationManager.NavigateTo(destino);
                return;
            }

            _drawerVisible = false;
            QuitarAccionDeLaUrl();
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
    /// Validación inline al salir del campo (mismo patrón que Centros.razor,
    /// Project-Hydra-Negocio/tecnico/docs/archive/design/UX_PATTERNS.md, P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
    /// </summary>
    private Task ValidarRazonSocialAsync() => ValidarCampoAsync(nameof(CrearEmpresaCommand.RazonSocial));

    private Task ValidarCifAsync() => ValidarCampoAsync(nameof(CrearEmpresaCommand.Cif));

    private Task ValidarCnaeAsync() => ValidarCampoAsync(nameof(CrearEmpresaCommand.Cnae));

    private Task ValidarConvenioAplicableAsync() => ValidarCampoAsync(nameof(CrearEmpresaCommand.ConvenioAplicable));

    private async Task ValidarCampoAsync(string campo)
    {
        var cif = string.IsNullOrWhiteSpace(_cif) ? null : _cif;
        var cnae = string.IsNullOrWhiteSpace(_cnae) ? null : _cnae;
        var convenioAplicable = string.IsNullOrWhiteSpace(_convenioAplicable) ? null : _convenioAplicable;

        var resultado = await ValidadorCrear.ValidateAsync(
            new CrearEmpresaCommand(_razonSocial, cif, _clienteIdsSeleccionados.ToList(), cnae, convenioAplicable, _esActividadAnexoI),
            opciones => opciones.IncludeProperties(campo));

        if (resultado.IsValid)
            _erroresCampo.Remove(campo);
        else
            _erroresCampo[campo] = resultado.Errors[0].ErrorMessage;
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

    private bool TodosExpandidos =>
        _elementosPagina.Count > 0 && _elementosPagina.All(e => _expandidos.Contains(e.Id));

    private void AlternarExpansion(Guid empresaId)
    {
        if (!_expandidos.Add(empresaId))
            _expandidos.Remove(empresaId); _incidenciasCompletas.Remove(empresaId);
    }

    private void AlternarTodosExpandidos(bool expandir)
    {
        if (!expandir)
        {
            _expandidos.Clear(); _incidenciasCompletas.Clear();
            return;
        }

        foreach (var elemento in _elementosPagina) _expandidos.Add(elemento.Id);
    }

    private async Task ConfirmarEliminarLoteAsync()
    {
        _eliminandoLote = true;

        try
        {
            var idsPedidos = _seleccionados.ToList();
            var resultado = await Mediator.Send(new EliminarEmpresasCommand(idsPedidos));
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
                    ? $"{dto.Eliminados} empresa(s) eliminada(s)."
                    : $"{dto.Eliminados} eliminada(s). {dto.Errores.Count} no se pudieron borrar: {string.Join(" ", dto.Errores)}",
                dto.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia,
                eliminados.Count > 0 ? Textos["ToastAccionDeshacer"].Value : null,
                eliminados.Count > 0 ? () => DeshacerEliminarLoteAsync(eliminados) : null);

            // Se retiran solo las fichas de los que cayeron (IdsEliminados); un superviviente
            // conserva la suya y su edición sin guardar. Sin ids en el DTO se retiran todas las
            // pedidas: mejor pasarse de retirar que dejar abierta una ficha muerta.
            if (dto.Eliminados > 0)
                WorkspaceService.RetirarSiEstaAbierto(EntidadWorkspace.Empresa, dto.IdsEliminados ?? idsPedidos);

            _seleccionados.Clear();
            _confirmarEliminarLoteVisible = false;
            await CargarAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar("No pudimos eliminar las empresas seleccionadas. Intenta nuevamente.", TonoToast.Error);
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
            var r = await RestauracionEnLote.RestaurarAsync(ids, id => Mediator.Send(new RestaurarEmpresaCommand(id)));

            ToastService.Mostrar(
                r.Errores.Count == 0
                    ? Textos["ToastLoteRestaurados", r.Restaurados].Value
                    : Textos["ToastLoteRestauradosConErrores", r.Restaurados, r.Errores.Count, string.Join(" ", r.Errores)].Value,
                r.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            if (r.Restaurados > 0)
                await CargarAsync();
        }
        finally
        {
            _restaurandoLote = false;
        }
    }

    private async Task ManejarAtajoAsync(string tecla)
    {
        // «e» no depende de que haya filas: sin fila enfocada edita la ficha que esté abierta,
        // aunque el filtro haya dejado la lista vacía.
        if (tecla == "e")
        {
            // La fila enfocada siempre está en la página: cada recarga de la lista la olvida.
            if ((_idEnfocado ?? EmpresaEnVistaPrevia) is { } idEditar)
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
                // Marcar enciende la selección múltiple: una fila marcada sin casilla a la
                // vista sería selección invisible justo antes de «Eliminar seleccionados».
                if (_idEnfocado is { } idAlternar)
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

    /// <summary>
    /// Los criterios de la exportación de la vista filtrada: los mismos que esta página pasa a la consulta del
    /// listado, con los nombres de parámetro del endpoint de exportación, que los lee igual.
    /// </summary>
    private Dictionary<string, string?> CriteriosExportar => new()
    {
        ["q"] = _busqueda,
        ["estado"] = _estadoFiltro,
        ["cliente"] = _clienteFiltro?.ToString(),
    };
}
