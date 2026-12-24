using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Common;
using System.Globalization;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using CaeManager.Domain.Common;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Bandeja.Recursos;
using MediatR;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;

namespace CaeManager.Web.Features.Bandeja.Pages;

public partial class MiTrabajo : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>
    /// Cultura de las fechas: catalán si la interfaz está en catalán y español en
    /// cualquier otro caso, también con la cultura invariante del runner de CI. Los
    /// patrones salen del recurso (<c>FormatoDiaMes</c>, <c>FormatoFechaLarga</c>).
    /// </summary>
    private static CultureInfo Cultura => CultureInfo.GetCultureInfo(
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ca" ? "ca-ES" : "es-ES");

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private AntiforgeryStateProvider AntiforgeryStateProvider { get; set; } = default!;
    [Inject] private ILogger<MiTrabajo> Logger { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    // Los filtros de la cola viven también en la URL (UX_PATTERNS: compartir, recargar y volver desde la
    // pantalla de una acción sin perderlos). Lo que no se reconoce (un tipo que no existe, un Tenant que no
    // es un Guid) se ignora: la URL es entrada del usuario. Un ?severidad= heredado de un enlace antiguo
    // también se ignora: la maqueta no tiene control de severidad y un filtro sin control visible escondería
    // trabajo sin que el Gestor CAE supiera cómo quitarlo. Nada del producto genera ya ese parámetro.

    /// <summary>Chip de tipo de tarea de la maqueta (<c>?tipo=vencidos</c>); un valor desconocido se ignora.</summary>
    [SupplyParameterFromQuery(Name = "tipo")] public string? TipoUrl { get; set; }

    /// <summary>
    /// Llega de «Desasignarme» en la fila «Gestor CAE» de Cliente 360 (<c>/mi-trabajo?sinAcceso=true</c>): quien mira acaba de dejar el Tenant
    /// que tenía abierto. Sin nombre de Tenant ni dato personal en la URL.
    /// </summary>
    [SupplyParameterFromQuery(Name = "sinAcceso")] public bool? SinAccesoUrl { get; set; }

    [Inject] private ToastService ToastService { get; set; } = default!;
    private bool _sinAccesoAvisado;
    [SupplyParameterFromQuery(Name = "empresa")] public string? EmpresaUrl { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? BusquedaUrl { get; set; }
    [SupplyParameterFromQuery(Name = "agrupar")] public string? AgruparUrl { get; set; }
    [SupplyParameterFromQuery(Name = "orden")] public string? OrdenUrl { get; set; }

    /// <summary>
    /// D-15: «Pídesela a tu Coordinador CAE» se lo decía al propio Coordinador CAE. Ahora le dice que su alcance
    /// sale de la cartera de los Gestores CAE de su equipo y le enlaza a Usuarios; no concede ni quita nada. Opcional: sin estado de
    /// autenticación en cascada se queda el texto general.
    /// </summary>
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    private bool _esCoordinadorCae;

    private MiTrabajoVista? _vista;
    private AntiforgeryRequestToken? _token;
    private bool _cargando = true;
    private bool _errorCarga;
    private int _completados;
    private int _totalPorCargar;

    /// <summary>Con la carga en marcha, la vista es parcial: lo que falte de la cartera no está «al día», está sin consultar.</summary>
    private bool ConsultandoCartera => _cargando && _vista is not null;

    private int PorcentajeCargado => _totalPorCargar == 0 ? 0 : _completados * 100 / _totalPorCargar;

    /// <summary>
    /// «Añadir a mi cartera» (contrato Gen2 § 13): solo si la Query de candidatos
    /// devuelve al menos una Empresa. Si falla —<c>SolicitudCartera.SinPermiso</c>
    /// cuando quien mira no es Gestor CAE en su organización— el botón no aparece,
    /// sin mensaje: no es un error de la pantalla, es que la acción no le toca.
    /// </summary>
    private bool _puedeAnadirACartera;
    private bool _dialogoCarteraVisible;

    private TipoTareaMiTrabajo? _tipo;
    private Guid? _tenantFiltro;
    private string _busqueda = string.Empty;
    private AgruparMiTrabajo _agrupar = AgruparMiTrabajo.Tenant;
    private OrdenMiTrabajo _orden = OrdenMiTrabajo.Prioridad;
    private readonly HashSet<string> _abiertos = [];
    /// <summary>
    /// Tenants cuya cabecera está desplegada en esta visita. No se persiste: la pantalla carga con el primer grupo
    /// desplegado (<see cref="AbrirPrimerGrupoUnaVez"/>, como la maqueta) y los demás plegados.
    /// </summary>
    private readonly HashSet<Guid> _tenantsAbiertos = [];

    /// <summary>Lo mismo en modo Severidad: las severidades cuya cabecera se ha desplegado en esta visita. Parte vacío y no se persiste.</summary>
    private readonly HashSet<SeveridadMiTrabajo> _severidadesAbiertas = [];

    /// <summary>Filas de «Propagaciones pendientes» que enseña el panel de la maqueta; el resto está tras «Ver todas».</summary>
    private const int TopePropagaciones = 3;
    private bool _propagacionesTodas;

    /// <summary>
    /// «Vista y filtros» (Empresa, Agrupar por, filtro de la cola y Expandir/Plegar todas) está desplegado. Arranca plegado
    /// salvo que la URL traiga ya una Empresa, una agrupación o una búsqueda: un filtro activo nunca queda escondido de partida.
    /// </summary>
    private bool _vistaAbierta;

    /// <summary>Opciones de «Vista y filtros» fuera de su valor por defecto; se cuentan en el botón plegado.</summary>
    private int VistaActivos => (_tenantFiltro is null ? 0 : 1) + (_agrupar == AgruparMiTrabajo.Tenant ? 0 : 1) + (string.IsNullOrWhiteSpace(_busqueda) ? 0 : 1);

    private bool _primerGrupoAbierto;
    private readonly HashSet<string> _lotesAbiertos = [];
    private string? _idAbierto;
    private string? _idEnfocado;

    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;
    private int _cargaVigente;

    public void Dispose()
    {
        if (_desechado) return;
        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    private bool EsVigente(int carga) => !_desechado && carga == _cargaVigente;

    private FiltroMiTrabajo Filtro => new(null, _tenantFiltro, _busqueda, _agrupar, _orden, _abiertos, _tenantsAbiertos, _severidadesAbiertas, _tipo);

    private IReadOnlyList<GrupoMiTrabajo> Grupos => _vista?.Grupos(Filtro) ?? [];

    /// <summary>«N grupos · M tareas visibles» de la maqueta, sobre los grupos que muestra la cola (plegados o no).</summary>
    private string ResumenLista
    {
        get
        {
            var grupos = Grupos;
            return MiTrabajoVista.Plural(grupos.Count, "GrupoUno", "GruposVarios") + " · "
                + MiTrabajoVista.Plural(grupos.Sum(g => g.Total), "TareaVisibleUna", "TareasVisiblesVarias");
        }
    }

    private IReadOnlyList<FilaMiTrabajo> Visibles => _vista?.Visibles(Filtro) ?? [];

    /// <summary>Vacío porque no queda trabajo en el Tenant elegido, no porque el filtro lo esconda.</summary>
    private bool AlDia => _vista is null || _vista.Ambito(Filtro with { Busqueda = string.Empty }).Count == 0;

    /// <summary>
    /// Filtros que esconden trabajo dentro del ámbito: el chip de tipo y la búsqueda. La
    /// Empresa elegida en el carril no cuenta: acota el ámbito, y su vacío es «al día».
    /// </summary>
    private bool HayFiltrosActivos => _tipo is not null || !string.IsNullOrWhiteSpace(_busqueda);

    private FilaCarteraMiTrabajo? TenantFiltrado => _tenantFiltro is { } id ? _vista?.Cartera.FirstOrDefault(t => t.TenantId == id) : null;

    private FilaMiTrabajo? FilaAbierta => _idAbierto is null ? null : Visibles.FirstOrDefault(f => f.Item.Id == _idAbierto);

    private bool TodoPlegado => _vista is not null && Grupos is { Count: > 0 } grupos && grupos.All(g => g.Plegado);

    /// <param name="Inerte">El tipo no tiene fuente de datos en la Query agregada: el chip se pinta con 0 y no se puede pulsar.</param>
    private sealed record ChipMiTrabajo(TipoTareaMiTrabajo? Tipo, string Etiqueta, int Cantidad, bool Inerte = false);

    /// <summary>Los chips de la maqueta, en su orden: Todos y un chip por tipo de tarea.</summary>
    private IReadOnlyList<ChipMiTrabajo> Chips =>
    [
        new(null, TextosMiTrabajo.Texto("ChipTodas"), _vista!.ContarTipo(Filtro, null)),
        Chip(TipoTareaMiTrabajo.Vencidos, "ChipVencidos"),
        Chip(TipoTareaMiTrabajo.Faltantes, "ChipFaltantes"),
        Chip(TipoTareaMiTrabajo.Visitas, "ChipVisitas"),
        Chip(TipoTareaMiTrabajo.BloqueaCentro, "ChipBloqueaCentro"),
        Chip(TipoTareaMiTrabajo.RevisionIa, "ChipRevisionIa"),
        Chip(TipoTareaMiTrabajo.Detecciones, "ChipDetecciones"),
        // Las Gestiones no vienen en la Query agregada de Mi trabajo: cero e inerte hasta que haya un lector.
        new(TipoTareaMiTrabajo.Gestiones, TextosMiTrabajo.Texto("ChipGestiones"), 0, Inerte: true),
    ];

    private ChipMiTrabajo Chip(TipoTareaMiTrabajo tipo, string clave) => new(tipo, TextosMiTrabajo.Texto(clave), _vista!.ContarTipo(Filtro, tipo));
    private string Pie
    {
        get
        {
            var mostrados = Visibles.Count;
            var plegados = Math.Max(0, (_vista?.Alcance(Filtro).Count ?? 0) - mostrados);
            return plegados == 0
                ? MiTrabajoVista.Plural(mostrados, "ElementosUno", "ElementosVarios")
                : $"{MiTrabajoVista.Plural(mostrados, "MostradosUno", "MostradosVarios")} · {MiTrabajoVista.Plural(plegados, "PlegadosUno", "PlegadosVarios")}";
        }
    }

    /// <summary>
    /// Valores de búsqueda que esta página ha escrito en la URL y cuyo eco puede llegar tarde: con la
    /// tecla siguiente ya en el campo, el eco de «ab» no debe pisar «abc». Un valor que no esté aquí
    /// viene de fuera (atrás, adelante, un enlace) y se adopta.
    /// </summary>
    private readonly HashSet<string> _busquedasEscritas = [];

    /// <summary>La URL de Mi trabajo con los filtros vigentes: lo que el destino de una acción ofrece como vuelta.</summary>
    private string UrlMiTrabajo
    {
        get
        {
            var consulta = new List<string>();
            if (_tipo is { } ti) consulta.Add($"tipo={Uri.EscapeDataString(ti.ToString().ToLowerInvariant())}");
            if (_tenantFiltro is { } t) consulta.Add($"empresa={t}");
            if (!string.IsNullOrWhiteSpace(_busqueda)) consulta.Add($"q={Uri.EscapeDataString(_busqueda)}");
            if (_agrupar != AgruparMiTrabajo.Tenant) consulta.Add($"agrupar={Uri.EscapeDataString(_agrupar.ToString().ToLowerInvariant())}");
            if (_orden != OrdenMiTrabajo.Prioridad) consulta.Add($"orden={Uri.EscapeDataString(_orden.ToString().ToLowerInvariant())}");
            return RetornoMiTrabajo.Ruta + (consulta.Count > 0 ? "?" + string.Join('&', consulta) : "");
        }
    }

    private static TEnum? ParsearEnum<TEnum>(string? valor) where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(valor, ignoreCase: true, out var resultado) && Enum.IsDefined(resultado) ? resultado : null;

    /// <summary>
    /// Los valores de la URL tal como se aplicaron por última vez. <c>OnParametersSet</c> también corre por
    /// motivos ajenos a la URL (y entre una escritura y su eco): sin esta guarda, una URL todavía sin el
    /// filtro recién tecleado lo borraba. Solo se adopta lo que la URL ha cambiado de verdad.
    /// </summary>
    private string? _urlAplicada;

    private void AplicarFiltrosDeLaUrl()
    {
        var urlActual = $"{TipoUrl}|{EmpresaUrl}|{BusquedaUrl}|{AgruparUrl}|{OrdenUrl}";
        if (urlActual == _urlAplicada) return;
        _urlAplicada = urlActual;

        _tipo = ParsearEnum<TipoTareaMiTrabajo>(TipoUrl) is { } tipoUrl && tipoUrl != TipoTareaMiTrabajo.Gestiones ? tipoUrl : null; // Gestiones es inerte: no se filtra por él
        _tenantFiltro = Guid.TryParse(EmpresaUrl, out var tenantId) ? tenantId : null;
        _agrupar = ParsearEnum<AgruparMiTrabajo>(AgruparUrl) ?? AgruparMiTrabajo.Tenant;
        _orden = ParsearEnum<OrdenMiTrabajo>(OrdenUrl) ?? OrdenMiTrabajo.Prioridad;

        var busqueda = BusquedaUrl ?? string.Empty;
        if (busqueda == _busqueda) _busquedasEscritas.Clear();
        else if (!_busquedasEscritas.Contains(busqueda))
        {
            _busqueda = busqueda;
            _busquedasEscritas.Clear();
        }

        // «Vista y filtros» se abre solo cuando la URL cambia Empresa, agrupación o búsqueda (un enlace profundo, o el eco de
        // lo que el Gestor CAE acaba de teclear). Un cambio de tipo u orden no la reabre: si la plegó con filtros activos, sigue plegada.
        var vistaUrl = $"{EmpresaUrl}|{BusquedaUrl}|{AgruparUrl}";
        if (vistaUrl != _vistaUrlAplicada && VistaActivos > 0) _vistaAbierta = true;
        _vistaUrlAplicada = vistaUrl;
    }

    private string? _vistaUrlAplicada;

    private void AlternarVista()
    {
        _vistaAbierta = !_vistaAbierta;
        _carteraAbierta = false; // la lista de Empresas no sobrevive al panel que la contiene
    }

    private void EscribirFiltrosEnUrl() => Navegacion.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
    {
        ["severidad"] = null, // la pantalla ya no filtra por severidad: la primera escritura de filtros retira el parámetro heredado
        ["tipo"] = _tipo?.ToString().ToLowerInvariant(),
        ["empresa"] = _tenantFiltro?.ToString(),
        ["q"] = _busqueda,
        ["agrupar"] = _agrupar == AgruparMiTrabajo.Tenant ? null : _agrupar.ToString().ToLowerInvariant(),
        ["orden"] = _orden == OrdenMiTrabajo.Prioridad ? null : _orden.ToString().ToLowerInvariant(),
    });

    protected override void OnInitialized() => AplicarFiltrosDeLaUrl();

    protected override void OnParametersSet() => AplicarFiltrosDeLaUrl();

    [Inject] private IServiceProvider ServiciosMiTrabajo { get; set; } = default!;

    protected override async Task OnInitializedAsync()
    {
        // Mi trabajo oculto para la demo (MiTrabajoVisibilidad): la URL directa acaba en Gestiones.
        if (MiTrabajoVisibilidad.EstaOculto(ServiciosMiTrabajo))
        {
            Navegacion.NavigateTo(MiTrabajoVisibilidad.RutaAlternativa, replace: true);
            return;
        }

        _token = AntiforgeryStateProvider.GetAntiforgeryToken();
        if (EstadoAutenticacion is not null)
            _esCoordinadorCae = (await EstadoAutenticacion).User.IsInRole(Roles.CoordinadorCae);
        AvisarSinAccesoDeLaUrl();
        // En serie, no en paralelo: las dos Queries comparten el ámbito del circuito.
        await CargarAsync();
        await CargarCandidatosCarteraAsync();
    }

    /// <summary>
    /// <c>/mi-trabajo?sinAcceso=true</c> avisa una vez por instancia de la pantalla: el parámetro sigue en la URL,
    /// así que una recarga (F5) lo vuelve a mostrar. Limpiar la URL queda fuera de este cambio.
    /// </summary>
    private void AvisarSinAccesoDeLaUrl()
    {
        if (_sinAccesoAvisado || SinAccesoUrl != true || _desechado)
            return;

        _sinAccesoAvisado = true;
        ToastService.Mostrar(TextosMiTrabajo.Texto("AvisoSinAccesoTenant"), TonoToast.Advertencia);
    }

    private async Task CargarCandidatosCarteraAsync()
    {
        if (_desechado) return;
        try
        {
            var resultado = await Mediator.Send(new ObtenerCandidatosIncorporacionCarteraQuery(), _ciclo.Token);
            if (_desechado) return;
            _puedeAnadirACartera = resultado.EsExitoso && resultado.Valor.Count > 0;
        }
        catch (Exception) when (_desechado)
        {
        }
        catch (Exception ex)
        {
            // Un botón secundario no tumba la cola: se esconde y queda registrado.
            Logger.LogWarning("Mi trabajo no pudo consultar los candidatos de incorporación a cartera. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _puedeAnadirACartera = false;
        }
    }

    private void AbrirDialogoCartera() => _dialogoCarteraVisible = true;

    private async Task CargarAsync()
    {
        if (_desechado) return;
        var carga = ++_cargaVigente;
        _cargando = true;
        _errorCarga = false;
        _vista = null;
        _completados = 0;
        _totalPorCargar = 0;
        StateHasChanged();

        try
        {
            // Cada Empresa (Tenant propietario) se pinta en cuanto termina; el recorrido sigue siendo secuencial y cada
            // parte ya llega autorizada. La vista se rehace con lo acumulado, que es siempre un subconjunto coherente.
            var tenants = new List<MiTrabajoTenantDto>();
            var noConsultados = new List<TenantNoConsultadoDto>();
            await foreach (var parte in Mediator.CreateStream(new ObtenerMiTrabajoPorPartesQuery(), _ciclo.Token))
            {
                if (!EsVigente(carga)) return;
                _completados = parte.Completados;
                _totalPorCargar = parte.Total;
                if (parte.Tenant is not null) tenants.Add(parte.Tenant);
                if (parte.NoConsultado is not null) noConsultados.Add(parte.NoConsultado);
                _vista = new MiTrabajoVista(new MiTrabajoAgregadoDto(tenants.ToList(), noConsultados.ToList()));
                StateHasChanged();
            }

            // Un recorrido sin Tenants no emite nada más que la apertura: la vista vacía es la de siempre.
            _vista ??= new MiTrabajoVista(new MiTrabajoAgregadoDto([], []));
            if (EsVigente(carga)) AbrirPrimerGrupoUnaVez();
        }
        catch (Exception) when (!EsVigente(carga))
        {
        }
        catch (Exception ex)
        {
            _errorCarga = true;
            Logger.LogError("Mi trabajo no pudo cargar la vista agregada. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            if (EsVigente(carga))
            {
                _cargando = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>El control compacto de ámbito de cartera (antes carril lateral) está desplegado.</summary>
    private bool _carteraAbierta;

    private void TeclaCartera(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e)
    {
        if (e.Key == "Escape") _carteraAbierta = false;
    }

    /// <summary>«Todos» está activo sin filtro de tipo; un chip inerte nunca lo está.</summary>
    private bool ChipActivo(ChipMiTrabajo chip) => !chip.Inerte && chip.Tipo == _tipo;

    private void CambiarTipo(TipoTareaMiTrabajo? tipo)
    {
        _tipo = tipo;
        _idEnfocado = null;
        EscribirFiltrosEnUrl();
    }

    private void CambiarTenant(Guid? tenantId)
    {
        _tenantFiltro = tenantId;
        _carteraAbierta = false;
        _idEnfocado = null;
        EscribirFiltrosEnUrl();
    }

    private void CambiarAgrupar(AgruparMiTrabajo agrupar)
    {
        _agrupar = agrupar;
        EscribirFiltrosEnUrl();
    }

    private void CambiarOrden(OrdenMiTrabajo orden)
    {
        _orden = orden;
        EscribirFiltrosEnUrl();
    }

    /// <summary>«Ordenar por» de la cabecera (maqueta): el valor de la opción es el nombre del enum; uno desconocido se ignora.</summary>
    private void CambiarOrdenDesdeSelect(ChangeEventArgs e)
    {
        if (ParsearEnum<OrdenMiTrabajo>(e.Value?.ToString()) is { } orden) CambiarOrden(orden);
    }

    /// <summary>
    /// Maqueta: al cargar se despliega el primer grupo en el orden de pantalla y los demás quedan plegados. Es el estado
    /// de partida, una sola vez por visita: el Gestor CAE puede plegarlo, y recargar tras un error o «Reintentar la
    /// consulta» no lo vuelve a abrir. Si la carga no dejó ningún grupo (p. ej. una Empresa o un tipo sin trabajo en la URL), esa carga no gasta el intento, pero cambiar el filtro después no lo reintenta: no hay recarga y los grupos que aparezcan salen plegados. El primer grupo de partida es el de la agrupación con que se cargó: pasar a Severidad y volver no lo cambia. Cualquier pliegue
    /// que el Gestor CAE toque antes de que termine la carga (también con la carga a medias) gasta el intento: lo que ve
    /// manda sobre el estado de partida.
    /// </summary>
    private void AbrirPrimerGrupoUnaVez()
    {
        if (_primerGrupoAbierto || _errorCarga) return;
        var primero = Grupos.FirstOrDefault();
        if (primero is null) return;

        _primerGrupoAbierto = true;
        if (primero.TenantId is { } tenantId) _tenantsAbiertos.Add(tenantId);
        else _severidadesAbiertas.Add(Enum.Parse<SeveridadMiTrabajo>(primero.Clave));
    }

    private void CambiarBusqueda(ChangeEventArgs e)
    {
        _busqueda = e.Value?.ToString() ?? string.Empty;
        _idEnfocado = null;
        _busquedasEscritas.Add(_busqueda);
        EscribirFiltrosEnUrl();
    }

    private void QuitarFiltros()
    {
        _tipo = null;
        _tenantFiltro = null;
        _busqueda = string.Empty;
        _idEnfocado = null;
        // La URL se limpia en la misma navegación: si no, OnParametersSet repondría los filtros desde ella.
        _busquedasEscritas.Add(string.Empty);
        EscribirFiltrosEnUrl();
    }

    private void AlternarSeveridad(string clave)
    {
        _primerGrupoAbierto = true; // el Gestor CAE ya decidió qué se ve: la apertura de partida no le pisa nada
        var severidad = Enum.Parse<SeveridadMiTrabajo>(clave);
        if (!_severidadesAbiertas.Remove(severidad))
            _severidadesAbiertas.Add(severidad);
    }

    private void AlternarTenant(Guid tenantId)
    {
        _primerGrupoAbierto = true;
        if (!_tenantsAbiertos.Remove(tenantId))
            _tenantsAbiertos.Add(tenantId);
    }

    private void AlternarTodas()
    {
        _primerGrupoAbierto = true;
        if (!TodoPlegado)
        {
            _tenantsAbiertos.Clear();
            _severidadesAbiertas.Clear();
        }
        else if (_agrupar == AgruparMiTrabajo.Tenant)
            _tenantsAbiertos.UnionWith(_vista!.Cartera.Select(t => t.TenantId));
        else
            _severidadesAbiertas.UnionWith(Enum.GetValues<SeveridadMiTrabajo>());
    }

    /// <summary>Un tramo se enseña entero si se abrió (con clic, o con j/k al entrar en él) o si hay búsqueda, que debe alcanzar cada gestión.</summary>
    private bool LoteAbierto(LoteMiTrabajo lote) => !lote.Colapsable
        || !string.IsNullOrWhiteSpace(_busqueda)
        || _lotesAbiertos.Contains(lote.Clave);

    /// <summary>j/k no pueden dejar el foco en una fila escondida: abren el tramo al entrar.</summary>
    private void AbrirLoteDeLaFilaEnfocada()
    {
        if (_idEnfocado is null) return;
        var lote = Grupos
            .SelectMany(g => MiTrabajoVista.AgruparPorTrabajador(g.Filas))
            .FirstOrDefault(l => l.Colapsable && l.Filas.Any(f => f.Item.Id == _idEnfocado));
        if (lote is not null) _lotesAbiertos.Add(lote.Clave);
    }

    private void AlternarLote(LoteMiTrabajo lote)
    {
        if (!_lotesAbiertos.Remove(lote.Clave))
            _lotesAbiertos.Add(lote.Clave);
    }

    private static string ResumenLote(LoteMiTrabajo lote)
    {
        var titulos = lote.Filas.Select(f => f.Item.Titulo).Distinct().ToList();
        return string.Join(" · ", titulos.Take(3)) + (titulos.Count > 3 ? " …" : "");
    }

    private void AbrirPliegue(string clave) => _abiertos.Add(clave);

    private void VolverAPlegar()
    {
        _primerGrupoAbierto = true;
        _abiertos.Clear();
        _tenantsAbiertos.Clear();
        _severidadesAbiertas.Clear();
        _lotesAbiertos.Clear();
    }

    /// <summary>
    /// «Gestionar» del grupo: decide con el estado vivo (no con el del render que pintó el botón, que un doble clic deja
    /// obsoleto), lo despliega si estaba plegado, abre el pliegue de calendario si es lo único que contiene y abre en el
    /// detalle su tarea de mayor severidad (a igual severidad, la primera en orden de pantalla).
    /// </summary>
    private void GestionarGrupo(GrupoMiTrabajo grupo)
    {
        var vivo = Grupos.FirstOrDefault(g => g.Clave == grupo.Clave);
        if (vivo is null) return;

        if (vivo.Plegado)
        {
            if (vivo.TenantId is { } tenantId) AlternarTenant(tenantId);
            else AlternarSeveridad(vivo.Clave);
            vivo = Grupos.FirstOrDefault(g => g.Clave == grupo.Clave);
        }

        if (vivo is { Plegado: false, Filas.Count: 0 })
        {
            AbrirPliegue(vivo.Clave);
            vivo = Grupos.FirstOrDefault(g => g.Clave == grupo.Clave);
        }

        var primera = vivo?.Filas.OrderBy(f => f.Severidad).FirstOrDefault();
        if (primera is null) return;
        AbrirDetalle(primera);
        AbrirLoteDeLaFilaEnfocada();
    }

    private void AbrirDetalle(FilaMiTrabajo fila)
    {
        _idAbierto = fila.Item.Id;
        _idEnfocado = fila.Item.Id;
    }

    /// <summary>Cierra el detalle: sin tarea abierta el panel no se pinta y la cola recupera su ancho.</summary>
    private void CerrarDetalle() => _idAbierto = null;

    /// <summary>j/k recorren las filas en orden de pantalla; Enter abre el detalle (mockup: «↵ abrir»). La acción en sí exige el botón, que hace el POST cross-Tenant.</summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var filas = Visibles;
        if (filas.Count == 0) return Task.CompletedTask;

        var indice = _idEnfocado is null ? -1 : filas.ToList().FindIndex(f => f.Item.Id == _idEnfocado);
        switch (tecla)
        {
            case "j":
                _idEnfocado = filas[Math.Min(indice + 1, filas.Count - 1)].Item.Id;
                break;
            case "k":
                _idEnfocado = filas[Math.Max(indice - 1, 0)].Item.Id;
                break;
            case "Enter" when indice >= 0:
                _idAbierto = _idEnfocado;
                break;
        }

        AbrirLoteDeLaFilaEnfocada();
        StateHasChanged();
        return Task.CompletedTask;
    }

    private string ClaseFila(FilaMiTrabajo fila) => "mi-trabajo-fila"
        + (fila.Severidad == SeveridadMiTrabajo.Bloqueo ? " mi-trabajo-fila-bloqueo" : "")
        + (fila.Item.Id == _idAbierto ? " mi-trabajo-fila-abierta" : "")
        + (fila.Item.Id == _idEnfocado ? " mi-trabajo-fila-enfocada" : "");

    private string ClaseFilaCartera(Guid? tenantId) => "mi-trabajo-cartera-fila" + (_tenantFiltro == tenantId ? " mi-trabajo-cartera-fila-activa" : "");

    private static string ClasePestana(bool activa) => "mi-trabajo-pestana" + (activa ? " mi-trabajo-pestana-activa" : "");

    /// <summary>
    /// «Rechazo anotado el dd/MM/yyyy», en hora peninsular. El instante guardado es el de la anotación en TALVEG, no la
    /// fecha que dio la plataforma, y el texto lo dice. <c>null</c> sin fecha: no se pinta nada. Solo va en la fila y en su
    /// detalle, nunca en la cabecera de un lote, cuyas filas pueden tener fechas distintas.
    /// </summary>
    private string? RotuloRechazo(ItemBandejaDto item) => item.RechazadaEnUtc is { } instante
        ? Textos["RechazoAnotadoEl", instante.EnHoraPeninsular().ToString("dd/MM/yyyy", Cultura)].Value
        : null;

    private string ContextoFila(FilaMiTrabajo fila)
    {
        var partes = new List<string?> { TipoItemBandejaUi.Texto(fila.Item), RotuloRechazo(fila.Item) };
        if (_agrupar == AgruparMiTrabajo.Severidad) partes.Add(fila.TenantNombre);
        if (!(_agrupar == AgruparMiTrabajo.Tenant && _orden == OrdenMiTrabajo.Cliente)) partes.Add(fila.Item.ClienteNombre);
        return string.Join(" · ", partes.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static TonoBadge TonoSeveridad(SeveridadMiTrabajo severidad) => severidad switch
    {
        SeveridadMiTrabajo.Bloqueo => TonoBadge.Peligro,
        SeveridadMiTrabajo.Actuacion => TonoBadge.Info,
        SeveridadMiTrabajo.Proximo => TonoBadge.Advertencia,
        _ => TonoBadge.Neutro
    };

    private static string Empresas(int n) => MiTrabajoVista.Plural(n, "EmpresasUna", "EmpresasVarias");

    private static string EmpresasConsultadas(int n) => MiTrabajoVista.Plural(n, "EmpresasConsultadasUna", "EmpresasConsultadasVarias");

    private static string SubtituloCartera(FilaCarteraMiTrabajo tenant) => tenant.Total == 0
        ? TextosMiTrabajo.Texto(tenant.AlcanceCero ? "SinAsignacionCartera" : "SinTrabajoPendiente")
        : tenant.Bloqueos == 0
            ? TextosMiTrabajo.Texto("SinBloqueos")
            : MiTrabajoVista.Plural(tenant.Bloqueos, "BloqueosUno", "BloqueosVarios");

    private static string Iniciales(string nombre) => string.Concat(nombre
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(p => char.IsLetter(p[0]))
        .Take(2)
        .Select(p => char.ToUpperInvariant(p[0])));
}
