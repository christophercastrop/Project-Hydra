using System.Globalization;
using Microsoft.Extensions.Logging;
using CaeManager.Web.Features.Centros.Components;
using CaeManager.Web.Features.Documentos;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionEmpresasDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionRequeridaDeCentro;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentroPorId;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Visitas.Queries.ObtenerProximaVisitaPorCentro;
using CaeManager.Domain.Centros;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Centros.Pages;

/// <summary>
/// Centro 360 (Centro 360 TALVEG, Parte XVI PROMPT 13) — la "segunda pantalla"
/// a la que se llega al pedir ver un centro por completo, ya sea desde el
/// enlace "Ver Centro 360" de la vista previa recortada de /centros
/// (AcordeonAsignacionesCentro.SoloIncidencias) o directamente por URL.
///
/// La edición de Información y Requisitos sigue en CentroWorkspacePanel. La ficha muestra
/// los requisitos aplicables y la documentación de las Empresas empleadoras, mediante lecturas
/// autorizadas diferidas. También compone la cabecera, Visitas, Trabajadores, Ficha e Historial;
/// no añade comandos ni cambia la configuración del Centro.
/// </summary>
public partial class CentroDetalle : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    [Parameter] public Guid CentroId { get; set; }
    [Parameter, SupplyParameterFromQuery(Name = "pestana")] public string? Pestana { get; set; }

    /// <summary>
    /// Filtros de la barra de trabajo, en la URL. Viajan ahí para que un
    /// centro filtrado se pueda enlazar y para que recargar no pierda lo que
    /// el gestor estaba mirando — igual que el resto de listas de la
    /// aplicación.
    /// </summary>
    [Parameter, SupplyParameterFromQuery(Name = "q")] public string? Busqueda { get; set; }

    [Parameter, SupplyParameterFromQuery(Name = "estado")] public string? Estado { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;
    private ILogger Logger => LoggerFactory.CreateLogger(GetType());

    private int? _numeroTrabajadores;

    private void ActualizarResumenTrabajadores((Guid CentroId, int? Trabajadores) resumen)
    {
        if (resumen.CentroId != CentroId) return;
        _numeroTrabajadores = resumen.Trabajadores;
    }

    private const string PestanaTrabajadores = "trabajadores";
    private const string PestanaDocumentacionCentro = "documentacion-centro";
    private const string PestanaRequisitos = "requisitos";
    private const string PestanaVisitas = "visitas";
    private const string PestanaFicha = "ficha";
    private const string PestanaHistorial = "historial";
    private const string PestanaConversaciones = "conversaciones";

    private bool HayAccesoFicha => _detalle is { } d &&
        (!string.IsNullOrWhiteSpace(d.Direccion) || d.FichaVisible &&
            (d.HorarioAcceso is not null || d.ControlAccesosNombre is not null || d.ControlAccesosTelefono is not null));
    private bool HayDatosBasicosFicha => _detalle is { } d &&
        (!string.IsNullOrWhiteSpace(d.CodigoCentro) || !string.IsNullOrWhiteSpace(d.Contacto) || d.ContratoVigenteHasta is not null);
    private bool HayPrevencionFicha => _detalle is { FichaVisible: true } d &&
        (d.TecnicoPrevencionNombre is not null || d.TecnicoPrevencionCorreo is not null || d.TecnicoPrevencionTelefono is not null
            || d.TrabajosEnAltura is not null || d.EspaciosConfinados is not null || d.AtmosferasExplosivas is not null);
    // Decisión de producto (2026-10-16): en Outbound un Centro nace vacío. Quien puede leer la ficha ve
    // siempre las cajas de Acceso y Prevención; sin datos muestran un estado vacío con «Configurar»,
    // nunca un «No» por defecto. Ningún campo de estas cajas genera requisitos ni entra en el cumplimiento.
    private bool AccesoSinConfigurar => _detalle is { } d && string.IsNullOrWhiteSpace(d.Direccion)
        && d.HorarioAcceso is null && d.ControlAccesosNombre is null && d.ControlAccesosTelefono is null;
    private bool PrevencionSinConfigurar => !HayPrevencionFicha;
    private bool MuestraCajaAcceso => HayAccesoFicha || _detalle is { FichaVisible: true };
    private bool MuestraCajaPrevencion => _detalle is { FichaVisible: true };
    private bool _editarFichaVisible;

    // Solo cambia el orden de presentación: _visitas[0] conserva la ventana de riesgo que eligió el lector.
    private IReadOnlyList<VisitaResumenDto> VisitasParaMostrar => _visitas
        .OrderBy(v => v.FechaInicio).ThenBy(v => v.FechaFin).ThenBy(v => v.VisitaId).ToList();
    private string _pestana = PestanaTrabajadores;
    private string? _pestanaDeLaUrl;

    /// <summary>Causas del ámbito Trabajador del Centro, agrupadas por Trabajador (las que no traen Trabajador no se pueden contar).</summary>
    private IEnumerable<IGrouping<Guid?, IncidenciaCentroDto>> CausasPorTrabajador => _resumen is null ? [] : _resumen.Recuentos.Vencidas
        .Concat(_resumen.Recuentos.Proximas)
        .Where(i => i.Ambito == AmbitoCausa.Trabajador && i.TrabajadorId is not null)
        .GroupBy(i => i.TrabajadorId);

    /// <summary>
    /// Trabajadores con incidencia: los que tienen alguna causa que no es solo «por vencer» (misma regla que el bloque Empresa,
    /// <see cref="IncidenciaCentroDto.HayIncidencia"/>). Un Trabajador cuyos documentos solo vencen pronto no cuenta aquí.
    /// </summary>
    private int TrabajadoresConIncidencias => CausasPorTrabajador.Count(g => IncidenciaCentroDto.HayIncidencia(g));

    /// <summary>Trabajadores cuyas causas son todas «por vencer»: se avisan aparte (contador sin alerta, nunca en rojo), no como incidencia.</summary>
    private int TrabajadoresSoloPorVencer => CausasPorTrabajador.Count(g => !IncidenciaCentroDto.HayIncidencia(g));

    /// <summary>
    /// Contador de la pestaña «Trabajadores»: con incidencias reales, su número en alerta; sin ellas pero con Trabajadores por
    /// vencer, ese número sin alerta (ContadorPestana no tiene tono ámbar; DECISION_LOG 2026-11-07, punto 3: «Por vencer» no es incidencia); sin nada, «0» como siempre.
    /// </summary>
    private ContadorPestana ContadorTrabajadores()
    {
        var conIncidencia = TrabajadoresConIncidencias;
        if (conIncidencia > 0 || TrabajadoresSoloPorVencer == 0)
            return new ContadorPestana(conIncidencia,
                Textos[conIncidencia == 1 ? "GlosaTrabajadorConIncidencias" : "GlosaTrabajadoresConIncidencias"],
                EnAlerta: conIncidencia > 0);

        var porVencer = TrabajadoresSoloPorVencer;
        return new ContadorPestana(porVencer,
            Textos[porVencer == 1 ? "GlosaTrabajadorPorVencer" : "GlosaTrabajadoresPorVencer"], EnAlerta: false);
    }

    // Centro 360 del 20-10: el estado se rotula con la plataforma del primer canal de gestión por plataforma; sin él, el rótulo genérico.
    private string? NombrePlataformaCentro => _canales
        .FirstOrDefault(c => c.Tipo == TipoCanalGestion.Plataforma && !string.IsNullOrWhiteSpace(c.ProveedorPlataformaCaeNombre))
        ?.ProveedorPlataformaCaeNombre;

    // Orden de la maqueta: primero lo que bloquea (Rechazado o Pendiente de subir), luego lo pendiente de validar, luego el resto.
    private IEnumerable<(DocumentacionEmpresaCentroDto Empresa, DocumentoEmpresaCentroDto Documento)> DocumentosEmpresaOrdenados =>
        _documentacionEmpresas
            .SelectMany(e => e.Documentos.Select(d => (Empresa: e, Documento: d)))
            .OrderBy(x => OrdenDocumentoEmpresa(x.Documento));

    private static int OrdenDocumentoEmpresa(DocumentoEmpresaCentroDto documento) => BloqueaPlataforma(documento) ? 0
        : documento.AcreditacionesEnElCentro?.Any(a => a.Estado == EstadoAcreditacion.Subida) == true ? 1 : 2;

    /// <summary>
    /// Bloque 4 del 21-10: las Empresas subcontratadas con documentación exigida en el Centro, cada una en su desplegable de
    /// «Documentación Empresa». Salen tras las Empresas del Centro, en el orden en que las devuelve la consulta.
    /// </summary>
    private IEnumerable<DocumentacionEmpresaCentroDto> SubcontratasConDocumentos =>
        _documentacionEmpresas.Where(e => e.DesdeRelacionSubcontrata && e.Documentos.Count > 0);

    /// <summary>Desplegables de Subcontrata abiertos mientras dure la vista: todos nacen plegados, como los grupos de «Agrupar».</summary>
    private readonly GruposAbiertos _subcontratasAbiertas = new();

    /// <summary>Subcontratas cuya lista de documentos ya se pidió completa («Ver los N restantes»).</summary>
    private readonly HashSet<Guid> _subcontratasCompletas = [];

    /// <summary>Orden dentro de una Subcontrata: lo que cuenta la pastilla de incidencias va primero, para que «Ver los N restantes» nunca esconda un rojo.</summary>
    private static int OrdenDocumentoSubcontrata(DocumentoEmpresaCentroDto documento) =>
        DocumentoConIncidencia(documento) ? 0 : OrdenDocumentoEmpresa(documento);

    /// <summary>Un documento «con incidencia» es el que bloquea en la plataforma o está en rojo en TALVEG (vencido o faltante).</summary>
    private static bool DocumentoConIncidencia(DocumentoEmpresaCentroDto documento) =>
        BloqueaPlataforma(documento) || EstadoDocumentoFicha360.Tono(documento.Estado) == TonoBadge.Peligro;

    private IReadOnlyList<PestanaDefinicion> Pestanas =>
    [
        new(PestanaTrabajadores, Textos["PestanaTrabajadores"])
        {
            Contador = ContadorTrabajadores()
        },
        // Maqueta del 20-10: el contador de «Documentación Empresa» son los documentos de la Empresa con incidencia, que antes
        // iban en un bloque al abrir «Trabajadores». Una pestaña sin nada que contar no enseña «0».
        new(PestanaDocumentacionCentro, Textos["PestanaDocumentacionCentro360"])
        {
            Contador = IncidenciasEmpresaHeader.Count > 0
                ? new ContadorPestana(IncidenciasEmpresaHeader.Count,
                    Textos[GlosaDocumentosEmpresa(IncidenciasEmpresaHeader)],
                    // En alerta (rojo) solo con vencidos, pendientes o bloqueos; con solo documentos por vencer, sin alerta.
                    EnAlerta: IncidenciaCentroDto.HayIncidencia(IncidenciasEmpresaHeader))
                : null
        },
        new(PestanaRequisitos, Textos["PestanaRequisitos360"]),
        new(PestanaVisitas, Textos["PestanaVisitas"])
        {
            Contador = _visitas.Count > 0 ? new ContadorPestana(_visitas.Count, Textos["VisitasProgramadas360"]) : null
        },
        .. HayPestanaConversaciones
            ? [new PestanaDefinicion(PestanaConversaciones, Textos["PestanaConversaciones"])]
            : Array.Empty<PestanaDefinicion>(),
        new(PestanaFicha, Textos["PestanaFicha"]),
        new(PestanaHistorial, Textos["PestanaHistorial"])
    ];

    /// <summary>La pestaña se ofrece cuando la consulta da la lectura (no es null) o cuando falló para alguien del equipo, para poder reintentar.</summary>
    private bool HayPestanaConversaciones => _conversaciones is not null || (_errorConversaciones && _detalle?.NotaInternaVisible == true);

    private async Task CambiarPestana(string pestana)
    {
        _pestana = pestana;
        _pestanaDeLaUrl = pestana == PestanaTrabajadores ? null : pestana;
        NavigationManager.ActualizarFiltroEnUrl("pestana", _pestanaDeLaUrl);
        await CargarLecturasFase2Async();
    }

    private CentroDetalleDto? _detalle;
    private CentroListaDto? _resumen;
    private IReadOnlyList<VisitaResumenDto> _visitas = [];
    private IReadOnlyList<CanalGestionResumenDto> _canales = [];
    /// <summary><c>null</c>: quien consulta no tiene esta lectura, o ningún módulo aporta la pestaña.</summary>
    private object? _conversaciones;
    private PestanaConversacionesDeCentro? PestanaHablado => PestanasHablado.FirstOrDefault();
    private BloqueComoSeEntraDeCentro? BloqueComoSeEntra => BloquesComoSeEntra.FirstOrDefault();
    private bool _errorConversaciones;
    /// <summary><c>null</c>: no se ha podido leer. No equivale a que no haya nada que reclamar.</summary>
    private int? _documentosPorReclamar = 0;

    /// <summary>
    /// Por qué cada Trabajador está bloqueado en ESTE Centro (<see cref="IEvaluacionDeAccesoPorCentroService"/>, la misma regla y
    /// los mismos datos que Mi trabajo). «Bloqueado» es un estado del Trabajador, nunca del Centro: el Centro enseña el detalle.
    /// </summary>
    private IReadOnlyList<DocumentacionBloqueantePendienteDto> _bloqueos = [];
    private bool _errorBloqueos;
    private bool _cargando = true;
    private bool _error;
    /// <summary>
    /// La consulta devolvió null: la ficha no está en el Tenant activo (o no existe; es el mismo estado, § 4.5).
    /// No es un fallo transitorio, así que no lleva «Reintentar»: lo pinta <c>FichaNoEncontrada</c>.
    /// </summary>
    private bool _noEncontrada;
    private bool _cargandoCanales = true;

    /// <summary>
    /// Centro que esta instancia tiene cargado. La ruta es una sola
    /// (<c>/centros/{id}</c>): Blazor reutiliza esta instancia al pasar de un
    /// centro a otro, y sin esto cada cambio de filtro en la URL relanzaría la
    /// carga entera.
    /// </summary>
    private Guid? _centroCargado;

    /// <summary>
    /// Generación del centro que se enseña, y un contador por carga. Cambiar de
    /// centro y retirar la página los suben: cada respuesta compara el suyo
    /// antes de escribir y, si ya no es el vigente, se descarta. Abrir otro
    /// centro con una carga en vuelo no puede pintar el anterior.
    /// </summary>
    private int _generacion;
    private int _cargaDetalle;
    private int _cargaCanales;

    /// <summary>
    /// Los contadores impiden que una respuesta tardía escriba; esto corta la
    /// consulta misma. Todas las consultas de esta página llevan su token y
    /// <see cref="Dispose"/> lo cancela: al navegar fuera, lo que estaba en
    /// vuelo deja de ocupar el DbContext del circuito. El token se copia al
    /// inicializar porque leer <c>Token</c> de un
    /// <see cref="CancellationTokenSource"/> ya desechado lanza.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private CancellationToken _cancelacion;

    private string _busqueda = string.Empty;
    private string _estadoFiltro = string.Empty;
    private string? _busquedaDeLaUrl;
    private string? _estadoDeLaUrl;

    private IReadOnlyList<IncidenciaCentroDto> IncidenciasEmpresaHeader =>
        _resumen is null
            ? []
            : _resumen.Recuentos.Vencidas.Concat(_resumen.Recuentos.Proximas).Where(i => i.Ambito == AmbitoCausa.Empresa).ToList();

    /// <summary>Clave de la glosa del contador de «Documentación Empresa»: «con incidencia» solo si la hay; si no, «por vencer».</summary>
    private static string GlosaDocumentosEmpresa(IReadOnlyList<IncidenciaCentroDto> documentos) =>
        (IncidenciaCentroDto.HayIncidencia(documentos), documentos.Count == 1) switch
        {
            (true, true) => "GlosaDocumentoEmpresaConIncidencia",
            (true, false) => "GlosaDocumentosEmpresaConIncidencia",
            (false, true) => "GlosaDocumentoEmpresaPorVencer",
            (false, false) => "GlosaDocumentosEmpresaPorVencer"
        };

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
        new[] { new BreadcrumbElemento("Centros"), new BreadcrumbElemento(_detalle?.Nombre ?? "…") };

    protected override void OnInitialized()
    {
        _cancelacion = _ciclo.Token;
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;
    }

    /// <summary>
    /// El panel «Requisitos del Centro» vive en MainLayout y guarda sin pasar por esta página: avisa por
    /// <see cref="ContextWorkspaceService.OnEntidadGuardada"/> (mismo patrón que los listados). Sin este aviso, las pestañas
    /// «Requisitos» y «Documentación», y los bloqueos, seguían enseñando lo anterior hasta recargar la página.
    /// </summary>
    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo == EntidadWorkspace.Centro && id == CentroId)
            _ = InvokeAsync(RecargarTrasGuardarEnPanelAsync);
    }

    /// <summary>
    /// Relee en silencio (sin <c>CargarAsync</c>, que cambia la ficha entera por el esqueleto de carga y desmonta los
    /// componentes hijos, con los borradores): las lecturas de las pestañas «Requisitos» y «Documentación» se invalidan y la
    /// activa se vuelve a pedir ya; la otra se pide al abrirla. Hueco conocido: los contadores de la cabecera y los bloqueos
    /// se actualizan en la siguiente carga de la página.
    /// </summary>
    private async Task RecargarTrasGuardarEnPanelAsync()
    {
        _lecturaRequisitosCentro = null;
        _lecturaDocumentacionCentro = null;
        try
        {
            await CargarLecturasFase2Async(silenciosa: true);
        }
        catch (Exception)
        {
            // El guardado ya es firme: la pestaña conserva lo anterior y se vuelve a pedir al abrirla.
        }
        StateHasChanged();
    }

    /// <summary>
    /// Solo recarga cuando cambia el centro. Los filtros de la barra de trabajo
    /// también llegan por aquí (viajan en la URL) y no tocan ninguna consulta:
    /// filtran client-side lo ya cargado.
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!string.Equals(_pestanaDeLaUrl, Pestana, StringComparison.Ordinal))
        {
            _pestanaDeLaUrl = Pestana;
            _pestana = Pestana is PestanaVisitas or PestanaFicha or PestanaHistorial or PestanaDocumentacionCentro or PestanaRequisitos or PestanaConversaciones ? Pestana : PestanaTrabajadores;
        }

        AdoptarFiltrosDeLaUrl();

        if (_centroCargado == CentroId)
        {
            // «Atrás» a una pestaña que esta persona no tiene: a la de entrada, no a un cuerpo en blanco.
            if (!_cargando && _pestana == PestanaConversaciones && !HayPestanaConversaciones)
                _pestana = PestanaTrabajadores;
            await CargarLecturasFase2Async();
            return;
        }

        _centroCargado = CentroId;
        ReiniciarParaNuevoCentro();
        await CargarAsync();
    }

    /// <summary>
    /// Los filtros de la URL se adoptan cuando cambian AHÍ FUERA —un deep link,
    /// el botón «atrás»—, no cada vez que se repinta: releerlos siempre pisaría
    /// lo que se está tecleando, porque <c>CampoTexto</c> tarda 300 ms en
    /// avisar y la URL va por detrás de la tecla.
    /// </summary>
    private void AdoptarFiltrosDeLaUrl()
    {
        if (!string.Equals(_busquedaDeLaUrl, Busqueda, StringComparison.Ordinal))
        {
            _busquedaDeLaUrl = Busqueda;
            _busqueda = Busqueda ?? string.Empty;
        }

        if (!string.Equals(_estadoDeLaUrl, Estado, StringComparison.Ordinal))
        {
            _estadoDeLaUrl = Estado;
            _estadoFiltro = Estado ?? string.Empty;
        }
    }

    private void Buscar(string valor)
    {
        _busqueda = valor;
        _busquedaDeLaUrl = string.IsNullOrWhiteSpace(valor) ? null : valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
    }

    private void CambiarEstado(string? valor)
    {
        _estadoFiltro = valor ?? string.Empty;
        _estadoDeLaUrl = string.IsNullOrWhiteSpace(valor) ? null : valor;
        NavigationManager.ActualizarFiltroEnUrl("estado", valor);
    }

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro);

    /// <summary>
    /// Quitar los filtros también los quita de la URL, en una sola navegación:
    /// una pantalla sin filtro cuya URL siga llevándolos los repone en cuanto
    /// alguien recarga o comparte el enlace.
    /// </summary>
    private void LimpiarFiltros()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _busquedaDeLaUrl = null;
        _estadoDeLaUrl = null;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?> { ["q"] = null, ["estado"] = null });
    }

    /// <summary>Invalida cualquier carga en vuelo: su respuesta ya no escribirá nada.</summary>
    private void InvalidarCargas()
    {
        _generacion++;
        _cargaDetalle++;
        _cargaCanales++;
        InvalidarLecturaActiva();
    }

    /// <summary>
    /// Nada del centro anterior sobrevive al cambio: ni sus datos, ni su menú
    /// de acciones abierto, ni el recuento que decide si «Reclamar
    /// documentación» tiene objeto.
    /// </summary>
    private void ReiniciarParaNuevoCentro()
    {
        InvalidarCargas();

        _documentacionEmpresas = [];
        _subcontratasAbiertas.PlegarTodos();
        _subcontratasCompletas.Clear();
        _requisitosCentro = [];
        _filtroRequisitos = string.Empty;
        _requisitosDesplegados.Clear();
        _lecturaDocumentacionCentro = null;
        _lecturaRequisitosCentro = null;
        _detalle = null;
        _resumen = null;
        _numeroTrabajadores = null;
        _visitas = [];
        _canales = [];
        _conversaciones = null;
        _errorConversaciones = false;
        _documentosPorReclamar = 0;
        _bloqueos = [];
        _errorBloqueos = false;
        _error = false;
        _cargandoCanales = true;
    }

    private async Task CargarAsync()
    {
        var carga = ++_cargaDetalle;
        InvalidarLecturaActiva();
        var centroId = CentroId;
        _cargando = true;
        _error = false;
        _noEncontrada = false;

        try
        {
            var detalle = await Mediator.Send(new ObtenerCentroPorIdQuery(centroId), _cancelacion);
            if (carga != _cargaDetalle) return;
            _detalle = detalle;
            if (_detalle is null)
            {
                _noEncontrada = true;
                return;
            }


            var pagina = await Mediator.Send(new ObtenerCentrosQuery(
                Busqueda: null, ClienteId: null, Pagina: 1, TamanoPagina: 1, CentroId: centroId), _cancelacion);
            if (carga != _cargaDetalle) return;
            _resumen = pagina.Elementos.FirstOrDefault();

            var visitasPorCentro = await Mediator.Send(new ObtenerProximaVisitaPorCentroQuery([centroId]), _cancelacion);
            if (carga != _cargaDetalle) return;
            _visitas = visitasPorCentro.GetValueOrDefault(centroId) ?? [];

            // Cuántos documentos hay pendientes de reclamar en ESTE centro.
            // Decide si el botón "Reclamar documentación" se pinta y con qué
            // recuento: antes aparecía siempre, también cuando no había nada
            // que reclamar, y remitía al panel para que el gestor descubriera
            // allí que no había objeto. Mismo criterio de "no tumbar la
            // página" que CentroWorkspacePanel: es contexto, no el Centro. Si
            // falla, la acción se ofrece sin recuento y el panel lo lee al abrirse.
            try
            {
                var lotes = await Mediator.Send(new ObtenerLoteReclamacionQuery(CentroId: centroId), _cancelacion);
                if (carga != _cargaDetalle) return;
                _documentosPorReclamar = lotes.FirstOrDefault()?.Documentos.Count ?? 0;
            }
            catch (Exception)
            {
                if (carga == _cargaDetalle)
                    _documentosPorReclamar = null;
            }

            await CargarBloqueosAsync(carga, centroId);
            if (carga != _cargaDetalle) return;

            await CargarConversacionesAsync(carga, centroId);
            if (carga != _cargaDetalle) return;

            // Guarda defensiva, mismo motivo que TrabajadorDetalle: la página ya no se
            // prerenderiza (prerender: false), pero si volviera a hacerlo,
            // OnParametersSetAsync correría también en el prerenderizado estático
            // de una carga en frío, y un "_ = " sin await ahí dejaría esta tarea
            // en vuelo cuando ASP.NET Core ya liberó el scope de DI al terminar esa
            // fase, tirando el DbContext a mitad de consulta (reportado en
            // producción vía Sentry: ObjectDisposedException sobre
            // IServiceProvider, mismo patrón exacto de pila que causó la carga en
            // frío colgada de Trabajador 360). Hoy la condición es siempre cierta.
            if (RendererInfo.IsInteractive)
                _ = CargarCanalesAsync();
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
                _error = true;
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargando = false;
        }

        if (carga == _cargaDetalle && !_error)
            await CargarLecturasFase2Async();
    }

    /// <summary>
    /// Trabajadores bloqueados en este Centro. Si falla no tumba la página, pero la lista de Trabajadores lo dice y ofrece
    /// reintentar: una lista vacía se leería como «nadie bloqueado».
    /// </summary>
    private async Task CargarBloqueosAsync(int carga, Guid centroId)
    {
        try
        {
            var bloqueos = await Mediator.Send(new ObtenerDocumentacionBloqueantePendienteQuery(centroId), _cancelacion);
            if (carga != _cargaDetalle) return;
            _bloqueos = bloqueos;
            _errorBloqueos = false;
        }
        catch (Exception)
        {
            if (carga != _cargaDetalle) return;
            _bloqueos = [];
            _errorBloqueos = true;
        }
    }

    private Task ReintentarBloqueosAsync() => CargarBloqueosAsync(_cargaDetalle, CentroId);

    /// <summary>Contexto, no el Centro: si falla no tumba la página, y la pestaña ofrece reintentar.</summary>
    private async Task CargarConversacionesAsync(int carga, Guid centroId)
    {
        // El error no se borra hasta tener respuesta: al reintentar, la pestaña activa no desaparece de la barra.
        try
        {
            var conversaciones = PestanaHablado is { } pestana
                ? await pestana.Cargar(Mediator, centroId, _cancelacion)
                : null;
            if (carga != _cargaDetalle) return;
            _conversaciones = conversaciones;
            _errorConversaciones = false;
            // Enlace a una pestaña que esta persona no tiene: a la de entrada, no a un cuerpo en blanco.
            if (_pestana == PestanaConversaciones && conversaciones is null)
                _pestana = PestanaTrabajadores;
        }
        catch (Exception)
        {
            if (carga != _cargaDetalle) return;
            _conversaciones = null;
            _errorConversaciones = true;
            // Sin pestaña que respalde el aviso de error, a la de entrada.
            if (_pestana == PestanaConversaciones && !HayPestanaConversaciones)
                _pestana = PestanaTrabajadores;
        }
    }

    private Task ReintentarConversacionesAsync() => CargarConversacionesAsync(_cargaDetalle, CentroId);

    /// <summary>Aparte del resto: "Canales de gestión" se muestra en Ficha, no debe bloquear el render de la cabecera ni del cuerpo si tarda o falla.</summary>
    private async Task CargarCanalesAsync()
    {
        var carga = ++_cargaCanales;
        var centroId = CentroId;
        _cargandoCanales = true;
        try
        {
            var canales = await Mediator.Send(new ObtenerCanalesGestionDeCentroQuery(centroId), _cancelacion);
            if (carga != _cargaCanales) return;
            _canales = canales;
        }
        catch (Exception ex)
        {
            if (carga == _cargaCanales)
            {
                // Sin aviso, la tarjeta vacía se leería como «este Centro no tiene canales».
                _canales = [];
                Logger.LogWarning("No se pudieron cargar los canales de gestión del Centro {CentroId}: {TipoExcepcion}.", centroId, ex.GetType().Name);
                ToastService.Mostrar(Textos["ToastCanalesNoCargados"].Value, TonoToast.Error);
            }
        }
        finally
        {
            if (carga == _cargaCanales)
            {
                _cargandoCanales = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// Al navegar fuera se invalida lo que estuviera en vuelo y se cancela la
    /// consulta emitida. La cancelación llega como una excepción que el catch
    /// de cada carga ya descarta, porque su contador dejó de ser el vigente.
    /// Solo <see cref="IDisposable"/>: esta página no implementa
    /// <c>IAsyncDisposable</c>, así que este es el único que Blazor llama.
    /// </summary>
    public void Dispose()
    {
        WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;
        InvalidarCargas();
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    private bool _confirmarEliminarVisible;
    private bool _eliminando;

    /// <summary>
    /// D-16: baja lógica del Centro desde su ficha (mismo EliminarCentroCommand que la baja en
    /// lote de /centros: oculta el Centro y da de baja sus asignaciones activas). El aviso ofrece
    /// «Deshacer» (RestaurarCentroCommand), como Empresa.
    /// </summary>
    private async Task ConfirmarEliminarAsync()
    {
        if (_eliminando) return;
        _eliminando = true;
        var id = CentroId;
        var nombre = _detalle?.Nombre ?? string.Empty;

        try
        {
            var resultado = await Mediator.Send(new EliminarCentroCommand(id));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            WorkspaceService.RetirarSiEstaAbierto(EntidadWorkspace.Centro, [id]);
            _confirmarEliminarVisible = false;
            ToastService.Mostrar(Textos["ToastCentroEliminado", nombre].Value, TonoToast.Exito, "Deshacer", () => DeshacerEliminarAsync(id));
            NavigationManager.NavigateTo("/centros");
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            // Pudo guardarse, y otra persona pudo restaurarlo después: se enseña lo que hay antes de volver a decidir.
            _confirmarEliminarVisible = false;
            ToastService.Mostrar(Textos["ToastCentroEliminadoSinConfirmar"].Value, TonoToast.Advertencia);
            await CargarAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ToastCentroEliminadoError"].Value, TonoToast.Error);
        }
        finally
        {
            _eliminando = false;
        }
    }

    private async Task DeshacerEliminarAsync(Guid id)
    {
        var resultado = await Mediator.Send(new RestaurarCentroCommand(id));
        if (resultado.EsFallido)
            ToastService.MostrarError(resultado.Error);
        else
            ToastService.Mostrar(Textos["ToastCentroRestaurado"].Value, TonoToast.Exito);
    }

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            NavigationManager.NavigateTo("/centros");
    }

    private void AbrirInformacion() =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Centro, CentroId, _detalle?.Nombre ?? string.Empty, "informacion");

    private void AbrirPlataforma() =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Centro, CentroId, _detalle?.Nombre ?? string.Empty, "plataforma");

    private void AbrirClienteEmpresarial() =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Cliente, _detalle!.ClienteId, _detalle.ClienteRazonSocial, "informacion");

    private void ProgramarVisita() =>
        NavigationManager.NavigateTo($"/visitas?centroId={CentroId}");

    /// <summary>
    /// "Generar informe del centro" del mockup no describe un informe nuevo —
    /// /reportes ya genera Vigencia documental/Incidencias/Asignaciones con
    /// alcance por Centro (GenerarInformeVigenciaQuery/GenerarInformeAsignacionesQuery,
    /// ambas con CentroId). Es un deep-link que preselecciona cliente y centro,
    /// mismo patrón que "Desglosar por cliente" de Inicio.
    /// </summary>
    private void GenerarInformeDelCentro() =>
        NavigationManager.NavigateTo($"/reportes?clienteId={_detalle!.ClienteId}&centroId={CentroId}");

    private IReadOnlyList<DocumentacionEmpresaCentroDto> _documentacionEmpresas = [];
    private static bool BloqueaPlataforma(DocumentoEmpresaCentroDto documento) =>
        documento.AcreditacionesEnElCentro?.Any(a => a.Estado is EstadoAcreditacion.Rechazada or EstadoAcreditacion.PendienteDeSubir) == true;

    private string TextoPlataforma(EstadoAcreditacion estado) => Textos[estado switch
    {
        EstadoAcreditacion.Rechazada => "PlataformaRechazado360",
        EstadoAcreditacion.PendienteDeSubir => "PlataformaPendienteSubir360",
        EstadoAcreditacion.Subida => "PlataformaPendienteValidacion360",
        EstadoAcreditacion.Aceptada => "PlataformaValidado360",
        EstadoAcreditacion.NoRequerida => "PlataformaNoExigido360",
        _ => "PlataformaSinDatos360"
    }];

    private static TonoBadge TonoPlataforma(EstadoAcreditacion estado) => estado switch
    {
        EstadoAcreditacion.Rechazada or EstadoAcreditacion.PendienteDeSubir => TonoBadge.Peligro,
        EstadoAcreditacion.Subida => TonoBadge.Advertencia,
        EstadoAcreditacion.Aceptada => TonoBadge.Exito,
        _ => TonoBadge.Neutro
    };
    private IReadOnlyList<DocumentacionRequeridaCentroDto> _requisitosCentro = [];
    private Guid? _lecturaDocumentacionCentro;
    private Guid? _lecturaRequisitosCentro;
    private bool _cargandoLecturasFase2;
    private bool _errorLecturasFase2;
    private string? _pestanaEnLectura;
    private int _versionLectura;

    private void InvalidarLecturaActiva()
    {
        _versionLectura++;
        _pestanaEnLectura = null;
        _cargandoLecturasFase2 = false;
        _errorLecturasFase2 = false;
    }

    private Task ReintentarLecturaAsync() => CargarLecturasFase2Async();

    /// <param name="silenciosa">
    /// Relectura tras un guardado del panel: no enseña spinner ni tarjeta de error (la pestaña conserva lo que ya mostraba y
    /// se vuelve a pedir al volver a ella si la relectura falla).
    /// </param>
    private async Task CargarLecturasFase2Async(bool silenciosa = false)
    {
        if (_detalle is null || _cargando || _error) return;
        if (!silenciosa && _pestanaEnLectura == _pestana) return;
        // Sin nada leído que conservar —la lectura falló o sigue en curso—, callar la relectura enseñaría la pestaña como vacía.
        silenciosa &= !_errorLecturasFase2 && !_cargandoLecturasFase2;
        InvalidarLecturaActiva();
        if (_pestana is not (PestanaDocumentacionCentro or PestanaRequisitos)) return;
        var id = CentroId;
        var documentacion = _pestana == PestanaDocumentacionCentro;
        if ((documentacion ? _lecturaDocumentacionCentro : _lecturaRequisitosCentro) == id) return;
        var version = _versionLectura;
        _pestanaEnLectura = _pestana;
        _cargandoLecturasFase2 = !silenciosa;
        try
        {
            if (documentacion)
            {
                var resultado = await Mediator.Send(new ObtenerDocumentacionEmpresasDeCentroQuery(id), _cancelacion);
                if (version != _versionLectura) return;
                _documentacionEmpresas = resultado;
                _lecturaDocumentacionCentro = id;
            }
            else
            {
                var resultado = await Mediator.Send(new ObtenerDocumentacionRequeridaDeCentroQuery(id), _cancelacion);
                if (version != _versionLectura) return;
                _requisitosCentro = _detalle.GestionCae == ModalidadGestionCae.SinGestionCae ? [] : (resultado ?? []).Where(r => r.Aplica).ToList();
                _lecturaRequisitosCentro = id;
            }
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { }
        catch (Exception)
        {
            if (version == _versionLectura && !silenciosa) _errorLecturasFase2 = true;
        }
        finally
        {
            if (version == _versionLectura)
            {
                _pestanaEnLectura = null;
                _cargandoLecturasFase2 = false;
            }
        }
    }

    /// <summary>
    /// Tras anotar a mano un estado en la plataforma (o deshacerlo) en «Documentación Empresa»: se vuelve a leer el Centro
    /// (contadores de pestañas, bloqueos) y la tabla, para recalcular el bloqueo, el tinte y el orden de cada fila.
    /// </summary>
    private async Task RecargarTrasCambioPlataformaAsync()
    {
        _lecturaDocumentacionCentro = null;
        await CargarAsync();
    }

    // «Ver» de «Documentación Empresa»: el visor del PDF (el mismo de la lista de Documentos) sin salir del Centro.
    private bool _visorVisible;
    private Guid _visorDocumentoId;
    private string _visorTitulo = string.Empty;

    private void AbrirVisorDocumento(Guid documentoId, string titulo)
    {
        _visorDocumentoId = documentoId;
        _visorTitulo = titulo;
        _visorVisible = true;
    }

    /// <summary>Ficha 360 del Documento (<c>DocumentoDetalle</c>), destino del nombre de cada fila con Documento.</summary>
    internal static string RutaFichaDocumento(Guid documentoId) => $"/documentos/{documentoId}";

    private Task AbrirEmpresaDocumentacion(DocumentacionEmpresaCentroDto empresa) =>
        WorkspaceService.AbrirAsync(empresa.DesdeRelacionSubcontrata ? EntidadWorkspace.Subcontrata : EntidadWorkspace.Empresa,
            empresa.EmpresaId, empresa.Nombre, "documentacion");
    private void IrAEmpresaDocumentacion(DocumentacionEmpresaCentroDto empresa) =>
        NavigationManager.NavigateTo($"/{(empresa.DesdeRelacionSubcontrata ? "subcontratas" : "empresas")}/{empresa.EmpresaId}");

    // ---------- Pestaña «Requisitos»: dos bloques (Empresa / Trabajador), 5 a la vista, filtro ----------

    /// <summary>Cuántos requisitos enseña cada bloque antes de «Ver los N restantes».</summary>
    internal const int RequisitosVisiblesPorBloque = 5;

    /// <summary>Texto de «Filtrar requisitos». Estado local de la pestaña: no viaja en la URL ni toca ninguna consulta.</summary>
    private string _filtroRequisitos = string.Empty;

    /// <summary>Bloques con el resto de sus requisitos desplegado. Estado local: se reinicia al cambiar de Centro.</summary>
    private readonly HashSet<AmbitoAplicacion> _requisitosDesplegados = [];

    private void FiltrarRequisitos(string valor) => _filtroRequisitos = valor ?? string.Empty;

    private void AlternarRestantesRequisitos(AmbitoAplicacion ambito)
    {
        if (!_requisitosDesplegados.Remove(ambito)) _requisitosDesplegados.Add(ambito);
    }

    private void AbrirRequisitos() =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Centro, CentroId, _detalle?.Nombre ?? string.Empty, "requisitos");

    /// <summary>
    /// Un tipo archivado ya exigido no bloquea: <c>EvaluacionDeAccesoPorCentroService</c> ignora los archivados aunque su
    /// <c>BloqueaAcceso</c> siga marcado en el requisito. Por eso el bloqueo mostrado nunca sale solo del DTO.
    /// </summary>
    private static bool BloqueaElAcceso(DocumentacionRequeridaCentroDto requisito) => requisito.BloqueaAcceso && !requisito.Archivado;

    /// <summary>Los requisitos de un ámbito que casan con «Filtrar requisitos» (sin distinguir mayúsculas ni tildes), con los que bloquean delante y los sustituidos al final; dentro de cada grupo, el orden de la lectura.</summary>
    private IReadOnlyList<DocumentacionRequeridaCentroDto> RequisitosDelBloque(AmbitoAplicacion ambito)
    {
        var filtro = _filtroRequisitos.Trim();
        return _requisitosCentro
            .Where(r => r.AmbitoAplicacion == ambito
                && (filtro.Length == 0 || CultureInfo.CurrentCulture.CompareInfo.IndexOf(r.Nombre, filtro, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0))
            .OrderBy(r => BloqueaElAcceso(r) ? 0 : r.Archivado ? 2 : 1)
            .ToList();
    }

    private string TextoToleranciaRequisito(DocumentacionRequeridaCentroDto requisito)
    {
        var dias = ReglaBloqueoDeAcceso.ResolverToleranciaDias(requisito.ToleranciaDias, requisito.ToleranciaHeredadaDias);
        return Textos[dias == 1 ? "RequisitoCentroToleranciaUnDia360" : "RequisitoCentroTolerancia360", dias].Value;
    }

    // ---------- Nota interna (mismo patrón que Empresa 360, editor en NotaInternaEditable) ----------

    /// <summary>Manda solo la nota y la <c>Version</c> que la ficha leyó.</summary>
    private Task<CaeManager.Domain.Common.Result> GuardarNotaInternaAsync(string nota) =>
        Mediator.Send(new CaeManager.Application.Centros.Commands.GuardarNotaInternaCentro
            .GuardarNotaInternaCentroCommand(_detalle!.Id, nota, _detalle.Version));

    /// <summary>
    /// Relee solo la cabecera (nota y Version) sin el spinner de CargarAsync, que rehará la ficha y perdería el
    /// borrador del editor. Si falla, la ficha se queda con lo que ya enseñaba: el siguiente guardado dará conflicto.
    /// </summary>
    private async Task RecargarTrasNotaInternaAsync()
    {
        var generacion = _generacion;
        var centroId = _detalle?.Id;
        if (centroId is null) return;

        try
        {
            var detalle = await Mediator.Send(new ObtenerCentroPorIdQuery(centroId.Value), _cancelacion);
            if (generacion == _generacion && detalle is not null && detalle.Id == _detalle?.Id)
                _detalle = detalle;
        }
        catch (Exception)
        {
            // Sin relectura la Version queda vieja: el siguiente guardado dará conflicto y releerá.
        }
    }
}
