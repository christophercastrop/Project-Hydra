using System.Globalization;
using System.Text.Json;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Domain.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Web.Features.Documentos.Recursos;
using CaeManager.Application.Common;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones;
using CaeManager.Web.Features.Integraciones;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaVisita;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Gestiones.Commands.CrearGestionesParaTrabajador;
using CaeManager.Application.Comunicaciones.Queries.ObtenerActividadBuzones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDireccionesDeRespuesta;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDocumentosARenovarDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerFormatosRequeridosCentro;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.VistaUnificada;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.PedirPrioridadValidacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerBorradorPedirPrioridad;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Commands.ReactivarConexion;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Services;
using CaeManager.Infrastructure.Autorizacion;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Comunicaciones.Pages;

public record EjecutivoSelectorDto(Guid Id, string NombreCompleto)
{
    /// <summary>Lo que se lee al elegir: el nombre y, si otra persona de la lista se llama igual, su correo.</summary>
    public string Etiqueta { get; init; } = NombreCompleto;
}

/// <summary>
/// Communication Workspace unificado (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 16, paso 2
/// del rediseño): fusiona lo que antes eran Bandeja (correo) y Chat
/// (WhatsApp) — una sola bandeja, una sola conversación seleccionada, un
/// único ComposerBar que cambia de modo según Canal. El principio rector
/// (§ 10.2) es que el gestor nunca elige "voy a Correo" o "voy a WhatsApp":
/// entra a Comunicaciones y ve conversaciones.
/// </summary>
public partial class Bandeja : CaeManager.Web.Components.PaginaInteractiva, IAsyncDisposable
{
    [Inject] private DirectorioUsuariosTenant DirectorioUsuarios { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Recursos.TextosComunes> TextosComunesPagina { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Features.Comunicaciones.Recursos.TextosErroresConversaciones> ErroresTextos { get; set; } = default!;
    [Inject] private CoordinadorDeRelectura Coordinador { get; set; } = default!;
    [Inject] private ILogger<Bandeja> Logger { get; set; } = default!;
    [Inject] private IOptions<ComunicacionesOptions> OpcionesComunicaciones { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private INotificadorMensajesTiempoReal Notificador { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "estado")] public string? EstadoInicial { get; set; }
    [SupplyParameterFromQuery(Name = "mes")] public string? MesInicial { get; set; }
    [SupplyParameterFromQuery(Name = "cliente")] public string? ClienteInicial { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? BusquedaInicial { get; set; }

    /// <summary>
    /// Deep-link a una conversación concreta (Horizonte 2.6 de
    /// Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md, § 7 punto 3): a diferencia de "ctx" en el
    /// Context Workspace (ContextWorkspace.razor), aquí no hay un mecanismo
    /// genérico que restaurar — la Bandeja unificada es maestro-detalle
    /// propio, así que este parámetro y su sincronización viven en la propia
    /// página, con el mismo patrón "la URL manda" que el resto de filtros.
    /// </summary>
    [SupplyParameterFromQuery(Name = "conversacion")] public string? ConversacionInicial { get; set; }

    /// <summary>
    /// Toggle "Clientes | Mi buzón personal" (rediseño acordado, ver memoria
    /// hydra-buzon-personal-rediseno-pendiente): "clientes" (por defecto) o
    /// "personal" — la URL manda, mismo criterio que el resto de filtros de
    /// esta página.
    /// </summary>
    [SupplyParameterFromQuery(Name = "vista")] public string? VistaInicial { get; set; }

    /// <summary>
    /// Filtro Origen (lienzo «Documentos · listado sin pestañas», PR6b): «reclamaciones» muestra en la tabla el historial de lotes
    /// de reclamación enviados, que era la pestaña Reclamaciones de Documentos. La URL manda, como el resto de filtros; es el
    /// destino de «Ver reclamación» del hilo (<c>/comunicaciones?origen=reclamaciones</c>).
    /// </summary>
    [SupplyParameterFromQuery(Name = "origen")] public string? OrigenInicial { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    private const string OrigenReclamaciones = "reclamaciones";
    private string _origen = string.Empty;

    /// <summary>
    /// El rol puede leer el historial de reclamaciones (<see cref="RolesComunicaciones.LecturaReclamaciones"/>, los mismos que lo ven
    /// hoy en Documentos). Consulta no: ni se le ofrece el Origen «Reclamaciones» ni se atiende desde la URL.
    /// </summary>
    private bool _puedeLeerReclamaciones;

    private bool OrigenReclamacionesActivo => _puedeLeerReclamaciones && _origen == OrigenReclamaciones;

    /// <summary>El historial ocupa el sitio de la tabla de conversaciones: solo en la vista de Clientes y sin conversación abierta.</summary>
    private bool MostrandoHistorial =>
        // El aviso de que se ha perdido el acceso ocupa el sitio de la conversación que se cerró, también si se abrió desde el historial.
        OrigenReclamacionesActivo && _vista == "clientes" && _conversacionSeleccionadaId is null && _cierreSinAcceso is null;

    private IReadOnlyList<OpcionEstado> OpcionesOrigen =>
        [new(OrigenReclamaciones, TextosReclamaciones["OrigenReclamaciones"].Value)];

    private async Task<bool> PuedeLeerReclamacionesAsync()
    {
        if (EstadoAutenticacion is null)
            return false;

        var usuario = (await EstadoAutenticacion).User;
        return RolesComunicaciones.LecturaReclamaciones
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(usuario.IsInRole);
    }

    /// <summary>
    /// Cambia el Origen. Pasar al historial cierra la conversación abierta (el historial ocupa la tabla) igual que cambiar de vista:
    /// con una respuesta a medias se pregunta antes. Vuelve a «Todos los orígenes» al elegir la opción que quita el filtro.
    /// </summary>
    private async Task CambiarOrigenAsync(string valor)
    {
        var nuevo = _puedeLeerReclamaciones && valor == OrigenReclamaciones ? OrigenReclamaciones : string.Empty;
        if (nuevo == _origen) return;

        if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;

        _origen = nuevo;
        DescartarConversacionAbierta();
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["origen"] = nuevo.Length == 0 ? null : nuevo,
            ["conversacion"] = null
        });

        if (nuevo.Length == 0)
            await CargarListaAsync();
    }

    private string _vista = "clientes";
    private IReadOnlyList<MensajeBuzonPersonalDto> _mensajesBuzonPersonal = [];

    // --- Filtros ---
    private string _intencionFiltro = string.Empty;
    private static readonly IntencionCae[] IntencionesCae = Enum.GetValues<IntencionCae>();
    private string _estadoFiltro = string.Empty;
    private string _mesFiltro = string.Empty; // input type="month" -> "yyyy-MM"
    private string _clienteIdFiltro = string.Empty;

    /// <summary>
    /// Las vistas del selector «Vista» (lienzo «Pulida: bandeja de la cartera», L-6). Son excluyentes, como en el lienzo, y cada una
    /// es un filtro de servidor que <see cref="ObtenerConversacionesQuery"/> ya tiene. «Abiertas» y «Archivadas» mandan su
    /// <see cref="GrupoEstadoConversacion"/> (DN-O, 2026-11-20): «Abiertas» son las conversaciones vivas (Abierta, Esperando respuesta
    /// del Interlocutor, En espera de tercero y el estado histórico Pendiente) y «Archivadas» las Resuelta y Cerrada; los dos grupos
    /// son una partición del enum, así que «Todas» (sin grupo) es la suma de ambas. «Abiertas» es la vista por defecto, como en el
    /// lienzo. «Propuestas» (L-16, decisión D3) lista las conversaciones con un recordatorio propuesto pendiente (<c>SoloConRecordatorioPropuesto</c>);
    /// esas propuestas solo existen en una espera viva, así que también manda el grupo de las vivas. Faltan las que ese filtro no puede expresar
    /// hoy (Por aprobar, Cubro, Borradores, Pospuestas, Enviados y No
    /// deseado) y «Resueltas» y «En espera de tercero», que son un estado concreto y ya salen del filtro «Estado» de «Más filtros»:
    /// no se dibujan. «Mías», «Esperando respuesta», «Sin asignar» y «Fuera de plazo» se cuentan y se listan dentro de «Abiertas»
    /// (mandan su mismo grupo), como en el lienzo, donde «Mías» y «Sin asignar» salen de la variable local <c>abiertas</c> (todo lo que no
    /// está Resuelta, línea 1354 del tablero): una conversación Resuelta o Cerrada no cuenta en ninguna de ellas, aunque siga asignada a
    /// alguien o sin asignar. Consecuencia: con un estado archivado elegido, esas vistas dejan de existir (pasa a «Todas», ver
    /// <c>AjustarVistaAlEstado</c>) y no hay combinación que liste solo mis archivadas o solo las archivadas sin asignar.
    /// </summary>
    private enum VistaLista { Abiertas, Mias, Esperando, Archivadas, SinAsignar, FueraDePlazo, Propuestas, Todas }

    // Orden del lienzo: las cuatro principales y, en «Más vistas», las que esta pantalla sabe filtrar (Todas la última).
    private static readonly VistaLista[] VistasPrincipales = [VistaLista.Abiertas, VistaLista.Mias, VistaLista.Esperando, VistaLista.Archivadas];
    private static readonly VistaLista[] VistasMasVistas = [VistaLista.SinAsignar, VistaLista.FueraDePlazo, VistaLista.Propuestas, VistaLista.Todas];

    private VistaLista _vistaLista = VistaLista.Abiertas;
    private CanalConversacion? _canalFiltro;
    private bool _vistasAbiertas;
    private bool _masVistasAbiertas;
    private ElementReference _disparadorVistas;

    /// <summary>Recuento de cada vista con los mismos filtros que la lista, canal incluido; se pide con el selector abierto, no en cada carga.</summary>
    private Dictionary<VistaLista, int> _recuentosVista = [];

    /// <summary>Recuento de la lista por canal: Todos, Correo, WhatsApp (ver <see cref="IndiceCanal"/>). Nulo mientras no se conoce.</summary>
    private int?[] _recuentosCanal = new int?[3];

    private static readonly CanalConversacion?[] CanalesDeLista = [null, CanalConversacion.Correo, CanalConversacion.WhatsApp];

    private static int IndiceCanal(CanalConversacion? canal) => canal is null ? 0 : (int)canal.Value + 1;

    private bool _cambiandoPrioridad;
    private Task? _refrescoPlazos;

    private async Task RefrescarPlazosAsync()
    {
        using var reloj = new PeriodicTimer(TimeSpan.FromMinutes(1), Reloj);
        try
        {
            while (await reloj.WaitForNextTickAsync(_ciclo.Token))
                await InvokeAsync(async () =>
                {
                    if (_vista != "personal")
                    {
                        Coordinador.AnotarAviso();
                        await RelecturaSinPedirla.PedirAsync();
                    }

                    StateHasChanged();
                });
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested) { }
    }

    private async Task CambiarPrioridadAsync(string valor)
    {
        if (_cambiandoPrioridad || _detalle is null || !Enum.TryParse<PrioridadConversacion>(valor, out var prioridad)) return;
        _cambiandoPrioridad = true;
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion.CambiarPrioridadConversacionCommand(_detalle.Id, prioridad), _ciclo.Token);
            if (resultado.EsFallido) { await RechazarAsync(resultado.Error, vigencia); return; }
            // Con otra conversación abierta, su detalle no cambió: solo la lista.
            if (MismaApertura(vigencia)) await CargarDetalleAsync();
            await CargarListaAsync();
        }
        finally { _cambiandoPrioridad = false; }
    }
    private string _busqueda = string.Empty;

    private bool _cargandoLista = true;
    private bool _errorCargaLista;
    private IReadOnlyList<ConversacionListaDto> _conversaciones = [];
    private Guid? _idEnfocado;

    // Paginación SQL compartida por la tabla inicial y la lista plana del hilo.
    // Ambas conservan el orden del resultado sin agrupar por Cliente empresarial.
    private const int TamanoPaginaBandeja = 20;
    private int _pagina = 1;
    private int _totalConversaciones;
    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalConversaciones / (double)TamanoPaginaBandeja));
    private IReadOnlyList<ClienteSelectorDto> _clientesSelector = [];
    private IReadOnlyList<EjecutivoSelectorDto> _ejecutivosDisponibles = [];
    private IReadOnlyList<CompaneroGestorCaeDto> _companeros = [];


    // --- Detalle / centro ---
    private Guid? _conversacionSeleccionadaId;
    private ConversacionDetalleDto? _detalle;
    private bool _cargandoDetalle;

    /// <summary>La última carga del detalle falló (maqueta 2026-11-01, E14): se pinta «No pudimos abrir la conversación» con «Reintentar» en vez de dejar el hilo anterior bajo la selección nueva.</summary>
    private bool _errorDetalle;

    /// <summary>Título del encabezado de la lista (E9): la vista activa, como hasta ahora el filtro rápido.</summary>
    private string TituloLista => NombreVista(_vistaLista);

    private string NombreVista(VistaLista vista) => TextosLista[vista switch
    {
        // Las claves de estas dos son el nombre del miembro (TextosListaConversaciones.resx): sin literal, para que el detector de textos
        // sin localizar no cuente como texto de pantalla una clave de recurso.
        VistaLista.Abiertas => nameof(VistaLista.Abiertas),
        VistaLista.Archivadas => nameof(VistaLista.Archivadas),
        VistaLista.Mias => "Mias",
        VistaLista.Esperando => "EsperandoCliente",
        VistaLista.SinAsignar => "SinAsignar",
        VistaLista.FueraDePlazo => "FueraDePlazo",
        VistaLista.Propuestas => nameof(VistaLista.Propuestas),
        _ => "Todas"
    }].Value;

    /// <summary>Lo que dice el disparador del selector «Vista»: «Mías · 12» (nombre de la vista y total de la lista).</summary>
    private string TextoVistaActual => _cargandoLista || _errorCargaLista ? TituloLista : $"{TituloLista} · {_totalConversaciones}";

    /// <summary>La tabla de conversaciones es un modo secundario (maqueta 2026-11-01): solo se ve si se ha pedido con «Tabla».</summary>
    private bool _modoTabla;

    /// <summary>
    /// Modo de la rejilla: con una conversación abierta, el hilo; sin ella, por defecto la lista de conversaciones (filtros, lista y centro
    /// vacío) y, solo si se ha pedido «Tabla» o se mira el historial de Reclamaciones, la tabla.
    /// </summary>
    private string ModoDeRejilla =>
        _vista != "clientes" ? "personal"
        : _conversacionSeleccionadaId is not null || _cierreSinAcceso is not null ? "hilo"
        : _modoTabla || MostrandoHistorial ? "tabla"
        : "lista";

    /// <summary>La lista de conversaciones va junto a los filtros salvo en el modo tabla (y con el historial, que ocupa el centro).</summary>
    private bool MostrarListaLateral =>
        _conversacionSeleccionadaId is not null || _cierreSinAcceso is not null || !(_modoTabla || MostrandoHistorial);

    private ClienteDetalleDto? _clienteActivo;
    private IReadOnlyList<MacroListaDto> _macrosDisponibles = [];
    private IReadOnlyList<CentroSelectorDto> _centrosClienteActivo = [];
    private IReadOnlyList<NotaInternaDetalleDto> _notasInternas = [];
    private IReadOnlyDictionary<Guid, string> _autoresNotas = new Dictionary<Guid, string>();

    /// <summary>
    /// Avatar elegido por cada autor de nota. Va por Id de usuario y no por conversación,
    /// así que se asigna al leerlo: una carga que llega tarde no pinta nada equivocado.
    /// </summary>
    private IReadOnlyDictionary<Guid, string> _avataresNotas = new Dictionary<Guid, string>();

    // --- Composer (compartido entre Correo/WhatsApp/fallback — ver ComposerBar) ---
    private string _textoRespuesta = string.Empty;
    private string _macroSeleccionadaId = string.Empty;
    private string _centroFormatosSeleccionado = string.Empty;
    private bool _enviando;
    private readonly List<AdjuntoParaEnviarDto> _adjuntosPendientes = [];
    private readonly AdjuntosCorreo _cargaAdjuntos = new();

    // La apertura en la que se eligieron los archivos que se están leyendo: su respuesta no sale hasta que estén, o iría sin ellos.
    // Al pasar a otra conversación deja de contar, porque esos archivos ya no son de la que se ve.
    private int? _aperturaConAdjuntosPorLeer;
    private bool LeyendoAdjuntos => _aperturaConAdjuntosPorLeer == _aperturaVigente;
    private string? _errorAdjuntos;
    private string _emailFallback = string.Empty;
    private string _ejecutivoSeleccionado = string.Empty;
    private bool _cambiandoEjecutivo;
    private bool _cambiandoEstado;

    private EleccionClienteEmpresarial? _eleccionDeCliente;
    private bool _asignandoCliente;

    // --- Actualizar documentación desde adjunto (§ 12.7) ---
    private bool _modalActualizarDocumentoVisible;
    private Guid _adjuntoParaActualizarDocumentoId;
    private bool _detectandoDocumento;
    private int _solicitudActualizarDocumentoVigente;
    private bool _aplicandoDocumento;
    private string? _errorActualizarDocumento;
    private IReadOnlyList<TipoDocumentoListaDto> _tiposDocumentoSelector = [];
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresSelector = [];
    private IReadOnlyList<EmpresaSelectorDto> _empresasSelector = [];
    private string _tipoDocumentoIdFormulario = string.Empty;
    private string _propietarioDocumentoFormulario = nameof(AmbitoAplicacion.Trabajador);
    private string _trabajadorDocumentoIdFormulario = string.Empty;
    private string _empresaDocumentoIdFormulario = string.Empty;

    /// <summary>Los Documentos vigentes entre los que hay que elegir. Vacía mientras el servidor no diga que hay varios.</summary>
    private IReadOnlyList<DocumentoARenovarDto> _documentosARenovar = [];
    private string _documentoARenovarIdFormulario = string.Empty;

    /// <summary>
    /// La persona eligió uno y ya no vale: hasta que elija otra vez, el siguiente intento no viaja sin elección, porque el servidor
    /// renovaría el único que quede. Es del tipo y el destino, como las opciones.
    /// </summary>
    private bool _exigirDocumentoARenovar;

    /// <summary>El aviso que hoy se pinta por tener que elegir: se retira con las opciones, y no con otro error que haya en su lugar.</summary>
    private string? _avisoDocumentoARenovar;
    private string _fechaEmisionDocumentoFormulario = string.Empty;
    private string _fechaVencimientoDocumentoFormulario = string.Empty;

    /// <summary>La caducidad tiene un texto que no es una fecha entera (entrega «»): Aplicar no la envía como «sin caducidad».</summary>
    private bool _vencimientoDocumentoNoValido;

    /// <summary>La fecha de emisión del documento tiene un texto que no es una fecha entera: Actualizar queda bloqueado.</summary>
    private bool _emisionDocumentoNoValida;
    private (Guid, (string, string, string, string))? _destinoGeneralConfirmado;
    private bool GeneralConfirmado
    {
        get => _destinoGeneralConfirmado == (_adjuntoParaActualizarDocumentoId, DestinoActualizarDocumento());
        set => _destinoGeneralConfirmado = value ? (_adjuntoParaActualizarDocumentoId, DestinoActualizarDocumento()) : null;
    }

    private bool _noCaducaDocumentoFormulario;
    private string _comentariosDocumentoFormulario = string.Empty;
    private int _confianzaDeteccionDocumento;

    private IDisposable? _suscripcionTiempoReal;

    /// <summary>
    /// Ciclo de vida de la pantalla: se cancela al retirarse el componente y
    /// su token viaja en TODAS las consultas y comandos de esta página. Sin
    /// él, una consulta lanzada justo antes de navegar seguía viva y volvía a
    /// escribir sobre un componente que ya no está en el árbol.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();

    // Puerta de los recuentos (de canal y de vista): uno por vez, para que reabrir el selector o recargar la lista no lance un segundo
    // bucle mientras el primero sigue en vuelo. La lista no toma la puerta ni espera a los recuentos: los lanza al terminar de pintarse
    // (CargarRecuentosTrasListaAsync) y no los espera, así que una acción que recarga la lista no queda detenida por ellos. Sus cargas
    // concurrentes se resuelven con la guarda de carga vigente. Lo que no se evita es la cola del acceso a datos del circuito, que
    // serializa SerializacionAccesoDatosBehavior: una lista nueva espera ahí a la consulta de recuento que ya esté ejecutándose
    // (como mucho una), y el bucle de recuentos se abandona en cuanto ve que la carga ya no es la vigente.
    private readonly SemaphoreSlim _puertaConsultas = new(1, 1);

    /// <summary>
    /// Guarda de carga vigente para la lista (lista de clientes o buzón
    /// personal, que comparten <c>_cargandoLista</c> y su hueco de error).
    /// Se captura ANTES del await y se compara después: una respuesta de una
    /// carga que ya no es la vigente —cambiar de vista, cambiar de filtro,
    /// pasar de página— se descarta en vez de pintar la lista anterior sobre
    /// la actual. Comparar el filtro no bastaría: dos cargas del MISMO filtro
    /// (refresco en tiempo real, reintento) también pueden cruzarse.
    /// </summary>
    private int _cargaListaVigente;

    /// <summary>Número de la última carga cuyo resultado llegó a <c>_conversaciones</c> (no descartada por otra posterior).</summary>
    private int _cargaListaAplicada;

    /// <summary>Lo mismo para el detalle del hilo abierto — ver <see cref="CargarDetalleAsync"/>.</summary>
    private int _cargaDetalleVigente;

    /// <summary>Número de la última petición de «Compartir formatos» — ver <see cref="CompartirFormatosCentroAsync"/>.</summary>
    private int _solicitudFormatosVigente;

    /// <summary>Número de la última apertura del Drawer de «Pedir prioridad»; sube también al cerrarlo — ver <see cref="AbrirPedirPrioridadAsync"/>.</summary>
    private int _solicitudPrioridadVigente;

    // --- Vigencia de lo que espera (inventario de caminos asíncronos de la revisión Codex r6 de la #2167) ---
    //
    // Toda operación que escribe estado, borrador o selección después de una espera captura su Vigencia ANTES de esperar y la
    // comprueba DESPUÉS con MismaApertura o MismoContexto. Dos generaciones, subidas solo desde CambiarApertura y CambiarContexto:
    // - Apertura: sube al abrir otra conversación, al volver a la bandeja, al cambiar de vista y cuando la conversación abierta
    //   desaparece. Lo que pertenece al borrador o a la conversación abierta (adjuntos, lo enviado, la sucesora tras resolver, el
    //   destino de una vinculación, el medidor) solo se escribe con la misma apertura. Una recarga no la cambia: el borrador sigue
    //   siendo el mismo.
    // - Contexto: sube con cada apertura y además cuando una recarga cambia el Cliente empresarial de la conversación (o la deja sin
    //   contexto). Lo que depende de ese Cliente empresarial (plantilla, formatos de un Centro, Empresas y detección del adjunto,
    //   borrador de prioridad) solo se escribe con el mismo contexto.
    // Las operaciones que se pueden repetir o cancelar (otra elección de Centro, cerrar y reabrir un modal o un Drawer) llevan
    // además su propia solicitud. La carga del detalle conserva la suya (_cargaDetalleVigente), que sube con cada carga.

    private int _aperturaVigente;
    private int _contextoVigente;

    private readonly record struct Vigencia(int Apertura, int Contexto, Guid? ConversacionId);

    private Vigencia CapturarVigencia() => new(_aperturaVigente, _contextoVigente, _conversacionSeleccionadaId);

    /// <summary>Retirar la página también sube las dos generaciones (<see cref="DisposeAsync"/>): lo que vuelve después no escribe.</summary>
    private bool MismaApertura(Vigencia vigencia) => vigencia.Apertura == _aperturaVigente;

    private bool MismoContexto(Vigencia vigencia) => vigencia.Contexto == _contextoVigente;

    /// <summary>La conversación abierta deja de ser la misma: también cambia su contexto.</summary>
    private void CambiarApertura()
    {
        ++_aperturaVigente;
        _cierreSinAcceso = null;
        _notaAntesDeLaCarga = null;
        _aperturaDeLaNotaHeredada = null;
        _respuestaConContenidoAutomatico = false;
        _hiloPintadoEnEstaApertura = false;
        // Los de la apertura anterior pueden seguir en pantalla un momento, pero lo suyo no cuenta en esta.
        _reparto = null;
        _repartosDeCargasFallidas.Clear();
        _borradorDeRecordatorio = null;
        CambiarContexto(conAviso: false);
    }

    /// <summary>
    /// Lo escrito en el recordatorio propuesto, con su formulario a la vista o retirado por una relectura que falla. Uno por apertura: el
    /// formulario de una apertura ya cerrada escribe en el suyo, y no aparece en la siguiente.
    /// </summary>
    private BorradorDeRecordatorio BorradorDelRecordatorio => _borradorDeRecordatorio ??= new BorradorDeRecordatorio(RepintarSiSigueViva);
    private BorradorDeRecordatorio? _borradorDeRecordatorio;

    /// <summary>Un envío que acaba con la página ya retirada también borra lo escrito, y entonces no hay nada que pintar.</summary>
    private void RepintarSiSigueViva()
    {
        if (!_ciclo.IsCancellationRequested) _ = InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// El contexto de la conversación abierta ya no es el que era. El modal de «Actualizar documentación», cargado o cargándose,
    /// ofrece Empresas y lo detectado de ese contexto: se cierra (su solicitud deja de ser la vigente) y, si la conversación sigue
    /// abierta, se avisa para que se vuelva a abrir con los datos actuales (revisión Codex r6 de la #2167, MEDIO 4).
    /// Excepción, con la misma conversación abierta: si el Gestor CAE ya cambió algo en el modal (fechas, comentarios), no se
    /// cierra en silencio, porque perdería lo escrito. Queda abierto con sus valores, «Aplicar» bloqueado y el aviso de contexto
    /// cambiado; lo cierra él cuando haya copiado lo que necesite (revisión Codex r7 de la #2167, MEDIO 4). Cambiar de apertura
    /// (otra conversación, volver, otra vista) ya pasó por la confirmación de abandono, así que ahí se cierra como siempre.
    /// </summary>
    private void CambiarContexto(bool conAviso = true)
    {
        ++_contextoVigente;
        if (!_modalActualizarDocumentoVisible) return;

        if (conAviso && !_detectandoDocumento && HayCambiosActualizarDocumento)
        {
            _actualizarDocumentoContextoCaducado = true;
            return;
        }

        CerrarModalActualizarDocumento();
        if (conAviso) ToastService.Mostrar(ErroresTextos["AvisoActualizarDocumentoContextoCambiado"].Value, TonoToast.Info);
    }

    /// <summary>
    /// Recarga del detalle en curso (<c>_cargandoDetalle</c>). Se crea al empezar una carga y se completa
    /// cuando la carga vigente termina o se abandona (<see cref="TerminarRecargaDetalle"/>).
    /// </summary>
    private TaskCompletionSource? _recargaDetalle;

    /// <summary>
    /// La recarga en curso no la ha pedido la persona y es del hilo que ya ve: no se pinta el esqueleto, que desmontaría la
    /// respuesta y la nota interna que esté escribiendo.
    /// </summary>
    private bool _relecturaEnSitio;

    /// <summary>La ficha y los Centros en memoria son del Cliente empresarial del hilo: sin él, o con el hilo cerrado, no queda ninguno.</summary>
    private void RetirarFichaYCentrosDelContexto()
    {
        _clienteActivo = null;
        _centrosClienteActivo = [];
    }

    private void TerminarRecargaDetalle()
    {
        var recarga = _recargaDetalle;
        _recargaDetalle = null;
        recarga?.TrySetResult();
    }

    /// <summary>
    /// Lo que depende del Cliente empresarial (una plantilla, el resumen de formatos de un Centro) y llega con una recarga del
    /// detalle en curso no se aplica todavía: esa recarga puede descubrir otro Cliente empresarial, y el contexto solo cambia
    /// cuando lo asigna (CambiarContexto). Se espera a que termine (y a las que empiecen mientras tanto) y se devuelve si el
    /// contexto sigue siendo el capturado (revisión Codex r7 de la #2167, MEDIO 1).
    /// </summary>
    private async Task<bool> ContextoConfirmadoAsync(Vigencia vigencia)
    {
        while (MismoContexto(vigencia) && _recargaDetalle is { } recarga)
            await recarga.Task;
        return MismoContexto(vigencia);
    }

    /// <summary>
    /// Callback de un componente hijo que, tras su propia espera, pide recargar el hilo (el recordatorio propuesto, ya enviado).
    /// La apertura viaja con el callback desde que se pintó: si el hijo era de otra apertura (se desmontó al abrir otra
    /// conversación), no se recarga la que hay ahora, que desmontaría su nota interna a medias (revisión Codex r7 de la #2167,
    /// MEDIO 3).
    /// </summary>
    private Task RecargarSiMismaAperturaAsync(int apertura) =>
        apertura == _aperturaVigente ? CargarDetalleAsync() : Task.CompletedTask;

    /// <summary>
    /// El recordatorio propuesto es de una versión de la conversación que el hilo no enseña: se vuelve a leer sin desmontar lo que se esté
    /// escribiendo. Con otra apertura, nada.
    /// </summary>
    private EventCallback RelecturaDeEstaApertura()
    {
        var apertura = _aperturaVigente;
        return EventCallback.Factory.Create(this, () => apertura == _aperturaVigente ? RevisarHiloAbiertoAsync(pedidoPorLaPersona: true) : Task.CompletedTask);
    }

    /// <summary>
    /// Aprobar un recordatorio propuesto: recarga el hilo (si sigue la misma apertura) y la lista, porque la conversación deja de tener una
    /// propuesta pendiente y la vista «Propuestas» y su cifra salen de esa misma definición (L-16). Mismo criterio que el resto de
    /// acciones sobre el hilo: con otra apertura, solo la lista.
    /// </summary>
    private EventCallback RecargaHiloYListaDeEstaApertura()
    {
        var apertura = _aperturaVigente;
        return EventCallback.Factory.Create(this, async () =>
        {
            await RecargarSiMismaAperturaAsync(apertura);
            await RecargarListaSiSigueVivaAsync();
        });
    }

    /// <summary>
    /// Descartar o deshacer el descarte de un recordatorio propuesto: solo cambia la lista (y la cifra de «Propuestas»), no el hilo.
    /// «Deshacer» vive en un aviso que sobrevive a la fila «Propuesto» y a la propia página: se recarga la lista mientras la página siga
    /// viva, aunque ya enseñe otra conversación (la lista es de la página, no del hilo), y no se hace nada si ya se retiró.
    /// </summary>
    private EventCallback RecargaListaCallback => EventCallback.Factory.Create(this, RecargarListaSiSigueVivaAsync);

    /// <summary>
    /// La guarda de página retirada para las recargas que llegan desde un componente hijo o un aviso tras un comando: si DisposeAsync ya
    /// corrió, _ciclo está cancelado y liberado, y cargar la lista pediría su Token sobre una página que ya no se ve (mismo criterio que
    /// la reconexión de buzón).
    /// </summary>
    private Task RecargarListaSiSigueVivaAsync() => _ciclo.IsCancellationRequested ? Task.CompletedTask : CargarListaAsync();

    private bool VentanaAbierta =>
        _detalle?.Canal == CanalConversacion.WhatsApp &&
        _detalle.FechaUltimoMensajeEntranteUtc is { } ultimo &&
        DateTime.UtcNow - ultimo < Conversacion.DuracionVentanaServicio;

    private string CierreVentanaLocal =>
        _detalle?.FechaUltimoMensajeEntranteUtc is { } ultimo
            ? TextosPlazos["CierreWhatsApp", ultimo.Add(Conversacion.DuracionVentanaServicio).EnHoraPeninsular()].Value
            : string.Empty;

    // --- Action Center (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.6): agrega las sugerencias
    // de todos los mensajes de la conversación — antes cada una se pintaba
    // junto a su propio mensaje en UnifiedTimeline, ahora viven todas juntas
    // en AccionCenter, en la columna derecha. ---
    private IReadOnlyList<SugerenciaVisitaDetalleDto> SugerenciasVisitaPendientes =>
        _detalle?.Mensajes.Where(m => m.SugerenciaVisita is not null).Select(m => m.SugerenciaVisita!).ToList() ?? [];

    private IReadOnlyList<SugerenciaGestionDetalleDto> SugerenciasGestionPendientes =>
        _detalle?.Mensajes.SelectMany(m => m.SugerenciasGestion).ToList() ?? [];

    private bool HayAccionesPendientes =>
        SugerenciasVisitaPendientes.Count > 0 || SugerenciasGestionPendientes.Count > 0 || _detalle?.SugerenciaVinculacion is not null;

    protected override async Task OnInitializedAsync()
    {
        // Módulo congelado por defecto (ComunicacionesOptions, P2 #26 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md): sin ingesta real detrás, se
        // presenta como si la ruta no existiera en vez de mostrar una
        // bandeja que nadie va a alimentar de verdad.
        if (!OpcionesComunicaciones.Value.Activo)
        {
            NavigationManager.NavigateTo("/not-found");
            return;
        }

        // Antes de sincronizar la URL: el Origen «Reclamaciones» solo se atiende a quien lee el historial.
        _puedeLeerReclamaciones = await PuedeLeerReclamacionesAsync();

        // Los [Parameter] ya están asignados en este punto — se leen aquí y
        // no solo en OnParametersSet porque en el primer render
        // OnInitializedAsync corre ANTES que OnParametersSet, y la carga
        // inicial de abajo necesita los filtros ya resueltos (P1-18 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md).
        SincronizarFiltrosDesdeUrl();

        _clientesSelector = await Mediator.Send(new ObtenerClientesParaSelectorQuery(), _ciclo.Token);

        // Acotado al tenant activo: GetUsersInRoleAsync devuelve los gestores
        // de todas las organizaciones (AspNetUsers no tiene filtro global),
        // así que el selector listaba nombres de empleados de otros tenants.
        var gestores = await DirectorioUsuarios.ObtenerVisiblesEnRolAsync(Roles.GestorCae);
        _ejecutivosDisponibles = GestorParaElegir.Listar(gestores.Select(u => (u.Id, u.NombreCompleto, u.Email)))
            .Select(g => new EjecutivoSelectorDto(g.Id, g.NombreCompleto) { Etiqueta = g.Etiqueta })
            .ToList();

        await CargarCompanerosAsync();

        // La suscripción es del Tenant del circuito: los avisos de otros
        // Tenants nunca llegan aquí (el notificador ya segrega por Tenant), y si
        // la selección de Tenant beneficiario se retira en caliente se da de baja
        // del anterior y pasa al de origen sin esperar al cierre del circuito.
        // Refresca la bandeja unificada al instante cuando la ingesta de
        // WhatsApp persiste un mensaje nuevo — antes solo lo hacía /chat.
        // Si se salió de la pantalla durante las lecturas de arriba, DisposeAsync ya corrió: suscribirse ahora dejaría
        // una suscripción, y su oyente de la retirada, que nadie soltaría hasta el cierre del circuito.
        if (_ciclo.IsCancellationRequested)
            return;
        _suscripcionTiempoReal = SuscripcionMensajesDelTenantActual.Abrir(Notificador, TenantActual, Coordinador, AlRecibirMensajeAsync);

        if (_vista == "personal")
            await CargarBuzonPersonalAsync();
        else
            await CargarListaAsync();
        _refrescoPlazos = RefrescarPlazosAsync();
        await CargarEmpresasGestionadasAsync();
        await CargarBuzonesConErrorAsync(_ciclo.Token);
    }

    // Selector «Empresa gestionada» y vista unificada en solo consulta (PR-S2b, L-1, D-6 b). La elección es una coordenada que solo
    // estrecha la lista: no cambia el Tenant activo, y toda orden de esta página sigue yendo a él. Con otra Empresa gestionada o
    // «Todas» elegidas, la página no abre conversaciones ni ofrece acciones: abrir una de otra Empresa gestionada exige cambiar antes
    // de contexto, que es S4 (DN-J), y actuar desde la vista unificada es la decisión DN-S, pendiente (recomendación: solo consulta).
    private IReadOnlyList<TenantBeneficiarioVistaUnificadaDto> _empresasGestionadas = [];

    // Los nombres de las Empresas gestionadas del conjunto que el servidor no pudo contar (NoConsultados): el selector marca su
    // total como parcial.
    private IReadOnlyList<string> _empresasSinContar = [];
    private EleccionEmpresaGestionada? _eleccionEmpresa;

    /// <summary>Otra Empresa gestionada o «Todas» elegidas: la lista es la de la vista unificada, en solo consulta.</summary>
    private bool EnVistaUnificada => _eleccionEmpresa is not null;

    private Guid TenantActivoId => TenantActual.TenantId ?? Guid.Empty;

    /// <summary>Como en Buzones (#2415): solo si el conjunto del servidor contiene el Tenant activo y alguna otra Empresa gestionada.</summary>
    private bool MuestraSelectorEmpresas =>
        TenantActual.TenantId is { } activo && _empresasGestionadas.Count > 1 && _empresasGestionadas.Any(e => e.TenantId == activo);

    private string NombreEmpresaConsultada =>
        _eleccionEmpresa?.TenantId is { } id ? _empresasGestionadas.FirstOrDefault(e => e.TenantId == id)?.TenantNombre ?? string.Empty : string.Empty;

    /// <summary>El título de la lista del lienzo (línea 1665): «Todas mis Empresas gestionadas · vista» o «Empresa gestionada · vista».</summary>
    private string TituloVistaUnificada => _eleccionEmpresa?.TenantId is null
        ? TextosLista["TituloTodasEmpresas", TextosLista["Abiertas"].Value].Value
        : TextosLista["TituloEmpresa", NombreEmpresaConsultada, TextosLista["Abiertas"].Value].Value;

    /// <summary>
    /// Las Abiertas que el selector enseña para lo elegido (la de la Empresa gestionada, o la suma con «Todas»): con más de cero, la
    /// lista vacía no pinta «Al día», porque el recuento y la lista no coinciden.
    /// </summary>
    private int? AbiertasSegunSelector => _eleccionEmpresa?.TenantId is { } id
        ? _empresasGestionadas.FirstOrDefault(e => e.TenantId == id)?.Abiertas
        : _empresasGestionadas.Sum(e => e.Abiertas);

    /// <summary>
    /// Las Empresas gestionadas del selector con su recuento de Abiertas (ObtenerTenantsBeneficiariosVistaUnificadaQuery, #2407). Sin
    /// Tenant activo no se pide. La página no mira el plano de plataforma: con Sesión Privilegiada, papel Inbound, Usuario de Cliente o
    /// Soporte TALVEG es la entrada de la vista unificada la que rechaza (UnauthorizedAccessException), y entonces, o si falla, la lista
    /// queda vacía y la página se comporta como antes, sin selector.
    /// </summary>
    private async Task CargarEmpresasGestionadasAsync()
    {
        if (TenantActual.TenantId is not { } activo || _ciclo.IsCancellationRequested) return;
        try
        {
            var conjunto = await Mediator.Send(new ObtenerTenantsBeneficiariosVistaUnificadaQuery(), _ciclo.Token);
            _empresasGestionadas = conjunto.Tenants;
            _empresasSinContar = conjunto.NoConsultados.Select(n => n.TenantNombre).ToList();
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
        }
        catch (UnauthorizedAccessException)
        {
            _empresasGestionadas = [];
            _empresasSinContar = [];
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudieron leer las Empresas gestionadas del selector de Comunicaciones. Tenant activo {TenantId}. {Diagnostico}",
                activo, DiagnosticoExcepcion.Describir(ex));
            _empresasGestionadas = [];
            _empresasSinContar = [];
        }
    }

    /// <summary>
    /// Elegir el Tenant activo vuelve a la lista de siempre; otra Empresa gestionada o «Todas» abren la vista unificada en solo consulta.
    /// Antes se pregunta por una respuesta a medias y se cierra la conversación abierta, que es del Tenant activo.
    /// </summary>
    private Task ElegirEmpresaGestionadaAsync(EleccionEmpresaGestionada eleccion) => AplicarEmpresaGestionadaAsync(eleccion);

    /// <summary>
    /// <see cref="ElegirEmpresaGestionadaAsync"/> diciendo si la elección quedó aplicada: «Seguir editando» la deja como estaba. El
    /// desplegable «Buzón» la usa para no filtrar por un buzón de una Empresa gestionada que no llegó a abrirse.
    /// </summary>
    private async Task<bool> AplicarEmpresaGestionadaAsync(EleccionEmpresaGestionada eleccion)
    {
        var siguiente = eleccion.TenantId == TenantActual.TenantId ? null : eleccion;
        if (siguiente == _eleccionEmpresa) return true;
        if (siguiente is not null)
        {
            if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return false;
            _cierreSinAcceso = null;
            if (_conversacionSeleccionadaId is not null)
            {
                DescartarConversacionAbierta();
                NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?> { ["conversacion"] = null });
            }
            _modoTabla = false;
        }
        _eleccionEmpresa = siguiente;
        // El buzón de la vista unificada era de la Empresa gestionada anterior: no pasa a la nueva.
        _buzonUnificado = null;
        return true;
    }

    // Desplegable «Buzón» de esta página (lienzo «Comunicaciones multi-buzón», L-9). Elegir un buzón es una coordenada que solo estrecha
    // la lista: el id de la conexión viaja a ObtenerConversacionesQuery (Tenant activo) o a ObtenerConversacionesUnificadasQuery (otra
    // Empresa gestionada, en solo consulta), que lo suman con AND a la regla de visibilidad del servidor. Esta página no decide qué
    // buzones existen ni qué conversaciones se ven: solo pide y pinta. Las lecturas son las que ya existen (#2407, #2415): ninguna nueva
    // entre Tenants.
    private IReadOnlyList<GrupoBuzonesDelDesplegable> _gruposBuzones = [];
    private bool _cargandoBuzones;

    /// <summary>El buzón que filtra la lista del Tenant activo; <c>null</c>, «Todos los buzones».</summary>
    private EleccionBuzon? _buzonActivo;

    /// <summary>El buzón que filtra la vista unificada; solo vale para la Empresa gestionada consultada (ver <see cref="ConexionFiltroUnificada"/>).</summary>
    private EleccionBuzon? _buzonUnificado;

    /// <summary>El id que viaja a <c>ObtenerConversacionesQuery</c>.</summary>
    private Guid? ConexionFiltroLista => _buzonActivo?.ConexionId;

    /// <summary>
    /// El id que viaja a la vista unificada: solo si es de la Empresa gestionada que se consulta. Salir de la vista unificada por
    /// cualquier camino (vista, Origen, URL, abrir una conversación) deja de aplicarlo, y volver a entrar lo limpia
    /// (<see cref="AplicarEmpresaGestionadaAsync"/>): nunca queda un buzón de la selección anterior.
    /// </summary>
    private Guid? ConexionFiltroUnificada =>
        _buzonUnificado is { } b && _eleccionEmpresa?.TenantId is { } consultada && b.TenantId == consultada ? b.ConexionId : null;

    /// <summary>Lo que el botón dice que muestra la lista.</summary>
    private EleccionBuzon BuzonEnBoton =>
        EnVistaUnificada
            ? ConexionFiltroUnificada is not null ? _buzonUnificado! : new EleccionBuzon(null, null, string.Empty)
            : _vista == "personal" ? new EleccionBuzon(null, null, string.Empty, Personal: true)
            : _buzonActivo ?? new EleccionBuzon(null, null, string.Empty);

    /// <summary>El subtexto de «Todos los buzones»: el ámbito vigente de la lista.</summary>
    private string SubtextoTodosLosBuzones =>
        EnVistaUnificada
            ? _eleccionEmpresa!.TenantId is null ? TextosLista["TodasLasEmpresasGestionadas"].Value : NombreEmpresaConsultada
            : _empresasGestionadas.FirstOrDefault(e => e.TenantId == TenantActivoId)?.TenantNombre ?? string.Empty;

    /// <summary>Las Abiertas del ámbito vigente, del mismo recuento que el selector de Empresa gestionada.</summary>
    private int? AbiertasTodosLosBuzones =>
        EnVistaUnificada ? AbiertasSegunSelector : _empresasGestionadas.FirstOrDefault(e => e.TenantId == TenantActivoId)?.Abiertas;

    /// <summary>
    /// Carga los buzones al abrir el desplegable: los del Tenant activo con <see cref="ObtenerConexionesIntegracionQuery"/> y su
    /// actividad, y los de cada otro Tenant beneficiario con <see cref="ObtenerBuzonesVistaUnificadaQuery"/> (#2415), que pasa por la
    /// entrada de la vista unificada. Si falla la lectura de un Tenant beneficiario, se omite su grupo de buzones.
    /// </summary>
    // shortcut: una lectura por Tenant beneficiario en cada apertura del desplegable, mejorar con una consulta agrupada
    // o una caché con invalidación si crece el número de Tenants beneficiarios en la Asignación de Cartera del Gestor CAE.
    private async Task CargarBuzonesDelDesplegableAsync()
    {
        if (TenantActual.TenantId is not { } activo || _cargandoBuzones) return;
        _cargandoBuzones = true;
        StateHasChanged();
        try
        {
            var grupos = new List<GrupoBuzonesDelDesplegable>();
            if (!MuestraSelectorEmpresas)
            {
                if (await GrupoDelTenantActivoAsync(activo, null) is { } unico) grupos.Add(unico);
            }
            else
            {
                foreach (var empresa in _empresasGestionadas)
                {
                    var grupo = empresa.TenantId == activo
                        ? await GrupoDelTenantActivoAsync(activo, empresa.TenantNombre)
                        : await GrupoDeOtraEmpresaAsync(empresa);
                    if (grupo is not null) grupos.Add(grupo);
                }
            }
            _gruposBuzones = grupos;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
        }
        finally
        {
            _cargandoBuzones = false;
        }
    }

    /// <summary>Los buzones compartidos del Tenant activo: el personal tiene su propia unidad, «Mi buzón personal».</summary>
    private async Task<GrupoBuzonesDelDesplegable?> GrupoDelTenantActivoAsync(Guid activo, string? nombre)
    {
        try
        {
            var conexiones = (await Mediator.Send(new ObtenerConexionesIntegracionQuery(SoloPropiasYGenerales: true), _ciclo.Token))
                .Where(c => c.GestorPropietarioId is null).ToList();
            IReadOnlyDictionary<Guid, ActividadBuzonDto> actividad = new Dictionary<Guid, ActividadBuzonDto>();
            if (conexiones.Count > 0)
            {
                try
                {
                    actividad = await Mediator.Send(new ObtenerActividadBuzonesQuery(conexiones.Select(c => c.Id).ToList()), _ciclo.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Sin actividad, los buzones salen sin recuento: nunca con un cero que no se ha contado.
                    Logger.LogWarning(
                        "No se pudo leer la actividad de los buzones del desplegable de Comunicaciones. Tenant activo {TenantId}. {Diagnostico}",
                        activo, DiagnosticoExcepcion.Describir(ex));
                }
            }
            return new GrupoBuzonesDelDesplegable(activo, nombre, conexiones.Select(c => Buzon(c, actividad)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                "No se pudieron leer los buzones del Tenant activo {TenantId} para el desplegable de Comunicaciones. {Diagnostico}",
                activo, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    private async Task<GrupoBuzonesDelDesplegable?> GrupoDeOtraEmpresaAsync(TenantBeneficiarioVistaUnificadaDto empresa)
    {
        try
        {
            var buzones = await Mediator.Send(new ObtenerBuzonesVistaUnificadaQuery(empresa.TenantId), _ciclo.Token);
            if (buzones is null) return null;
            return new GrupoBuzonesDelDesplegable(empresa.TenantId, empresa.TenantNombre,
                buzones.Conexiones.Where(c => c.GestorPropietarioId is null).Select(c => Buzon(c, buzones.Actividad)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                "No se pudieron leer los buzones del Tenant beneficiario {TenantId} para el desplegable de Comunicaciones. {Diagnostico}",
                empresa.TenantId, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    // «En pausa» no se pinta: no hay estado de pausa persistido (L-57, necesita migración). «Con error» sí: EstadoConexionIntegracion.ConError.
    private static BuzonDelDesplegable Buzon(ConexionIntegracionListaDto c, IReadOnlyDictionary<Guid, ActividadBuzonDto> actividad) =>
        new(c.Id, c.Nombre, c.BuzonEmail, actividad.TryGetValue(c.Id, out var a) ? a.ConversacionesAbiertas : null,
            c.Estado == EstadoConexionIntegracion.ConError);

    /// <summary>
    /// Elegir una unidad del desplegable. «Todos los buzones» quita solo el filtro de buzón y conserva la Empresa gestionada elegida;
    /// «Mi buzón personal» es la vista personal; un buzón del Tenant activo filtra su lista; el de otra Empresa gestionada abre su
    /// vista unificada en solo consulta por el mismo camino que el selector (pregunta por la respuesta a medias, cierra la conversación
    /// abierta) y la filtra por ese buzón.
    /// </summary>
    private async Task ElegirBuzonAsync(EleccionBuzon eleccion)
    {
        if (eleccion.Personal)
        {
            await CambiarVistaAsync("personal");
            return;
        }

        if (eleccion.EsTodos)
        {
            if (EnVistaUnificada)
            {
                _buzonUnificado = null;
                return;
            }
            var habia = _buzonActivo is not null;
            _buzonActivo = null;
            if (_vista == "personal") await CambiarVistaAsync("clientes");
            else if (habia) await RecargarListaFiltradaAsync();
            return;
        }

        if (eleccion.TenantId == TenantActual.TenantId)
        {
            var veniaDeUnificada = EnVistaUnificada;
            if (veniaDeUnificada && !await AplicarEmpresaGestionadaAsync(new EleccionEmpresaGestionada(eleccion.TenantId))) return;
            var previo = _buzonActivo;
            _buzonActivo = eleccion;
            if (_vista == "personal")
            {
                // Como cualquier otro filtro, la lista filtrada empieza en la página 1 (revisión puente, MEDIA 1).
                var paginaPrevia = _pagina;
                _pagina = 1;
                await CambiarVistaAsync("clientes");
                // «Seguir editando» deja la vista personal: el buzón no se queda puesto a escondidas.
                if (_vista == "personal")
                {
                    _buzonActivo = previo;
                    _pagina = paginaPrevia;
                }
                return;
            }
            if (veniaDeUnificada || previo?.ConexionId != eleccion.ConexionId) await RecargarListaFiltradaAsync();
            return;
        }

        if (!await AplicarEmpresaGestionadaAsync(new EleccionEmpresaGestionada(eleccion.TenantId))) return;
        _buzonUnificado = eleccion;
    }

    private Task RecargarListaFiltradaAsync()
    {
        // Como cualquier otro filtro: vuelve a la página 1.
        _pagina = 1;
        return CargarListaAsync();
    }

    /// <summary>
    /// «Contactar con un compañero»: los demás Gestores CAE de mi Operador CAE. El acotado es de Application
    /// (<see cref="ObtenerCompanerosGestorCaeQuery"/>); aquí solo se pide. Es un dato auxiliar: si la lectura
    /// falla, la sección no aparece y la pantalla sigue funcionando, en vez de caerse por un listín.
    /// </summary>
    private async Task CargarCompanerosAsync()
    {
        try
        {
            _companeros = await Mediator.Send(new ObtenerCompanerosGestorCaeQuery(), _ciclo.Token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudieron leer los compañeros Gestores CAE para la pantalla de Comunicaciones. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            _companeros = [];
        }
    }

    public async ValueTask DisposeAsync()
    {
        _suscripcionTiempoReal?.Dispose();
        _relecturaSinPedirla?.Liberar();

        // Antes de soltar nada más: cancelar lo que siga en vuelo. Cancelar y
        // liberar aquí es el equivalente asíncrono del IDisposable del patrón
        // — el componente ya implementa IAsyncDisposable, que es el que Blazor
        // llama, y añadir además IDisposable lo liberaría dos veces.
        // La página retirada es otra apertura: una respuesta que llegue ahora no puede cerrar nada ni cambiar la URL de la página
        // que la ha sustituido. Se suben antes de la primera espera.
        ++_aperturaVigente;
        ++_contextoVigente;
        ++_cargaDetalleVigente;
        ++_cargaListaVigente;
        TerminarRecargaDetalle();
        await _ciclo.CancelAsync();
        if (_refrescoPlazos is not null) await _refrescoPlazos;
        _ciclo.Dispose();

        if (_moduloClipboard is not null)
        {
            // El circuito puede estar ya cerrado: soltar un módulo JS entonces
            // lanza, y una excepción aquí tumba la retirada del componente.
            try
            {
                await _moduloClipboard.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
            }
        }
    }

    /// <summary>Llega desde el hilo del job de fondo — todo lo que toque estado del componente va dentro de InvokeAsync.</summary>
    private Task AlRecibirMensajeAsync(MensajeWhatsAppRecibidoEvent aviso) =>
        InvokeAsync(() =>
        {
            _hayMensajesSinRevisar = true;
            return RelecturaSinPedirla.PedirAsync();
        });

    /// <summary>Lo que se relee sin que la persona lo pida: un mensaje que llega y el minuto de los plazos.</summary>
    private RelecturaAutomatica RelecturaSinPedirla => _relecturaSinPedirla ??= new(Coordinador, ReleerSinPedirloAsync, ex =>
        Logger.LogWarning("No se pudo refrescar Comunicaciones sin pedirlo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex)));

    private RelecturaAutomatica? _relecturaSinPedirla;
    private bool _hayMensajesSinRevisar;

    private async Task ReleerSinPedirloAsync()
    {
        var hayMensajes = _hayMensajesSinRevisar;
        _hayMensajesSinRevisar = false;
        await LeerListaAsync(deFondo: true);
        // Refresco ligero: NO pasa por SeleccionarConversacionAsync para no perder lo que el Gestor CAE esté escribiendo a mitad
        // de una respuesta cuando llega un mensaje nuevo.
        if (hayMensajes) await RevisarHiloAbiertoAsync();
        StateHasChanged();
    }

    /// <summary>
    /// Con cualquier mensaje se vuelve a leer el hilo abierto, aunque sea de otro: varios avisos juntos hacen una sola vuelta y
    /// no se guarda de quién era cada uno. Solo se recarga si cambió, y sin desmontar lo que se esté escribiendo. Si la lectura
    /// responde que la persona ya no lo alcanza, se cierra en el acto: preguntar otra vez podría fallar y dejarlo a la vista.
    /// </summary>
    /// <param name="pedidoPorLaPersona">Sale de algo que la persona acaba de hacer en el hilo: si se cierra, el foco va al aviso.</param>
    private async Task RevisarHiloAbiertoAsync(bool pedidoPorLaPersona = false)
    {
        if (_ciclo.IsCancellationRequested || _conversacionSeleccionadaId is not { } id) return;
        ConversacionDetalleDto? actual = null;
        // Si ya hay una relectura en el sitio en curso, la que la sustituye tampoco desmonta lo que se esté escribiendo.
        var enSitio = _cargandoDetalle && _relecturaEnSitio && DetalleEsDeLaSeleccion;
        if (!_cargandoDetalle && _detalle is { } enPantalla && enPantalla.Id == id)
        {
            enSitio = true;
            var denegado = false;
            var apertura = _aperturaVigente;
            var rechazos = _rechazosPorVersion;
            // Lo que depende del Cliente empresarial espera ya a esta lectura (ContextoConfirmadoAsync): puede descubrir otro.
            _recargaDetalle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                actual = await Mediator.Send(new ObtenerConversacionPorIdQuery(id), _ciclo.Token);
                denegado = actual is null;
            }
            catch (Exception)
            {
                // La repite la recarga de abajo, que registra el fallo y lo dice.
            }

            // La página se ha retirado: se suelta a quien esperaba esta recarga y no se empieza otra.
            if (_ciclo.IsCancellationRequested)
            {
                TerminarRecargaDetalle();
                return;
            }

            if (denegado && apertura == _aperturaVigente)
            {
                CerrarPorPerdidaDeAcceso(enfocarAviso: pedidoPorLaPersona);
                return;
            }

            if (apertura != _aperturaVigente
                || (actual is not null && JsonSerializer.Serialize(actual) == JsonSerializer.Serialize(enPantalla)))
            {
                // Releído y sin cambios: lo que está a la vista ya es lo último, y se puede confirmar.
                if (apertura == _aperturaVigente && ReferenceEquals(_detalle, enPantalla)) _rechazosLeidos = Math.Max(_rechazosLeidos, rechazos);
                // Si entretanto empezó una carga, la termina ella.
                if (!_cargandoDetalle) TerminarRecargaDetalle();
                return;
            }

            await CargarDetalleDesdeAsync(actual, enSitio, rechazos);
            return;
        }

        await CargarDetalleDesdeAsync(null, enSitio);
    }

    /// <summary>
    /// Re-sincroniza los filtros con la URL en navegaciones posteriores
    /// dentro de la propia página (volver atrás, compartir la URL) — la
    /// recarga la sigue disparando explícitamente AplicarFiltrosAsync, no
    /// este método, para no depender del timing del router.
    /// </summary>
    protected override void OnParametersSet() => SincronizarFiltrosDesdeUrl();

    /// <summary>
    /// Igual que SincronizarFiltrosDesdeUrl pero async — OnParametersSet(Async)
    /// corre después de OnInitializedAsync incluso en el primer render (por
    /// eso basta con esto y no hace falta duplicar la llamada allí), así que
    /// cubre a la vez la carga en frío del deep-link y sus recargas
    /// posteriores (compartir la URL, atrás/adelante del navegador).
    ///
    /// La guarda contra <c>_conversacionSeleccionadaId</c> es lo que evita el
    /// bucle URL→selección→URL: SeleccionarConversacionAsync también escribe
    /// "conversacion" en la URL, lo que dispara este mismo método otra vez.
    /// </summary>
    protected override Task OnParametersSetAsync() =>
        // La recién cerrada por falta de acceso puede seguir un momento en la URL: no se vuelve a abrir ni borra su aviso.
        Guid.TryParse(ConversacionInicial, out var idDeepLink) && idDeepLink != _conversacionSeleccionadaId
            && idDeepLink != _cierreSinAcceso?.ConversacionId
            ? SeleccionarConversacionAsync(idDeepLink)
            : Task.CompletedTask;

    private void SincronizarFiltrosDesdeUrl()
    {
        var estadoPrevio = _estadoFiltro;
        _estadoFiltro = EstadoInicial ?? string.Empty;
        if (_estadoFiltro != estadoPrevio) AjustarVistaAlEstado();
        _mesFiltro = MesInicial ?? string.Empty;
        _clienteIdFiltro = ClienteInicial ?? string.Empty;
        _busqueda = BusquedaInicial ?? string.Empty;

        // El Origen que llega por la URL (atrás/adelante, «Ver reclamación» del hilo): si cambia con una conversación abierta, la
        // conversación se abandona porque el historial ocupa su sitio. Un valor que no es «reclamaciones» es «todos los orígenes».
        // Quien no lee el historial (Consulta) tampoco lo fija desde la URL: su Origen queda en «todos» y un enlace como «Ver
        // reclamación» del hilo no le cierra la conversación abierta.
        var origenUrl = _puedeLeerReclamaciones && OrigenInicial == OrigenReclamaciones ? OrigenReclamaciones : string.Empty;
        var vistaUrl = VistaInicial == "personal" ? "personal" : "clientes";

        // Una vista o un Origen que llegan por la URL (Atrás, enlace) son del Tenant activo: salen de la vista unificada, como el botón.
        if (origenUrl != _origen || vistaUrl != _vista) _eleccionEmpresa = null;

        if (origenUrl != _origen)
        {
            _origen = origenUrl;
            if (_conversacionSeleccionadaId is not null)
                DescartarConversacionAbierta();
        }

        if (vistaUrl == _vista) return;

        // La vista cambió desde la URL (atrás/adelante, enlace compartido), no por el botón: lo que espera sobre la conversación
        // abierta en la otra vista deja de escribir igual que con CambiarVistaAsync (revisión Codex r6 de la #2167, BAJO).
        _vista = vistaUrl;
        DescartarConversacionAbierta();
    }

    /// <summary>
    /// La conversación abierta se abandona (volver a la bandeja, cambiar de vista por botón o por URL): la carga del detalle en
    /// vuelo deja de ser la vigente y la apertura y el contexto suben, de modo que nada de lo que esperaba la conversación
    /// abandonada escribe después (plantilla, formatos, adjuntos, modal de documentación, solicitudes de prioridad).
    /// </summary>
    private void DescartarConversacionAbierta()
    {
        ++_cargaDetalleVigente;
        _cargandoDetalle = false;
        _errorDetalle = false;
        _conversacionSeleccionadaId = null;
        _detalle = null;
        CambiarApertura();
        // La carga abandonada ya no llegará a su finally como vigente: lo que esperaba a que terminara se libera aquí (con el
        // contexto ya cambiado, así que descarta lo suyo).
        TerminarRecargaDetalle();
    }

    // ---- La persona ha perdido el acceso a la Conversación abierta ----

    /// <summary>
    /// Lo que ocupa el centro tras cerrar una Conversación que la persona ya no alcanza: el aviso y, por separado, lo que ella estaba
    /// escribiendo. La respuesta y la nota interna no se juntan: una nota copiada como respuesta saldría fuera del Tenant propietario.
    /// </summary>
    private sealed class CierreSinAcceso(Guid conversacionId, int apertura, int aperturaDeLaNota, string? respuesta, string? notaInterna)
    {
        public Guid ConversacionId { get; } = conversacionId;

        /// <summary>La apertura que se cerró: un envío o una nota que salieron de ella y acaban bien después retiran aquí su texto.</summary>
        public int Apertura { get; } = apertura;

        /// <summary>La del editor en que se escribió la nota, que puede ser una anterior de la misma Conversación.</summary>
        public int AperturaDeLaNota { get; } = aperturaDeLaNota;

        public string? Respuesta { get; private set; } = string.IsNullOrWhiteSpace(respuesta) ? null : respuesta;
        public string? NotaInterna { get; private set; } = string.IsNullOrWhiteSpace(notaInterna) ? null : notaInterna;

        // Lo que la persona cambia en el aviso ya no es lo que estaba saliendo, aunque acabe teniendo el mismo texto: desde ahí ningún
        // envío ni guardado anterior lo retira.
        private bool _respuestaEditada;
        private bool _notaEditada;

        public void EditarRespuesta(string texto)
        {
            Respuesta = texto;
            _respuestaEditada = true;
        }

        public void EditarNotaInterna(string texto)
        {
            NotaInterna = texto;
            _notaEditada = true;
        }

        /// <summary>Había una respuesta con texto que puso el servidor: no se conserva nada de ella.</summary>
        public bool RespuestaConContenidoAutomatico { get; set; }

        /// <summary>La respuesta que había al cerrar es la que está viajando.</summary>
        public bool RespuestaEnVuelo { get; init; }

        /// <summary>Había algo más a medias que no se conserva: archivos, una dirección, un formulario o cambios en un panel.</summary>
        public bool ConDescartes { get; init; }

        /// <summary>Los archivos o la dirección que viajan con el envío en vuelo: si acaba bien, no se han perdido.</summary>
        public bool ConDescartesEnVuelo { get; set; }

        public bool ConTexto => !string.IsNullOrWhiteSpace(Respuesta) || !string.IsNullOrWhiteSpace(NotaInterna);

        /// <summary>El envío que estaba en vuelo ha salido: su texto no está «sin enviar». Lo que se haya cambiado después se queda.</summary>
        public void EnvioConfirmado(string texto)
        {
            if (!_respuestaEditada && string.Equals(Respuesta, texto, StringComparison.Ordinal)) Respuesta = null;
            if (RespuestaEnVuelo) RespuestaConContenidoAutomatico = false;
            ConDescartesEnVuelo = false;
        }

        /// <summary>Lo mismo con la nota interna que se estaba guardando.</summary>
        public void NotaGuardada(string texto)
        {
            if (!_notaEditada && string.Equals(NotaInterna, texto, StringComparison.Ordinal)) NotaInterna = null;
        }
    }

    private string TextoDelCierre(CierreSinAcceso cierre) => string.Join(' ', new[]
    {
        ErroresTextos["SinAccesoAyuda"].Value,
        cierre.RespuestaConContenidoAutomatico ? ErroresTextos["SinAccesoRespuestaAutomatica"].Value : null,
        cierre.ConDescartes || cierre.ConDescartesEnVuelo ? ErroresTextos["SinAccesoDescartes"].Value : null,
    }.Where(t => t is not null));

    private CierreSinAcceso? _cierreSinAcceso;
    private ElementReference _avisoSinAcceso;
    private bool _enfocarAvisoSinAcceso;

    /// <summary>
    /// La nota interna a medias mientras no tiene editor: una carga lo desmonta. Si esa carga descubre que ya no hay acceso, es la que
    /// se conserva; si el acceso continúa, la recoge el editor nuevo (<see cref="TomarNotaPendiente"/>). Con un editor montado no
    /// cuenta: la nota es la suya, también si la persona la ha borrado.
    /// </summary>
    private string? _notaAntesDeLaCarga;

    /// <summary>
    /// El editor de la nota interna, si es de la Conversación actual. Blazor Server puede aplazar el pintado que retira el de la
    /// anterior, y mientras tanto sigue recibiendo lo que se escribe. Lo dice el propio editor y no <c>_detalle</c>, que ya puede ser el
    /// de otra Conversación o haberse retirado. Puede ser de una apertura anterior de la misma: al salir de ella se guardó o descartó lo
    /// que tenía, así que lo que haya ahora se ha escrito después. Todo lo que lee o guarda el texto de la nota pasa por aquí.
    /// </summary>
    private ComposerNotaInterna? EditorDeNotaVigente =>
        _composerNota is { Montado: true } nota && nota.ConversacionId == _conversacionSeleccionadaId ? nota : null;

    /// <summary>
    /// La apertura anterior de la misma Conversación en cuyo editor se escribió lo que ahora tiene esta: si ese editor llegó a guardarlo,
    /// su aviso retira también lo heredado (<see cref="NotaCreadaAsync"/>). Deja de contar en cuanto la persona escribe en el editor de
    /// esta: desde ahí la nota es otra, aunque acabe teniendo el mismo texto.
    /// </summary>
    private int? _aperturaDeLaNotaHeredada;

    private void GuardarNotaAntesDeDesmontar()
    {
        if (EditorDeNotaVigente is not { } nota) return;

        _notaAntesDeLaCarga = nota.TieneTextoSinGuardar ? nota.TextoSinGuardar : null;
        if (_notaAntesDeLaCarga is not null && nota.Apertura != _aperturaVigente) _aperturaDeLaNotaHeredada = nota.Apertura;
    }

    // La copia es siempre de la Conversación actual (CambiarApertura la vacía); el editor que la pide tiene que ser de ella.
    private string? TomarNotaPendiente()
    {
        if (!DetalleEsDeLaSeleccion) return null;

        var nota = _notaAntesDeLaCarga;
        _notaAntesDeLaCarga = null;
        return nota;
    }

    /// <summary>
    /// El hilo, o su panel de contexto, llegó a pintarse en esta apertura: lo anota la propia rama que lo pinta, porque se llega a ella
    /// por varios caminos (una carga que termina, o una que falla y conserva el contexto anterior). Una recarga que falla puede dejar <c>_detalle</c> a null
    /// con lo escrito aún en memoria: si el reintento lo deniega es una pérdida de acceso. Sin haberse pintado, no hay nada que perder.
    /// </summary>
    private bool _hiloPintadoEnEstaApertura;

    private void AnotarHiloPintado() => _hiloPintadoEnEstaApertura |= DetalleEsDeLaSeleccion;

    // El reparto de adjuntos, por lo que tenga a medias: si la conversación se cierra, el aviso dice que se pierde. Blazor conserva la
    // referencia al retirarlo y solo la cambia al montar otro: retirado por una recarga, sigue diciendo lo que se perdió con él, también
    // si una operación suya acaba después.
    private RepartoAdjuntosPanel? _reparto;

    private bool HayPanelesAMedias =>
        _borradorDeRecordatorio?.HayTexto == true
        || _repartosDeCargasFallidas.Append(_reparto).Any(r => r?.HayCambiosSinGuardar == true);

    /// <summary>
    /// Los repartos que había al empezar cada carga de esta apertura desde la última que acabó bien. Una que falla puede volver a montar
    /// el hilo con uno nuevo, vacío: los cambios de los retirados se han perdido igual, y el aviso del cierre tiene que decirlo.
    /// Los retirados sin cambios ya no pueden tenerlos: se sueltan al empezar la siguiente.
    /// </summary>
    private readonly List<RepartoAdjuntosPanel?> _repartosDeCargasFallidas = [];

    /// <summary>
    /// Las conversaciones cerradas por falta de acceso y la última carga de la lista pedida hasta entonces: esa y las anteriores
    /// pueden traer aún su fila, con el asunto y el Cliente empresarial. Una pedida después ya la responde el servidor sin ella.
    /// </summary>
    private readonly Dictionary<Guid, int> _cerradasSinAcceso = [];

    /// <summary>
    /// Las mismas en «Mi buzón personal», cuya consulta no recorta por Asignación de Cartera: puede seguir trayendo la fila de una
    /// conversación cuyo detalle ya se deniega. Solo vuelve a verse cuando su detalle se lee con éxito.
    /// </summary>
    private readonly HashSet<Guid> _cerradasDelBuzonPersonal = [];

    private IReadOnlyList<ConversacionListaDto> SinCerradas(IReadOnlyList<ConversacionListaDto> filas, int carga)
    {
        foreach (var antigua in _cerradasSinAcceso.Where(c => c.Value < carga).Select(c => c.Key).ToList())
            _cerradasSinAcceso.Remove(antigua);
        return _cerradasSinAcceso.Count == 0 ? filas : filas.Where(f => !_cerradasSinAcceso.ContainsKey(f.Id)).ToList();
    }

    /// <summary>
    /// Único punto que cierra la Conversación abierta porque el servidor ha dicho que la persona ya no la alcanza. Nada de ella
    /// queda a la vista ni en memoria (hilo, notas, ficha del Cliente empresarial, su fila en la lista, formularios abiertos sobre
    /// ella). Solo se conserva lo que la persona escribió. Un fallo de red o de base de datos no llega aquí.
    /// </summary>
    /// <param name="enfocarAviso">
    /// El control que la persona usaba estaba en el hilo. En una relectura de fondo puede estar escribiendo en otro sitio: ahí solo
    /// se mueve el foco si estaba en algo que desaparece (la nota fija o un formulario de la Conversación); del resto del centro se
    /// ocupa <c>foco-listado.js</c>.
    /// </param>
    private void CerrarPorPerdidaDeAcceso(bool enfocarAviso)
    {
        if (_ciclo.IsCancellationRequested || _conversacionSeleccionadaId is not { } id) return;

        // Lo que puso el servidor lleva datos de la conversación: con algo suyo dentro, de la respuesta no se conserva nada.
        var respuestaAutomatica = _respuestaConContenidoAutomatico && !string.IsNullOrWhiteSpace(_textoRespuesta);
        var enVuelo = _envioEnCurso is { } envio && MismaApertura(envio.Vigencia) ? envio : null;
        var direccionEnVuelo = enVuelo?.EmailFallback is not null && enVuelo.EmailFallback == _emailFallback;
        var cierre = new CierreSinAcceso(
            id,
            _aperturaVigente,
            EditorDeNotaVigente is { } editor && editor.Apertura != _aperturaVigente ? editor.Apertura : _aperturaDeLaNotaHeredada ?? _aperturaVigente,
            respuestaAutomatica ? null : _textoRespuesta,
            EditorDeNotaVigente is { } nota ? nota.TextoSinGuardar : _notaAntesDeLaCarga)
        {
            RespuestaConContenidoAutomatico = respuestaAutomatica,
            RespuestaEnVuelo = enVuelo is not null && enVuelo.Texto == _textoRespuesta,
            ConDescartesEnVuelo = direccionEnVuelo || enVuelo?.Adjuntos.Count > 0,
            ConDescartes = _adjuntosPendientes.Any(a => enVuelo?.Adjuntos.Any(e => ReferenceEquals(e, a)) != true)
                           || (!direccionEnVuelo && !string.IsNullOrWhiteSpace(_emailFallback))
                           || NotaFijaAMedias || HayCambiosActualizarDocumento || HayCambiosPrioridad
                           || HayPanelesAMedias,
        };
        _enfocarAvisoSinAcceso = !_redactarVisible
            && (enfocarAviso || _notaFija?.EnEdicion == true || _modalActualizarDocumentoVisible || _drawerPrioridadVisible);

        // Blazor no pone a null la referencia de un componente que retira: la página seguiría creyendo que hay texto a medias y
        // guardando el hilo que cada uno recibió. Al abrir otra conversación se montan de nuevo y las vuelve a asignar.
        _composerNota?.Descartar();
        _notaFija?.Descartar();
        _composerNota = null;
        _notaFija = null;
        _reparto = null;
        _panelSugerencia = null;
        _medidorTiempo = null;
        DescartarConversacionAbierta();
        if (_drawerPrioridadVisible) CerrarDrawerPrioridad();
        VaciarFormulariosDeLaConversacion();
        _contextoDe = null;
        RetirarFichaYCentrosDelContexto();
        _macrosDisponibles = [];
        _notasInternas = [];
        _autoresNotas = new Dictionary<Guid, string>();
        _avataresNotas = new Dictionary<Guid, string>();
        _detalleDelInterlocutor = null;
        _interlocutorNotaFija = null;
        _ejecutivoSeleccionado = string.Empty;
        _eleccionDeCliente = null;
        _notaInternaActiva = false;
        VaciarRespuesta();
        _macroSeleccionadaId = string.Empty;
        _centroFormatosSeleccionado = string.Empty;
        _emailFallback = string.Empty;
        _adjuntosPendientes.Clear();
        _errorAdjuntos = null;
        if (_idEnfocado == id) _idEnfocado = null;

        // Su fila lleva el asunto y el Cliente empresarial: no espera a la siguiente lectura de la lista, ni vuelve con una ya pedida.
        _cerradasSinAcceso[id] = _cargaListaVigente;
        _cerradasDelBuzonPersonal.Add(id);
        var filas = _conversaciones.Where(c => c.Id != id).ToList();
        _totalConversaciones -= _conversaciones.Count - filas.Count;
        _conversaciones = filas;
        _mensajesBuzonPersonal = _mensajesBuzonPersonal.Where(m => m.ConversacionId != id).ToList();

        _cierreSinAcceso = cierre;
        NavigationManager.ActualizarFiltroEnUrl("conversacion", null);
        StateHasChanged();
    }

    /// <summary>
    /// Lo que quedaba en memoria de «Actualizar documentación» y «Pedir prioridad», ya cerrados: datos y opciones de la conversación.
    /// Las instantáneas también los guardan. Abrir cualquiera de los dos los vuelve a rellenar.
    /// </summary>
    private void VaciarFormulariosDeLaConversacion()
    {
        _adjuntoParaActualizarDocumentoId = Guid.Empty;
        _destinoGeneralConfirmado = null;
        _errorActualizarDocumento = null;
        _tipoDocumentoIdFormulario = string.Empty;
        _trabajadorDocumentoIdFormulario = string.Empty;
        _empresaDocumentoIdFormulario = string.Empty;
        OlvidarDocumentoARenovar();
        _fechaEmisionDocumentoFormulario = string.Empty;
        _fechaVencimientoDocumentoFormulario = string.Empty;
        _vencimientoDocumentoNoValido = false;
        _emisionDocumentoNoValida = false;
        _noCaducaDocumentoFormulario = false;
        _comentariosDocumentoFormulario = string.Empty;
        _confianzaDeteccionDocumento = 0;
        _trabajadoresSelector = [];
        _empresasSelector = [];
        FijarInstantaneaActualizarDocumento();

        _centroPrioridadId = null;
        _mensajeErrorPrioridad = null;
        _borradorPrioridad = null;
        _destinatarioPrioridad = string.Empty;
        _asuntoPrioridad = string.Empty;
        _cuerpoPrioridad = string.Empty;
        _instantaneaPrioridad.Fijar(ValoresPrioridad());
    }

    /// <summary>«Volver a la lista» o «Descartar el texto»: el centro vuelve a su estado sin selección.</summary>
    private void DescartarAvisoSinAcceso() => _cierreSinAcceso = null;

    /// <summary>
    /// Rechazo de una operación sobre la Conversación abierta. Si es sobre ella misma, se cierra; si es sobre algo que cuelga de ella
    /// o se eligió para ella, se dice y se vuelve a leer, y solo esa lectura la cierra. Con otra apertura, solo se dice.
    /// </summary>
    private Task RechazarAsync(Error error, Vigencia vigencia)
    {
        if (PerdidaDeAcceso.EsDeLaConversacion(error) && MismaApertura(vigencia))
        {
            CerrarPorPerdidaDeAcceso(enfocarAviso: true);
            return Task.CompletedTask;
        }

        ToastService.MostrarError(error);
        return ComprobarAccesoTrasRechazoAsync(error, vigencia);
    }

    /// <summary>Lo mismo cuando el rechazo ya se ha dicho en su formulario: el concluyente cierra y el ambiguo vuelve a leer.</summary>
    private Task ComprobarAccesoTrasRechazoAsync(Error error, Vigencia vigencia)
    {
        if (!MismaApertura(vigencia) || !PerdidaDeAcceso.HayQueComprobarla(error)) return Task.CompletedTask;
        if (!PerdidaDeAcceso.EsDeLaConversacion(error)) return RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);

        CerrarPorPerdidaDeAcceso(enfocarAviso: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Un componente del hilo ha recibido un rechazo que habla, o puede hablar, del acceso y ya lo ha dicho. Trae la Conversación con la
    /// que lanzó la operación, y el callback la apertura con la que se pintó: con otra, no se toca la que hay ahora. El concluyente
    /// cierra en el acto; el ambiguo vuelve a leerla.
    /// </summary>
    private Task AtenderRechazoDelHiloAsync(int apertura, RechazoDeAcceso rechazo)
    {
        if (apertura != _aperturaVigente || rechazo.ConversacionId != _conversacionSeleccionadaId) return Task.CompletedTask;
        if (!rechazo.Concluyente) return RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);

        CerrarPorPerdidaDeAcceso(enfocarAviso: true);
        return Task.CompletedTask;
    }

    /// <summary>Como <see cref="RelecturaDeEstaApertura"/>: lleva la apertura del momento en que se pinta el componente.</summary>
    private EventCallback<RechazoDeAcceso> RechazoEnEstaApertura()
    {
        var apertura = _aperturaVigente;
        return EventCallback.Factory.Create<RechazoDeAcceso>(this, rechazo => AtenderRechazoDelHiloAsync(apertura, rechazo));
    }

    /// <summary>
    /// Una página retirada no se repinta: retirarla sube la apertura, que es la clave de los componentes del hilo, y pintarla otra vez
    /// los montaría de nuevo con sus lecturas.
    /// </summary>
    protected override bool ShouldRender() => !_ciclo.IsCancellationRequested;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);

        // Una carga que al final no llegó a desmontar el editor: la nota es la de él. Este aviso puede ser el de un pintado anterior
        // (Blazor Server los aplaza): si el hilo ya no se puede mostrar, el editor está a punto de irse y la copia es la que vale.
        // Y si el editor es de una apertura anterior, la copia es para el que lo va a sustituir.
        if (!_cargandoDetalle && !HiloRetiradoPorError && EditorDeNotaVigente is { } editor && editor.Apertura == _aperturaVigente)
            _notaAntesDeLaCarga = null;

        if (!_enfocarAvisoSinAcceso) return;

        _enfocarAvisoSinAcceso = false;
        if (_cierreSinAcceso is null) return;
        try
        {
            await _avisoSinAcceso.FocusAsync();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            // Sin foco en el aviso, su role="alert" lo sigue anunciando.
        }
    }

    /// <summary>
    /// Cambia entre "Clientes" y "Mi buzón personal" — limpia la conversación
    /// seleccionada (una conversación de una vista no tiene sentido en la
    /// otra) y recarga la lista de la vista de destino. La URL manda, mismo
    /// criterio que el resto de filtros de esta página.
    /// </summary>
    private async Task CambiarVistaAsync(string vista)
    {
        // «Clientes» y «Mi buzón personal» son siempre del Tenant activo: salen de la vista unificada.
        _eleccionEmpresa = null;
        if (_vista == vista) return;

        // Cambiar de vista desmonta el composer sin salir de la página: se pregunta
        // antes de tocar nada (P1-E2b).
        if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;

        _vista = vista;
        // Igual que VolverABandejaAsync: la carga del detalle en vuelo deja de ser la vigente y todo lo que espera sobre la
        // conversación abandonada (plantilla, formatos, adjuntos, modal) deja de escribir (revisión Codex r6 de la #2167, MEDIO 1).
        DescartarConversacionAbierta();
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["vista"] = vista == "clientes" ? null : vista,
            ["conversacion"] = null
        });

        if (vista == "personal")
            await CargarBuzonPersonalAsync();
        else
            await CargarListaAsync();
    }

    /// <summary>La consulta de la lista que está pintada: una relectura de fondo de esa misma consulta se hace en el sitio.</summary>
    private ObtenerConversacionesQuery? _listaPintada;
    private bool _buzonPersonalPintado;

    /// <summary>La última relectura de fondo falló: la lista anterior sigue a la vista y puede faltar lo más reciente.</summary>
    private bool _listaSinActualizar;

    private Task CargarBuzonPersonalAsync() => LeerBuzonPersonalAsync(deFondo: false);

    private async Task LeerBuzonPersonalAsync(bool deFondo)
    {
        if (_ciclo.IsCancellationRequested) return;
        // En el sitio solo con la lista ya a la vista: sin esqueleto, y si falla no se retira.
        var enSitio = deFondo && !_cargandoLista && !_errorCargaLista && _buzonPersonalPintado;
        var carga = ++_cargaListaVigente;
        if (!enSitio)
        {
            _cargandoLista = true;
            _errorCargaLista = false;
            _listaSinActualizar = false;
            StateHasChanged();
        }

        try
        {
            var mensajes = await Mediator.Send(new ObtenerMensajesBuzonPersonalQuery(), _ciclo.Token);
            if (carga != _cargaListaVigente) return;

            _mensajesBuzonPersonal = mensajes.Where(m => !_cerradasDelBuzonPersonal.Contains(m.ConversacionId)).ToList();
            _buzonPersonalPintado = true;
            _listaSinActualizar = false;
        }
        catch (OperationCanceledException)
        {
            // Retirada de la pantalla: no hay nada que contar al usuario.
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al cargar el buzón personal dentro de Comunicaciones. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            if (carga != _cargaListaVigente) return;

            if (enSitio) _listaSinActualizar = true;
            else _errorCargaLista = true;
        }
        finally
        {
            if (carga == _cargaListaVigente)
            {
                _cargandoLista = false;
                StateHasChanged();
            }
        }
    }

    private Task CargarListaAsync() => LeerListaAsync(deFondo: false);

    /// <param name="deFondo">La pide la página sola (aviso de tiempo real o refresco de plazos), no la persona.</param>
    private async Task LeerListaAsync(bool deFondo)
    {
        // En «Mi buzón personal» la lista de la vista es el buzón: un aviso de tiempo real, un reintento o una acción sobre un
        // hilo abierto desde el buzón no puede cargar la lista de Clientes, que además dejaría de ser vigente la carga del buzón en
        // vuelo y apagaría su indicador con el buzón vacío (inventario de la revisión Codex r6 de la #2167).
        if (_vista == "personal")
        {
            await LeerBuzonPersonalAsync(deFondo);
            return;
        }

        if (_ciclo.IsCancellationRequested) return;
        var consulta = ConsultaLista(_vistaLista, _canalFiltro, _pagina, TamanoPaginaBandeja);
        // Con los mismos filtros y página que lo pintado, la relectura de fondo no enseña el esqueleto ni vacía las cifras.
        var enSitio = deFondo && !_cargandoLista && !_errorCargaLista && _listaPintada == consulta;
        var carga = ++_cargaListaVigente;
        if (!enSitio)
        {
            _cargandoLista = true;
            _errorCargaLista = false;
            _listaSinActualizar = false;
            _recuentosCanal = new int?[3];
            StateHasChanged();
        }

        try
        {
            // Los filtros de la consulta que se envía, no los de cuando vuelve: «sin filtros» es una propiedad de esta carga.
            var sinFiltrosAlPedir = !HayFiltrosActivos;
            var resultado = await Mediator.Send(consulta, _ciclo.Token);

            // Guarda de carga vigente: si mientras esta consulta viajaba se
            // pidió otra —otro filtro, otra página, la otra vista—, lo que
            // vuelve aquí ya no es la lista que el gestor está mirando.
            if (carga != _cargaListaVigente) return;

            // La página pedida ya no existe (se cerraron o reasignaron filas): se pide la última que sí, una sola vez.
            if (resultado.Elementos.Count == 0 && resultado.TotalElementos > 0 && _pagina > 1)
            {
                consulta = consulta with { Pagina = (resultado.TotalElementos + consulta.TamanoPagina - 1) / consulta.TamanoPagina };
                resultado = await Mediator.Send(consulta, _ciclo.Token);
                if (carga != _cargaListaVigente) return;
                // La página mirada solo cambia con la respuesta en la mano: si la petición falla, sigue la que hay a la vista.
                _pagina = consulta.Pagina;
            }

            // Solo con la lista vacía y sin ningún filtro: «Sin buzones conectados» (L-15). Se resuelve antes de pintar el resultado
            // para que la lista no pase por un «No quedan conversaciones» que luego se corrige.
            var sinBuzones = resultado.TotalElementos == 0 && sinFiltrosAlPedir && await NoHayBuzonConectadoAsync(_ciclo.Token);
            if (carga != _cargaListaVigente) return;
            _sinBuzonesConectados = sinBuzones;

            // El canal es un filtro opcional de la lista (chips de canal, lienzo L-10, D1 del 2026-11-17): con «Todos» —lo de siempre—
            // el Gestor CAE ve las conversaciones sin separar «correo» y «WhatsApp»; con un chip, solo las de ese canal. Así lo recoge el
            // § 10 (principio 2) y § 12.1 de Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md, con su nota del 2026-11-20: filtrar por
            // Conversacion.Canal ya no basta con los hilos mixtos del § 13.1.
            _conversaciones = SinCerradas(resultado.Elementos, carga);
            _totalConversaciones = resultado.TotalElementos - (resultado.Elementos.Count - _conversaciones.Count);
            _cargaListaAplicada = carga;
            _listaPintada = consulta;
            _listaSinActualizar = false;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // _errorCargaLista solo pinta un aviso genérico: sin este log, un
            // fallo al cargar la bandeja no deja ningún rastro que permita
            // diagnosticarlo después.
            Logger.LogError(
                "Error al cargar la lista de conversaciones de la bandeja. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            if (carga != _cargaListaVigente) return;

            if (enSitio) _listaSinActualizar = true;
            else _errorCargaLista = true;
        }
        finally
        {
            if (carga == _cargaListaVigente)
            {
                _cargandoLista = false;
                StateHasChanged();
            }
        }

        // La lista ya se ve: las cifras (chips de canal y, con el panel abierto, las del selector de vistas) se piden después y no se
        // esperan aquí; un fallo suyo no tumba la lista.
        if (carga == _cargaListaVigente && !_errorCargaLista && !_listaSinActualizar) _ = CargarRecuentosTrasListaAsync(carga);
    }

    /// <summary>
    /// Recuentos que siguen a una lista ya pintada: los chips de canal y, si el selector de vistas está abierto, sus cifras (que
    /// de otro modo quedarían viejas tras un aviso de tiempo real, el refresco de plazos o volver atrás). No recarga la lista, así
    /// que no hay bucle. Corre sin esperarse: cada paso recoge sus propios fallos.
    /// </summary>
    private async Task CargarRecuentosTrasListaAsync(int carga)
    {
        await CargarRecuentosCanalAsync(carga);
        if (carga == _cargaListaVigente && _vistasAbiertas) await CargarRecuentosVistaAsync(reiniciar: false);
    }

    /// <summary>
    /// Una cifra de canal o de vista: la misma consulta de la lista con otra vista o con otro canal y solo el recuento, para que
    /// salga de los mismos filtros que la lista (y de la misma visibilidad).
    /// </summary>
    private ObtenerConversacionesQuery ConsultaRecuento(VistaLista vista, CanalConversacion? canal) =>
        ConsultaLista(vista, canal, 1, 1) with { SoloRecuento = true };

    /// <summary>La consulta de la lista con los filtros de la pantalla.</summary>
    private ObtenerConversacionesQuery ConsultaLista(VistaLista vista, CanalConversacion? canal, int pagina, int tamanoPagina)
    {
        // El input HTML type="month" entrega "yyyy-MM" — se parsea a mano
        // para no depender de que el formato coincida con la cultura actual.
        int? anio = null;
        int? mes = null;
        var partesMes = _mesFiltro.Split('-');
        if (partesMes.Length == 2 && int.TryParse(partesMes[0], out var anioParseado) && int.TryParse(partesMes[1], out var mesParseado))
        {
            anio = anioParseado;
            mes = mesParseado;
        }

        return new ObtenerConversacionesQuery(
            Intencion: Enum.TryParse<IntencionCae>(_intencionFiltro, out var intencion) ? intencion : null,
            // Llega de la URL sin validar: un valor que no es un estado no filtra (la consulta se construye fuera del try).
            Estado: Enum.TryParse<EstadoConversacion>(_estadoFiltro, out var estado) ? estado : null,
            Anio: anio,
            Mes: mes,
            ClienteId: Guid.TryParse(_clienteIdFiltro, out var clienteId) ? clienteId : null,
            SoloAsignadasAMi: vista == VistaLista.Mias,
            SoloSinAsignar: vista == VistaLista.SinAsignar,
            SoloEsperandoCliente: vista == VistaLista.Esperando,
            SoloFueraDeSla: vista == VistaLista.FueraDePlazo,
            SoloConRecordatorioPropuesto: vista == VistaLista.Propuestas,
            Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
            Canal: canal,
            Pagina: pagina,
            TamanoPagina: tamanoPagina,
            GrupoEstado: GrupoDeVista(vista),
            ConexionIntegracionId: ConexionFiltroLista);
    }

    /// <summary>
    /// El grupo de estados que manda una vista a la query (DN-O): «Abiertas» y las vistas que el lienzo deriva de ella (Mías,
    /// Esperando respuesta, Sin asignar, Fuera de plazo y Propuestas) mandan el grupo de las vivas, para que recuento y lista salgan del mismo
    /// universo; «Archivadas», Resuelta y Cerrada; «Todas», ninguno. El grupo se suma con AND a la visibilidad y a los demás filtros
    /// de la query: nunca amplía lo que se ve.
    /// </summary>
    private static GrupoEstadoConversacion? GrupoDeVista(VistaLista vista) => vista switch
    {
        VistaLista.Abiertas or VistaLista.Mias or VistaLista.Esperando or VistaLista.SinAsignar or VistaLista.FueraDePlazo
            or VistaLista.Propuestas
            => GrupoEstadoConversacion.Abiertas,
        VistaLista.Archivadas => GrupoEstadoConversacion.Archivadas,
        _ => null
    };

    /// <summary>
    /// El estado concreto («Estado» de «Más filtros» o <c>?estado=</c>) y el grupo de la vista se suman con AND y nunca amplían lo
    /// visible. Si el estado que llega no cabe en el grupo de la vista vigente (por ejemplo «Resuelta» o «Cerrada» bajo la vista por
    /// defecto «Abiertas»), la lista sería siempre vacía y el filtro «Estado» dejaría de servir: la vista pasa entonces a «Todas», que
    /// no manda grupo, y el título, el disparador y los recuentos dicen lo que se está viendo. Solo se aplica cuando el estado cambia,
    /// no al elegir una vista: quien elige «Abiertas» con un estado archivado ve la lista vacía y lo sabe.
    /// </summary>
    private void AjustarVistaAlEstado()
    {
        if (!Enum.TryParse<EstadoConversacion>(_estadoFiltro, out var estado)) return;
        if (GrupoDeVista(_vistaLista) is { } grupo && !GruposEstadoConversacion.Estados(grupo).Contains(estado))
            _vistaLista = VistaLista.Todas;
    }

    /// <summary>
    /// Cifras de los chips de canal (Todos, Correo, WhatsApp): el canal activo ya lo cuenta la lista; los otros, una consulta
    /// cada uno (salvo con «Fuera de plazo» vigente, que no se cuenta: ver el atajo de <see cref="CargarRecuentosVistaAsync"/>).
    /// </summary>
    // shortcut: cada recuento es una ObtenerConversacionesQuery con SoloRecuento, que resuelve la visibilidad y cuenta con todo el
    // predicado, sin leer filas. Van una tras otra para no solapar
    // bucles de recuento: dos más por carga de lista, y seis más cada vez que se abre el selector de vistas o se recarga la lista con él
    // abierto (las ocho vistas menos la vigente y menos «Fuera de plazo», que no se cuenta), siete si «Fuera de plazo» es la vigente;
    // incluido el refresco de plazos de cada minuto. Si el selector se abre durante la fase de canal de CargarRecuentosTrasListaAsync,
    // pueden ejecutarse dos bucles de vista seguidos. Un recuento por canal y por vista en la propia query (como ContarPorEstadoAsync
    // de Clientes) cuando haya que quitar esas idas y vueltas.
    private async Task CargarRecuentosCanalAsync(int carga)
    {
        var puertaTomada = false;
        try
        {
            await _puertaConsultas.WaitAsync(_ciclo.Token);
            puertaTomada = true;
            var nuevos = new int?[3];
            foreach (var canal in CanalesDeLista)
            {
                if (carga != _cargaListaVigente) return;
                if (canal == _canalFiltro)
                {
                    nuevos[IndiceCanal(canal)] = _totalConversaciones;
                    continue;
                }

                if (_vistaLista == VistaLista.FueraDePlazo) continue;

                var resultado = await Mediator.Send(ConsultaRecuento(_vistaLista, canal), _ciclo.Token);
                if (carga != _cargaListaVigente) return;
                nuevos[IndiceCanal(canal)] = resultado.TotalElementos;
            }

            _recuentosCanal = nuevos;
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudieron contar las conversaciones por canal. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            if (carga == _cargaListaVigente)
            {
                _recuentosCanal = new int?[3];
                StateHasChanged();
            }
        }
        finally
        {
            if (puertaTomada) _puertaConsultas.Release();
        }
    }

    /// <summary>
    /// Cifra de cada vista del selector, con los mismos filtros que la lista, canal incluido (con «Correo» activo, «Mías» cuenta las
    /// mías de correo, como la lista y el disparador); la vista activa ya la tiene la lista.
    /// </summary>
    /// <param name="reiniciar">
    /// Al abrir el selector, las cifras de la apertura anterior (otros filtros, otra búsqueda) no se anuncian mientras llegan las nuevas.
    /// Al recargar la lista con el selector ya abierto se conservan hasta que llegan las nuevas, para que no parpadeen.
    /// </param>
    private async Task CargarRecuentosVistaAsync(bool reiniciar = true)
    {
        if (reiniciar) _recuentosVista = [];
        var carga = _cargaListaVigente;
        var puertaTomada = false;
        try
        {
            await _puertaConsultas.WaitAsync(_ciclo.Token);
            puertaTomada = true;
            var nuevos = new Dictionary<VistaLista, int>();
            foreach (var vista in VistasPrincipales.Concat(VistasMasVistas))
            {
                if (carga != _cargaListaVigente || !_vistasAbiertas) return;
                if (vista == _vistaLista && !_cargandoLista && !_errorCargaLista)
                {
                    nuevos[vista] = _totalConversaciones;
                    continue;
                }

                // shortcut: sin cifra para «Fuera de plazo» salvo que sea la vista vigente: su filtro calcula el plazo de todas las
                // conversaciones vivas (una consulta de contexto por conversación) y no compensa pagarlo en cada apertura del selector;
                // un recuento barato de plazos vencidos en la propia query (PR-F1 o posterior) cuando se quiera la cifra del lienzo.
                if (vista == VistaLista.FueraDePlazo) continue;

                var resultado = await Mediator.Send(ConsultaRecuento(vista, _canalFiltro), _ciclo.Token);
                if (carga != _cargaListaVigente) return;
                nuevos[vista] = resultado.TotalElementos;
            }

            _recuentosVista = nuevos;
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudieron contar las conversaciones por vista. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            if (puertaTomada) _puertaConsultas.Release();
        }
    }

    private async Task AlternarVistasAsync()
    {
        _vistasAbiertas = !_vistasAbiertas;
        if (_vistasAbiertas) await CargarRecuentosVistaAsync();
    }

    private async Task CerrarVistasAsync()
    {
        _vistasAbiertas = false;
        await _disparadorVistas.FocusAsync();
    }

    private void AlternarMasVistas() => _masVistasAbiertas = !_masVistasAbiertas;

    private async Task TeclaVistasAsync(KeyboardEventArgs e)
    {
        if (e.Key != "Escape") return;
        _vistasAbiertas = false;
        await _disparadorVistas.FocusAsync();
    }

    private async Task ElegirVistaAsync(VistaLista vista)
    {
        _vistasAbiertas = false;
        await _disparadorVistas.FocusAsync();
        if (vista == _vistaLista) return;
        _vistaLista = vista;
        _pagina = 1;
        await CargarListaAsync();
    }

    private Task ElegirCanalAsync(CanalConversacion? canal)
    {
        if (canal == _canalFiltro) return Task.CompletedTask;
        _canalFiltro = canal;
        _pagina = 1;
        return CargarListaAsync();
    }

    /// <summary>La cifra de una vista del panel; 0 mientras no se conoce (el panel no pinta cifras en cero, como el lienzo).</summary>
    private int RecuentoVista(VistaLista vista) => _recuentosVista.GetValueOrDefault(vista);

    /// <summary>La cifra de un chip de canal, o nada mientras no se conoce.</summary>
    private int? RecuentoCanal(CanalConversacion? canal) => _recuentosCanal[IndiceCanal(canal)];

    /// <summary>
    /// Nombre accesible de un chip de canal: «Todos los canales: 3 conversaciones» o «Correo: 1 conversación» (lienzo). Sin cifra,
    /// solo el nombre.
    /// </summary>
    private string AccesibleCanal(CanalConversacion? canal)
    {
        var nombre = TextosLista[canal switch
        {
            CanalConversacion.Correo => "CanalCorreo",
            CanalConversacion.WhatsApp => "CanalWhatsApp",
            _ => "CanalTodosAccesible"
        }].Value;
        return RecuentoCanal(canal) is { } n
            ? $"{nombre}: {TextosLista[n == 1 ? "RecuentoConversacion" : "RecuentoConversaciones", n].Value}"
            : nombre;
    }

    /// <summary>
    /// Los filtros de la bandeja: cuatro que viajan en la URL (estado,
    /// mes, Cliente empresarial y búsqueda), intención CAE, la vista distinta de «Abiertas», el canal y el buzón del desplegable.
    /// </summary>
    private bool HayFiltrosActivos =>
        HayFiltrosAvanzados || HayBusqueda || _vistaLista != VistaLista.Abiertas || _canalFiltro is not null || _buzonActivo is not null;

    // --- Vacíos de la lista (lienzo «Pulida: bandeja de la cartera», L-15) ---

    private bool HayBusqueda => !string.IsNullOrWhiteSpace(_busqueda);

    /// <summary>Los filtros de «Más filtros» (estado, intención, mes y Cliente empresarial): el lienzo no los dibuja, así que su vacío es el de una búsqueda.</summary>
    private bool HayFiltrosAvanzados =>
        !string.IsNullOrEmpty(_intencionFiltro) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || !string.IsNullOrWhiteSpace(_mesFiltro) || !string.IsNullOrWhiteSpace(_clienteIdFiltro);

    /// <summary>
    /// El Tenant beneficiario no tiene ningún buzón de correo conectado (ver <see cref="EsBuzonConectado"/>). Solo se mira cuando la
    /// lista llega vacía y sin ningún filtro puesto; con filtros, un vacío nunca es «Sin buzones conectados».
    /// </summary>
    private bool _sinBuzonesConectados;

    /// <summary>
    /// La vista «Abiertas», la de por defecto: la única cuyo vacío es «Al día» y «No quedan conversaciones», porque es la única que
    /// dice que no queda nada vivo por atender. En el resto, vacío es «Nada en «vista»».
    /// </summary>
    private bool EsVistaAbiertas => _vistaLista == VistaLista.Abiertas;

    /// <summary>La vista «Propuestas» (L-16): lleva su cabecera sobre la lista y su propio vacío, «Sin propuestas».</summary>
    private bool EsVistaPropuestas => _vistaLista == VistaLista.Propuestas;

    /// <summary>
    /// El vacío es el de un filtro de resultados: búsqueda, «Más filtros», un chip de canal o un buzón del desplegable, en cualquier
    /// vista. El lienzo dice «Al día» con un chip de canal, pero «Al día» junto a «Quitar los filtros» se contradice y en main era
    /// «Sin resultados».
    /// </summary>
    private bool VacioPorFiltros => HayBusqueda || HayFiltrosAvanzados || _canalFiltro is not null || _buzonActivo is not null;

    /// <summary>«Al día» (lienzo, `alDia`): sin búsqueda ni filtros, en la vista por defecto y con buzones conectados.</summary>
    private bool AlDiaVacio => !VacioPorFiltros && !_sinBuzonesConectados && EsVistaAbiertas;

    private string TituloVacio =>
        VacioPorFiltros ? TextosLista["SinResultados"].Value
        : _sinBuzonesConectados ? TextosLista["SinBuzonesConectados"].Value
        : EsVistaAbiertas ? TextosLista["SinConversaciones"].Value
        : EsVistaPropuestas ? TextosLista["SinPropuestas"].Value
        : TextosLista["NadaEnVista", NombreVista(_vistaLista)].Value;

    private string AyudaVacio =>
        HayBusqueda && !HayFiltrosAvanzados ? TextosLista["SinResultadosBusquedaAyuda"].Value
        : VacioPorFiltros ? TextosLista["SinResultadosAyuda"].Value
        : _sinBuzonesConectados ? TextosLista["SinBuzonesConectadosAyuda"].Value
        : EsVistaAbiertas ? TextosLista["SinConversacionesAyuda"].Value
        : EsVistaPropuestas ? TextosLista["SinPropuestasAyuda"].Value
        : TextosLista["NadaEnVistaAyuda"].Value;
    /// <summary>La conexión de correo que alimenta la bandeja y desde la que se redacta: Habilitada y no personal de un Gestor CAE.</summary>
    private static bool EsBuzonConectado(ConexionIntegracionListaDto c) =>
        c.Estado == EstadoConexionIntegracion.Habilitada && c.GestorPropietarioId == null;

    /// <summary>
    /// Pregunta, solo con la lista vacía y sin filtros, si hay algún buzón conectado. Un fallo (por ejemplo, un rol sin acceso a las
    /// conexiones) no es «sin buzones»: se queda en el vacío genérico en vez de afirmar lo que no se sabe.
    /// </summary>
    private async Task<bool> NoHayBuzonConectadoAsync(CancellationToken token)
    {
        try
        {
            var conexiones = await Mediator.Send(new ObtenerConexionesIntegracionQuery(SoloPropiasYGenerales: true), token);
            return !conexiones.Any(EsBuzonConectado);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudo comprobar si hay buzones conectados para el vacío de la lista de conversaciones. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    // ---- Banda de error de buzón (lienzo «Pulida: bandeja de la cartera», L-3, PR-C4) ----
    // Solo los buzones compartidos del Tenant activo, leídos con la misma consulta que ya usa esta página
    // (ObtenerConexionesIntegracionQuery con SoloPropiasYGenerales, bajo el RLS del Tenant activo): ninguna lectura entre Tenants. El buzón
    // personal tiene su propia unidad («Mi buzón personal») y no se anuncia aquí, igual que en el desplegable de buzones.

    private const string RolAdministrador = Roles.Administrador;

    private IReadOnlyList<ConexionIntegracionListaDto> _buzonesConError = [];
    private Guid? _reconectandoBuzonId;

    /// <summary>
    /// En la vista unificada (solo consulta de otra Empresa gestionada) no se dibuja: la banda habla del Tenant activo y sus buzones no son los
    /// de la lista que se está mirando.
    /// </summary>
    private bool MuestraBandaBuzon => !EnVistaUnificada && _buzonesConError.Count > 0;

    private static bool BuzonCompartidoConError(ConexionIntegracionListaDto c) =>
        c.Estado == EstadoConexionIntegracion.ConError && c.GestorPropietarioId is null;

    /// <summary>
    /// Lee los buzones en error. Un fallo (por ejemplo, un rol sin acceso a las conexiones) no es «ninguno en error»: se deja lo último
    /// que se supo y se registra, en vez de afirmar lo que no se sabe.
    /// </summary>
    private async Task CargarBuzonesConErrorAsync(CancellationToken token)
    {
        try
        {
            var conexiones = await Mediator.Send(new ObtenerConexionesIntegracionQuery(SoloPropiasYGenerales: true), token);
            if (token.IsCancellationRequested) return;
            _buzonesConError = conexiones.Where(BuzonCompartidoConError)
                .OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                "No se pudo leer el estado de los buzones para la banda de error de Comunicaciones. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>
    /// «Reconectar buzón»: la misma acción que «Reconectar» de Buzones, <c>ReactivarConexionCommand</c>, que vuelve a comprobar el buzón en
    /// Microsoft y exige Administrador efectivo en el servidor; la banda solo decide a quién se le ofrece. Después se vuelve a leer el estado.
    /// </summary>
    private async Task ReconectarBuzonAsync(ConexionIntegracionListaDto buzon)
    {
        if (_reconectandoBuzonId is not null) return;
        _reconectandoBuzonId = buzon.Id;
        try
        {
            var resultado = await Mediator.Send(new ReactivarConexionCommand(buzon.Id));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                ToastService.Mostrar(TextosLista["BandaBuzonReconectado", buzon.Nombre].Value, TonoToast.Exito);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(
                "Error al reconectar la conexión {ConexionId} desde la banda de Comunicaciones. {Diagnostico}",
                buzon.Id, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(TextosLista["BandaBuzonErrorReconectar"].Value, TonoToast.Error);
        }
        finally
        {
            _reconectandoBuzonId = null;
        }

        // Si la página se retiró mientras el comando seguía en vuelo, DisposeAsync ya liberó _ciclo: pedir su Token lanzaría
        // ObjectDisposedException fuera de cualquier try. Igual que el resto de la página, se sale en cuanto se canceló.
        if (_ciclo.IsCancellationRequested) return;
        await CargarBuzonesConErrorAsync(_ciclo.Token);
    }

    /// <summary>
    /// Todos de una vez y una sola recarga, por el mismo motivo que
    /// documenta <see cref="AplicarFiltrosAsync"/>: encadenar navegaciones
    /// arriesga que cada una lea la URL sin el cambio de la anterior.
    /// </summary>
    private Task LimpiarFiltrosAsync()
    {
        _intencionFiltro = string.Empty;
        _estadoFiltro = string.Empty;
        _mesFiltro = string.Empty;
        _clienteIdFiltro = string.Empty;
        _busqueda = string.Empty;
        _vistaLista = VistaLista.Abiertas;
        _canalFiltro = null;
        _buzonActivo = null;
        return AplicarFiltrosAsync();
    }

    private Task AplicarFiltrosAsync()
    {
        // Los cuatro a la vez en una sola navegación — llamar a
        // ActualizarFiltroEnUrl varias veces seguidas arriesgaría que cada
        // NavigateTo lea la URL todavía sin el cambio del anterior.
        // Filtrar no sale de la página ni borra la respuesta a medias: esa
        // navegación no pregunta (ver HayCambiosSinGuardar).
        _navegandoDentroDeLaPagina = true;
        try
        {
            NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
            {
                ["estado"] = _estadoFiltro,
                ["mes"] = _mesFiltro,
                ["cliente"] = _clienteIdFiltro,
                ["q"] = _busqueda
            });
        }
        finally
        {
            _navegandoDentroDeLaPagina = false;
        }

        // Cambiar cualquier filtro vuelve a la página 1 — quedarse en la 3 de
        // un filtro que ahora tiene una sola página dejaría la lista en blanco.
        _pagina = 1;
        return CargarListaAsync();
    }

    // «Esperando respuesta» sigue siendo un estado derivado, no persistido (§ 16.4) — pero el filtro no se aplica en memoria sobre la
    // lista cargada: con paginación en SQL, filtrar aquí dejaría páginas que parecen vacías cuando en realidad hay coincidencias
    // más adelante. Cada vista (ver VistaLista) va al servidor con su propio filtro de ObtenerConversacionesQuery.

    private Task CambiarPaginaBandejaAsync(int pagina)
    {
        _pagina = pagina;
        return CargarListaAsync();
    }

    /// <summary>El teclado recorre el mismo orden que la tabla y la lista plana del hilo.</summary>
    private List<ConversacionListaDto> ConversacionesVisiblesEnOrden() => _conversaciones.ToList();

    private bool HaySiguienteConversacion
    {
        get
        {
            var indice = ConversacionesVisiblesEnOrden().FindIndex(c => c.Id == _conversacionSeleccionadaId);
            return !_errorCargaLista && indice >= 0 && (indice + 1 < _conversaciones.Count || _pagina < TotalPaginas);
        }
    }

    /// <summary>«Siguiente conversación» del pie del editor y su botón de icono en la cabecera comparten esta regla.</summary>
    private bool SiguienteNoDisponible => _cargandoLista || _cambiandoEstado || !HaySiguienteConversacion;

    /// <summary>
    /// La fila de la lista que corresponde a la conversación abierta: de ahí sale el plazo de la cabecera, que el detalle no trae.
    /// Nula si la conversación no está en la página cargada (enlace directo, otra página de la lista): entonces la cabecera no pinta plazo.
    /// </summary>
    private ConversacionListaDto? FilaDeLaConversacionAbierta =>
        _conversacionSeleccionadaId is { } id ? _conversaciones.FirstOrDefault(c => c.Id == id) : null;

    private async Task SiguienteConversacionAsync()
    {
        if (_cargandoLista || _errorCargaLista) return;
        var filas = ConversacionesVisiblesEnOrden();
        var indice = filas.FindIndex(c => c.Id == _conversacionSeleccionadaId);
        if (indice < 0) return;
        if (indice + 1 < filas.Count)
        {
            await SeleccionarConversacionAsync(filas[indice + 1].Id);
            return;
        }
        if (_pagina < TotalPaginas)
        {
            if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;
            var vigencia = CapturarVigencia();
            var paginaPedida = ++_pagina;
            // Un refresco de fondo no invalida esta carga: lo que cuenta es que la lista aplicada
            // sea posterior a la petición y que el Gestor CAE no haya navegado a otra conversación
            // (ni reabierto la misma: comparar el id dejaba pasar A→B→A).
            var cargada = await RecargarListaFrescaAsync();
            // Si esa página ya no existe, la carga vuelve a una anterior: su primera fila no es la siguiente conversación.
            if (cargada && _pagina == paginaPedida && MismaApertura(vigencia) && _conversaciones.FirstOrDefault() is { } siguiente)
                await SeleccionarConversacionAsync(siguiente.Id);
        }
    }

    /// <summary>
    /// Recarga la lista y confirma que lo que quedó en <c>_conversaciones</c> se pidió DESPUÉS de esta llamada.
    /// Si un refresco de fondo (aviso de tiempo real) se adelantó y descartó esta carga, el resultado vigente
    /// aún puede estar en vuelo; se repite una vez, que es más barato que decidir sobre una lista vieja.
    /// </summary>
    private async Task<bool> RecargarListaFrescaAsync()
    {
        for (var intento = 0; intento < 2; intento++)
        {
            var propia = _cargaListaVigente + 1;
            await CargarListaAsync();
            if (!_errorCargaLista && _cargaListaAplicada >= propia) return true;
        }

        return false;
    }

    /// <summary>
    /// j/k mueven el foco por la lista y Enter abre la conversación enfocada.
    /// <c>atajos-lista.js</c> ya descarta las teclas con el foco en un textarea, input o select
    /// (el Composer) y con Ctrl/Meta/Alt, así que escribir una respuesta nunca llega aquí.
    /// </summary>
    private async Task ManejarAtajoListaAsync(string tecla)
    {
        // Con el historial de reclamaciones en pantalla la lista de conversaciones no se ve: j/k/Enter no abren nada a ciegas.
        if (MostrandoHistorial) return;

        var filas = ConversacionesVisiblesEnOrden();
        if (filas.Count == 0) return;

        var indice = _idEnfocado is null ? -1 : filas.FindIndex(f => f.Id == _idEnfocado);
        switch (tecla)
        {
            case "j":
                _idEnfocado = filas[Math.Min(indice + 1, filas.Count - 1)].Id;
                break;
            case "k":
                _idEnfocado = filas[Math.Max(indice - 1, 0)].Id;
                break;
            case "Enter" when indice >= 0:
                await SeleccionarConversacionAsync(filas[indice].Id);
                return;
        }

        StateHasChanged();
    }

    private bool _notaInternaActiva;

    private Task VolverABandejaAsync() => CerrarConversacionAbiertaAsync();

    private async Task CerrarConversacionAbiertaAsync()
    {
        if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;
        DescartarConversacionAbierta();
        _clienteActivo = null;
        _notaInternaActiva = false;
        VaciarRespuesta();
        _adjuntosPendientes.Clear();
        _errorAdjuntos = null;
        NavigationManager.ActualizarFiltroEnUrl("conversacion", null);
    }

    /// <summary>«Tabla» (encabezado de la lista): con una conversación abierta la cierra primero (con la confirmación de abandono) y abre la tabla.</summary>
    private async Task VerTablaAsync()
    {
        if (_conversacionSeleccionadaId is not null)
        {
            await CerrarConversacionAbiertaAsync();
            if (_conversacionSeleccionadaId is not null) return; // «Seguir editando»: nada cambia
        }
        else if (_cierreSinAcceso is not null)
        {
            if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;
            _cierreSinAcceso = null;
        }

        _modoTabla = true;
    }

    /// <summary>«Ver como lista» (encabezado de la tabla): vuelve al modo por defecto.</summary>
    private void VerComoLista() => _modoTabla = false;

    private async Task SeleccionarConversacionAsync(Guid id)
    {
        // Otra conversación desmonta el composer (y su nota, por su @key) sin salir de la
        // página: con una respuesta o nota a medias se pregunta ANTES de cambiar la
        // selección, la URL o el detalle; «Seguir editando» deja todo como estaba (P1-E2b).
        // Pulsar la conversación que ya está abierta no cambia nada: ni pregunta ni recarga
        // (confirmar un «descarte» sin navegación después dejaría pasar sin preguntar la
        // siguiente salida; revisión Codex del lote C).
        if (id == _conversacionSeleccionadaId) return;

        if (!await _ambitoConversacion.ConfirmarAbandonoAsync() || _ciclo.IsCancellationRequested) return;

        // La conversación que se abre es del Tenant activo (un enlace o la URL): la vista unificada se cierra.
        _eleccionEmpresa = null;
        _conversacionSeleccionadaId = id;
        CambiarApertura();
        _idEnfocado = id;
        _notaInternaActiva = false;
        VaciarRespuesta();
        _macroSeleccionadaId = string.Empty;
        _eleccionDeCliente = null;
        _adjuntosPendientes.Clear();
        _errorAdjuntos = null;
        _centroFormatosSeleccionado = string.Empty;
        _emailFallback = string.Empty;

        // Deep-link (Horizonte 2.6 de Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md): la URL queda
        // como la fuente de verdad de qué conversación está abierta, mismo
        // patrón que el resto de filtros de esta página (y que "ctx" en el
        // Context Workspace). replace: seleccionar un hilo no es un paso de
        // navegación propio para "Atrás" del navegador.
        //
        // Solo si de verdad cambia algo: ActualizarFiltroEnUrl navega
        // incondicionalmente, y OnParametersSetAsync llega hasta aquí
        // precisamente cuando "conversacion" YA trae este id (carga en frío
        // de un deep-link). NavigateTo durante el prerenderizado estático de
        // InteractiveServer (antes de que exista circuito) se resuelve como
        // una redirección HTTP real — repetirla a la misma URL en cada vuelta
        // del prerender es el bucle de "demasiadas redirecciones" que se veía
        // al abrir un enlace de conversación en una pestaña nueva.
        if (id.ToString() != ConversacionInicial)
            NavigationManager.ActualizarFiltroEnUrl("conversacion", id.ToString());

        await CargarDetalleAsync();
    }

    private async Task<(IReadOnlyList<NotaInternaDetalleDto> Notas, IReadOnlyDictionary<Guid, string> Autores, IReadOnlyDictionary<Guid, string> Avatares)> CargarNotasInternasAsync(Guid conversacionId)
    {
        var notas = await Mediator.Send(new ObtenerNotasInternasConversacionQuery(conversacionId), _ciclo.Token);
        if (notas.Count == 0) return (notas, new Dictionary<Guid, string>(), new Dictionary<Guid, string>());

        var idsAutores = notas.Select(n => n.AutorUsuarioId).Distinct().ToList();
        var autores = await DirectorioUsuarios.ObtenerNombresVisiblesAsync(idsAutores, _ciclo.Token);
        var avatares = await DirectorioUsuarios.ObtenerAvataresVisiblesAsync(idsAutores, _ciclo.Token);
        return (notas, autores, avatares);
    }

    /// <summary>
    /// Una nota se ha guardado en la apertura en que se pintó su editor. Ese editor puede haberse desmontado mientras: la copia que la
    /// página guardaba de su texto, o la que recogió el editor nuevo, ya no es una nota a medias. Con otra apertura no se toca lo que se
    /// esté escribiendo, salvo que se heredara de ella; si es de la misma Conversación (se salió y se volvió a ella), se recargan las
    /// notas para que se vea.
    /// </summary>
    private async Task NotaCreadaAsync(int apertura, Guid? conversacionId, string texto)
    {
        if (_cierreSinAcceso is { } cierre && (cierre.Apertura == apertura || cierre.AperturaDeLaNota == apertura)) cierre.NotaGuardada(texto);
        if (_ciclo.IsCancellationRequested || conversacionId is null || conversacionId != _conversacionSeleccionadaId) return;

        if (apertura == _aperturaVigente || apertura == _aperturaDeLaNotaHeredada)
        {
            if (string.Equals(_notaAntesDeLaCarga, texto, StringComparison.Ordinal)) _notaAntesDeLaCarga = null;
            EditorDeNotaVigente?.RetirarSiEs(texto);
        }

        try
        {
            await RecargarNotasInternasAsync();
        }
        catch (OperationCanceledException)
        {
            // Se salió de la pantalla durante la relectura: la nota ya está guardada.
        }
    }

    private EventCallback<string> NotaCreadaEnEstaApertura()
    {
        var apertura = _aperturaVigente;
        var conversacionId = _conversacionSeleccionadaId;
        return EventCallback.Factory.Create<string>(this, texto => NotaCreadaAsync(apertura, conversacionId, texto));
    }

    /// <summary>Tras guardar una nota: solo se recargan las notas, no el hilo entero ni sus selectores.</summary>
    private async Task RecargarNotasInternasAsync()
    {
        if (_conversacionSeleccionadaId is not { } id) return;

        var carga = _cargaDetalleVigente;
        var (notas, autores, avatares) = await CargarNotasInternasAsync(id);
        if (carga != _cargaDetalleVigente) return;

        _notasInternas = notas;
        _autoresNotas = autores;
        _avataresNotas = avatares;

        // Ninguna nota justo después de guardar una: esta consulta responde vacío, y no con un error, a quien ya no alcanza el hilo.
        if (notas.Count == 0) await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
    }

    /// <summary>
    /// Conversación y Cliente empresarial a los que pertenece el contexto en memoria (ficha, macros, centros y selectores).
    /// <c>_detalle</c> se asigna a mitad de la carga, antes que ese contexto: su Id no dice de quién es el contexto, y una carga
    /// solapada puede dejarlo a medias (revisión puente del delta r1 de la #2167, tres pasadas). Se invalida al asignar un
    /// detalle que no es el de ese par y se fija al terminar la carga con éxito; si una carga falla, solo se conserva el detalle
    /// con el contexto cuando el par coincide.
    /// </summary>
    private (Guid ConversacionId, Guid? Cliente)? _contextoDe;

    private bool ContextoEs(Guid conversacionId, Guid? cliente) =>
        _contextoDe is { } c && c.ConversacionId == conversacionId && c.Cliente == cliente;

    // Un único acceso a ese campo del detalle para el contexto: deuda terminológica heredada (Empresa.Id en posición de Cliente empresarial).
    private static Guid? ClienteDelDetalle(ConversacionDetalleDto detalle) => detalle.ClienteId;

    private Task CargarDetalleAsync() => CargarDetalleDesdeAsync(null, enSitio: false);

    /// <param name="leido">El hilo abierto, si quien llama lo acaba de leer; si no, se lee aquí.</param>
    /// <param name="enSitio">Ver <see cref="_relecturaEnSitio"/>.</param>
    /// <param name="rechazosAlLeer">Los que había al empezar la lectura de <paramref name="leido"/>.</param>
    /// <param name="pedidoPorLaPersona">Ver <see cref="RevisarHiloAbiertoAsync"/>.</param>
    private async Task CargarDetalleDesdeAsync(ConversacionDetalleDto? leido, bool enSitio, int rechazosAlLeer = 0, bool pedidoPorLaPersona = false)
    {
        if (_ciclo.IsCancellationRequested || _conversacionSeleccionadaId is not { } id) return;

        var carga = ++_cargaDetalleVigente;
        // Antes de pintar «Cargando», que desmonta el editor de la nota.
        GuardarNotaAntesDeDesmontar();
        _repartosDeCargasFallidas.RemoveAll(r => r?.HayCambiosSinGuardar != true);
        if (!_repartosDeCargasFallidas.Contains(_reparto)) _repartosDeCargasFallidas.Add(_reparto);
        _cargandoDetalle = true;
        _relecturaEnSitio = enSitio;
        _recargaDetalle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _errorDetalle = false;
        StateHasChanged();

        try
        {
            var rechazos = leido is null ? _rechazosPorVersion : rechazosAlLeer;
            var detalle = leido ?? await Mediator.Send(new ObtenerConversacionPorIdQuery(id), _ciclo.Token);

            // Guarda de carga vigente: el detalle de un hilo que el gestor ya
            // no tiene abierto no puede sobrescribir el que sí. Sin esto, abrir
            // dos hilos seguidos dejaba en pantalla el que respondiera último,
            // que no es necesariamente el elegido.
            if (carga != _cargaDetalleVigente) return;

            // El hilo ya se vio en esta apertura (aunque una recarga que falló lo haya retirado) y ahora no se alcanza: se cierra
            // diciéndolo, y también si aún no se ha pintado pero ya tiene una nota escrita: se salió y se volvió a ella con el editor
            // todavía en pantalla. Un enlace que nunca llegó a pintarse sigue el camino en silencio de más abajo.
            if (detalle is null && (_hiloPintadoEnEstaApertura || !string.IsNullOrWhiteSpace(_notaAntesDeLaCarga)))
            {
                CerrarPorPerdidaDeAcceso(enfocarAviso: !enSitio || pedidoPorLaPersona);
                return;
            }

            if (detalle is not null)
            {
                _cerradasDelBuzonPersonal.Remove(id);
            }

            // Las notas internas viajan aparte del detalle (su audiencia es más
            // estrecha: ver ObtenerNotasInternasConversacionQuery) y se asignan
            // junto a él, bajo la misma guarda de carga vigente, para que el
            // timeline de un hilo nunca muestre las notas de otro.
            IReadOnlyList<NotaInternaDetalleDto> notas = [];
            IReadOnlyDictionary<Guid, string> autores = new Dictionary<Guid, string>();
            IReadOnlyDictionary<Guid, string> avatares = new Dictionary<Guid, string>();
            if (detalle is not null)
                (notas, autores, avatares) = await CargarNotasInternasAsync(id);
            if (carga != _cargaDetalleVigente) return;

            _detalle = detalle;
            _rechazosLeidos = rechazos;
            RetirarEleccionDeOtraVersion();
            // Otra conversación o el mismo hilo con otro Cliente empresarial: el contexto en memoria deja de ser el suyo y lo que
            // espera sobre el anterior deja de escribir (CambiarContexto, también cierra el modal de documentación cargado).
            if (detalle is not null && !ContextoEs(id, ClienteDelDetalle(detalle)))
            {
                _contextoDe = null;
                CambiarContexto();
            }
            _notasInternas = notas;
            _autoresNotas = autores;
            _avataresNotas = avatares;

            // Enlace corrupto o conversación fuera de alcance (borrada, de
            // otro tenant, sin visibilidad): mismo criterio que
            // ContextWorkspace.TryParsearCtx con un "ctx" inválido — se
            // ignora en silencio y la página vuelve al estado "sin selección"
            // en vez de quedarse con un panel central en blanco para siempre.
            if (_detalle is null)
            {
                _conversacionSeleccionadaId = null;
                CambiarApertura();
                NavigationManager.ActualizarFiltroEnUrl("conversacion", null);
                return;
            }

            _ejecutivoSeleccionado = _detalle.EjecutivoAsignadoId?.ToString() ?? string.Empty;

            if (_detalle.ClienteId is not null)
            {
                var clienteActivo = await Mediator.Send(new ObtenerClientePorIdQuery(_detalle.ClienteId.Value), _ciclo.Token);
                var macros = await Mediator.Send(new ObtenerMacrosQuery(_detalle.ClienteId), _ciclo.Token);
                var centros = await Mediator.Send(new ObtenerCentrosParaSelectorQuery(ClienteId: _detalle.ClienteId), _ciclo.Token);
                if (carga != _cargaDetalleVigente) return;

                _clienteActivo = clienteActivo;
                _macrosDisponibles = macros;
                _centrosClienteActivo = centros;
                RetirarCentroNoDisponible(centros);
            }
            else
            {
                // Las macros se asignan después de comprobar la carga vigente, como en la rama con Cliente empresarial: una lectura
                // tardía de una carga antigua no sustituye las macros de la conversación abierta (revisión Codex r3 de la #2167, MEDIO 2).
                var macros = await Mediator.Send(new ObtenerMacrosQuery(), _ciclo.Token);
                if (carga != _cargaDetalleVigente) return;

                RetirarFichaYCentrosDelContexto();
                _macrosDisponibles = macros;
                RetirarCentroNoDisponible([]);
            }

            // Selectores del Action Center (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.6): se
            // cargan aquí en vez de solo al abrir el modal de "Actualizar
            // documento" (más abajo) porque la revisión de una sugerencia de
            // gestión puede necesitarlos antes de que el gestor toque ese
            // otro flujo. Sin filtro de Cliente, pero sí de cartera (el mismo que
            // usa ese modal): CrearGestionesParaTrabajador rechaza un
            // Trabajador fuera de la Asignación de Cartera del Gestor CAE.
            var tiposDocumento = await Mediator.Send(new ObtenerTiposDocumentoQuery(ParaAltaNueva: true), _ciclo.Token);
            var trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera), _ciclo.Token);
            if (carga != _cargaDetalleVigente) return;

            _tiposDocumentoSelector = tiposDocumento;
            _trabajadoresSelector = trabajadores;
            _contextoDe = (id, ClienteDelDetalle(_detalle));
            _repartosDeCargasFallidas.Clear();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al abrir la conversación {ConversacionId}. {Diagnostico}",
                id, DiagnosticoExcepcion.Describir(ex));
            if (carga != _cargaDetalleVigente) return;

            _errorDetalle = true;
            // Sin hilo ni contexto de la conversación anterior: la columna de acciones no puede operar sobre otra (revisión puente).
            // Si el detalle en memoria ES el de esta conversación (una recarga: un mensaje nuevo, un envío), se conserva con su
            // contexto: vaciarlo desmontaría el panel y destruiría el borrador de la nota fija sin pasar por la confirmación de
            // abandono (revisión Codex r1 de la #2167, MEDIO 2). El error se avisa igualmente con el toast.
            // Una recarga que falla conserva el detalle y su contexto solo si el contexto en memoria es el de ESTA conversación y
            // este Cliente empresarial (_contextoDe); si no, el contexto sería de otro hilo (revisión puente del delta r1 de la #2167).
            if (!(_detalle is { } actual && ContextoEs(id, ClienteDelDetalle(actual))))
            {
                _contextoDe = null;
                CambiarContexto();
                _clienteActivo = null;

                // Excepción: con la nota fija de esta conversación en edición el detalle se conserva sin contexto (el panel solo
                // pinta esa nota, PanelContextoVisible); vaciarlo desmontaría el borrador sin confirmar el abandono (revisión
                // Codex r3 de la #2167, MEDIO 1: una segunda recarga que falla tras otra que cambió el Cliente empresarial).
                if (!NotaFijaEnEdicionDeLaConversacion(id))
                {
                    GuardarNotaAntesDeDesmontar();
                    _detalle = null;
                }
            }
            ToastService.Mostrar(ErroresTextos["ErrorAbrirConversacion"].Value, TonoToast.Error);
        }
        finally
        {
            if (carga == _cargaDetalleVigente)
            {
                _cargandoDetalle = false;
                // La nota la recoge su editor al volver a pintarse el hilo (TomarNotaPendiente). Tras un fallo se conserva para el reintento.
                TerminarRecargaDetalle();
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// Una recarga que cambia el Cliente empresarial sustituye los Centros disponibles: si el elegido en «Compartir formatos de
    /// centro» ya no está entre ellos, se retira la selección y «Pedir prioridad» deja de ofrecerse sobre él (revisión Codex r5
    /// de la #2167, MEDIO 3).
    /// </summary>
    private void RetirarCentroNoDisponible(IReadOnlyList<CentroSelectorDto> disponibles)
    {
        if (!Guid.TryParse(_centroFormatosSeleccionado, out var elegido) || disponibles.All(c => c.Id != elegido))
            _centroFormatosSeleccionado = string.Empty;
    }

    private bool _aplicandoMacro;

    // ---- Respuesta sugerida por Vega (E18) ----

    private RespuestaSugeridaPanel? _panelSugerencia;

    private static readonly IComparer<Guid> OrdenUuidPostgres = Comparer<Guid>.Create(UltimoMensajeEntrante.CompararComoPostgres);

    /// <summary>
    /// Mensaje que contestaría una sugerencia: el último entrante no automático del hilo abierto, con el mismo desempate que el servidor
    /// (<see cref="UltimoMensajeEntrante"/>): a igual FechaUtc, el Id mayor en orden de uuid de PostgreSQL.
    /// </summary>
    private Guid? UltimoMensajeEntranteId => _detalle?.Mensajes
        .Where(m => m.Direccion == DireccionMensaje.Entrante && !m.EsAutomatico)
        .OrderByDescending(m => m.FechaUtc)
        .ThenByDescending(m => m.Id, OrdenUuidPostgres)
        .Select(m => (Guid?)m.Id)
        .FirstOrDefault();

    /// <summary>
    /// Se ofrece pedir una sugerencia si la conversación sigue viva y su último mensaje no automático es del contacto. Es la
    /// misma regla que aplica GenerarRespuestaSugeridaCommand: aquí solo decide si se muestra el botón; el servidor decide en firme.
    /// </summary>
    private bool PuedeSugerirRespuesta =>
        _detalle is { Estado: not (EstadoConversacion.Resuelta or EstadoConversacion.Cerrada) } detalle
        && detalle.Mensajes.Where(m => !m.EsAutomatico).OrderByDescending(m => m.FechaUtc).FirstOrDefault()?.Direccion == DireccionMensaje.Entrante;

    /// <summary>«Insertar para revisar»: el texto va al redactor y no se envía nada. Si ya había algo, el panel ha preguntado antes.</summary>
    private Task InsertarSugerenciaAsync(RespuestaSugeridaPanel.SugerenciaDeLaSeleccion aviso)
    {
        // Una devolución tardía de otra conversación no escribe en el redactor de la que está abierta. La apertura cambia
        // al pulsar otra conversación y el detalle solo cuando termina de cargar (revisión Codex r1, ALTO 2): hacen falta las
        // dos. Y la de una apertura anterior de esta misma conversación tampoco (A→B→A, revisión Codex r2, MEDIO 1): el panel
        // recibe la apertura vigente como token de selección (_aperturaVigente, que una recarga no cambia).
        var sugerencia = aviso.Sugerencia;
        if (aviso.Seleccion != _aperturaVigente || !EsLaConversacionAbierta(sugerencia.ConversacionId)) return Task.CompletedTask;

        // La persona aceptó sustituir el redactor que había al pulsar. Si mientras el servidor respondía siguió escribiendo,
        // eso es suyo y no se pisa (revisión Codex r3, MEDIO): la sugerencia queda sin revisar fuera del redactor, y el panel
        // ofrece ponerla preguntando antes. Un redactor vaciado entretanto no tiene nada que perder.
        if (!string.IsNullOrWhiteSpace(_textoRespuesta) && !string.Equals(_textoRespuesta, aviso.TextoAlPedir, StringComparison.Ordinal))
            return Task.CompletedTask;

        // En correo la sugerencia se guarda como HTML; el redactor es texto (revisión Codex r1, MEDIO 8). El servidor compara
        // los dos como texto (RevisionRespuestaSugerida.TextoComparable), así que el bloqueo es el mismo.
        _textoRespuesta = RespuestaSugeridaPanel.TextoParaRedactor(sugerencia, _detalle!.Canal == CanalConversacion.WhatsApp);
        _respuestaConContenidoAutomatico = true;
        _notaInternaActiva = false;
        _sugerenciaEnRedactor = new SugerenciaEnRedactor(sugerencia.Id, _aperturaVigente, sugerencia.Origen);
        return Task.CompletedTask;
    }

    /// <summary>
    /// La sugerencia que esta página puso en su redactor y en qué apertura (revisión Codex r3 de la #2163, ALTO). Solo esa se
    /// ha mostrado aquí, y solo esa pueden confirmar «Lo he revisado» o el envío de un texto editado más del umbral. Abrir otra
    /// conversación, o volver a esta, cambia la apertura y la deja sin efecto.
    /// </summary>
    private SugerenciaEnRedactor? _sugerenciaEnRedactor;

    private readonly record struct SugerenciaEnRedactor(Guid Id, int Apertura, OrigenRespuestaSugerida Origen);

    /// <summary>
    /// En la respuesta que se está escribiendo se incorporó alguna vez texto que puso el servidor (una plantilla, los formatos de un
    /// Centro o una sugerencia), con datos de la conversación. Se anota al incorporarlo y no se deduce del parecido con el original:
    /// editarlo mucho no quita el nombre de un Trabajador. Solo se limpia al enviarla con éxito (<see cref="LimpiarLoEnviado"/>) o al
    /// cambiar de apertura (<see cref="CambiarApertura"/>). Vaciar el campo no la limpia: deshacer, o cortar y pegar, devuelve ese texto.
    /// </summary>
    private bool _respuestaConContenidoAutomatico;

    /// <summary>La respuesta queda vacía: lo siguiente que se escriba ya no sale de una sugerencia.</summary>
    private void VaciarRespuesta()
    {
        _textoRespuesta = string.Empty;
        _sugerenciaEnRedactor = null;
    }

    /// <summary>
    /// Lo que la persona escribe en el redactor. Si lo vacía, lo que escriba después ya no sale de la sugerencia insertada:
    /// deja de contar como en el redactor y no la confirma (revisión puente de la r3 de la #2163). Sustituir el texto sin
    /// vaciarlo antes (seleccionar y pegar) no se distingue de editarlo; quien lo hace sí ha visto la sugerencia aquí.
    /// </summary>
    private void CambiarTextoRespuesta(string texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) VaciarRespuesta();
        _textoRespuesta = texto;
    }

    private Guid? SugerenciaEnRedactorVigente =>
        _sugerenciaEnRedactor is { } enRedactor && enRedactor.Apertura == _aperturaVigente ? enRedactor.Id : null;

    /// <summary>
    /// El id que viaja en el comando de envío (issue #2007): la sugerencia de Vega de este redactor en esta apertura. El
    /// servidor la valida y marca el correo como contenido de IA revisado; una macro no viaja, porque no es de Vega.
    /// <para>
    /// El origen de IA se conserva mientras el texto de la sugerencia siga en el redactor, aunque se descarte, el panel la
    /// sustituya por otra generación o el servidor rechace un envío (decisión de Chris del 2026-11-16): ni el descarte ni
    /// el rechazo sueltan el id. Lo sueltan vaciar el redactor (<see cref="CambiarTextoRespuesta"/>), insertar otra
    /// sugerencia, cambiar de conversación y enviar con éxito.
    /// </para>
    /// </summary>
    private Guid? SugerenciaDeVegaEnRedactor =>
        _sugerenciaEnRedactor is { Origen: OrigenRespuestaSugerida.Vega } enRedactor && enRedactor.Apertura == _aperturaVigente
            ? enRedactor.Id
            : null;

    /// <summary>La conversación seleccionada y la que muestra el detalle son esta: ni la anterior, ni una que aún carga.</summary>
    private bool EsLaConversacionAbierta(Guid conversacionId) =>
        _conversacionSeleccionadaId == conversacionId && _detalle?.Id == conversacionId;

    /// <summary>
    /// Tras descartar, el redactor no se queda con el texto descartado: el servidor sigue bloqueando enviarlo y la persona
    /// acabaría ante un rechazo de algo que acaba de descartar. Si ya lo editó más del umbral, es suyo y se respeta.
    /// </summary>
    private Task SugerenciaDescartadaAsync(RespuestaSugeridaPanel.SugerenciaDeLaSeleccion aviso)
    {
        var sugerencia = aviso.Sugerencia;
        if (aviso.Seleccion == _aperturaVigente && EsLaConversacionAbierta(sugerencia.ConversacionId) &&
            !RevisionRespuestaSugerida.EditadaLoSuficiente(_textoRespuesta, sugerencia.Texto))
            CambiarTextoRespuesta(string.Empty);

        // Si el texto se queda, sigue saliendo de la sugerencia de Vega: el id se conserva (SugerenciaDeVegaEnRedactor).
        return Task.CompletedTask;
    }

    /// <summary>
    /// Antes de enviar: una sugerencia insertada en este redactor en esta apertura y editada más allá del umbral cuenta como
    /// revisada y se confirma en el servidor, que bloquea todo envío mientras siga sin revisar. Una sin revisar que no está en
    /// este redactor no se confirma con lo que se envía (revisión Codex r3, ALTO). Recibe el texto fijado al pulsar Enviar, no
    /// el del redactor cuando acabe de esperar, y la sugerencia del redactor de ese mismo momento. <c>false</c>: no se envía.
    /// </summary>
    private Task<bool> AsegurarSugerenciaRevisadaAsync(Guid conversacionId, string texto) =>
        _panelSugerencia is { } panel
            ? panel.ConfirmarSiEditadaAsync(conversacionId, texto, SugerenciaEnRedactorVigente)
            : Task.FromResult(true);

    private async Task AplicarMacro(string macroIdTexto)
    {
        if (string.IsNullOrWhiteSpace(macroIdTexto))
        {
            _macroSeleccionadaId = string.Empty;
            return;
        }
        if (_aplicandoMacro || _conversacionSeleccionadaId is not { } conversacionId ||
            !Guid.TryParse(macroIdTexto, out var macroId)) return;
        _aplicandoMacro = true;
        // Misma guarda que «Compartir formatos de centro» (CompartirFormatosCentroAsync): comparar solo la conversación deja pasar
        // A→B→A y un Cliente empresarial cambiado en una recarga durante la espera (revisión Codex r5 de la #2167, MEDIO 1). La
        // plantilla se rellenó con la conversación y el Cliente empresarial del contexto que la pidió; si ese contexto ya no es el
        // vigente (otra apertura, otra vista o una recarga que cambió el Cliente empresarial), no se añade al borrador.
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new AplicarMacroCommand(conversacionId, macroId), _ciclo.Token);
            // Sin acceso a la conversación no hay nada que esperar: una recarga en curso podría fallar y dejarla a la vista.
            if (resultado.EsFallido && PerdidaDeAcceso.EsDeLaConversacion(resultado.Error))
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }
            // Si llega con una recarga en curso, espera a saber con qué Cliente empresarial termina (ContextoConfirmadoAsync).
            if (!await ContextoConfirmadoAsync(vigencia))
            {
                // Misma apertura, contexto recargado: se avisa y se libera el selector.
                if (MismaApertura(vigencia))
                {
                    _macroSeleccionadaId = string.Empty;
                    ToastService.Mostrar(ErroresTextos["AvisoPlantillaContextoCambiado"].Value, TonoToast.Info);
                }
                return;
            }
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }
            _macroSeleccionadaId = macroIdTexto;
            var cuerpo = _detalle?.Canal == CanalConversacion.WhatsApp
                ? AvisoSinBuzonCorreo.HtmlATexto(resultado.Valor) ?? string.Empty
                : resultado.Valor;
            _textoRespuesta = string.IsNullOrWhiteSpace(_textoRespuesta)
                ? cuerpo
                : $"{_textoRespuesta.TrimEnd()}\n\n{cuerpo}";
            _respuestaConContenidoAutomatico = true;
            await CargarDetalleAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al aplicar la plantilla en la conversación {ConversacionId}. {Diagnostico}",
                conversacionId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar("No se pudo aplicar la plantilla.", TonoToast.Error);
        }
        finally { _aplicandoMacro = false; }
    }

    /// <summary>Genera el resumen de documentación exigida por el Centro elegido y lo añade a la respuesta en curso — mismo patrón de prellenado que AplicarMacro.</summary>
    private async Task CompartirFormatosCentroAsync(string centroIdTexto)
    {
        _centroFormatosSeleccionado = centroIdTexto;
        // Toda elección es una petición nueva, también volver a «Selecciona un centro…»: la respuesta de una petición anterior
        // deja de ser la vigente aunque esta no llegue a salir (revisión Codex r5 de la #2167, MEDIO 2).
        var solicitud = ++_solicitudFormatosVigente;
        if (!Guid.TryParse(centroIdTexto, out var centroId)) return;

        // El resumen solo se añade al borrador del mismo contexto que lo pidió (revisión Codex r3 y r4 de la #2167, MEDIO 4).
        // Dos comprobaciones tras la espera:
        // - MismoContexto: cubre otra conversación, la misma reabierta (A→B→A), otra vista y un Cliente empresarial que cambió
        //   en una recarga durante la espera. El composer no se pinta mientras carga el detalle, salvo en una relectura en el
        //   sitio (_relecturaEnSitio). Una recarga puede EMPEZAR durante la espera o estar en curso, y el contexto solo cambia cuando esa recarga asigna el detalle:
        //   una respuesta que llega antes se retiene hasta que la recarga termina (ContextoConfirmadoAsync, revisión Codex r7).
        // - _solicitudFormatosVigente sube en cada petición: si el Gestor CAE elige otro Centro mientras espera, la respuesta
        //   del Centro anterior ya no es la vigente.
        var vigencia = CapturarVigencia();
        try
        {
            var formatos = await Mediator.Send(new ObtenerFormatosRequeridosCentroQuery(centroId), _ciclo.Token);
            if (solicitud != _solicitudFormatosVigente) return;
            var confirmado = await ContextoConfirmadoAsync(vigencia);
            // Durante esa espera el selector sigue a la vista: si se ha elegido otro Centro, responde su petición.
            if (solicitud != _solicitudFormatosVigente) return;
            // Con el contexto ya cambiado, el selector sigue un momento con los Centros del Cliente empresarial anterior: la
            // elección es del contexto nuevo, pero su Centro no.
            if (!confirmado || CentroSeleccionadoVigente != centroId)
            {
                // Misma apertura, contexto recargado: se avisa y se libera el selector para que pueda volver a elegirse.
                if (MismaApertura(vigencia))
                {
                    _centroFormatosSeleccionado = string.Empty;
                    ToastService.Mostrar(ErroresTextos["AvisoFormatosContextoCambiado"].Value, TonoToast.Info);
                }
                return;
            }

            if (formatos is null)
            {
                ToastService.Mostrar("Este centro no tiene requisitos documentales configurados.", TonoToast.Info);
                return;
            }

            _textoRespuesta = string.IsNullOrWhiteSpace(_textoRespuesta) ? formatos : $"{_textoRespuesta}{formatos}";
            _respuestaConContenidoAutomatico = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al generar los formatos requeridos del centro {CentroId}. {Diagnostico}",
                centroId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorResumenDocumentacion"].Value, TonoToast.Error);
        }
    }

    /// <summary>
    /// Mismo tope que valida `ResponderConversacionCommand` del lado del
    /// servidor (`LimitesAdjuntosCorreo`) — comprobarlo aquí también evita
    /// que el usuario rellene el formulario entero antes de enterarse de
    /// que el conjunto de archivos no cabe.
    /// </summary>
    private async Task ManejarArchivosAdjuntosAsync(InputFileChangeEventArgs e)
    {
        // La lectura de los archivos espera al navegador: se hace sobre una copia y solo se incorpora al borrador si sigue siendo
        // el de la apertura que la empezó. Sin esto, los archivos elegidos en una conversación acababan en el borrador de otra, o
        // en el de la misma reabierta (A→B→A), porque la lista es la misma instancia (revisión Codex r5 de la #2167, inventario de
        // caminos asíncronos). Una recarga del detalle no cambia el borrador, así que no tira el archivo.
        var vigencia = CapturarVigencia();
        var lote = _adjuntosPendientes.ToList();
        var previos = lote.Count;
        RechazoAdjunto rechazo;
        // Con otra lectura en marcha, esta elección se rechaza sin leer nada: la marca es de la primera.
        var esLaUnica = _aperturaConAdjuntosPorLeer is null;
        if (esLaUnica)
        {
            _aperturaConAdjuntosPorLeer = _aperturaVigente;
            _errorAdjuntos = null;
        }

        try
        {
            rechazo = await _cargaAdjuntos.AgregarAsync(e, lote);
        }
        finally
        {
            if (esLaUnica) _aperturaConAdjuntosPorLeer = null;
        }

        if (!MismaApertura(vigencia))
        {
            if (_conversacionSeleccionadaId == vigencia.ConversacionId)
                ToastService.Mostrar(ErroresTextos["AvisoAdjuntosContextoCambiado"].Value, TonoToast.Info);
            return;
        }

        // Solo lo leído en esta selección; si el Gestor CAE quitó un adjunto mientras tanto, no vuelve.
        _adjuntosPendientes.AddRange(lote.Skip(previos));
        // La otra dirección se confirmó sin estos archivos: con ellos hay que volver a decirlo.
        if (lote.Count > previos && DestinoEnPantalla is { Confirmado: true } eleccion && eleccion.Elegida != eleccion.Remitente)
            _eleccionDeDestino = eleccion with { Confirmado = false };
        // Si mientras se leía se rechazó otra elección, su aviso se queda: ese archivo no va y hay que volver a elegirlo.
        _errorAdjuntos = AdjuntosCorreo.Mensaje(rechazo, ErroresTextos) ?? _errorAdjuntos;
    }

    private void QuitarAdjuntoPendiente(AdjuntoParaEnviarDto adjunto)
    {
        _adjuntosPendientes.Remove(adjunto);
        _errorAdjuntos = null;
    }

    /// <summary>El código con el que el servidor dice que la conversación ya no es la que se veía al escribir.</summary>
    private const string CodigoConversacionCambiada = "Conversacion.CambioAntesDeEnviar";

    /// <summary>
    /// La apertura cuyo envío se rechazó porque la conversación había cambiado. No se vuelve a enviar hasta que alguien confirme que ha
    /// visto lo nuevo: la relectura deja el editor listo, y a él llegan las activaciones repetidas del envío anterior (doble clic, tecla
    /// mantenida, lector de pantalla), que no se distinguen de una nueva. Al abrir otra conversación deja de contar.
    /// </summary>
    private int? _aperturaPorRevisar;

    /// <summary>
    /// Cuántos envíos se han rechazado por este motivo y cuántos había al empezar la lectura del hilo que está a la vista. Comparar
    /// versiones no basta: el rechazado puede ser un envío anterior a la que ya se ve, y lo que lo hizo cambiar, posterior a ella.
    /// </summary>
    private int _rechazosPorVersion;
    private int _rechazosLeidos;

    private bool RevisionPendiente => _aperturaPorRevisar == _aperturaVigente;

    private bool NovedadesCargadas => _detalle is not null && _rechazosLeidos == _rechazosPorVersion;

    /// <summary>Confirma la versión que enseñaba el hilo al pintar el botón; si entretanto ha entrado otra, sigue habiendo algo sin ver.</summary>
    private EventCallback ConfirmacionDeLoPintado()
    {
        var versionVista = _detalle?.Version;
        return EventCallback.Factory.Create(this, () =>
        {
            if (!_enviando && NovedadesCargadas && _detalle?.Version == versionVista) _aperturaPorRevisar = null;
        });
    }

    private Task VolverACargarNovedadesAsync() =>
        _enviando || _cargandoDetalle ? Task.CompletedTask : RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);

    /// <summary>
    /// Lleva la versión del momento en que se pinta el editor. Una recarga en el sitio cambia <c>_detalle</c> antes de repintar: leer la
    /// versión al atender el clic daría por visto un mensaje que nadie ha visto, y la respuesta iría a quien lo escribió.
    /// </summary>
    private EventCallback EnvioDeLoPintado()
    {
        var versionVista = _detalle?.Version ?? Guid.Empty;
        var (destinatario, otraVista) = (DestinatarioAnunciado, DestinoEnPantalla is { Confirmado: true });
        return EventCallback.Factory.Create(this, () => EnviarAsync(versionVista, destinatario, otraVista));
    }

    /// <summary>
    /// El correo al que se responde pide la respuesta en otra dirección y hay que decir a cuál va. Es de una apertura y de una versión de
    /// la conversación: con otro mensaje se vuelve a responder a quien escribió, que es lo que sale si nadie elige.
    /// </summary>
    private sealed record EleccionDeDestino(int Apertura, Guid Version, string Remitente, IReadOnlyList<string> Otras)
    {
        public string Elegida { get; init; } = Remitente;
        public bool Confirmado { get; init; }
    }

    private EleccionDeDestino? _eleccionDeDestino;

    private EleccionDeDestino? DestinoEnPantalla =>
        _eleccionDeDestino is { } eleccion && eleccion.Apertura == _aperturaVigente && eleccion.Version == _detalle?.Version ? eleccion : null;

    /// <summary>El «Para» del editor, que es a donde sale.</summary>
    private string? DestinatarioAnunciado => DestinoEnPantalla?.Elegida ?? _detalle?.DestinatarioRespuesta;

    private void ElegirDestino(string direccion)
    {
        if (_enviando || DestinoEnPantalla is not { Confirmado: false } eleccion) return;
        if (direccion == eleccion.Remitente || eleccion.Otras.Contains(direccion)) _eleccionDeDestino = eleccion with { Elegida = direccion };
    }

    /// <summary>Confirma la dirección que enseñaba el editor al pintar el botón.</summary>
    private EventCallback ConfirmacionDelDestinoPintado()
    {
        var pintado = DestinoEnPantalla;
        return EventCallback.Factory.Create(this, () =>
        {
            if (!_enviando && pintado is not null && ReferenceEquals(DestinoEnPantalla, pintado)) _eleccionDeDestino = pintado with { Confirmado = true };
        });
    }

    /// <summary>
    /// El envío avisó de que el correo pide otra dirección. Si no se puede leer cuál es, se sigue pudiendo responder a quien escribió.
    /// </summary>
    private async Task PedirDestinoAsync(Guid conversacionId, Guid versionVista, Vigencia vigencia)
    {
        if (!MismaApertura(vigencia) || _detalle is not { DestinatarioRespuesta: { } remitente } detalle || detalle.Version != versionVista) return;
        _eleccionDeDestino = new EleccionDeDestino(vigencia.Apertura, versionVista, remitente, []);
        var direcciones = await Mediator.Send(new ObtenerDireccionesDeRespuestaQuery(conversacionId), _ciclo.Token);
        if (direcciones.EsExitoso && direcciones.Valor.Version == versionVista && MismaApertura(vigencia))
            _eleccionDeDestino = new EleccionDeDestino(vigencia.Apertura, versionVista, remitente, direcciones.Valor.Otras);
    }

    /// <summary>
    /// Único punto de envío del ComposerBar — decide el Command según el
    /// canal de la conversación abierta (§ 13.3: la respuesta sale por el
    /// canal de origen). El fallback WhatsApp→correo tiene su propio método
    /// (EnviarFallbackCorreoAsync) porque es un Command distinto.
    /// </summary>
    /// <param name="versionVista">La de la conversación que enseñaba el hilo al pintar el editor (<see cref="EnvioDeLoPintado"/>).</param>
    /// <param name="destinatario">El «Para» que enseñaba el editor al pintarse: el correo sale ahí o no sale.</param>
    /// <param name="otraDireccionVista">Ya se avisó de que el correo pide otra dirección y se confirmó <paramref name="destinatario"/>.</param>
    private async Task EnviarAsync(Guid versionVista, string? destinatario, bool otraDireccionVista)
    {
        // A prueba de doble clic: el segundo clic llega mientras el primero
        // espera al servidor y, hasta que ese await devuelva, el botón todavía
        // no se ha vuelto a pintar deshabilitado. Sin esta guarda salen DOS
        // correos idénticos al mismo destinatario, y un correo enviado no se
        // deshace.
        if (_enviando || _aplicandoMacro || VariablesPlantillaRespuesta.Pendientes(_textoRespuesta).Count > 0) return;
        if (RevisionPendiente || LeyendoAdjuntos || DestinoEnPantalla is { Confirmado: false }) return;
        if (_conversacionSeleccionadaId is not { } conversacionId || string.IsNullOrWhiteSpace(_textoRespuesta)) return;
        // Mientras carga otra conversación, el detalle aún es el de la anterior: no se envía con un canal que no es el suyo.
        if (_detalle is not { } detalle || detalle.Id != conversacionId) return;

        // Revisión Codex r1 (#2163, ALTO 3): destino, canal, texto y adjuntos se fijan aquí, antes de cualquier espera. Si
        // durante la confirmación de la sugerencia o el envío se abre otra conversación, sale lo que se pidió enviar en esta
        // y a esta, nunca el borrador de la otra; y lo de la otra no se borra al terminar (LimpiarLoEnviado).
        var esWhatsApp = detalle.Canal == CanalConversacion.WhatsApp;

        _enviando = true;
        // Instantánea exacta de lo que sale: con éxito se limpia solo eso (LimpiarLoEnviado). WhatsApp no lleva adjuntos.
        var enviado = new BorradorEnviado(CapturarVigencia(), _textoRespuesta,
            esWhatsApp ? [] : _adjuntosPendientes.ToList(), _errorAdjuntos, EmailFallback: null);
        _envioEnCurso = enviado;
        // Fijada con el texto, antes de esperar: la sugerencia de Vega que estaba en este redactor al pulsar (issue #2007).
        var sugerenciaDeVega = SugerenciaDeVegaEnRedactor;
        try
        {
            if (!await AsegurarSugerenciaRevisadaAsync(conversacionId, enviado.Texto)) return;

            var resultado = esWhatsApp
                ? await Mediator.Send(new ResponderConversacionWhatsAppCommand(conversacionId, enviado.Texto.Trim(), versionVista, sugerenciaDeVega), _ciclo.Token)
                : await Mediator.Send(new ResponderConversacionCommand(
                    conversacionId, enviado.Texto, versionVista, enviado.Adjuntos.Count > 0 ? enviado.Adjuntos.ToList() : null, sugerenciaDeVega,
                    destinatario, otraDireccionVista),
                    _ciclo.Token);

            if (resultado.EsFallido)
            {
                // Fallo de negocio: se dice cuál, y NO se toca lo escrito ni
                // los adjuntos — el gestor corrige y vuelve a darle a Enviar
                // sin reescribir la respuesta entera. Tampoco la sugerencia de Vega del redactor, aunque el servidor la
                // rechace (ver SugerenciaDeVegaEnRedactor). Salvo que ya no alcance la conversación: se cierra y conserva su texto.
                if (resultado.Error.Codigo == DireccionesDeRespuesta.PideOtraDireccion.Codigo)
                {
                    ToastService.MostrarError(resultado.Error);
                    await PedirDestinoAsync(conversacionId, versionVista, enviado.Vigencia);
                    return;
                }

                // Este buzón no puede fijar el destinatario: se vuelve a poder elegir, porque a la dirección que pide el correo sí responde.
                if (resultado.Error.Codigo == CodigosErrorMicrosoft365.SinPermisoEscritura
                    && MismaApertura(enviado.Vigencia) && DestinoEnPantalla is { Confirmado: true } sinPermiso)
                    _eleccionDeDestino = sinPermiso with { Confirmado = false };

                var haCambiado = resultado.Error.Codigo == CodigoConversacionCambiada;
                if (haCambiado)
                {
                    _aperturaPorRevisar = enviado.Vigencia.Apertura;
                    _rechazosPorVersion++;
                    ToastService.Mostrar(ErroresTextos["RespuestaNoEnviadaConversacionCambiada"].Value, TonoToast.Error);
                }
                else await RechazarAsync(resultado.Error, enviado.Vigencia);
                // Ha cambiado: se enseña lo nuevo sin desmontar lo escrito. No se vuelve a enviar solo: lo decide quien lo lea.
                if (haCambiado && MismaApertura(enviado.Vigencia))
                    await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
                return;
            }

            // Se vacía lo que se envió, no lo que haya ahora (LimpiarLoEnviado): un adjunto añadido o una dirección cambiada
            // mientras viajaba el envío se conservan, y otra apertura (otra conversación, o la misma reabierta con el mismo texto)
            // no se toca (revisión Codex r6 de la #2167, MEDIO 2). No se compara la carga del detalle: una recarga por un mensaje
            // entrante dejaría lo enviado en el composer, listo para mandarse dos veces.
            LimpiarLoEnviado(enviado);
            ToastService.Mostrar("Respuesta enviada.", TonoToast.Exito);

            // El medidor y el detalle son los de la conversación pintada: con otra apertura, solo la lista. Se comprueba tras cada
            // espera, como en CambiarEstadoAsync: si mientras el medidor cierra el tramo se abre otra conversación, recargarla
            // desmontaría su nota interna a medias (revisión Codex r7 de la #2167, MEDIO 2).
            await RecargarTrasEnvioAsync(async () =>
            {
                if (MismaApertura(enviado.Vigencia))
                {
                    await RegistrarAccionMedidaAsync();
                    if (MismaApertura(enviado.Vigencia)) await CargarDetalleAsync();
                }
                await CargarListaAsync();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (ValidationException ex)
        {
            // Desenlace distinto del fallo genérico: aquí el servidor SÍ dice
            // qué está mal (el tope de los adjuntos, el cuerpo vacío…), así que
            // se enseña su mensaje en vez de "intenta nuevamente", que invita a
            // repetir lo mismo y volver a fallar igual.
            ToastService.Mostrar(string.Join(" ", ex.Errors.Select(e => e.ErrorMessage).Distinct()), TonoToast.Error);
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al responder en la conversación {ConversacionId}. {Diagnostico}",
                conversacionId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorEnviarRespuesta"].Value, TonoToast.Error);
        }
        finally
        {
            _enviando = false;
            _envioEnCurso = null;
        }
    }

    /// <summary>Fallback de canal (§ 16.5): WhatsApp con la ventana de 24h cerrada continúa el MISMO hilo por correo.</summary>
    private async Task EnviarFallbackCorreoAsync()
    {
        if (_enviando || _aplicandoMacro || VariablesPlantillaRespuesta.Pendientes(_textoRespuesta).Count > 0) return;
        if (RevisionPendiente) return;
        if (_conversacionSeleccionadaId is not { } conversacionId || string.IsNullOrWhiteSpace(_textoRespuesta) || string.IsNullOrWhiteSpace(_emailFallback))
            return;
        if (_detalle?.Id != conversacionId) return;

        // Como en EnviarAsync (revisión Codex r1, ALTO 3): lo que se envía y a dónde se fija antes de esperar.
        _enviando = true;
        // El fallback no lleva adjuntos: la instantánea es el texto y la dirección.
        var enviado = new BorradorEnviado(CapturarVigencia(), _textoRespuesta, [], ErrorAdjuntos: null, _emailFallback);
        _envioEnCurso = enviado;
        var sugerenciaDeVega = SugerenciaDeVegaEnRedactor;
        try
        {
            if (!await AsegurarSugerenciaRevisadaAsync(conversacionId, enviado.Texto)) return;

            var resultado = await Mediator.Send(new MigrarConversacionACorreoCommand(
                conversacionId, enviado.EmailFallback!.Trim(), VariablesPlantillaRespuesta.TextoPlanoAHtml(enviado.Texto), sugerenciaDeVega), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, enviado.Vigencia);
                return;
            }

            // Ver EnviarAsync: solo se vacía lo que se envió (una dirección nueva escrita durante el envío se conserva).
            LimpiarLoEnviado(enviado);
            ToastService.Mostrar("Mensaje enviado por correo — la conversación continúa en este mismo hilo.", TonoToast.Exito);

            await RecargarTrasEnvioAsync(async () =>
            {
                if (MismaApertura(enviado.Vigencia)) await CargarDetalleAsync();
                await CargarListaAsync();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (ValidationException ex)
        {
            ToastService.Mostrar(string.Join(" ", ex.Errors.Select(e => e.ErrorMessage).Distinct()), TonoToast.Error);
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al migrar a correo la conversación {ConversacionId}. {Diagnostico}",
                conversacionId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorEnviarCorreoFallback"].Value, TonoToast.Error);
        }
        finally
        {
            _enviando = false;
            _envioEnCurso = null;
        }
    }

    /// <summary>
    /// Lo que se relee cuando el envío ya ha ido bien. Un fallo aquí es de carga: con el aviso de envío, la persona repetiría
    /// un correo que ya salió.
    /// </summary>
    private async Task RecargarTrasEnvioAsync(Func<Task> recargar)
    {
        try
        {
            await recargar();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError("Error al recargar tras un envío. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(TextosComunesPagina["CambiosSinCargar"].Value, TonoToast.Error);
        }
    }

    private IJSObjectReference? _moduloClipboard;

    /// <summary>
    /// "Copiar enlace" (§ 7 punto 3 y Horizonte 2.6 de
    /// Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md): con "conversacion" ya sincronizado en la
    /// URL por SeleccionarConversacionAsync, la URL actual del navegador ya
    /// es el deep-link — mismo criterio que ContextWorkspace.CopiarEnlaceAsync
    /// y mismo módulo clipboard.js que BotonCopiar.
    /// </summary>
    private async Task CopiarEnlaceAsync()
    {
        try
        {
            _moduloClipboard ??= await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/clipboard.js");
            await _moduloClipboard.InvokeVoidAsync("copiarAlPortapapeles", NavigationManager.Uri);
            ToastService.Mostrar("Se copió el enlace a esta conversación al portapapeles.", TonoToast.Exito);
        }
        catch (Exception)
        {
            ToastService.Mostrar("No pudimos copiar el enlace.", TonoToast.Error);
        }
    }

    /// <summary>
    /// Medidor de tiempo de enfoque de la conversación abierta. Null mientras no hay
    /// hilo seleccionado, y sin efecto si la medición está apagada para el tenant.
    /// </summary>
    private MedidorTiempoGestion? _medidorTiempo;

    /// <summary>
    /// Cierra el tramo de medición con motivo "acción completada". Se llama tras cada
    /// acción real del Gestor sobre el hilo — enviar, cambiar estado, confirmar una
    /// sugerencia —, que es justo el evento que la propuesta define como fin de bloque.
    /// </summary>
    private Task RegistrarAccionMedidaAsync() =>
        _medidorTiempo?.RegistrarAccionCompletadaAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Recrea el selector tras cada intento para restaurar el estado real cuando el comando falla.
    /// </summary>
    private int _intentosCambioEstado;

    private async Task CambiarEstadoDesdeSelectorAsync(string valor)
    {
        if (!Enum.TryParse<EstadoConversacion>(valor, out var nuevoEstado) || !Enum.IsDefined(nuevoEstado)
            || nuevoEstado == _detalle?.Estado || nuevoEstado == EstadoConversacion.Cerrada)
            return;

        try
        {
            await CambiarEstadoAsync(nuevoEstado);
        }
        finally
        {
            _intentosCambioEstado++;
        }
    }

    private async Task CambiarEstadoAsync(EstadoConversacion nuevoEstado)
    {
        if (_conversacionSeleccionadaId is not { } id || _cambiandoEstado) return;

        // La sucesora se fija por identidad ANTES de enviar el comando: la siguiente fila de la lista
        // que el Gestor CAE ve ahora (mismos filtros y Asignación de Cartera). Tras recargar, ni el
        // índice ni el orden son fiables: la fila puede haber salido del filtro y otra, entrar.
        var filasAntes = ConversacionesVisiblesEnOrden();
        var indiceAnterior = filasAntes.FindIndex(c => c.Id == id);
        Guid? sucesoraId = indiceAnterior >= 0 && indiceAnterior + 1 < filasAntes.Count
            ? filasAntes[indiceAnterior + 1].Id
            : null;

        _cambiandoEstado = true;
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new CambiarEstadoConversacionCommand(id, nuevoEstado), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }

            // Solo importa si el Gestor CAE navegó a otra conversación (o reabrió la misma: comparar el id dejaba pasar A→B→A
            // y saltar a la sucesora desde la reapertura) mientras el comando viajaba. Los refrescos de fondo de la lista no son
            // motivo para dejar de registrar ni de recargar.
            if (!MismaApertura(vigencia))
            {
                await CargarListaAsync();
                return;
            }

            await RegistrarAccionMedidaAsync();
            if (!MismaApertura(vigencia))
            {
                await CargarListaAsync();
                return;
            }

            await CargarDetalleAsync();
            var listaFresca = await RecargarListaFrescaAsync();
            if (!MismaApertura(vigencia) || !listaFresca) return;
            if (nuevoEstado is EstadoConversacion.Resuelta or EstadoConversacion.Cerrada
                && sucesoraId is { } sucesora && _conversaciones.Any(c => c.Id == sucesora))
                await SeleccionarConversacionAsync(sucesora);
        }
        finally
        {
            _cambiandoEstado = false;
        }
    }

    private async Task CambiarEjecutivoAsync(string ejecutivoIdTexto)
    {
        _ejecutivoSeleccionado = ejecutivoIdTexto;
        if (_conversacionSeleccionadaId is null) return;

        _cambiandoEjecutivo = true;
        var vigencia = CapturarVigencia();
        try
        {
            var ejecutivoId = Guid.TryParse(ejecutivoIdTexto, out var id) ? id : (Guid?)null;
            var resultado = await Mediator.Send(new AsignarEjecutivoConversacionCommand(
                _conversacionSeleccionadaId.Value, ejecutivoId, _detalle?.EjecutivoAsignadoId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                // Un correo solo vuelve atrás si otra persona ya lo reasignó o lo cambió a la vez.
                var vuelveAtras = _detalle?.Canal == CanalConversacion.WhatsApp
                    || resultado.Error.Codigo is AsignarEjecutivoConversacionCommandHandler.CodigoYaReasignada or ConcurrenciaOptimista.CodigoConflicto;
                if (MismaApertura(vigencia) && vuelveAtras && _detalle is not null)
                    _ejecutivoSeleccionado = _detalle.EjecutivoAsignadoId?.ToString() ?? string.Empty;
                await RechazarAsync(resultado.Error, vigencia);
                // El rechazo puede deberse a que otra persona la cambió: el selector y la fila vuelven a quien la atiende ahora.
                if (MismaApertura(vigencia) && vuelveAtras
                    && !PerdidaDeAcceso.HayQueComprobarla(resultado.Error))
                {
                    await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
                    await CargarListaAsync();
                }
                return;
            }

            // Al asignarla a otra persona, quien lo hace puede dejar de alcanzarla: se comprueba sin desmontar lo que escribe.
            if (MismaApertura(vigencia)) await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
            await CargarListaAsync();
        }
        finally
        {
            _cambiandoEjecutivo = false;
        }
    }

    private void ElegirClienteTriage(string valor)
    {
        _eleccionDeCliente = EleccionClienteEmpresarial.Leer(valor);
        RetirarEleccionDeOtraVersion();
    }

    /// <summary>
    /// Elegir el Cliente empresarial vale para la versión de la conversación que se veía. En cuanto la página tiene otra, la elección
    /// se retira y se avisa, aunque el navegador todavía no la haya pintado: el clic que ya venga de camino no encuentra qué asignar.
    /// </summary>
    private void RetirarEleccionDeOtraVersion()
    {
        if (_eleccionDeCliente is not { } eleccion) return;
        var esDeLaAbierta = eleccion.Conversacion == _conversacionSeleccionadaId;
        if (esDeLaAbierta && eleccion.VersionVista == _detalle?.Version) return;

        _eleccionDeCliente = null;
        // Lo elegido en una conversación que se abandonó no dice nada de la abierta. Con una asignación en vuelo avisa su propio
        // resultado: el cambio de versión puede ser el suyo.
        if (esDeLaAbierta && !_asignandoCliente) AvisarDeConversacionCambiadaAlAsignar();
    }

    private void AvisarDeConversacionCambiadaAlAsignar() =>
        ToastService.Mostrar(ErroresTextos["AvisoConversacionCambiadaAlAsignar"].Value, TonoToast.Advertencia);

    private async Task AsignarClienteTriageAsync()
    {
        if (_asignandoCliente || _detalle?.Id != _conversacionSeleccionadaId) return;
        // «Asignar» solo se puede pulsar con una elección: si al llegar el clic ya no está, se retiró entretanto.
        if (_detalle is not { } detalle || _eleccionDeCliente is not { } eleccion)
        {
            AvisarDeConversacionCambiadaAlAsignar();
            return;
        }

        _asignandoCliente = true;
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new AsignarClienteConversacionCommand(detalle.Id, eleccion.Cliente, eleccion.VersionVista), _ciclo.Token);
            if (resultado.EsFallido)
            {
                if (resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
                {
                    // Cliente.NoEncontrado habla del Cliente empresarial elegido: la conversación solo se cierra si su relectura lo dice.
                    await RechazarAsync(resultado.Error, vigencia);
                    return;
                }

                ToastService.MostrarError(resultado.Error);

                // La elección se retira antes de recargar, y aunque la recarga falle: un segundo clic no la reutiliza. Se enseña lo
                // que cambió sin desmontar lo que se esté escribiendo.
                if (_eleccionDeCliente == eleccion) _eleccionDeCliente = null;
                if (MismaApertura(vigencia)) await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
                return;
            }

            if (_eleccionDeCliente == eleccion) _eleccionDeCliente = null;
            ToastService.Mostrar("Conversación asignada al Cliente.", TonoToast.Exito);
            // Mismo criterio que el resto de acciones sobre el hilo: con otra apertura, solo la lista.
            if (MismaApertura(vigencia)) await CargarDetalleAsync();
            await CargarListaAsync();
        }
        finally
        {
            _asignandoCliente = false;
        }
    }

    /// <summary>
    /// Navega a /visitas con la sugerencia y, si el gestor corrigió Centro o
    /// fechas en la revisión del Action Center, los overrides correspondientes
    /// — ver comentario de CentroIdOverride en Visitas.razor.cs.
    /// </summary>
    private void IrACrearVisitaDesdeSugerencia(
        Guid sugerenciaId, Guid? centroIdCorregido = null, DateOnly? fechaInicioCorregida = null, DateOnly? fechaFinCorregida = null)
    {
        var query = $"sugerenciaId={sugerenciaId}";
        if (centroIdCorregido is not null) query += $"&centroId={centroIdCorregido}";
        if (fechaInicioCorregida is not null) query += $"&fechaInicio={fechaInicioCorregida:yyyy-MM-dd}";
        if (fechaFinCorregida is not null) query += $"&fechaFin={fechaFinCorregida:yyyy-MM-dd}";

        NavigationManager.NavigateTo($"/visitas?{query}");
    }

    private async Task DescartarSugerenciaVisitaAsync(Guid sugerenciaId)
    {
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new DescartarSugerenciaVisitaCorreoCommand(sugerenciaId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }

            if (MismaApertura(vigencia) && _conversacionSeleccionadaId is not null)
                await CargarDetalleAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al descartar la sugerencia de visita {SugerenciaId}. {Diagnostico}",
                sugerenciaId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorDescartarSugerencia"].Value, TonoToast.Error);
        }
    }

    /// <summary>
    /// A diferencia de "Crear visita" (que abre /visitas a que el Gestor
    /// complete fecha y confirme), aquí no hace falta ningún dato adicional
    /// del Gestor: Trabajador y TipoDocumento ya los resolvió la IA, y los
    /// Centros salen de las Asignaciones activas del propio Trabajador — el
    /// clic en el botón ya es la confirmación explícita exigida.
    /// </summary>
    private async Task GenerarGestionesDesdeSugerenciaAsync(Guid sugerenciaId, Guid trabajadorId, Guid tipoDocumentoId)
    {
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new CrearGestionesParaTrabajadorCommand(trabajadorId, tipoDocumentoId, sugerenciaId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                // Aquí el código de la conversación habla de la de origen de la sugerencia: se dice y se comprueba la abierta.
                ToastService.MostrarError(resultado.Error);
                if (MismaApertura(vigencia) && PerdidaDeAcceso.HayQueComprobarla(resultado.Error))
                    await RevisarHiloAbiertoAsync(pedidoPorLaPersona: true);
                return;
            }

            ToastService.Mostrar($"Se generaron {resultado.Valor.Creadas} gestión(es).", TonoToast.Exito);

            if (MismaApertura(vigencia) && _conversacionSeleccionadaId is not null)
                await CargarDetalleAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al generar gestiones desde la sugerencia {SugerenciaId}. {Diagnostico}",
                sugerenciaId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorGenerarGestiones"].Value, TonoToast.Error);
        }
    }

    /// <summary>
    /// Confirma la propuesta del Conversation Matching Engine (§ 13.2):
    /// fusiona la conversación WhatsApp abierta en la conversación elegida y
    /// selecciona el resultado — el hilo original (ahora Cerrada, sin
    /// mensajes propios) deja de tener sentido seguir viendo.
    /// </summary>
    private async Task VincularConversacionAsync(Guid conversacionDestinoId)
    {
        if (_conversacionSeleccionadaId is not { } conversacionOrigenId) return;

        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new VincularConversacionCommand(conversacionOrigenId, conversacionDestinoId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }

            ToastService.Mostrar("Conversaciones vinculadas.", TonoToast.Exito);
            // Si mientras se vinculaba el Gestor CAE abrió otra conversación (o reabrió esta), no se le lleva al destino: se
            // quedaría sin la que eligió (inventario de la revisión Codex r6 de la #2167).
            if (MismaApertura(vigencia)) await SeleccionarConversacionAsync(conversacionDestinoId);
            await CargarListaAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al vincular la conversación {Origen} con {Destino}. {Diagnostico}",
                conversacionOrigenId, conversacionDestinoId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorVincularConversacion"].Value, TonoToast.Error);
        }
    }

    /// <summary>El gestor confirma que un mensaje marcado como ruido (ronda de reducción de ruido en Comunicaciones) sí importa — deja de tratarse como tal.</summary>
    private async Task ConfirmarRuidoAsync(Guid mensajeId)
    {
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new ConfirmarClasificacionRuidoMensajeCommand(mensajeId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }

            if (MismaApertura(vigencia)) await CargarDetalleAsync();
            await CargarListaAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al confirmar la clasificación de ruido del mensaje {MensajeId}. {Diagnostico}",
                mensajeId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorConfirmarRuido"].Value, TonoToast.Error);
        }
    }

    private async Task DescartarSugerenciaGestionAsync(Guid sugerenciaId)
    {
        var vigencia = CapturarVigencia();
        try
        {
            var resultado = await Mediator.Send(new DescartarSugerenciaGestionCorreoCommand(sugerenciaId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                await RechazarAsync(resultado.Error, vigencia);
                return;
            }

            if (MismaApertura(vigencia) && _conversacionSeleccionadaId is not null)
                await CargarDetalleAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al descartar la sugerencia de gestión {SugerenciaId}. {Diagnostico}",
                sugerenciaId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(ErroresTextos["ErrorDescartarSugerencia"].Value, TonoToast.Error);
        }
    }

    /// <summary>
    /// Abre el flujo "Actualizar documentación desde conversación"
    /// (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.7) para un adjunto concreto. Carga los
    /// selectores y lanza la detección en el mismo gesto — si
    /// ExtraccionDocumentoAdjuntoOptions está apagado (por defecto), la
    /// detección vuelve vacía y el gestor rellena los campos a mano.
    /// </summary>
    private async Task AbrirActualizarDocumentoAsync(Guid adjuntoId)
    {
        _adjuntoParaActualizarDocumentoId = adjuntoId;
        _modalActualizarDocumentoVisible = true;
        _actualizarDocumentoContextoCaducado = false;
        _errorActualizarDocumento = null;
        _tipoDocumentoIdFormulario = string.Empty;
        _propietarioDocumentoFormulario = nameof(AmbitoAplicacion.Trabajador);
        _trabajadorDocumentoIdFormulario = string.Empty;
        _empresaDocumentoIdFormulario = string.Empty;
        OlvidarDocumentoARenovar();
        _fechaEmisionDocumentoFormulario = FechaDeHoy.ParaCampoFecha(Reloj);
        _fechaVencimientoDocumentoFormulario = string.Empty;
        _vencimientoDocumentoNoValido = false;
        _emisionDocumentoNoValida = false;
        _noCaducaDocumentoFormulario = false;
        _comentariosDocumentoFormulario = string.Empty;
        _confianzaDeteccionDocumento = 0;
        _aplicandoDocumento = false;
        FijarInstantaneaActualizarDocumento();

        _detectandoDocumento = true;
        StateHasChanged();

        // Lo que llega tras cada espera solo se escribe si esta apertura del modal sigue siendo la vigente. Cerrarlo, reabrirlo o
        // cambiar el contexto (otra apertura de la conversación, otra vista, una recarga que cambia el Cliente empresarial) sube
        // _solicitudActualizarDocumentoVigente: CambiarContexto cierra el modal y avisa (revisión Codex r5 y r6 de la #2167). Una
        // recarga que no cambia el Cliente empresarial no lo cierra: las Empresas y lo detectado siguen siendo de su contexto.
        var solicitud = ++_solicitudActualizarDocumentoVigente;
        var clienteEmpresas = _detalle?.ClienteId;
        var vigencia = CapturarVigencia();
        bool Vigente() => solicitud == _solicitudActualizarDocumentoVigente;

        try
        {
            var tipos = await Mediator.Send(new ObtenerTiposDocumentoQuery(ParaAltaNueva: true), _ciclo.Token);
            if (!Vigente()) return;
            _tiposDocumentoSelector = tipos;

            var trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera), _ciclo.Token);
            if (!Vigente()) return;
            _trabajadoresSelector = trabajadores;

            var empresas = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(clienteEmpresas), _ciclo.Token);
            if (!Vigente()) return;
            _empresasSelector = empresas;
            // Primero las relacionadas con el Cliente empresarial del hilo y detrás el resto de la cartera: el reparto de adjuntos deja
            // fijar cualquiera de ellas, y lo que allí queda pendiente se resuelve aquí. El alta comprueba el alcance en el servidor.
            if (clienteEmpresas is not null)
            {
                var cartera = await LeerCarteraDeEmpresasAsync(adjuntoId);
                if (!Vigente()) return;
                _empresasSelector = [.. empresas.UnionBy(cartera, e => e.Id)];
            }

            var deteccion = await Mediator.Send(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjuntoId), _ciclo.Token);
            if (deteccion.EsFallido)
            {
                if (Vigente()) _errorActualizarDocumento = deteccion.Error.Mensaje;
                // También con el modal ya cerrado: el rechazo es de la conversación abierta.
                await ComprobarAccesoTrasRechazoAsync(deteccion.Error, vigencia);
                return;
            }
            if (!Vigente()) return;

            var valor = deteccion.Valor;
            _confianzaDeteccionDocumento = valor.ConfianzaGeneral;
            if (valor.TipoDocumentoId is { } tipoDocumentoId) _tipoDocumentoIdFormulario = tipoDocumentoId.ToString();
            if (valor.Ambito == AmbitoAplicacion.Empresa) _propietarioDocumentoFormulario = nameof(AmbitoAplicacion.Empresa);
            if (valor.TrabajadorId is { } trabajadorId) _trabajadorDocumentoIdFormulario = trabajadorId.ToString();
            // Si la cartera no se pudo leer, la detectada puede no estar en la lista: no se aplica sobre una Empresa que no se ve.
            if (valor.EmpresaId is { } empresaId && _empresasSelector.Any(e => e.Id == empresaId)) _empresaDocumentoIdFormulario = empresaId.ToString();
            if (valor.FechaEmision is { } fechaEmision) _fechaEmisionDocumentoFormulario = fechaEmision.ToString("yyyy-MM-dd");
            if (valor.FechaVencimiento is { } fechaVencimiento) _fechaVencimientoDocumentoFormulario = fechaVencimiento.ToString("yyyy-MM-dd");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al detectar la actualización de documentación del adjunto {AdjuntoId}. {Diagnostico}",
                adjuntoId, DiagnosticoExcepcion.Describir(ex));
            if (Vigente())
                _errorActualizarDocumento = "No pudimos analizar el adjunto. Puedes rellenar los campos a mano.";
        }
        finally
        {
            if (Vigente())
            {
                _detectandoDocumento = false;
                // Lo que rellenó la detección no es un cambio de quien revisa.
                FijarInstantaneaActualizarDocumento();
            }
            StateHasChanged();
        }
    }

    /// <summary>
    /// Cierra el modal y termina su apertura: lo que aún espere de ella (detección, aplicar) deja de escribir en el modal. Lo
    /// usan «Cancelar» y la X, el descarte de cambios y CambiarContexto.
    /// </summary>
    private void CerrarModalActualizarDocumento()
    {
        _modalActualizarDocumentoVisible = false;
        _detectandoDocumento = false;
        _actualizarDocumentoContextoCaducado = false;
        ++_solicitudActualizarDocumentoVigente;
    }

    /// <summary>
    /// El modal sigue abierto con lo que el Gestor CAE escribió, pero su contexto ya no es el de la conversación (CambiarContexto):
    /// «Aplicar» queda bloqueado con este motivo hasta que lo cierre.
    /// </summary>
    private bool _actualizarDocumentoContextoCaducado;

    private string? MotivoAplicarDocumentoDeshabilitado =>
        _actualizarDocumentoContextoCaducado ? ErroresTextos["AvisoActualizarDocumentoContextoCaducado"].Value : null;

    // El mismo motivo, a la vista dentro del modal (el title del botón no basta para explicar por qué no se aplica).
    private RenderFragment? AvisoActualizarDocumentoCaducado =>
        MotivoAplicarDocumentoDeshabilitado is { } motivo ? AvisoFormularioCon(motivo) : null;

    private static RenderFragment AvisoFormularioCon(string mensaje) => builder =>
    {
        builder.OpenComponent<AvisoFormulario>(0);
        builder.AddAttribute(1, nameof(AvisoFormulario.Mensaje), mensaje);
        builder.CloseComponent();
    };

    // Al volver a ser una fecha entera (o quedar vacía), el aviso «no es una fecha» de un envío anterior ya no es cierto.
    private void AlCambiarEmisionDocumentoNoValida(bool noValida)
    {
        _emisionDocumentoNoValida = noValida;
        if (!noValida && !_vencimientoDocumentoNoValido && _errorActualizarDocumento == TextosComunesPagina["CampoFechaCorregirAntes"])
            _errorActualizarDocumento = null;
    }

    private void AlCambiarVencimientoDocumentoNoValido(bool noValido)
    {
        _vencimientoDocumentoNoValido = noValido;
        if (!noValido && !_emisionDocumentoNoValida && _errorActualizarDocumento == TextosComunesPagina["CampoFechaCorregirAntes"])
            _errorActualizarDocumento = null;
    }

    // Las opciones son de un tipo y un destino: al cambiar cualquiera de los dos dejan de valer, y con ellas el aviso que las pide.
    private void OlvidarDocumentoARenovar()
    {
        if (_avisoDocumentoARenovar is not null && _errorActualizarDocumento == _avisoDocumentoARenovar)
            _errorActualizarDocumento = null;
        _avisoDocumentoARenovar = null;
        _documentosARenovar = [];
        _documentoARenovarIdFormulario = string.Empty;
        _exigirDocumentoARenovar = false;
    }

    private void AvisarDocumentoARenovar(string aviso) => _errorActualizarDocumento = _avisoDocumentoARenovar = aviso;

    // El resto de la cartera es un añadido: sin él, el modal sigue con las Empresas del Cliente empresarial del hilo y con la detección.
    private async Task<IReadOnlyList<EmpresaSelectorDto>> LeerCarteraDeEmpresasAsync(Guid adjuntoId)
    {
        try
        {
            return await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(), _ciclo.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(
                "Error al leer la cartera de Empresas para el adjunto {AdjuntoId}. {Diagnostico}", adjuntoId, DiagnosticoExcepcion.Describir(ex));
            return [];
        }
    }

    private (string, string, string, string) DestinoActualizarDocumento() =>
        (_tipoDocumentoIdFormulario, _propietarioDocumentoFormulario, _trabajadorDocumentoIdFormulario, _empresaDocumentoIdFormulario);

    /// <summary>
    /// Lee las opciones del tipo y el destino enviados y las ofrece con su aviso. Mientras viajan se pudo cerrar el modal o cambiar el
    /// tipo o el destino: entonces ya no son las suyas.
    /// </summary>
    private async Task OfrecerDocumentosARenovarAsync(
        Guid adjuntoId, Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId, (string, string, string, string) destino, int solicitud)
    {
        var opciones = await LeerDocumentosARenovarAsync(adjuntoId, tipoDocumentoId, trabajadorId, empresaId);
        if (solicitud != _solicitudActualizarDocumentoVigente || destino != DestinoActualizarDocumento()) return;

        _documentosARenovar = opciones ?? [];
        var aviso = (_exigirDocumentoARenovar, opciones) switch
        {
            (true, null) => "DocumentoARenovarNoReleido",
            (true, { Count: 0 }) => "DocumentoARenovarNinguno",
            (true, _) => "DocumentoARenovarOtraVez",
            (false, { Count: > 0 }) => "DocumentoARenovarFalta",
            _ => "DocumentoARenovarNoCargado",
        };
        // Sin ninguno vigente no hay nada que elegir: con el aviso delante, el siguiente intento sigue la regla del alta.
        if (opciones is { Count: 0 }) _exigirDocumentoARenovar = false;
        AvisarDocumentoARenovar(ErroresTextos[aviso].Value);
    }

    // Un fallo de esta lectura no es un fallo del alta, que ya respondió sin guardar nada: devuelve null y el modal lo dice así.
    private async Task<IReadOnlyList<DocumentoARenovarDto>?> LeerDocumentosARenovarAsync(
        Guid adjuntoId, Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId)
    {
        try
        {
            return await Mediator.Send(
                new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjuntoId, tipoDocumentoId, trabajadorId, empresaId)
                { GeneralConfirmado = GeneralConfirmado }, _ciclo.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(
                "Error al leer los documentos que puede renovar el adjunto {AdjuntoId}. {Diagnostico}",
                adjuntoId, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    // Dos opciones con el mismo texto (mismas fechas y subidas en el mismo minuto) se numeran, de la más reciente a la más antigua.
    private IEnumerable<(DocumentoARenovarDto Documento, string Texto)> OpcionesDeDocumentoARenovar()
    {
        var opciones = _documentosARenovar.Select(d => (Documento: d, Texto: TextoDocumentoARenovar(d))).ToList();
        var repetidos = opciones.GroupBy(o => o.Texto).Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.Select(o => o.Documento.Id).ToList());
        return opciones.Select(o => repetidos.TryGetValue(o.Texto, out var iguales)
            ? (o.Documento, ErroresTextos["DocumentoARenovarOpcionRepetida", o.Texto, iguales.IndexOf(o.Documento.Id) + 1, iguales.Count].Value)
            : o);
    }

    // La fecha de alta va siempre: dos documentos pueden coincidir en emisión y caducidad.
    private string TextoDocumentoARenovar(DocumentoARenovarDto documento) =>
        ErroresTextos["DocumentoARenovarOpcion", documento.FechaEmision.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), documento.EstadoVigencia switch
        {
            EstadoVigenciaDocumento.NoCaduca => TextosVigenciaDocumento.Texto("NoCaduca"),
            _ when documento.FechaVencimiento is { } vence => string.Format(
                CultureInfo.CurrentCulture, TextosVigenciaDocumento.Texto("DetalleCaducaFecha"), vence.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)),
            _ => TextosVigenciaDocumento.Texto("SinConfirmar"),
        }, documento.CreadoEnUtc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)].Value;

    private async Task AplicarActualizacionDocumentoAsync()
    {
        // Con el contexto caducado el botón ya está deshabilitado; esto cubre cualquier otra vía de envío del formulario.
        if (_actualizarDocumentoContextoCaducado) return;

        if (!Guid.TryParse(_tipoDocumentoIdFormulario, out var tipoDocumentoId))
        {
            _errorActualizarDocumento = "Selecciona un tipo de documento.";
            return;
        }

        // Una emisión a medias ya llega como «» (no se calcula el vencimiento de la anterior); la marca pide corregirla.
        if (_emisionDocumentoNoValida || !DateOnly.TryParse(_fechaEmisionDocumentoFormulario, out var fechaEmision))
        {
            _errorActualizarDocumento = _emisionDocumentoNoValida ? TextosComunesPagina["CampoFechaCorregirAntes"] : "Indica la fecha de emisión.";
            return;
        }

        var esTrabajador = _propietarioDocumentoFormulario == nameof(AmbitoAplicacion.Trabajador);
        Guid? trabajadorId = esTrabajador && Guid.TryParse(_trabajadorDocumentoIdFormulario, out var idTrabajador) ? idTrabajador : null;
        Guid? empresaId = !esTrabajador && Guid.TryParse(_empresaDocumentoIdFormulario, out var idEmpresa) ? idEmpresa : null;

        if (trabajadorId is null && empresaId is null)
        {
            _errorActualizarDocumento = esTrabajador ? "Selecciona un trabajador." : "Selecciona una empresa.";
            return;
        }

        // Un vencimiento a medias o ilegible llega como «»: sin este bloqueo el documento se actualizaría «sin vencimiento».
        if (_vencimientoDocumentoNoValido)
        {
            _errorActualizarDocumento = TextosComunesPagina["CampoFechaCorregirAntes"];
            return;
        }

        DateOnly? fechaVencimientoManual = DateOnly.TryParse(_fechaVencimientoDocumentoFormulario, out var fv) ? fv : null;
        if (fechaVencimientoManual is not null && _noCaducaDocumentoFormulario)
        {
            _errorActualizarDocumento = TextosVigenciaDocumento.Texto("ErrorFechaYNoCaduca");
            return;
        }

        Guid? documentoARenovarId = Guid.TryParse(_documentoARenovarIdFormulario, out var idARenovar) ? idARenovar : null;
        if (_documentosARenovar.Count > 0 && documentoARenovarId is null)
        {
            AvisarDocumentoARenovar(ErroresTextos[_exigirDocumentoARenovar ? "DocumentoARenovarOtraVez" : "DocumentoARenovarFalta"].Value);
            return;
        }

        _aplicandoDocumento = true;
        _errorActualizarDocumento = null;
        var destino = DestinoActualizarDocumento();
        // El error y el cierre son de esta apertura del modal; si un cambio de contexto lo cerró (y quizá se reabrió con otro
        // adjunto) mientras viajaba el comando, no se escriben en el modal que haya ahora. La validación sigue siendo del servidor.
        var solicitud = _solicitudActualizarDocumentoVigente;
        var vigencia = CapturarVigencia();
        var adjuntoId = _adjuntoParaActualizarDocumentoId;
        try
        {
            if (_exigirDocumentoARenovar && documentoARenovarId is null)
            {
                await OfrecerDocumentosARenovarAsync(adjuntoId, tipoDocumentoId, trabajadorId, empresaId, destino, solicitud);
                return;
            }

            var resultado = await Mediator.Send(new ActualizarDocumentoDesdeAdjuntoCommand(
                adjuntoId, tipoDocumentoId, trabajadorId, empresaId, fechaEmision, fechaVencimientoManual,
                string.IsNullOrWhiteSpace(_comentariosDocumentoFormulario) ? null : _comentariosDocumentoFormulario,
                _noCaducaDocumentoFormulario, DocumentoARenovarId: documentoARenovarId,
                DocumentoARenovarVersion: _documentosARenovar.FirstOrDefault(d => d.Id == documentoARenovarId)?.Version ?? default)
            { GeneralConfirmado = GeneralConfirmado }, _ciclo.Token);

            if (resultado.EsFallido)
            {
                // El elegido ya no está como se vio: se vuelve a elegir, aunque quede uno solo.
                var hayQueElegirOtraVez = documentoARenovarId is not null
                    && resultado.Error.Codigo == ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto;
                if (solicitud == _solicitudActualizarDocumentoVigente)
                {
                    _errorActualizarDocumento = resultado.Error.Mensaje;
                    // Lo ofrecido o lo elegido ya no vale: el siguiente intento vuelve a pedir las opciones si hacen falta. Con cualquier
                    // otro rechazo (una fecha, el archivo) la elección sigue en pie.
                    if (resultado.Error.Codigo is ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto
                        or ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoVariosVigentes
                        or ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoYaResuelto)
                        OlvidarDocumentoARenovar();
                    // Este aviso es del tipo y el destino enviados: si ya se han cambiado no se pinta, y si se cambian mientras llegan
                    // las opciones se va con ellas.
                    if (resultado.Error.Codigo == ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoVariosVigentes)
                    {
                        AvisarDocumentoARenovar(resultado.Error.Mensaje);
                        if (destino != DestinoActualizarDocumento()) OlvidarDocumentoARenovar();
                    }
                    if (hayQueElegirOtraVez && destino == DestinoActualizarDocumento()) _exigirDocumentoARenovar = true;
                }

                if (hayQueElegirOtraVez || resultado.Error.Codigo == ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoVariosVigentes)
                    await OfrecerDocumentosARenovarAsync(adjuntoId, tipoDocumentoId, trabajadorId, empresaId, destino, solicitud);

                await ComprobarAccesoTrasRechazoAsync(resultado.Error, vigencia);
                return;
            }

            ToastService.Mostrar("Documentación actualizada.", TonoToast.Exito);
            if (solicitud == _solicitudActualizarDocumentoVigente) CerrarModalActualizarDocumento();
            // Sin desmontar el hilo: lo escrito en otras filas del reparto y en el redactor sigue ahí.
            if (MismaApertura(vigencia))
            {
                var antes = _detalle;
                await CargarDetalleDesdeAsync(null, enSitio: DetalleEsDeLaSeleccion && (!_cargandoDetalle || _relecturaEnSitio), pedidoPorLaPersona: true);
                // El reparto se relee al recibir otro detalle. Si el hilo no se pudo releer conserva el de antes, y la fila recién
                // asignada seguiría como pendiente.
                if (MismaApertura(vigencia) && antes is not null && ReferenceEquals(antes, _detalle) && _reparto is { } reparto)
                    await reparto.ReleerAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al actualizar la documentación desde el adjunto {AdjuntoId}. {Diagnostico}",
                adjuntoId, DiagnosticoExcepcion.Describir(ex));
            if (solicitud == _solicitudActualizarDocumentoVigente) _errorActualizarDocumento = ErroresTextos["ErrorActualizarDocumento"].Value;
        }
        finally
        {
            // Con el modal reabierto, el indicador es de la apertura nueva (que lo puso a false al abrirse) y no se toca.
            if (!_modalActualizarDocumentoVisible || solicitud == _solicitudActualizarDocumentoVigente) _aplicandoDocumento = false;
        }
    }

    /// <summary>Ver DocumentoCitadoDetalleDto — el tono/etiqueta hace visible el nivel de certeza, no solo agrupa.</summary>
    private static TonoBadge NivelBadgeTono(NivelConfianzaDocumentoCitado nivel) => nivel switch
    {
        NivelConfianzaDocumentoCitado.Confirmado => TonoBadge.Exito,
        NivelConfianzaDocumentoCitado.CandidatoIA => TonoBadge.Advertencia,
        _ => TonoBadge.Neutro
    };

    private static string NivelBadgeEtiqueta(NivelConfianzaDocumentoCitado nivel) => nivel switch
    {
        NivelConfianzaDocumentoCitado.Confirmado => "Confirmado",
        NivelConfianzaDocumentoCitado.CandidatoIA => "Posible (IA)",
        _ => "Del propietario"
    };

    /// <summary>Dos letras de la razón social para el avatar de la columna de contexto — mismo criterio que FilaConversacion.ObtenerIniciales.</summary>
    private static string ObtenerInicialesCliente(string razonSocial)
    {
        var palabras = razonSocial.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return palabras.Length >= 2
            ? $"{palabras[0][0]}{palabras[1][0]}".ToUpperInvariant()
            : razonSocial.Length >= 2 ? razonSocial[..2].ToUpperInvariant() : razonSocial.ToUpperInvariant();
    }

    // --- Redactar (Parte XVI PROMPT 09) — ver comentario del Drawer en el .razor ---

    private bool _redactarVisible;
    private IReadOnlyList<ConexionIntegracionListaDto> _conexionesRedactar = [];
    private Guid? _conexionRedactarId;
    private string _redactarDestinatarios = string.Empty;
    private string _redactarAsunto = string.Empty;
    private string _redactarCuerpo = string.Empty;
    private string? _redactarError;
    private bool _enviandoRedaccion;

    private async Task AbrirRedactarAsync()
    {
        _redactarDestinatarios = string.Empty;
        _redactarAsunto = string.Empty;
        _redactarCuerpo = string.Empty;
        _redactarError = null;

        var conexiones = await Mediator.Send(new ObtenerConexionesIntegracionQuery(SoloPropiasYGenerales: true), _ciclo.Token);
        _conexionesRedactar = conexiones
            .Where(EsBuzonConectado)
            .ToList();
        _conexionRedactarId = _conexionesRedactar.Count == 1 ? _conexionesRedactar[0].Id : null;
        _instantaneaRedactar.Fijar(ValoresRedactar());

        // FS-15: sin buzón el Drawer se abre igualmente, con el aviso que dice por qué y quién lo conecta
        // (AvisoSinBuzonCorreo) en lugar del formulario. Antes era un toast que se iba solo.
        _redactarVisible = true;
    }

    // --- Pedir prioridad (Parte XVI PROMPT 09) — mismo comando que CentroWorkspacePanel, aquí sobre _centroFormatosSeleccionado ---

    private bool _drawerPrioridadVisible;
    private bool _cargandoBorradorPrioridad;
    private bool _enviandoPrioridad;
    private string? _mensajeErrorPrioridad;
    private BorradorPedirPrioridadDto? _borradorPrioridad;
    private string _destinatarioPrioridad = string.Empty;
    private string _asuntoPrioridad = string.Empty;
    private string _cuerpoPrioridad = string.Empty;

    /// <summary>Centro para el que se preparó el borrador abierto en el Drawer de «Pedir prioridad».</summary>
    private Guid? _centroPrioridadId;

    private async Task AbrirPedirPrioridadAsync()
    {
        if (CentroSeleccionadoVigente is not { } centroId) return;

        // Cada apertura es una solicitud nueva; cerrar el Drawer también la termina (CerrarDrawerPrioridad). Cancelar y reabrir
        // para el MISMO Centro deja la primera respuesta sin dueño: no sobrescribe la segunda ni apaga su indicador de carga
        // (revisión Codex r6 de la #2167, MEDIO 3). Comparar el Centro no lo distinguía.
        var solicitud = ++_solicitudPrioridadVigente;
        var vigencia = CapturarVigencia();
        _centroPrioridadId = centroId;
        _drawerPrioridadVisible = true;
        _cargandoBorradorPrioridad = true;
        _mensajeErrorPrioridad = null;
        _borradorPrioridad = null;
        _instantaneaPrioridad.Fijar(ValoresPrioridad());

        try
        {
            var resultado = await Mediator.Send(new ObtenerBorradorPedirPrioridadQuery(centroId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                if (solicitud == _solicitudPrioridadVigente)
                {
                    _mensajeErrorPrioridad = CentroSeleccionadoVigente == centroId
                        ? resultado.Error.Mensaje : ErroresTextos["AvisoPrioridadCentroRetirado"].Value;
                    _cargandoBorradorPrioridad = false;
                }
                // También con el Drawer ya cerrado: el rechazo es de la conversación abierta.
                await ComprobarAccesoTrasRechazoAsync(resultado.Error, vigencia);
                return;
            }
            if (solicitud != _solicitudPrioridadVigente) return;
            // El contexto del borrador es su Centro: CentroSeleccionadoVigente deja de ser este en cuanto una recarga cambia el
            // Cliente empresarial (o mientras lo recarga) y en cuanto se abre otra conversación, así que no hace falta otra
            // generación de contexto aquí. Su borrador no se ofrece.
            if (CentroSeleccionadoVigente != centroId)
            {
                _mensajeErrorPrioridad = ErroresTextos["AvisoPrioridadCentroRetirado"].Value;
                return;
            }

            _borradorPrioridad = resultado.Valor;
            _destinatarioPrioridad = resultado.Valor.DestinatarioSugerido ?? string.Empty;
            _asuntoPrioridad = resultado.Valor.Asunto;
            _cuerpoPrioridad = resultado.Valor.CuerpoHtml;
            // El borrador propuesto no es un cambio de quien lo revisa.
            _instantaneaPrioridad.Fijar(ValoresPrioridad());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al preparar el borrador de pedir prioridad para el centro {CentroId}. {Diagnostico}",
                centroId, DiagnosticoExcepcion.Describir(ex));
            if (solicitud == _solicitudPrioridadVigente) _mensajeErrorPrioridad = ErroresTextos["ErrorBorradorPrioridad"].Value;
        }
        finally
        {
            // El indicador es de la solicitud vigente: la de una apertura anterior no lo apaga antes de tiempo.
            if (solicitud == _solicitudPrioridadVigente) _cargandoBorradorPrioridad = false;
        }
    }

    /// <summary>«Cancelar», la X y el descarte de cambios: cerrar el Drawer termina su solicitud.</summary>
    private void CerrarDrawerPrioridad()
    {
        _drawerPrioridadVisible = false;
        _cargandoBorradorPrioridad = false;
        ++_solicitudPrioridadVigente;
    }

    private async Task EnviarPrioridadAsync()
    {
        // Ver EnviarAsync: dos clics no pueden pedir prioridad dos veces.
        if (_enviandoPrioridad) return;
        // Solo sobre el Centro del borrador y mientras siga entre los del contexto vigente: una recarga que cambia el Cliente
        // empresarial con el Drawer abierto lo retira (revisión Codex r5 de la #2167, MEDIO 3).
        if (_borradorPrioridad is not { } borrador || _centroPrioridadId is not { } centroId || CentroSeleccionadoVigente != centroId)
        {
            _mensajeErrorPrioridad = ErroresTextos["AvisoPrioridadCentroRetirado"].Value;
            return;
        }

        var destinatarios = _destinatarioPrioridad
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (destinatarios.Count == 0)
        {
            _mensajeErrorPrioridad = "Indica al menos un destinatario.";
            return;
        }

        _enviandoPrioridad = true;
        _mensajeErrorPrioridad = null;
        // El error y el cierre son de esta apertura del Drawer, no de una posterior.
        var solicitud = _solicitudPrioridadVigente;
        var vigencia = CapturarVigencia();

        try
        {
            var resultado = await Mediator.Send(
                new PedirPrioridadValidacionCommand(centroId, destinatarios, _asuntoPrioridad, _cuerpoPrioridad)
                {
                    AcreditacionesConfirmadas = borrador.AcreditacionesSubidas
                }, _ciclo.Token);

            if (resultado.EsFallido)
            {
                if (solicitud == _solicitudPrioridadVigente) _mensajeErrorPrioridad = resultado.Error.Mensaje;
                await ComprobarAccesoTrasRechazoAsync(resultado.Error, vigencia);
                return;
            }

            ToastService.Mostrar("Solicitud de prioridad enviada.", TonoToast.Exito);
            if (solicitud == _solicitudPrioridadVigente) CerrarDrawerPrioridad();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ValidationException ex)
        {
            if (solicitud == _solicitudPrioridadVigente)
                _mensajeErrorPrioridad = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage).Distinct());
        }
        finally
        {
            _enviandoPrioridad = false;
        }
    }

    private async Task EnviarMensajeNuevoDesdeRedactarAsync()
    {
        // Ver EnviarAsync: mismo motivo, y aquí el doble envío es aún más
        // visible porque el destinatario recibe dos correos nuevos, no dos
        // mensajes dentro de un hilo que ya conocía.
        if (_enviandoRedaccion) return;

        if (_conexionRedactarId is null)
        {
            _redactarError = "Selecciona desde qué buzón enviarlo.";
            return;
        }

        var destinatarios = _redactarDestinatarios
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (destinatarios.Count == 0)
        {
            _redactarError = "Indica al menos un destinatario.";
            return;
        }

        _enviandoRedaccion = true;
        _redactarError = null;
        try
        {
            var resultado = await Mediator.Send(new EnviarMensajeNuevoCommand(
                _conexionRedactarId.Value, destinatarios, _redactarAsunto, VariablesPlantillaRespuesta.TextoPlanoAHtml(_redactarCuerpo)), _ciclo.Token);

            if (resultado.EsFallido)
            {
                // El formulario NO se cierra: destinatarios, asunto y cuerpo
                // siguen ahí para corregir y reintentar.
                _redactarError = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar("Mensaje enviado.", TonoToast.Exito);
            _redactarVisible = false;
            await RecargarTrasEnvioAsync(AplicarFiltrosAsync);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ValidationException ex)
        {
            // Tercer desenlace: el servidor dice qué campo está mal. Decirlo
            // tal cual, y no "intenta nuevamente" — que aquí sería falso: el
            // mismo intento volvería a fallar igual.
            _redactarError = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage).Distinct());
        }
        catch (Exception ex)
        {
            Logger.LogError(
                "Error al enviar un mensaje nuevo desde la conexión {ConexionId}. {Diagnostico}",
                _conexionRedactarId, DiagnosticoExcepcion.Describir(ex));
            _redactarError = ErroresTextos["ErrorEnviarMensajeNuevo"].Value;
        }
        finally
        {
            _enviandoRedaccion = false;
        }
    }

    // --- Aviso de cambios sin guardar (P1-E2b) ---

    private readonly InstantaneaFormulario _instantaneaActualizarDocumento = new();
    private readonly InstantaneaFormulario _instantaneaRedactar = new();
    private readonly InstantaneaFormulario _instantaneaPrioridad = new();
    private ComposerNotaInterna? _composerNota;
    private bool _navegandoDentroDeLaPagina;

    /// <summary>
    /// La conversación abierta como zona que se desmonta sin navegar: elegir otra o cambiar a
    /// «Mi buzón personal» pregunta con el mismo aviso antes de hacerlo (ConfirmarAbandonoAsync).
    /// </summary>
    private readonly AmbitoCambiosSinGuardar _ambitoConversacion = new();

    /// <summary>
    /// Escribir la nota solo re-renderiza el composer: tener este manejador hace que la página
    /// se re-renderice también, para que el aviso del navegador al recargar o cerrar la pestaña
    /// (ConfirmExternalNavigation, que se calcula en el render de la página) vea la nota.
    /// </summary>
    private void AlCambiarNotaInterna()
    {
        // El editor puede seguir en pantalla un momento más con el pintado que lo retira aplazado: la copia sigue a lo que se escribe.
        if (_cargandoDetalle || HiloRetiradoPorError || EditorDeNotaVigente?.Apertura != _aperturaVigente) GuardarNotaAntesDeDesmontar();
        if (EditorDeNotaVigente?.Apertura == _aperturaVigente) _aperturaDeLaNotaHeredada = null;
    }

    /// <summary>
    /// Lo mismo con la nota fija, que además avisa al terminar su edición. Si era lo único que mantenía el hilo en pantalla tras una
    /// recarga fallida, el pintado siguiente lo retira: antes se guarda la nota interna a medias, como al empezar una carga.
    /// </summary>
    private void AlCambiarNotaFija()
    {
        if (HiloRetiradoPorError && DetalleEsDeLaSeleccion) GuardarNotaAntesDeDesmontar();
    }

    /// <summary>
    /// P1-E2b: único punto de verdad de «hay cambios» en la página, para
    /// AvisoCambiosSinGuardar: el modal de actualizar documentación, el drawer de redactar
    /// o el de pedir prioridad comparados con cómo se abrieron, o una respuesta o nota
    /// interna a medias en la conversación abierta. La respuesta a medias no cuenta en la
    /// navegación de los filtros de esta misma página, que no la borra.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        HayCambiosActualizarDocumento || HayCambiosRedactar || HayCambiosPrioridad
        || (!_navegandoDentroDeLaPagina && (HayRespuestaONotaAMedias || _borradorDeRecordatorio?.HayTexto == true || _cierreSinAcceso is { ConTexto: true }));

    // Cada Drawer/Modal lee solo el suyo: cerrarlo no descarta la respuesta a medias.
    // Un vencimiento a medias no cambia el valor del formulario («»), pero es texto que se pierde al cerrar.
    private bool HayCambiosActualizarDocumento =>
        _modalActualizarDocumentoVisible
        && (_instantaneaActualizarDocumento.Difiere(ValoresActualizarDocumento()) || _vencimientoDocumentoNoValido || _emisionDocumentoNoValida);

    private bool HayCambiosRedactar => _redactarVisible && _instantaneaRedactar.Difiere(ValoresRedactar());

    private bool HayCambiosPrioridad =>
        _drawerPrioridadVisible && _borradorPrioridad is not null && _instantaneaPrioridad.Difiere(ValoresPrioridad());

    // El composer solo se pinta con una conversación abierta en la vista «Clientes». Si una recarga falla y retira el hilo, lo escrito
    // sigue en memoria para el reintento, y abandonarlo también se pregunta. De las dos notas cuenta el editor que siga montado,
    // también el de la conversación anterior: lo escrito en él no pasa a la nueva, pero no se pierde sin preguntar. Sin editor cuenta la
    // copia, también si esta apertura aún no se ha pintado: se escribió al volver y la carga ha fallado.
    private bool HayRespuestaONotaAMedias =>
        _vista == "clientes"
        && (_composerNota is { Montado: true, TieneTextoSinGuardar: true } || _notaFija is { Montado: true, TieneTextoSinGuardar: true }
            || (EditorDeNotaVigente is null && !string.IsNullOrWhiteSpace(_notaAntesDeLaCarga))
            || ((_detalle is not null || _hiloPintadoEnEstaApertura)
                && (!string.IsNullOrWhiteSpace(_textoRespuesta) || _adjuntosPendientes.Count > 0
                    || !string.IsNullOrWhiteSpace(_emailFallback))));

    private object?[] ValoresActualizarDocumento() =>
    [
        _tipoDocumentoIdFormulario, _propietarioDocumentoFormulario, _trabajadorDocumentoIdFormulario,
        _empresaDocumentoIdFormulario, _fechaEmisionDocumentoFormulario, _fechaVencimientoDocumentoFormulario,
        _noCaducaDocumentoFormulario, GeneralConfirmado, _comentariosDocumentoFormulario, _documentoARenovarIdFormulario,
    ];

    private object?[] ValoresRedactar() => [_conexionRedactarId, _redactarDestinatarios, _redactarAsunto, _redactarCuerpo];

    private object?[] ValoresPrioridad() => [_destinatarioPrioridad, _asuntoPrioridad, _cuerpoPrioridad];

    // FS-15: sin buzón no hay formulario que rellenar; se dice por qué y quién lo conecta (el kit deja «Enviar» deshabilitado con su motivo).
    private RenderFragment SinBuzonRedactar => builder =>
    {
        builder.OpenComponent<AvisoSinBuzonCorreo>(0);
        builder.CloseComponent();
    };

    // El borrador no llegó (la carga falló): el kit pinta el error en lugar de los campos y deja «Enviar» deshabilitado con su motivo.
    private RenderFragment? SinBorradorPrioridad => _borradorPrioridad is null && !_cargandoBorradorPrioridad ? PintarErrorBorradorPrioridad : null;

    private void PintarErrorBorradorPrioridad(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "alerta-formulario");
        builder.AddAttribute(2, "role", "alert");
        builder.AddContent(3, _mensajeErrorPrioridad ?? ErroresTextos["ErrorBorradorPrioridad"].Value);
        builder.CloseElement();
    }

    private void FijarInstantaneaActualizarDocumento() => _instantaneaActualizarDocumento.Fijar(ValoresActualizarDocumento());

    private void CerrarFormulariosDescartando()
    {
        if (_modalActualizarDocumentoVisible) CerrarModalActualizarDocumento();
        _redactarVisible = false;
        if (_drawerPrioridadVisible) CerrarDrawerPrioridad();
        VaciarRespuesta();
        _macroSeleccionadaId = string.Empty;
        _adjuntosPendientes.Clear();
        _errorAdjuntos = null;
        _emailFallback = string.Empty;
        _composerNota?.Descartar();
        _notaAntesDeLaCarga = null;
        _notaFija?.Descartar();
        _borradorDeRecordatorio?.Olvidar();
        _cierreSinAcceso = null;
    }

    // ---- Nota fija del contacto y notas del equipo (E21) ----

    private NotaFijaContacto? _notaFija;

    private bool NotaFijaAMedias =>
        _notaFija is { TieneTextoSinGuardar: true } nota && nota.ConversacionId == _conversacionSeleccionadaId;

    private ConversacionDetalleDto? _detalleDelInterlocutor;
    private InterlocutorNotaFija.Interlocutor? _interlocutorNotaFija;

    private InterlocutorNotaFija.Interlocutor? InterlocutorNotaFijaActual
    {
        get
        {
            if (_detalle is null) return null;
            if (!ReferenceEquals(_detalleDelInterlocutor, _detalle))
            {
                // Recarga de la misma conversación (un mensaje nuevo, un envío) con la nota fija en edición o guardándose: el
                // interlocutor se mantiene hasta que termine. Si el último entrante es ahora de otro participante, cambiarlo
                // vaciaría la edición sin aviso; se recalcula en el primer render tras salir de la edición.
                if (_detalleDelInterlocutor?.Id == _detalle.Id && _notaFija?.EnEdicion == true) return _interlocutorNotaFija;

                _detalleDelInterlocutor = _detalle;
                _interlocutorNotaFija = InterlocutorNotaFija.De(_detalle);
            }

            return _interlocutorNotaFija;
        }
    }

    private Task<IReadOnlyDictionary<Guid, string>> ResolverNombresAutoresAsync(IReadOnlyCollection<Guid> ids) =>
        DirectorioUsuarios.ObtenerNombresVisiblesAsync(ids.ToList(), _ciclo.Token);

    /// <summary>
    /// Nota fija del contacto o notas del equipo que enseñar en el panel de contexto (revisión Codex r1 de la #2163, MEDIO 6):
    /// una conversación anclada a una Empresa, sin Cliente empresarial activo ni acciones pendientes, también las tiene.
    /// </summary>
    private bool HayNotasDeContexto =>
        _detalle is not null && (InterlocutorNotaFijaActual is not null || _notasInternas.Count > 0);

    /// <summary>
    /// El detalle en memoria es el de la conversación seleccionada (revisión Codex r3 de la #2163, MEDIO). Al pulsar otra
    /// conversación la selección cambia antes de esperar su detalle, y hasta que llega <c>_detalle</c> sigue siendo el de la
    /// anterior: su panel de contexto no se pinta, para que su nota fija no se edite ni se guarde bajo la selección nueva.
    /// Recargar la misma conversación (tras enviar, por ejemplo) no lo oculta: el Id no cambia.
    /// </summary>
    private bool DetalleEsDeLaSeleccion => _detalle is not null && _detalle.Id == _conversacionSeleccionadaId;

    /// <summary>
    /// El contexto en memoria (ficha, centros, selectores y acciones) es el de este detalle y su Cliente empresarial. Que el detalle
    /// sea el de la selección no basta: <c>CargarDetalleAsync</c> lo asigna antes de esperar el contexto nuevo, y durante esa espera
    /// la ficha y los selectores aún son los del Cliente empresarial anterior (revisión Codex r2 de la #2167, MEDIO 1). Hasta que la
    /// carga fija el par (conversación, Cliente) no se pinta nada del contexto.
    /// </summary>
    private bool ContextoEsDelDetalle => DetalleEsDeLaSeleccion && ContextoEs(_detalle!.Id, ClienteDelDetalle(_detalle));

    /// <summary>
    /// La nota fija de esta conversación se está editando o guardando. Si una recarga cambia el Cliente empresarial, el contexto
    /// deja de ser el del detalle hasta que la carga lo fija; mientras tanto el componente de la nota fija no puede desmontarse, o
    /// su borrador se perdería sin pasar por la confirmación de abandono (revisión Codex r3 de la #2167, MEDIO 1).
    /// </summary>
    private bool NotaFijaEnEdicionDelDetalle => DetalleEsDeLaSeleccion && NotaFijaEnEdicionDeLaConversacion(_detalle!.Id);

    /// <summary>
    /// Una carga falló y no hay hilo que mostrar con su contexto: se pinta el error con «Reintentar». Con la nota fija en edición el
    /// hilo se mantiene hasta que termina. La página y lo que conserva la nota interna lo deciden aquí, para que no se contradigan.
    /// </summary>
    private bool HiloRetiradoPorError =>
        _errorDetalle && (!DetalleEsDeLaSeleccion || (!ContextoEsDelDetalle && !NotaFijaEnEdicionDelDetalle));

    private bool NotaFijaEnEdicionDeLaConversacion(Guid conversacionId) =>
        _detalle?.Id == conversacionId && _detalleDelInterlocutor?.Id == conversacionId && _notaFija?.EnEdicion == true;

    /// <summary>Panel de contexto: el del detalle con su contexto vigente, o solo la nota fija en edición mientras ese contexto se recarga.</summary>
    private bool PanelContextoVisible =>
        ContextoEsDelDetalle
            ? _clienteActivo is not null || HayAccionesPendientes || HayNotasDeContexto
            : NotaFijaEnEdicionDelDetalle;

    // Macros y centros del compositor salen de ese mismo contexto: hasta que es el del detalle no se ofrecen los del hilo anterior.
    private IReadOnlyList<MacroListaDto> MacrosDelContexto => ContextoEsDelDetalle ? _macrosDisponibles : [];
    private IReadOnlyList<CentroSelectorDto> CentrosDelContexto => ContextoEsDelDetalle ? _centrosClienteActivo : [];

    /// <summary>
    /// Centro elegido en «Compartir formatos de centro» mientras siga entre los Centros del contexto vigente; si no, ninguno.
    /// «Pedir prioridad» solo se ofrece, prepara y envía sobre este Centro (revisión Codex r5 de la #2167, MEDIO 3).
    /// </summary>
    private Guid? CentroSeleccionadoVigente =>
        Guid.TryParse(_centroFormatosSeleccionado, out var id) && CentrosDelContexto.Any(c => c.Id == id) ? id : null;

    /// <summary>
    /// Lo que salió en un envío del composer, capturado antes de esperar: la apertura en la que se escribió, el texto, los
    /// adjuntos por identidad, el aviso de adjuntos que acompañaba a ese borrador y, en el fallback, la dirección.
    /// </summary>
    private sealed record BorradorEnviado(
        Vigencia Vigencia, string Texto, IReadOnlyList<AdjuntoParaEnviarDto> Adjuntos, string? ErrorAdjuntos, string? EmailFallback);

    /// <summary>El envío que espera al servidor (<c>_enviando</c> solo deja uno a la vez).</summary>
    private BorradorEnviado? _envioEnCurso;

    /// <summary>
    /// Tras un envío con éxito se vacía exactamente lo enviado, y solo en la apertura que lo envió (revisión Codex r6 de la #2167,
    /// MEDIO 2): el texto si no ha cambiado, cada adjunto enviado (por referencia: un archivo leído durante el envío es otra
    /// instancia aunque se llame igual), el aviso de adjuntos si sigue siendo el de entonces y la dirección del fallback si sigue
    /// siendo la usada. Lo añadido o cambiado mientras viajaba el envío se queda en el composer.
    /// </summary>
    private void LimpiarLoEnviado(BorradorEnviado enviado)
    {
        // Ya no está en vuelo: si la recarga posterior descubre la pérdida de acceso, lo enviado no cuenta como descartado.
        _envioEnCurso = null;

        // Si la conversación se cerró por falta de acceso mientras viajaba, lo enviado no puede quedar en el aviso como «sin enviar».
        if (_cierreSinAcceso is { } cierre && cierre.Apertura == enviado.Vigencia.Apertura) cierre.EnvioConfirmado(enviado.Texto);
        if (!MismaApertura(enviado.Vigencia)) return;

        if (_textoRespuesta == enviado.Texto)
        {
            // Lo siguiente que se escriba ya no sale de la sugerencia enviada (issue #2007), como al vaciar el redactor a mano.
            VaciarRespuesta();
            _respuestaConContenidoAutomatico = false;
            _macroSeleccionadaId = string.Empty;
        }
        _adjuntosPendientes.RemoveAll(a => enviado.Adjuntos.Any(e => ReferenceEquals(e, a)));
        if (enviado.ErrorAdjuntos is not null && _errorAdjuntos == enviado.ErrorAdjuntos) _errorAdjuntos = null;
        if (enviado.EmailFallback is not null && _emailFallback == enviado.EmailFallback) _emailFallback = string.Empty;
    }
}
