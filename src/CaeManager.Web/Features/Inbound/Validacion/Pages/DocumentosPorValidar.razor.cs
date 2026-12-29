using CaeManager.Application.Common;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.Validacion.Pages;

public partial class DocumentosPorValidar : IDisposable
{
    [Inject] private IServicioValidacionInbound Servicio { get; set; } = default!;
    [Inject] private ColaEnCursoValidacion ColaEnCurso { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private ToastService Toast { get; set; } = default!;
    [Inject] private ContextWorkspaceService Workspace { get; set; } = default!;
    [Inject] private FilasPorValidarEnPantalla EnPantalla { get; set; } = default!;
    [Inject] private ITenantActual Tenant { get; set; } = default!;
    [Inject] private IPersonaEnCentroPorValidar PersonasEnCentro { get; set; } = default!;

    // Solo identificadores: nunca el nombre ni el DNI en la dirección.
    [SupplyParameterFromQuery(Name = "centro")] public string? CentroDeLaPersona { get; set; }
    [SupplyParameterFromQuery(Name = "trabajador")] public string? TrabajadorFiltrado { get; set; }

    private PersonaEnCentro? _persona;
    private (string? Centro, string? Trabajador) _direccionLeida;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    // «Sin agrupar» la añade el propio desplegable.
    private static readonly AgrupacionCola[] Agrupaciones =
        [AgrupacionCola.Requerimiento, AgrupacionCola.EmpresaContratista, AgrupacionCola.Centro, AgrupacionCola.Entidad];

    // Filtros guardados: sin backend no se guardan (shortcut: sin backend, cablear cuando entre B-21).

    private readonly HashSet<Guid> _marcados = [];

    private ColaValidacion? _cola;
    // Cuántas veces se ha leído del servidor: filtrar y paginar rehacen la lista sin leer.
    private int _lecturas;
    private int _numeroPagina = 1;
    private int _tamanoPagina = 20;
    private CancellationTokenSource? _lecturaCola;
    // Sube al retirarse la selección de Tenant, en el hilo que la retira.
    private int _retiradas;
    private bool _cargando = true;
    private bool _desechada;
    private bool _noDisponible;
    private bool _error;
    private bool _hayBase;
    private Task<AuthenticationState>? _identidadCargada;

    private string _busqueda = string.Empty;
    private string _req = string.Empty;
    private string _entidad = string.Empty;
    private string _empresa = string.Empty;
    private string _centro = string.Empty;
    private string _lectura = string.Empty;
    private bool _mostrarMasFiltros;
    private string _tramo = string.Empty;
    private AgrupacionCola _agrupar = AgrupacionCola.Requerimiento;

    private bool _confirmarLote;
    private bool _enviandoLote;
    private LoteRegistrado? _loteHecho;

    private bool HayDatos => !_error && !_noDisponible && _hayBase && _cola is not null;

    private FiltrosCola Filtros => FiltrosCon(_persona);

    private FiltrosCola FiltrosCon(PersonaEnCentro? persona) => new(
        _busqueda, _req,
        Enum.TryParse<EntidadValidable>(_entidad, out var entidad) ? entidad : null,
        _empresa, _centro,
        Enum.TryParse<ResultadoLectura>(_lectura, out var lectura) ? lectura : null,
        Enum.TryParse<TramoAntiguedad>(_tramo, out var tramo) ? tramo : null,
        persona?.Filtro);

    private bool FiltraPorPersona => _direccionLeida != default;

    private string TextoFiltroPersona => _persona switch
    {
        { Trabajador: { } trabajador, Centro: { } centro, Empresa: { } empresa } =>
            TextosValidacion["FiltroPersonaYEmpresa", trabajador, empresa, centro],
        { Trabajador: { } trabajador, Centro: { } centro } => TextosValidacion["FiltroPersona", trabajador, centro],
        _ => TextosValidacion["FiltroPersonaDesconocida"]
    };

    private string TextoSinDocumentosDePersona => _persona is { Trabajador: { } trabajador, Centro: { } centro }
        ? TextosValidacion["SinDocumentosDePersona", trabajador, centro]
        : TextosValidacion["SinDocumentosConEsteFiltro"];

    // Lo que no tiene la persona, no lo que ocultan los demás filtros: con otros filtros puestos se dice lo de siempre.
    private bool SinDocumentosDeLaPersona => _persona is not null && _cola is { } cola
        && LogicaValidacionInbound.Paginar(cola, new(1, 1, new FiltrosCola(Persona: _persona.Filtro)), cola.Ahora).Ids.Count == 0;

    private bool HayFiltrosActivos => Filtros.Hay;
    private string TextoMasFiltros => _mostrarMasFiltros ? TextosValidacion["OcultarMasFiltros"] : TextosValidacion["MostrarMasFiltros"];

    private IReadOnlyList<DocumentoPorValidar> Visibles => _cola?.Documentos ?? [];
    private int Total => _cola?.Ids.Count ?? 0;

    private IReadOnlyList<(string Titulo, IReadOnlyList<DocumentoPorValidar> Documentos)> Grupos =>
        LogicaValidacionInbound.Agrupar(Visibles, _agrupar);

    private string TituloPagina => $"{TextosValidacion["DocumentosPorValidar"]} — {Marca.Nombre}";

    private string TextoEmpezar => HayFiltrosActivos && HayDatos
        ? TextosValidacion["EmpezarValidacionFiltrada", Total]
        : TextosValidacion["EmpezarValidacion"];

    private string SubtituloCola => LogicaValidacionInbound.Subtitulo(_agrupar, TextosValidacion);

    private IReadOnlyList<OpcionAgrupar> OpcionesAgrupar =>
        [.. Agrupaciones.Select(a => new OpcionAgrupar(a.ToString(), LogicaValidacionInbound.Texto(a, TextosValidacion)))];

    private string? ClaveAgrupacion => _agrupar == AgrupacionCola.SinAgrupar ? null : _agrupar.ToString();

    private Task CambiarAgrupacion(string? clave) => Cambiar(() =>
        _agrupar = Enum.TryParse<AgrupacionCola>(clave, out var agrupacion) ? agrupacion : AgrupacionCola.SinAgrupar);

    // Vuelve a leer la cola con la página, los filtros y la agrupación vigentes, sin reabrir la pantalla.
    private Task ActualizarAsync() => _cargando ? Task.CompletedTask : CargarAsync();

    // Se traduce el rótulo una vez formado el grupo para conservar su clave y su orden.
    private string TituloGrupo(string titulo, DocumentoPorValidar primero) => _agrupar switch
    {
        AgrupacionCola.Entidad => TextoEntidad(primero.Entidad, plural: true),
        AgrupacionCola.Centro => TextoCentros(primero.Centros),
        _ => titulo
    };

    private string TextoDocumentos(int cantidad) => cantidad == 1
        ? TextosValidacion["UnDocumento"]
        : TextosValidacion["VariosDocumentos", cantidad];

    private string TextoEntidad(EntidadValidable entidad, bool plural = false) =>
        LogicaValidacionInbound.Texto(entidad, TextosValidacion, plural);

    private string TextoCentros(IReadOnlyList<string> centros) => centros.Count > 1
        ? TextosValidacion["VariosCentros", centros.Count]
        : LogicaValidacionInbound.TextoCentros(centros);

    private string TextoFiltroLectura(ResultadoLectura resultado) => LogicaValidacionInbound.TextoLecturaGeneral(resultado, TextosValidacion);

    private string ClaseFila(Guid id) => "dpv-fila fila-pulsable"
        + (Workspace.FrameActual is { Tipo: EntidadWorkspace.DocumentoPorValidar } frame && frame.EntidadId == id ? " fila-enfocada" : "")
        + (_marcados.Contains(id) ? " dpv-fila-marcada" : "");

    private Task AbrirVistaRapidaAsync(Guid id) =>
        Workspace.AbrirAsync(EntidadWorkspace.DocumentoPorValidar, id, TextosValidacion["VistaRapidaDocumento"].Value, "informacion");

    private void AlCambiarVistaRapida() => _ = InvokeAsync(StateHasChanged);

    private string TextoLoteValidado(int cantidad) => cantidad == 1
        ? TextosValidacion["UnDocumentoValidadoEnLote"]
        : TextosValidacion["DocumentosValidadosEnLote", cantidad];

    private static IReadOnlyList<OpcionEstado> Opciones(IReadOnlyList<string>? valores) =>
        valores?.Select(x => new OpcionEstado(x, x)).ToList() ?? [];

    private IReadOnlyList<OpcionEstado> OpcionesRequerimiento => Opciones(_cola?.Requerimientos);
    private IReadOnlyList<OpcionEstado> OpcionesEmpresa => Opciones(_cola?.Empresas);
    private IReadOnlyList<OpcionEstado> OpcionesCentro => Opciones(_cola?.Centros);

    private IReadOnlyList<OpcionEstado> OpcionesEntidad =>
        [.. Enum.GetValues<EntidadValidable>().Select(e => new OpcionEstado(e.ToString(), TextoEntidad(e, plural: true)))];

    private IReadOnlyList<OpcionEstado> OpcionesLectura =>
        [.. Enum.GetValues<ResultadoLectura>().Select(r => new OpcionEstado(r.ToString(), TextoFiltroLectura(r)))];

    private IReadOnlyList<OpcionFranjaEstado> OpcionesTramo =>
    [
        new(LogicaValidacionInbound.Texto(TramoAntiguedad.MenosDe24h, TextosValidacion), TonoBadge.Exito, nameof(TramoAntiguedad.MenosDe24h)),
        new(LogicaValidacionInbound.Texto(TramoAntiguedad.UnoATresDias, TextosValidacion), TonoBadge.Advertencia, nameof(TramoAntiguedad.UnoATresDias)),
        new(LogicaValidacionInbound.Texto(TramoAntiguedad.MasDeTresDias, TextosValidacion), TonoBadge.Peligro, nameof(TramoAntiguedad.MasDeTresDias))
    ];

    protected override Task OnInitializedAsync()
    {
        Workspace.OnCambio += AlCambiarVistaRapida;
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado += AlRetirarSeleccion;
        _identidadCargada = EstadoAutenticacion;
        _direccionLeida = (CentroDeLaPersona, TrabajadorFiltrado);
        return CargarAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (ReferenceEquals(_identidadCargada, EstadoAutenticacion))
        {
            // Otra dirección en la misma pantalla (un enlace a otro Trabajador): se resuelve y se lee de nuevo.
            if (_direccionLeida == (CentroDeLaPersona, TrabajadorFiltrado)) return;
            // Lo de la dirección anterior no queda a la vista ni se puede empezar mientras tanto.
            _direccionLeida = (CentroDeLaPersona, TrabajadorFiltrado);
            VaciarLista();
            _numeroPagina = 1;
            await CargarAsync();
            return;
        }
        _identidadCargada = EstadoAutenticacion;
        _direccionLeida = (CentroDeLaPersona, TrabajadorFiltrado);
        SoltarLoLeido();
    }

    // Llega en el hilo de quien retira la selección: la lectura en curso se invalida y la Vista rápida se queda sin filas aquí mismo,
    // sin esperar al turno de la lista (una continuación ya encolada iría por delante).
    private void AlRetirarSeleccion(Guid tenantId)
    {
        Interlocked.Increment(ref _retiradas);
        EnPantalla.Vaciar();
        _ = InvokeAsync(() =>
        {
            // Desechada entre medias: volver a publicar haría creer a la Vista rápida que la siguiente lista ya habló.
            if (_desechada) return;
            SoltarLoLeido();
            StateHasChanged();
        });
    }

    // Lo leído con otra identidad o con otra selección no se conserva ni se publica: queda a la vista «Reintentar».
    private void SoltarLoLeido()
    {
        _lecturaCola?.Cancel();
        _cargando = false;
        VaciarLista();
        _error = true;
        _loteHecho = null;
    }

    // Filas, marcas y persona salen juntas: ninguna acción puede partir de una lista que ya no es la de la pantalla.
    private void VaciarLista()
    {
        _cola = null;
        _persona = null;
        _marcados.Clear();
        _confirmarLote = false;
        EnPantalla.Vaciar();
    }

    private void PublicarEnPantalla()
    {
        if (_cola is null) EnPantalla.Vaciar();
        else EnPantalla.Publicar(_cola.Documentos, _cola.Ids);
    }

    private async Task CargarAsync()
    {
        if (_desechada) return;
        _lecturaCola?.Cancel();
        using var lectura = _lecturaCola = new CancellationTokenSource();
        var retiradas = _retiradas;
        _cargando = true;
        _error = false;
        try
        {
            var respuesta = await Servicio.ObtenerColaAsync(new(_numeroPagina, _tamanoPagina, FiltrosCon(null), _agrupar), lectura.Token);
            // Cancelada: otra lectura, un cambio de filtro o el desecho ya mandan sobre la pantalla.
            if (lectura.IsCancellationRequested) return;
            if (retiradas != _retiradas)
            {
                // Se suelta aquí y no solo en el turno encolado: entre medias no puede pintarse «ni cargando, ni cola, ni error».
                SoltarLoLeido();
                return;
            }

            // La persona se averigua con cada lectura y después de la cola, que antes de listar aplica los veredictos vencidos y puede
            // cambiar qué le impide entrar. Se publican a la vez: hasta entonces sigue a la vista la pareja anterior.
            PersonaEnCentro? persona = null;
            var cola = respuesta.Valor;
            if (FiltraPorPersona && cola is not null)
            {
                persona = await PersonasEnCentro.ResolverAsync(_direccionLeida.Centro, _direccionLeida.Trabajador, lectura.Token);
                if (lectura.IsCancellationRequested) return;
                if (retiradas != _retiradas)
                {
                    SoltarLoLeido();
                    return;
                }
                if (persona is null)
                {
                    VaciarLista();
                    _error = true;
                    return;
                }
                cola = LogicaValidacionInbound.Paginar(cola, new(_numeroPagina, _tamanoPagina, FiltrosCon(persona), _agrupar), cola.Ahora);
            }

            _noDisponible = !respuesta.Disponible;
            // Una cola rechazada por el servidor (Mensaje) no es una cola vacía: se dice como error, no como «no te queda nada».
            _error = respuesta.Disponible && cola is null;
            _cola = cola;
            _lecturas++;
            _persona = persona;
            _hayBase = _cola is { Requerimientos.Count: > 0 };
            _numeroPagina = _cola?.Numero ?? 1;
            PodarMarcas();
            PublicarEnPantalla();
        }
        catch (Exception)
        {
            if (!lectura.IsCancellationRequested)
            {
                if (retiradas != _retiradas)
                {
                    SoltarLoLeido();
                }
                else
                {
                    VaciarLista();
                    _error = true;
                }
            }
        }
        finally
        {
            if (_lecturaCola == lectura)
            {
                _lecturaCola = null;
                _cargando = false;
            }
        }
    }

    private Task CambiarPaginaAsync(int numero)
    {
        _numeroPagina = numero;
        return CargarAsync();
    }

    private Task CambiarTamanoAsync(int tamano)
    {
        _tamanoPagina = tamano;
        return CambiarPaginaAsync(1);
    }

    private Task BuscarAsync(string texto) => Cambiar(() => _busqueda = texto);

    private Task Cambiar(Action cambio)
    {
        cambio();
        // Se pueden plegar a mano. Al cambiar la vista, vuelve a mostrar los criterios que la restringen.
        if (_entidad != "" || _lectura != "") _mostrarMasFiltros = true;
        _lecturaCola?.Cancel();
        _cargando = false;
        _numeroPagina = 1;
        // Sin lista porque se estaba leyendo: esa lectura se ha cancelado y hace falta otra, ya con el cambio.
        if (_cola is null && !_error && !_noDisponible) return CargarAsync();
        if (_cola is not null)
        {
            _cola = LogicaValidacionInbound.Paginar(_cola, new(1, _tamanoPagina, Filtros, _agrupar), _cola.Ahora);
            PodarMarcas();
            PublicarEnPantalla();
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _desechada = true;
        Workspace.OnCambio -= AlCambiarVistaRapida;
        if (Tenant is IAvisoSeleccionRetirada seleccion) seleccion.TenantSeleccionadoRetirado -= AlRetirarSeleccion;
        _lecturaCola?.Cancel();
        EnPantalla.Retirar();
    }

    // Conserva el resto de la dirección, como la Vista rápida abierta.
    private void QuitarPersonaDeLaDireccion() => Navegacion.ActualizarFiltrosEnUrl(
        new Dictionary<string, string?> { ["centro"] = null, ["trabajador"] = null });

    private Task LimpiarFiltros()
    {
        var conPersona = FiltraPorPersona;
        var limpiar = Cambiar(() =>
        {
            _direccionLeida = default;
            _persona = null;
            _busqueda = _req = _entidad = _empresa = _centro = _lectura = _tramo = string.Empty;
        });
        if (conPersona) QuitarPersonaDeLaDireccion();
        return limpiar;
    }

    // Quita solo el filtro de la persona; los demás se conservan.
    private Task QuitarFiltroDePersona()
    {
        var quitar = Cambiar(() =>
        {
            _direccionLeida = default;
            _persona = null;
        });
        QuitarPersonaDeLaDireccion();
        return quitar;
    }

    // Las filas que entran en un lote ahora mismo: las que el Gestor CAE ve con los filtros de ahora y que son elegibles.
    // Es la única definición del lote: marcar, podar y enviar parten de ella.
    private HashSet<Guid> ElegiblesVisibles =>
        [.. Visibles.Where(d => LogicaValidacionInbound.MotivoNoLote(d, TextosValidacion) is null).Select(d => d.Id)];

    // Una fila que los filtros esconden, o que la recarga deja fuera de lote, deja de estar marcada: el lote es lo que el
    // Gestor CAE ve y puede validar, no lo que marcó antes.
    private void PodarMarcas()
    {
        var elegibles = ElegiblesVisibles;
        _marcados.RemoveWhere(id => !elegibles.Contains(id));
    }

    private Task EmpezarAsync(IReadOnlyList<Guid> ids)
    {
        // Un clic que ya venía de camino cuando la lista se retiró no abre nada.
        if (ids.Count > 0) ColaEnCurso.AbrirPrimero(ids, Navegacion);
        return Task.CompletedTask;
    }

    private Task AbrirAsync(Guid id)
    {
        if (_cola is not { } cola || !cola.Ids.Contains(id)) return Task.CompletedTask;
        ColaEnCurso.Fijar(cola.Ids);
        Navegacion.NavigateTo($"/inbound/validacion/{id}");
        return Task.CompletedTask;
    }

    private void AlternarMarca(Guid id, bool marcada)
    {
        if (!marcada)
        {
            _marcados.Remove(id);
            return;
        }

        // El navegador puede reactivar una casilla deshabilitada: el servidor del circuito no se fía del atributo disabled.
        var documento = _cola?.Documentos.FirstOrDefault(d => d.Id == id);
        if (documento is null || LogicaValidacionInbound.MotivoNoLote(documento, TextosValidacion) is not null)
        {
            _marcados.Remove(id);
            return;
        }

        var tope = _cola?.TopeLote ?? 0;
        if (tope > 0 && _marcados.Count >= tope)
        {
            Toast.Mostrar(TextosValidacion["TopeLote", tope]);
            return;
        }

        _marcados.Add(id);
    }

    private async Task ValidarLoteAsync()
    {
        _enviandoLote = true;
        try
        {
            // Solo las filas que el Gestor CAE sigue viendo y que siguen siendo elegibles: una marca oculta no entra en el lote.
            var elegibles = ElegiblesVisibles;
            IReadOnlyList<Guid> ids = [.. _marcados.Where(elegibles.Contains)];
            if (ids.Count == 0)
            {
                // Defensa en profundidad: la poda deja las marcas dentro del lote, así que solo se llega aquí con la barra ya cerrada.
                _marcados.Clear();
                return;
            }

            var respuesta = await Servicio.ValidarLoteAsync(ids);
            if (!respuesta.Disponible)
                Toast.Mostrar(TextosValidacion["LoteNoDisponible"]);
            else if (respuesta.Mensaje is not null)
                Toast.Mostrar(respuesta.Mensaje);
            else if (respuesta.Valor is { } lote)
            {
                _loteHecho = lote;
                _marcados.Clear();
                await CargarAsync();
            }
        }
        finally
        {
            _enviandoLote = false;
            _confirmarLote = false;
        }
    }

    private async Task DeshacerLoteAsync()
    {
        if (_loteHecho is not { } lote) return;
        var respuesta = await Servicio.DeshacerLoteAsync(lote.LoteId);
        if (respuesta.Aceptada)
        {
            _loteHecho = null;
            Toast.Mostrar(TextosValidacion["LoteDeshecho"]);
            await CargarAsync();
            return;
        }

        // Si falla, el aviso se queda con su botón: es la única vía para volver a intentarlo. Si el plazo venció mientras tanto, el
        // aviso se cierra y el texto no puede pedir otro intento; por eso se mira después de releer, justo antes de cerrarlo.
        await CargarAsync();
        var vencido = _avisoLote is not { Vencido: false };
        Toast.Mostrar(respuesta.Mensaje ?? TextosValidacion[vencido ? "ErrorDeshacer" : "ErrorDeshacerLote"]);
        if (_avisoLote is { } aviso) await aviso.ReactivarAsync();
    }

    private AvisoDeshacer? _avisoLote;

    // Vencido el plazo de Deshacer, la lista se relee: ya puede enseñar en qué quedó el lote.
    private Task CerrarAvisoLote()
    {
        _loteHecho = null;
        return CargarAsync();
    }
}
