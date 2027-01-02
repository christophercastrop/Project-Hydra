using System.Globalization;
using System.Text.Json;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Configuracion.Commands.EliminarFiltroGuardado;
using CaeManager.Application.Configuracion.Commands.GuardarFiltro;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.EliminarDocumentos;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerEntidadesAsociadasDeDocumentos;
using CaeManager.Application.Documentos.Commands.RestaurarDocumento;
using CaeManager.Application.Documentos.Queries.DetectarCamposDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectosParaSelector;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerPlataformasEnUso;
using CaeManager.Application.Trabajadores.Commands.AsignarAliasTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using CaeManager.Web.Features.Documentos.Recursos;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using CaeManager.Infrastructure.Identity;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.QuickGrid;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Features.Documentos.Pages;

public partial class Documentos : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>Quien mira no alcanza nada en este Tenant (<see cref="CaeManager.Web.Features.IncorporacionCartera.Components.VacioSegunAlcance"/>):
    /// sin «+ Nuevo» en cabecera, para no duplicar lo que quizá ya existe fuera de su cartera.</summary>
    private bool _alcanceCero;
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }
    private bool _puedeEscribir;

    /// <summary>
    /// Plataforma y Reclamaciones (las dos vistas de gestión interna que siguen en esta pantalla, alcanzables por su Id de
    /// <c>?pestana=</c> sin barra) despachan Commands. La página en sí no restringe rol (Documentos
    /// también es la superficie de lectura del rol Cliente, ver NavMenu.razor),
    /// así que cada rama de contenido se protege aquí para que el rol Cliente (y Consulta, que tampoco
    /// escribe — ver AutorizacionEscrituraBehavior) no llegue ni a ver el
    /// formulario, aunque el Command ya lo rechazaría igual. Revisión IA y Plantillas son pantallas propias a las que redirige
    /// <see cref="RedireccionDePestanas"/>.
    /// </summary>
    private const string RolesDeGestionDocumental =
        $"{CaeManager.Infrastructure.Identity.Roles.Administrador},{CaeManager.Infrastructure.Identity.Roles.DireccionCae}," +
        $"{CaeManager.Infrastructure.Identity.Roles.CoordinadorCae},{CaeManager.Infrastructure.Identity.Roles.GestorCae}";

    /// <summary>
    /// Permite llegar aquí desde Alertas o Calendario con un documento
    /// concreto ya listo para gestionar (p. ej. "/documentos?documentoId=...")
    /// en vez de obligar a buscarlo manualmente en la lista.
    /// </summary>
    [SupplyParameterFromQuery] public Guid? DocumentoId { get; set; }

    /// <summary>
    /// Permite llegar aquí desde el Dashboard con el filtro de Estado ya
    /// aplicado (p. ej. la tarjeta KPI "Vigentes" enlaza a
    /// "/documentos?estado=Vigente").
    /// </summary>
    [SupplyParameterFromQuery] public string? Estado { get; set; }

    /// <summary>
    /// Permite llegar aquí desde Alertas con un documento "faltante" (P1-15
    /// de Project-Hydra-Negocio/MATURITY_REVIEW.md — Trabajador con Asignación activa
    /// a un Centro que exige un TipoDocumento obligatorio, sin ningún
    /// Documento de ese tipo): abre el drawer de creación con el propietario
    /// y el tipo ya elegidos, en vez de "gestionar" un Documento que todavía
    /// no existe (DocumentoId, arriba, siempre es null en este caso).
    /// </summary>
    [SupplyParameterFromQuery] public Guid? TrabajadorId { get; set; }

    /// <summary>Misma idea que <see cref="TrabajadorId"/> pero para un documento "faltante" de Ámbito Empresa (ver Detalle de la visita).</summary>
    [SupplyParameterFromQuery] public Guid? EmpresaIdFaltante { get; set; }

    [SupplyParameterFromQuery] public Guid? TipoDocumentoId { get; set; }

    [SupplyParameterFromQuery(Name = "q")] public string? TerminoBusquedaInicial { get; set; }

    /// <summary>Ámbito del filtro de la rejilla — mismo mecanismo que <see cref="Estado"/>, ver OnParametersSet.</summary>
    [SupplyParameterFromQuery] public string? Ambito { get; set; }

    /// <summary>
    /// Filtro «Tipo de documento» de la rejilla: el Id del tipo. No es <see cref="TipoDocumentoId"/>, que con
    /// <see cref="TrabajadorId"/> o <see cref="EmpresaIdFaltante"/> abre el alta de un documento que falta.
    /// </summary>
    [SupplyParameterFromQuery] public string? Tipo { get; set; }

    /// <summary>Filtro «Plataforma» de la rejilla: el Id de la plataforma CAE.</summary>
    [SupplyParameterFromQuery] public string? Plataforma { get; set; }

    /// <summary>Filtro «Estado en la plataforma» (P-1): el nombre de un <see cref="EstadoEnPlataformaFiltro"/>.</summary>
    [SupplyParameterFromQuery] public string? EstadoPlataforma { get; set; }

    /// <summary>
    /// Filtro «Vence en» (D-21): los días, un valor RELATIVO (<c>?VenceEn=30</c>), nunca una fecha. Solo valen los de
    /// <see cref="OpcionesVenceEn"/>; cualquier otro se descarta.
    /// </summary>
    [SupplyParameterFromQuery] public string? VenceEn { get; set; }

    /// <summary>
    /// Filtro «Pendiente de revisión IA» (<c>?PendienteRevisionIa=1</c>). Solo lo atiende quien accede a la pestaña
    /// Revisión IA (<see cref="RolesDeGestionDocumental"/>); con otro rol se ignora, aquí y en el servidor.
    /// </summary>
    [SupplyParameterFromQuery] public string? PendienteRevisionIa { get; set; }

    /// <summary>
    /// Agrupación de la lista (<c>?agrupar=plataforma</c>), como la lee <see cref="Agrupaciones"/>: ausente, sin agrupar;
    /// <c>ambito</c>, <c>plataforma</c>, <c>cliente</c> o <c>tipo</c>; <c>no</c> u otro valor, sin agrupar. Viaja en la URL para
    /// que forme parte de la vista recordada (D-19, 2026-11-13).
    /// </summary>
    [SupplyParameterFromQuery(Name = AgrupacionDeLista.Parametro)] public string? Agrupar { get; set; }

    // «Propietario» es el rótulo de Design para la entidad asociada al Documento, nunca el Tenant propietario.
    [SupplyParameterFromQuery] public string? Propietario { get; set; }

    /// <summary>Orden de columna de la rejilla (<c>?orden=vencimiento-desc</c>). Sin él, el de inicio: por severidad.</summary>
    [SupplyParameterFromQuery(Name = "orden")] public string? OrdenInicial { get; set; }

    /// <summary>
    /// El orden de columna viaja en la URL y forma parte de la vista. La rejilla nace sin ordenar: el
    /// orden de inicio lo pone la consulta (<see cref="ObtenerDocumentosQuery.OrdenPorSeveridad"/>).
    /// «entidad» y «ambito» son la misma columna, y «vencimiento» y «emision» también.
    /// </summary>
    private readonly OrdenDeRejilla _orden = new(
    [
        ("entidad", nameof(DocumentoListaDto.PropietarioNombre)),
        ("ambito", nameof(DocumentoListaDto.Ambito)),
        ("tipo", nameof(DocumentoListaDto.TipoDocumentoNombre)),
        ("vencimiento", nameof(DocumentoListaDto.FechaVencimiento)),
        ("emision", nameof(DocumentoListaDto.FechaEmision)),
        ("estado", nameof(DocumentoListaDto.Estado)),
    ]);

    /// <summary>El orden que llega (URL o vista recordada). Si cambia, la rejilla se remonta ya ordenada.</summary>
    private bool LeerOrden(string? valor)
    {
        if (!_orden.Leer(valor))
            return false;

        if (_orden.Propiedad is nameof(DocumentoListaDto.PropietarioNombre) or nameof(DocumentoListaDto.Ambito))
            _ordenEntidadAsociadaPorAmbito = _orden.Propiedad == nameof(DocumentoListaDto.Ambito);
        if (_orden.Propiedad is nameof(DocumentoListaDto.FechaVencimiento) or nameof(DocumentoListaDto.FechaEmision))
            _ordenVigenciaPorEmision = _orden.Propiedad == nameof(DocumentoListaDto.FechaEmision);
        return true;
    }

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosDocumentos> Textos { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private IServiceProvider Servicios { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;

    /// <summary>Estado 4a del mockup del selector: hay que elegir una empresa de la cartera antes de ver la lista.</summary>
    private bool _sinEmpresaSeleccionada;

    /// <summary>La empresa activa aún no se ha resuelto: se pinta una carga en vez de la lista.</summary>
    private bool _resolviendoEmpresa = true;

    /// <summary>El enlace profundo (query) ya se aplicó o se descartó; solo se aplica una vez, con la empresa resuelta.</summary>
    private bool _enlaceProfundoAplicado;

    /// <summary>Comando del palette "Crear documento" (P3-31): /documentos?accion=crear abre el formulario con permiso de escritura.</summary>
    [SupplyParameterFromQuery] public string? Accion { get; set; }

    /// <summary>Id de pestaña de un enlace antiguo o deep-link desde otras superficies: ya no hay barra, y cada Id va a su sustituto (<see cref="RedireccionDePestanas"/>).</summary>
    [SupplyParameterFromQuery] public string? Pestana { get; set; }

    /// <summary>
    /// Deep-link de la pestaña Plataforma a una acreditación concreta (P0-9b):
    /// «Corregir en {plataforma}» de Mi trabajo y /bandeja llega con
    /// <c>?pestana=plataforma&amp;acreditacionId=</c>, y la pestaña resalta su fila.
    /// </summary>
    [SupplyParameterFromQuery] public Guid? AcreditacionId { get; set; }

    private GridItemsProvider<DocumentoListaDto>? _proveedorElementos;

    /// <summary>Ids de <c>?pestana=</c> válidos (ya no hay tira de pestañas): lo demás cae en el listado.</summary>
    private static readonly string[] _idsDePestana =
        ["listado", "plataforma", "reclamaciones", "sugerencias", "revision-ia", "plantillas"];


    /// <summary>
    /// D-32: además de los ids canónicos, la URL acepta el nombre de la pestaña
    /// tal como se lee en pantalla (<c>plataformas</c>, <c>preventivo</c>,
    /// <c>estado</c>, <c>revision</c>), que es lo que se escribe a mano. Un
    /// valor desconocido devuelve null y la pestaña no cambia.
    /// </summary>
    public static string? IdDePestanaDeUrl(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return null;

        var v = valor.Trim().ToLowerInvariant();
        v = v switch
        {
            "estado" => "listado",
            "plataformas" => "plataforma",
            "preventivo" => "sugerencias",
            "revision" => "revision-ia",
            _ => v
        };
        return _idsDePestana.Contains(v) ? v : null;
    }

    /// <summary>
    /// Qué pinta la pantalla: <c>listado</c> (casi siempre), <c>plataforma</c> y <c>reclamaciones</c> (las dos vistas sin
    /// sustituto completo, alcanzables por su Id sin barra) o <c>redirigiendo</c> (a la espera de saber el rol para llevar al
    /// sustituto). Ver <see cref="RedireccionDePestanas"/>.
    /// </summary>
    private string _pestanaActiva = "listado";

    /// <summary>Quien gestiona documentos (<see cref="RolesDeGestionDocumental"/>); null hasta leer el rol.</summary>
    private bool? _gestionaDocumentos;

    /// <summary>La pantalla propia de Revisión IA (D-49): destino del Id de pestaña <c>revision-ia</c>.</summary>
    internal const string RutaRevisionIa = RedireccionDePestanas.RutaRevisionIa;

    /// <summary>
    /// Pasa el Id de <c>?pestana=</c> a la vista de esta pantalla y, si el sustituto es el propio listado, a sus filtros
    /// (<c>agrupar</c>, <c>venceEn</c>, <c>orden</c>) sin pisar los que la URL ya trae. No navega: lo hace
    /// <see cref="RedirigirPestanaSiProcede"/>.
    /// </summary>
    private PestanaResuelta AplicarPestanaDeLaUrl()
    {
        var resuelta = RedireccionDePestanas.Resolver(IdDePestanaDeUrl(Pestana), AcreditacionId is not null, _gestionaDocumentos);
        _pestanaActiva = resuelta.Vista switch
        {
            VistaDePestana.PlataformaDeAcreditacion => "plataforma",
            VistaDePestana.Reclamaciones => "reclamaciones",
            VistaDePestana.Redirigiendo => "redirigiendo",
            _ => "listado",
        };
        if (resuelta.Agrupar is not null && string.IsNullOrWhiteSpace(Agrupar))
            _agrupacion = AgrupacionDeLaUrl(resuelta.Agrupar);
        if (resuelta.VenceEn is not null && string.IsNullOrWhiteSpace(VenceEn))
            _venceEnFiltro = VenceEnValido(resuelta.VenceEn);
        if (resuelta.Orden is not null && string.IsNullOrWhiteSpace(OrdenInicial))
            LeerOrden(resuelta.Orden);
        return resuelta;
    }

    /// <summary>
    /// Los enlaces guardados y los deep links con «?pestana=» (menú, Alertas, Calendario, Comunicaciones, correos) siguen
    /// llegando: con el rol ya leído, quien tiene sustituto en otra pantalla se va a ella y, si el sustituto es este mismo
    /// listado, el parámetro se cambia por los filtros equivalentes. Quien no gestiona (Consulta, Usuario de Cliente) se queda
    /// en el listado, sin aviso de rol: la pantalla destino exigiría un rol de gestión y no debe toparse con un «acceso
    /// denegado». Devuelve true si se salió a otra pantalla.
    /// </summary>
    private bool RedirigirPestanaSiProcede()
    {
        if (string.IsNullOrWhiteSpace(Pestana) || _gestionaDocumentos is null)
        {
            return false;
        }

        var resuelta = AplicarPestanaDeLaUrl();
        if (resuelta.RutaExterna is { } ruta)
        {
            NavigationManager.NavigateTo(ruta, replace: true);
            return true;
        }

        if (resuelta.Vista == VistaDePestana.Listado)
        {
            var parametros = new Dictionary<string, string?> { [nameof(Pestana)] = null };
            if (resuelta.Agrupar is not null && string.IsNullOrWhiteSpace(Agrupar))
                parametros[AgrupacionDeLista.Parametro] = resuelta.Agrupar;
            if (resuelta.VenceEn is not null && string.IsNullOrWhiteSpace(VenceEn))
                parametros[nameof(VenceEn)] = resuelta.VenceEn;
            if (resuelta.Orden is not null && string.IsNullOrWhiteSpace(OrdenInicial))
                parametros["orden"] = resuelta.Orden;
            // La traducción del enlace antiguo (guardado, o una entrada en frío) la hace la página, no el usuario: la vista
            // recordada no la toma por un cambio suyo («agrupar por Plataforma CAE» o «Vence en 90 días» no se guardan, ni se
            // olvida lo recordado, por abrir un enlace a una pestaña de main). Los enlaces internos ya no pasan por aquí: van
            // directos al destino (RedireccionDePestanas.RutaPlataformaCae, RutaPreventivo). Se anuncia ANTES de navegar: con
            // circuito los avisos del enlace y del destino llegan después, y esta ruta puede pedir el mismo destino dos veces
            // (OnInitializedAsync y OnParametersSet antes de la vuelta del navegador).
            _vistaRecordada.AnunciarNavegacionDeLaPagina(NavigationManager.Uri, NavigationManager.DestinoDeFiltrosEnUrl(parametros));
            NavigationManager.ActualizarFiltrosEnUrl(parametros);
        }

        return false;
    }

    // --- Ciclo de vida y contexto en pantalla ---------------------------------------------------

    /// <summary>
    /// Se cancela al retirarse la página: las consultas en curso dejan de
    /// trabajar para nadie y ninguna respuesta tardía repinta un componente ya
    /// desechado. Mismo patrón que <c>Empresas.razor.cs</c>.
    ///
    /// <para>
    /// Su <c>Token</c> se lee SIEMPRE antes del primer <c>await</c> del método
    /// que lo usa. Leerlo después deja que un <see cref="Dispose"/> intermedio
    /// lo haya desechado, y la lectura lanzaría <see cref="ObjectDisposedException"/>
    /// en una continuación donde nadie la recoge.
    /// </para>
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    /// <summary>
    /// Número de la última carga de la lista. Cada carga captura el suyo ANTES
    /// del <c>await</c> y, al volver, solo escribe estado si sigue siendo la
    /// vigente: sin esto, la respuesta de un filtro ya abandonado pisaba el
    /// total, las filas y la selección de la pregunta que sí se está mirando.
    /// </summary>
    private int _cargaVigente;

    /// <summary>
    /// Qué documentos hay en pantalla: cambia al cambiar de pestaña o de
    /// cualquiera de los tres filtros. Lo que una modal, una selección o un
    /// formulario tuvieran preparado pertenecía al contexto anterior y deja de
    /// valer — las modales y la barra de lote se pintan FUERA del bloque de
    /// pestañas, así que sin esto sobreviven al cambio y se ejecutan sobre lo
    /// que ya no se ve.
    ///
    /// <para>
    /// Es un número, y no un booleano, porque también decide si el
    /// <c>finally</c> de una escritura puede apagar su bandera de «en curso»:
    /// la escritura anterior, al terminar, apagaría la bandera de la que
    /// empezó después y la reabriría a un segundo envío.
    /// </para>
    /// </summary>
    private int _contextoVigente;

    /// <summary>
    /// Firma del contexto tal y como se vio la última vez, para distinguir
    /// «los parámetros se volvieron a evaluar» de «cambió lo que hay en
    /// pantalla». <c>null</c> es la primera pasada, que no cierra nada: no hay
    /// nada anterior a lo que pudiera pertenecer lo abierto.
    /// </summary>
    private (string Filtros, string Busqueda)? _contextoEnPantalla;

    // ── La fila se refresca tras guardar en la vista rápida ─────────────────────────────────────
    // El panel vive en MainLayout y guarda sin pasar por esta página: avisa por
    // ContextWorkspaceService.OnEntidadGuardada. Se vuelve a pedir SOLO esa fila y se sustituye
    // en sitio (mismo criterio que Centros.RefrescarCentroAsync): filtros, orden, página,
    // selección, fila enfocada y desplazamiento no se tocan, y la fila permanece aunque el
    // cambio la saque del filtro activo, hasta la siguiente carga. Los recuentos de la franja
    // tampoco se recalculan hasta entonces. Excepción (P-1): agrupada por Plataforma CAE o por
    // Cliente empresarial se recarga la lista entera, porque grupos, estados en la plataforma y
    // recuentos de cabecera solo los trae la consulta de página (ver RefrescarFilaAsync).

    /// <summary>
    /// La siguiente petición de QuickGrid se sirve de <see cref="_elementosPagina"/> sin consultar:
    /// QuickGrid solo repinta sus filas cuando su proveedor le entrega una página, y una carga
    /// de verdad limpiaría la selección y la fila enfocada. El total no cambia, así que no hay
    /// segunda petición (ver RecargarAsync).
    /// </summary>
    private bool _servirPaginaEnMemoria;

    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo == EntidadWorkspace.Documento)
            _ = InvokeAsync(() => RefrescarFilaAsync(id));
    }

    private async Task RefrescarFilaAsync(Guid id)
    {
        // Con una carga en vuelo no se sustituye nada: la sustitución caería sobre una página que
        // está a punto de cambiar. Hueco conocido: si esa carga leyó antes de que el guardado
        // fuera firme, la fila conserva el dato anterior hasta la siguiente carga.
        var enAvisos = _avisosEspecificos.Any(a => a.Id == id);
        if (_desechado || _grid is null || _cargando || _pestanaActiva != "listado"
            || (!enAvisos && !_elementosPagina.Any(e => e.Id == id)))
            return;

        // Agrupada por vínculo, cada fila lleva el estado de su acreditación en esa Plataforma CAE o Cliente empresarial y
        // la cabecera, los recuentos del servidor. Guardar en la vista rápida puede cambiarlos (una versión nueva devuelve
        // las acreditaciones a «Pendiente de subir»), y la consulta por Id no trae el grupo: conservar el de la fila
        // arrastraría el estado viejo y «Anotar vigencia (N)» contaría acreditaciones que ya no están «Sin vigencia».
        // Se recarga la lista entera, que trae grupos, estados y recuentos frescos (y limpia la selección, como toda carga).
        // Al cambiar la fecha de un específico puede aparecer o desaparecer su aviso, incluso desde otra página.
        if (AgrupadaPorVinculo || enAvisos || _elementosPagina.Any(e => e.Id == id && e.EsEspecifico))
        {
            try
            {
                await RecargarAsync();
            }
            catch (Exception)
            {
                // Igual que abajo: el guardado ya es firme y el aviso se atiende sin esperar; un fallo al recargar no se
                // enseña aquí (el proveedor ya pinta su propio error de carga) y la lista queda como estaba.
            }
            return;
        }

        var carga = _cargaVigente;
        try
        {
            var resultado = await Mediator.Send(new ObtenerDocumentosQuery(TrabajadorId: null, Ambito: null, Busqueda: null, DocumentoId: id, ConDestinosEnCentros: true), _ciclo.Token);
            var indice = _elementosPagina.FindIndex(e => e.Id == id);
            if (_desechado || _grid is null || _cargando || carga != _cargaVigente || indice < 0
                || resultado.Elementos.FirstOrDefault() is not { } actualizada)
                return;

            // La relectura por Id no pide «Pendiente de revisión IA»: la fila conserva la confianza con la que se cargó la página
            // (con el filtro aplicado) en vez de quedarse sin ella hasta la siguiente carga.
            _elementosPagina[indice] = actualizada with { ConfianzaRevisionIa = _elementosPagina[indice].ConfianzaRevisionIa };
            _servirPaginaEnMemoria = true;
            await _grid.RefreshDataAsync();
            if (!_desechado && carga == _cargaVigente) StateHasChanged();
        }
        catch (Exception)
        {
            // El guardado ya es firme: que falle la relectura no es un error que enseñar. La
            // fila conserva el dato anterior hasta la siguiente carga, como antes de este aviso.
        }
        finally
        {
            _servirPaginaEnMemoria = false;
        }
    }

    public void Dispose()
    {
        if (_desechado)
            return;

        _desechado = true;
        WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    /// <summary>La respuesta es de la pregunta vigente y la página sigue viva.</summary>
    private bool EsVigente(int carga) => !_desechado && carga == _cargaVigente;

    /// <summary>Lo preparado sigue perteneciendo a lo que hay en pantalla.</summary>
    private bool ContextoSigueSiendo(int contexto) => !_desechado && contexto == _contextoVigente;

    /// <summary>
    /// Cambió lo que hay en pantalla: se cierran los formularios y
    /// se tira lo que tuviera preparado. No basta con cerrar la modal — hay que
    /// soltar además el objetivo que guardaba, o volver a abrirla mostraría el
    /// documento de antes.
    /// </summary>
    private void CambiarContextoDocumental()
    {
        _contextoVigente++;

        _confirmarEliminarLoteVisible = false;
        _reclamacionVisible = false;
        _lotesReclamacion = null;
        _reclamacionEnviada = false;
        _preparandoReclamacion = false;
        _seleccionados.Clear();
        _documentosAbiertos.Clear();
        _destinosCompletos.Clear();

        _mostrarGuardarFiltro = false;
        _nombreFiltroNuevo = string.Empty;
        _mensajeErrorFiltro = null;

        // Las banderas de «en curso» se reinician porque pertenecían a lo
        // anterior: dejarlas encendidas bloquearía para siempre el botón del
        // contexto nuevo. Su contrapartida está en cada finally, que solo
        // apaga la suya si el contexto sigue siendo el que la encendió.
        _eliminandoLote = false;
        _guardandoFiltro = false;
    }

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
    private List<DocumentoListaDto> _elementosPagina = [];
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

    /// <summary>
    /// Contrato persistido de los filtros guardados (<c>ValoresJson</c>): los guardados antes de cada campo opcional no lo
    /// traen y siguen cargando (el campo queda en <c>null</c>). «Estado en la plataforma» entró en D-19 (2026-11-13).
    /// «Vence en» (<c>VenceEnDias</c>, D-21) se guarda como número de días, nunca como fecha: aplicarlo mañana es «30 días
    /// desde mañana». <c>RevisionIa</c> es «Pendiente de revisión IA».
    /// </summary>
    private record FiltrosDocumentosJson(string? Busqueda, string? Ambito, string? Estado, string? Tipo = null, string? Plataforma = null, string? Propietario = null, string? EstadoPlataforma = null, string? Agrupar = null, int? VenceEnDias = null, bool? RevisionIa = null);

    private DrawerGestionDocumento _drawerGestion = default!;
    private PlataformaTab? _plataformaTab;

    private bool _visorVisible;
    private Guid _visorDocumentoId;
    private string _visorTitulo = string.Empty;

    /// <summary>
    /// «Ver PDF» de la columna Archivo. Solo se pinta con <c>ArchivoUrl</c> presente, así que aquí
    /// siempre hay algo que mostrar; el visor es el mismo de Visitas y se monta solo mientras está abierto.
    /// </summary>
    private void AbrirVisor(DocumentoListaDto documento)
    {
        _visorDocumentoId = documento.Id;
        _visorTitulo = $"{documento.NombreEnPantalla} — {documento.PropietarioNombre}";
        _visorVisible = true;
    }

    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;

        // Antes del primer await: la rejilla puede montarse y pedir la lista en cualquier render intermedio.
        SincronizarCamposConLaUrl();

        if (EstadoAutenticacion is not null)
        {
            var usuario = (await EstadoAutenticacion).User;
            if (_desechado) return;
            _puedeEscribir = Roles.ConEscrituraCsv.Split(',').Any(usuario.IsInRole);
            _gestionaDocumentos = RolesDeGestionDocumental.Split(',').Any(usuario.IsInRole);
            if (RedirigirPestanaSiProcede())
            {
                return;
            }
        }
        else
        {
            _gestionaDocumentos = false;
            AplicarPestanaDeLaUrl();
        }

        if (EstadoAutenticacion is not null)
        {
            // «Pendiente de revisión IA» se ofrece por el rol EFECTIVO, la misma fuente con la que el handler decide si lo aplica
            // (ColaRevisionIa.AccedeElRol): no por el claim, que bajo una Sesión Privilegiada lleva el rol del Tenant de plataforma. Así
            // ni la pastilla, ni el chip, ni «Guardar filtro», ni «Exportar esta vista», ni la vista recordada llevan el filtro mientras
            // la primera carga está en vuelo. Por la puerta de acceso a datos: dentro de un Workspace operativo derivado el rol efectivo
            // se resuelve contra la cartera (consulta al DbContext) y la página se inicializa en paralelo con el layout (ver
            // SubidaMasiva). Sin servicio de usuario, falla cerrado.
            var usuarioActual = Servicios.GetService<ICurrentUserService>();
            var rolEfectivo = usuarioActual is null
                ? null
                : await PuertaAccesoDatos.EjecutarAsync(() => usuarioActual.ObtenerRolEfectivoAsync());
            if (_desechado) return;
            _puedeGestionarDocumentos = ColaRevisionIa.AccedeElRol(rolEfectivo);
        }
        _rolEfectivoLeido = true;
        DescartarRevisionIaSinAcceso();

        // Delegado estable — ver Clientes.razor.cs (bucle de recargas de QuickGrid).
        _proveedorElementos = ProveerElementosAsync;

        var token = _ciclo.Token;

        // Hasta resolver la empresa activa no se monta la lista ni sus acciones: con la consulta en
        // vuelo el render saldría con «hay empresa» y lanzaría la carga (y la exportación) del origen.
        try
        {
            var contexto = await ContextoEmpresaActiva.ResolverAsync(Mediator, TenantActual, token);
            _sinEmpresaSeleccionada = contexto.SinSeleccion;
        }
        finally
        {
            _resolviendoEmpresa = false;
        }

        // La página se retiró mientras se resolvía la empresa: nada más que pedir.
        if (_desechado)
            return;

        // Sin empresa elegida no se piden los datos de la organización de origen.
        if (_sinEmpresaSeleccionada)
            return;

        _filtrosGuardados = await Mediator.Send(new ObtenerFiltrosGuardadosQuery(PantallasConFiltrosGuardados.Documentos), token);
        await CargarOpcionesDeFiltroAsync(token);
    }

    /// <summary>
    /// Opciones de los filtros «Tipo de documento» y «Plataforma». Si una falla, ese filtro se queda sin opciones
    /// y el listado sigue: la rejilla no depende de ellas.
    /// </summary>
    private async Task CargarOpcionesDeFiltroAsync(CancellationToken token)
    {
        try
        {
            var tipos = await Mediator.Send(new ObtenerTiposDocumentoQuery(), token);
            _opcionesTipo = tipos.OrderBy(t => t.Nombre, StringComparer.CurrentCultureIgnoreCase)
                .Select(t => new OpcionEstado(t.Id.ToString(), t.Nombre)).ToList();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning("No se pudieron cargar las opciones del filtro «Tipo de documento» del listado de documentos. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _opcionesTipo = [];
        }

        try
        {
            var plataformas = await Mediator.Send(new ObtenerPlataformasEnUsoQuery(), token);
            _opcionesPlataforma = plataformas.Select(p => new OpcionEstado(p.Id.ToString(), p.Nombre)).ToList();
            _codigoDePlataformaPorId = plataformas.Where(p => !string.IsNullOrWhiteSpace(p.Codigo))
                .ToDictionary(p => p.Id.ToString(), p => p.Codigo!);
            _codigoDePlataformaPorNombre = plataformas.Where(p => !string.IsNullOrWhiteSpace(p.Codigo))
                .GroupBy(p => p.Nombre, StringComparer.CurrentCultureIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Codigo!, StringComparer.CurrentCultureIgnoreCase);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning("No se pudieron cargar las opciones del filtro «Plataforma» del listado de documentos. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _opcionesPlataforma = [];
            _codigoDePlataformaPorId = new Dictionary<string, string>();
            _codigoDePlataformaPorNombre = new Dictionary<string, string>();
        }
    }

    /// <summary>
    /// _drawerGestion (@ref) todavía no está asignado durante OnInitializedAsync
    /// — Blazor lo rellena tras el primer render del árbol de componentes. La
    /// apertura automática por query string (deep-link desde Alertas/Calendario/
    /// Dashboard/palette) tiene que esperar a este punto.
    /// </summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_desechado) return;
        var grid = _grid;

        // La opción cambia SortBy; ordenar tras el render garantiza que QuickGrid lee la propiedad nueva.
        // Esto precede a la guarda del enlace profundo, que se aplica una sola vez.
        if (_columnaOrdenPendiente is { } pendiente && grid is not null && _pestanaActiva == "listado"
            && !_resolviendoEmpresa && !_sinEmpresaSeleccionada)
        {
            var columna = pendiente == ColumnaOrdenListado.EntidadAsociada ? _columnaEntidadAsociada : _columnaVigencia;
            if (columna is not null)
            {
                _columnaOrdenPendiente = null;
                await grid.SortByColumnAsync(columna, _sentidoOrdenPendiente);
                if (_desechado || !ReferenceEquals(grid, _grid) || _pestanaActiva != "listado") return;
                await grid.HideColumnOptionsAsync();
            }
        }
        // El enlace profundo espera a que la empresa esté resuelta: con el 4a activo no se abre nada
        // (el drawer escribiría en el Tenant de origen), y mientras se resuelve tampoco.
        if (_enlaceProfundoAplicado || _resolviendoEmpresa) return;
        _enlaceProfundoAplicado = true;
        if (_sinEmpresaSeleccionada) return;

        if (DocumentoId is not null)
            await _drawerGestion.AbrirEditarAsync(DocumentoId.Value);
        // Todo lo que sigue es un alta: sin escritura no hay formulario que se pueda guardar.
        else if (!await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion))
            return;
        else if (TrabajadorId is not null && TipoDocumentoId is not null)
            await _drawerGestion.AbrirCrearParaFaltanteAsync(TrabajadorId.Value, TipoDocumentoId.Value);
        else if (EmpresaIdFaltante is not null && TipoDocumentoId is not null)
            await _drawerGestion.AbrirCrearParaFaltanteEmpresaAsync(EmpresaIdFaltante.Value, TipoDocumentoId.Value);
        else if (Accion == "crear")
            await _drawerGestion.AbrirCrearAsync();
        else
            return;

        StateHasChanged();
    }

    /// <summary>
    /// D-32: el cajón abierto por enlace profundo dejaba <c>?documentoId=…</c> en
    /// la URL tras cerrarlo, y recargar lo reabría. Al cerrar (o guardar) se
    /// quitan los parámetros que lo abrieron; solo si estaban, para no navegar en vano.
    /// </summary>
    private void LimpiarEnlaceProfundoDeUrl()
    {
        if (DocumentoId is null && TrabajadorId is null && EmpresaIdFaltante is null && TipoDocumentoId is null && Accion is null)
            return;

        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["documentoId"] = null,
            ["trabajadorId"] = null,
            ["empresaIdFaltante"] = null,
            ["tipoDocumentoId"] = null,
            ["accion"] = null,
        });
    }

    private async Task ManejarDocumentoGuardadoAsync()
    {
        LimpiarEnlaceProfundoDeUrl();

        // La versión corregida devuelve las acreditaciones del Documento a
        // Pendiente de subir: la pestaña Plataforma tiene que enseñarlo ya,
        // no la fila Rechazada que había antes de guardar. La rejilla del
        // listado no está montada en esa pestaña (su @ref sería la de una
        // QuickGrid ya desmontada) y se recarga sola al volver a ella.
        if (_pestanaActiva == "plataforma" && _plataformaTab is not null)
            await _plataformaTab.RecargarAsync();
        else
            await RecargarAsync();
    }

    /// <summary>
    /// «Subir versión corregida» de una acreditación Rechazada: el mismo drawer que
    /// «Renovar» del listado, que guarda con <c>RenovarDocumentoCommand</c>.
    /// </summary>
    private Task AbrirVersionCorregidaAsync(Guid documentoId) => _drawerGestion.AbrirEditarAsync(documentoId);

    /// <summary>
    /// Se re-ejecuta en cada navegación dentro de la propia página (recargar,
    /// compartir la URL, volver atrás) — no solo en el primer render — para
    /// que la URL sea la fuente de verdad de los filtros de la rejilla,
    /// no solo su semilla inicial (P1-18 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
    /// </summary>
    protected override void OnParametersSet()
    {
        SincronizarCamposConLaUrl();
        if (RedirigirPestanaSiProcede())
        {
            return;
        }

        // Los filtros son la fuente de verdad de QUÉ hay en pantalla, y viajan
        // por la URL: cambiarlos desde el selector, desde otra pantalla o
        // volviendo atrás pasa siempre por aquí. Si el conjunto cambió, lo que
        // una modal tuviera preparado ya no es de esta pantalla. Va ANTES de
        // "accion=guardar-filtro", que abre su modal a propósito.
        //
        // El separador no es decorativo: concatenando a pelo, mover una letra
        // de un filtro al siguiente daría la misma firma y el cambio pasaría
        // por no-cambio.
        DescartarRevisionIaSinAcceso();
        var filtros = string.Join('\n', _pestanaActiva, _ambitoFiltro, _estadoFiltro, _tipoFiltro, _plataformaFiltro,
            _propietarioFiltro, _estadoPlataformaFiltro, _venceEnFiltro, RevisionIaActiva, ClaveDeAgrupacion);
        var anterior = _contextoEnPantalla;
        _contextoEnPantalla = (filtros, _busqueda);
        if (anterior is { } previo && previo != (filtros, _busqueda))
        {
            // La búsqueda puede llegar con retraso, después de abrir el menú de orden.
            // Las opciones de la columna no dependen de los documentos encontrados.
            if (previo.Filtros != filtros) _opcionesOrdenVisible = null;
            CambiarContextoDocumental();
        }

        // A diferencia de "accion=crear" (OnAfterRenderAsync, solo primer
        // render: siempre llega desde otra página), "guardar-filtro" tiene
        // que funcionar estando YA en /documentos — el propio Command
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

    /// <summary>
    /// Pasa de la URL a los campos los filtros, el orden y la pestaña. Se llama también al empezar
    /// <see cref="OnInitializedAsync"/>: ComponentBase no corre OnParametersSet hasta que éste termina, y
    /// <c>_resolviendoEmpresa</c> ya está en false mientras espera sus consultas (filtros guardados, opciones de
    /// filtro). Con ese render intermedio la rejilla se monta y su proveedor pide la lista con los campos aún
    /// vacíos: el listado entero con <c>?q=…</c> en la URL (misma carrera que Vehículos, #1621).
    /// </summary>
    private void SincronizarCamposConLaUrl()
    {
        _estadoFiltro = EstadosValidos(Estado);
        _busqueda = TerminoBusquedaInicial ?? string.Empty;
        _ambitoFiltro = Ambito ?? string.Empty;
        _tipoFiltro = IdValido(Tipo);
        _plataformaFiltro = IdValido(Plataforma);
        _estadoPlataformaFiltro = EstadoPlataformaValido(EstadoPlataforma);
        _venceEnFiltro = VenceEnValido(VenceEn);
        _revisionIaFiltro = RevisionIaValida(PendienteRevisionIa);
        _propietarioFiltro = IdValido(Propietario);
        LeerOrden(OrdenInicial);
        _agrupacion = AgrupacionDeLaUrl(Agrupar);

        // Deep-link de pestaña: lo usa el timeline de Comunicaciones para llevar
        // desde el evento de reclamación enviada a su pestaña. Se ignora un
        // valor que no exista en vez de dejar la página en blanco.
        // Sin «?pestana=» la URL pide el listado, que es lo que «Estado» (la barra de las pantallas hermanas) y el menú lateral
        // enlaza: desde cualquier otra pestaña de esta misma instancia, ese enlace solo quita el parámetro.
        AplicarPestanaDeLaUrl();
    }

    private readonly PaginationState _paginacion = new() { ItemsPerPage = 20 };

    // H2 (Project-Hydra-Negocio/tecnico/docs/ux-audit/02-clientes.md): paginador único en español, ver Clientes.razor.cs.
    /// <summary>Filas que se piden por página: agrupada, todas las filtradas, para que el tamaño de página no corte los grupos.</summary>
    private int TamanoPedido => AgrupacionDeLista.TamanoPedido(Agrupada, _paginacion.ItemsPerPage);

    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_totalElementos / (double)TamanoPedido));

    /// <summary>
    /// Agrupada, la consulta trae como mucho <see cref="AgrupacionDeLista.TamanoPaginaAgrupada"/> Documentos y la vista no
    /// pagina: si el universo filtrado tiene más, el resto no se ve y hay que decirlo.
    /// </summary>
    private bool AgrupadaSuperaElTope => Agrupada && _totalElementos > AgrupacionDeLista.TamanoPaginaAgrupada;

    /// <summary>Pie de la vista agrupada con resultados: sin paginar (con cero resultados queda el pie de maqueta de siempre).</summary>
    private bool PieAgrupado => Agrupada && _totalElementos > 0;

    private static readonly IReadOnlyList<int> TamanosDePagina = [20, 50, 100];
    private static readonly IReadOnlyList<int> SinTamanosDePagina = [];

    /// <summary>Pie de la vista agrupada: filas y Documentos cargados (por vínculo, un Documento puede salir en varias filas).</summary>
    private string TextoPieAgrupado => _agrupacion switch
    {
        AgrupacionListado.PlataformaCae or AgrupacionListado.ClienteEmpresarial =>
            Textos["PieAgrupadoFilas", _elementosPagina.Count, _elementosPagina.Select(d => d.Id).Distinct().Count()].Value,
        AgrupacionListado.TipoDocumento =>
            Textos["PieAgrupadoTipos", _elementosPagina.Count, _elementosPagina.Select(ClaveDeTipo).Distinct().Count()].Value,
        _ => Textos["PieAgrupadoDocumentos", _elementosPagina.Count].Value,
    };

    /// <summary>Los grupos abiertos de la vista: todos nacen plegados y se recuerdan hasta recargar.</summary>
    private readonly GruposAbiertos _gruposAbiertos = new();

    /// <summary>Fila en rojo: lo que falta o vence (el tinte de peligro de la fila).</summary>
    private static bool EsFilaRoja(DocumentoListaDto item) => item.Estado is EstadoDocumento.Faltante or EstadoDocumento.Vencido;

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

    private QuickGrid<DocumentoListaDto>? _grid;
    private TemplateColumn<DocumentoListaDto>? _columnaEntidadAsociada;
    private TemplateColumn<DocumentoListaDto>? _columnaVigencia;
    private bool _ordenEntidadAsociadaPorAmbito;
    private bool _ordenVigenciaPorEmision;
    private ColumnBase<DocumentoListaDto>? _ultimaColumnaOrden;
    private bool _ultimoOrdenAscendente = true;
    private enum ColumnaOrdenListado { EntidadAsociada, Vigencia }
    private ColumnaOrdenListado? _columnaOrdenPendiente;
    private ColumnaOrdenListado? _opcionesOrdenVisible;
    private void CerrarOrdenConTecla(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e)
    {
        if (e.Key == "Escape") _opcionesOrdenVisible = null;
    }
    private SortDirection _sentidoOrdenPendiente = SortDirection.Ascending;
    private static readonly GridSort<DocumentoListaDto> OrdenEntidadAsociadaListado = GridSort<DocumentoListaDto>.ByAscending(d => d.PropietarioNombre);
    private static readonly GridSort<DocumentoListaDto> OrdenAmbitoListado = GridSort<DocumentoListaDto>.ByAscending(d => d.Ambito);
    private static readonly GridSort<DocumentoListaDto> OrdenEmisionListado = GridSort<DocumentoListaDto>.ByAscending(d => d.FechaEmision);
    private static readonly GridSort<DocumentoListaDto> OrdenVencimientoListado = GridSort<DocumentoListaDto>.ByAscending(d => d.FechaVencimiento);

    private void CambiarCampoOrdenEntidadAsociada(bool porAmbito)
    {
        _opcionesOrdenVisible = null;
        _ordenEntidadAsociadaPorAmbito = porAmbito;
        ProgramarOrdenListado(ColumnaOrdenListado.EntidadAsociada, _columnaEntidadAsociada);
    }

    private void CambiarCampoOrdenVigencia(bool porEmision)
    {
        _opcionesOrdenVisible = null;
        _ordenVigenciaPorEmision = porEmision;
        ProgramarOrdenListado(ColumnaOrdenListado.Vigencia, _columnaVigencia);
    }

    private void ProgramarOrdenListado(ColumnaOrdenListado columna, ColumnBase<DocumentoListaDto>? referencia)
    {
        // Conserva el sentido elegido cuando cambia el campo de la columna que ya ordena.
        _sentidoOrdenPendiente = ReferenceEquals(_ultimaColumnaOrden, referencia) && !_ultimoOrdenAscendente
            ? SortDirection.Descending : SortDirection.Ascending;
        _columnaOrdenPendiente = columna;
    }

    private IReadOnlyList<OpcionEstado> OpcionesAmbitoListado =>
    [
        new(nameof(AmbitoAplicacion.Trabajador), Textos["ListaAmbitoTrabajador"].Value),
        new(nameof(AmbitoAplicacion.Cliente), Textos["ListaAmbitoClienteEmpresarial"].Value),
        new(nameof(AmbitoAplicacion.Empresa), Textos["ListaAmbitoEmpresa"].Value),
        new(nameof(AmbitoAplicacion.Vehiculo), Textos["ListaAmbitoVehiculo"].Value),
        new(nameof(AmbitoAplicacion.Proyecto), Textos["ListaAmbitoProyecto"].Value),
    ];

    /// <summary>
    /// La selección de estados que llega de fuera (la URL, un filtro guardado) reducida a nombres de
    /// <see cref="EstadoDocumento"/>; lo demás se descarta. Cadena vacía si no queda ninguno.
    /// </summary>
    private static string EstadosValidos(string? seleccion) =>
        SeleccionEstados.Unir(SeleccionEstados.Separar<EstadoDocumento>(seleccion).Select(e => e.ToString())) ?? string.Empty;

    private string EtiquetaAmbitoListado(AmbitoAplicacion ambito) =>
        EtiquetaAmbitoListado(ambito.ToString());

    /// <summary>La clave de grupo del listado «Por Ámbito» es el nombre del <see cref="AmbitoAplicacion"/>.</summary>
    private string EtiquetaAmbitoListado(string claveAmbito) =>
        OpcionesAmbitoListado.FirstOrDefault(o => o.Valor == claveAmbito)?.Texto ?? claveAmbito;

    private string _busqueda = string.Empty;

    /// <summary>
    /// La agrupación elegida: ninguna, por Ámbito (grupos que nacen plegados) o, desde P-1, por Plataforma CAE o por
    /// Cliente empresarial (grupos que nacen abiertos salvo el de «Sin …»; su clave viaja en cada fila,
    /// <see cref="DocumentoListaDto.Grupo"/>, y su cabecera en <see cref="_resumenPorGrupo"/>).
    /// </summary>
    private AgrupacionListado _agrupacion = AgrupacionListado.Ninguna;

    /// <summary>
    /// «Por tipo de documento» (D-54, 2026-11-13) se agrupa en la página con las filas ya cargadas: agrupada pide todas las
    /// filtradas (<see cref="AgrupacionDeLista.TamanoPaginaAgrupada"/>), una fila por Documento, y el tipo viaja en cada
    /// fila (<see cref="DocumentoListaDto.TipoDocumentoId"/>). No necesita agrupación en la consulta.
    /// </summary>
    private enum AgrupacionListado { Ninguna, Ambito, PlataformaCae, ClienteEmpresarial, TipoDocumento }

    private const string AgruparPorAmbitoClave = "ambito";
    private const string AgruparPorPlataformaClave = "plataforma";
    private const string AgruparPorClienteClave = "cliente";
    private const string AgruparPorTipoClave = "tipo";

    /// <summary>La pantalla nace sin agrupar; la clave de cada agrupación es la que viaja en <c>?agrupar=</c>.</summary>
    private static readonly AgrupacionDeLista Agrupaciones = new(null,
        AgruparPorAmbitoClave, AgruparPorPlataformaClave, AgruparPorClienteClave, AgruparPorTipoClave);

    /// <summary>Única lectura del valor de <c>agrupar</c>, venga de la URL o de la vista recordada o guardada.</summary>
    private static AgrupacionListado AgrupacionDeLaUrl(string? valor) => Agrupaciones.Leer(valor) switch
    {
        AgruparPorAmbitoClave => AgrupacionListado.Ambito,
        AgruparPorPlataformaClave => AgrupacionListado.PlataformaCae,
        AgruparPorClienteClave => AgrupacionListado.ClienteEmpresarial,
        AgruparPorTipoClave => AgrupacionListado.TipoDocumento,
        _ => AgrupacionListado.Ninguna,
    };

    /// <summary>La agrupación vigente como clave de <see cref="AgrupacionDeLista"/>: <c>null</c> es «sin agrupar».</summary>
    private string? ClaveDeAgrupacion => _agrupacion switch
    {
        AgrupacionListado.Ambito => AgruparPorAmbitoClave,
        AgrupacionListado.PlataformaCae => AgruparPorPlataformaClave,
        AgrupacionListado.ClienteEmpresarial => AgruparPorClienteClave,
        AgrupacionListado.TipoDocumento => AgruparPorTipoClave,
        _ => null,
    };

    private bool _agruparPorAmbito => _agrupacion == AgrupacionListado.Ambito;
    private bool Agrupada => _agrupacion != AgrupacionListado.Ninguna;
    private bool AgrupadaPorVinculo => _agrupacion is AgrupacionListado.PlataformaCae or AgrupacionListado.ClienteEmpresarial;
    private bool AgrupadaPorPlataforma => _agrupacion == AgrupacionListado.PlataformaCae;
    private bool AgrupadaPorTipo => _agrupacion == AgrupacionListado.TipoDocumento;
    private bool AgrupadaPorCliente => _agrupacion == AgrupacionListado.ClienteEmpresarial;

    /// <summary>
    /// La columna de expandir los destinos por Centro. Los artboards de agrupar por Plataforma CAE, por Cliente empresarial y
    /// por tipo no la dibujan (la tabla arranca en Propietario o Documento), así que ahí no hay columna chevron; sin agrupar y
    /// por Ámbito sigue como en Main.
    /// </summary>
    private bool MostrarDestinos => HayDestinos && !AgrupadaPorPlataforma && !AgrupadaPorTipo && !AgrupadaPorCliente;

    /// <summary>
    /// Anchos del <c>colgroup</c> de los artboards, sin la columna de selección: por Plataforma CAE Propietario, Nombre en la
    /// plataforma, Cliente empresarial, Vence, Estado documental y Estado en la plataforma (14/23/13/10/12/15 %) y 232 px de
    /// acciones; por tipo Propietario, Plataformas CAE, Vence y Estado documental (24/30/13/14 %) y 190 px; por Cliente Documento,
    /// Propietario, Vence y Estado documental (30/30/13/14 %) y 232 px, no los 190 px del artboard: la fila conserva el icono 360
    /// del tipo, que el dibujo no pinta, y con 190 px las acciones se saldrían de la celda.
    /// </summary>
    private string[] AnchosColumnasAgrupadas
    {
        get
        {
            string[] anchos = _agrupacion switch
            {
                AgrupacionListado.PlataformaCae => ["14%", "23%", "13%", "10%", "12%", "15%", "232px"],
                AgrupacionListado.TipoDocumento => ["24%", "30%", "13%", "14%", "190px"],
                AgrupacionListado.ClienteEmpresarial => ["30%", "30%", "13%", "14%", "232px"],
                _ => [],
            };

            // Con «Pendiente de revisión IA» la columna «Revisión IA» va antes de las acciones: barra de 72 px, separación y «Confianza 100 %»
            // en una línea (el artboard no la limita: la deja a su contenido); 190 px para que no se corte, y el resto de anchos no se tocan.
            return ColumnaRevisionIa && anchos.Length > 0 ? [.. anchos[..^1], AnchoColumnaRevisionIa, anchos[^1]] : anchos;
        }
    }

    private const string AnchoColumnaRevisionIa = "190px";

    /// <summary>
    /// La vista sin agrupar (o por Ámbito) con la columna «Revisión IA»: sin <c>colgroup</c>, la tabla de layout fijo reparte el ancho a
    /// partes iguales (173 px por columna a 1440 px) y «Estado documental» (144 px de texto) se cortaba con «…» en su caja de 141 px.
    /// Las dos columnas que cambian llevan ancho propio en el CSS (190 px «Revisión IA», 184 px «Estado documental»); las demás se reparten
    /// el resto. Las agrupaciones ya fijan sus anchos en el <c>colgroup</c> (<see cref="AnchosColumnasAgrupadas"/>), y la vista sin el
    /// filtro no cambia.
    /// </summary>
    private bool AnchosFijosPorRevisionIa => ColumnaRevisionIa && !AgrupadaPorPlataforma && !AgrupadaPorTipo && !AgrupadaPorCliente;

    private AgrupacionDocumentos? AgrupacionPedida => _agrupacion switch
    {
        AgrupacionListado.PlataformaCae => AgrupacionDocumentos.PlataformaCae,
        AgrupacionListado.ClienteEmpresarial => AgrupacionDocumentos.ClienteEmpresarial,
        _ => null
    };

    /// <summary>Cabeceras de los grupos por Plataforma CAE o Cliente empresarial, contadas por el servidor sobre todo el universo filtrado.</summary>
    private IReadOnlyDictionary<string, ResumenDeGrupo>? _resumenPorGrupo;

    /// <summary>Grupos por vínculo plegados a mano; el de «Sin …» nace plegado, como en la maqueta.</summary>
    private readonly HashSet<string> _gruposPlegados = [ObtenerDocumentosQuery.GrupoSin];

    /// <summary>Sin agrupar, una sola clave: el listado es un único bloque y conserva el orden elegido entre Ámbitos.</summary>
    private string ClaveDeGrupo(DocumentoListaDto documento) => _agrupacion switch
    {
        AgrupacionListado.Ninguna => string.Empty,
        AgrupacionListado.Ambito => documento.Ambito.ToString(),
        AgrupacionListado.TipoDocumento => ClaveDeTipo(documento),
        _ => documento.Grupo?.Clave ?? ObtenerDocumentosQuery.GrupoSin,
    };

    /// <summary>La clave del grupo «Por tipo de documento»: el Id del tipo de TALVEG; sin él (filas antiguas), su nombre.</summary>
    private static string ClaveDeTipo(DocumentoListaDto documento) =>
        documento.TipoDocumentoId != Guid.Empty ? documento.TipoDocumentoId.ToString() : "tipo:" + documento.TipoDocumentoNombre;

    /// <summary>
    /// Por tipo de documento, los tipos que nacen abiertos: los que tienen algún Documento vencido o urgente. Se calcula al
    /// cargar; lo que el usuario abre o pliega después manda (<see cref="_tiposElegidos"/>).
    /// </summary>
    private readonly HashSet<string> _tiposAbiertosPorDefecto = [];

    private readonly Dictionary<string, bool> _tiposElegidos = [];

    private void CalcularTiposAbiertosPorDefecto(IEnumerable<DocumentoListaDto> filas)
    {
        _tiposAbiertosPorDefecto.Clear();
        foreach (var grupo in filas.GroupBy(ClaveDeTipo))
            if (grupo.Any(d => EstadoDocumentoUi.HaVencido(d.Estado) || d.Estado == EstadoDocumento.Urgente))
                _tiposAbiertosPorDefecto.Add(grupo.Key);
    }

    private bool GrupoAbierto(string clave) => _agrupacion switch
    {
        AgrupacionListado.Ninguna => true,
        AgrupacionListado.PlataformaCae or AgrupacionListado.ClienteEmpresarial => !_gruposPlegados.Contains(clave),
        AgrupacionListado.TipoDocumento => _tiposElegidos.TryGetValue(clave, out var elegido) ? elegido : _tiposAbiertosPorDefecto.Contains(clave),
        _ => _gruposAbiertos.EstaAbierto(clave),
    };

    /// <summary>
    /// Los grupos en el orden en que se pintan. Por Ámbito, el de la página. Por vínculo y por tipo, de más a menos grave
    /// (inferencia de los artboards, que muestran primero lo que tiene rechazos, vencidos o urgentes) y, a igual gravedad,
    /// por nombre; el de «Sin …» siempre al final.
    /// </summary>
    private IEnumerable<IGrouping<string, DocumentoListaDto>> GruposDeLaPagina()
    {
        var grupos = _elementosPagina.GroupBy(ClaveDeGrupo);
        if (!AgrupadaPorVinculo && !AgrupadaPorTipo) return grupos;
        return grupos.Select(g => (Grupo: g, Gravedad: GravedadDeGrupo(g)))
            .OrderBy(x => x.Grupo.Key == ObtenerDocumentosQuery.GrupoSin)
            .ThenByDescending(x => x.Gravedad.Primera)
            .ThenByDescending(x => x.Gravedad.Segunda)
            .ThenByDescending(x => x.Gravedad.Tercera)
            .ThenBy(x => NombreDeGrupo(x.Grupo), StringComparer.CurrentCulture)
            .Select(x => x.Grupo);
    }

    /// <summary>
    /// Por Plataforma CAE: rechazadas, pendientes de subir y sin vigencia; por Cliente empresarial: vencidos y urgentes;
    /// por tipo: vencidos, urgentes y por vencer. Por vínculo salen del recuento del servidor, el mismo que pinta la cabecera.
    /// </summary>
    private (int Primera, int Segunda, int Tercera) GravedadDeGrupo(IGrouping<string, DocumentoListaDto> grupo)
    {
        if (AgrupadaPorTipo)
            return (grupo.Count(d => EstadoDocumentoUi.HaVencido(d.Estado)), grupo.Count(d => d.Estado == EstadoDocumento.Urgente),
                grupo.Count(d => d.Estado == EstadoDocumento.Proximo));
        var resumen = ResumenDe(grupo.Key);
        if (resumen is null) return default;
        return AgrupadaPorPlataforma
            ? (resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.Rechazado),
               resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.PendienteDeSubir),
               resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.SinVigencia))
            : (resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.Vencido)),
               resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.EnToleranciaMensual)),
               resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.Urgente)));
    }

    /// <summary>
    /// Una línea por Plataforma CAE (no por Centro): un Documento destinado a varios Centros de la misma plataforma tiene una
    /// acreditación por Centro, y repetirlas haría crecer la fila sin límite. De cada plataforma se queda el estado más grave, y
    /// salen primero las más graves (rechazada, pendiente de subir, subida, aceptada) y luego por nombre.
    /// </summary>
    private static IReadOnlyList<AcreditacionResumenDto> PlataformasDeLaFila(DocumentoListaDto documento) =>
        PlataformasCaeDelDocumento.Resumir(documento.Acreditaciones);

    private ResumenDeGrupoDocumental? ResumenDe(string clave) =>
        _resumenPorGrupo?.GetValueOrDefault(clave) as ResumenDeGrupoDocumental;

    private string NombreDeGrupo(string clave) => clave == ObtenerDocumentosQuery.GrupoSin
        ? Textos[AgrupadaPorPlataforma ? "GrupoSinPlataformaCae" : "GrupoSinClienteEmpresarial"].Value
        : ResumenDe(clave)?.Nombre ?? string.Empty;

    private string NombreDeGrupo(IGrouping<string, DocumentoListaDto> grupo) => AgrupadaPorTipo
        ? NombreDelTipo(grupo.First())
        : NombreDeGrupo(grupo.Key);

    /// <summary>
    /// El nombre que la Plataforma CAE da al Documento (B2). Ese dato no existe todavía: hasta entonces es el nombre del tipo
    /// de TALVEG, y esta es la única línea que cambiará cuando exista.
    /// </summary>
    private static string NombreEnPlataforma(DocumentoListaDto documento) => documento.TipoDocumentoNombre;

    /// <summary>Tooltip del nombre: el nombre entero y el tipo de TALVEG; si son el mismo, solo el nombre.</summary>
    private string TituloNombreEnPlataforma(DocumentoListaDto documento)
    {
        var nombre = NombreEnPlataforma(documento);
        return string.Equals(nombre, documento.TipoDocumentoNombre, StringComparison.Ordinal)
            ? nombre
            : Textos["NombreEnPlataformaTitulo", nombre, documento.TipoDocumentoNombre].Value;
    }

    private static string TituloPlataformasDelTipo(DocumentoListaDto documento) =>
        string.Join(" · ", documento.Acreditaciones.Select(a => $"{a.NombrePlataforma}: {EstadoAcreditacionUi.TextoCapitalizado(a.Estado)}"));

    private string NombreDelTipo(DocumentoListaDto documento) =>
        string.IsNullOrWhiteSpace(documento.TipoDocumentoNombre) ? Textos["GrupoTipoSinNombre"].Value : documento.TipoDocumentoNombre;

    /// <summary>
    /// Las acreditaciones «Sin vigencia» del grupo que anota «Anotar vigencia (N)»: con la selección múltiple inactiva (lo
    /// normal), todas las del grupo; con ella activa, solo las de las filas marcadas.
    /// </summary>
    private List<(Guid Id, Guid Version)> SinVigenciaAnotables(IEnumerable<DocumentoListaDto> filasDelGrupo) =>
        filasDelGrupo.Where(d => (!_seleccionMultiple || _seleccionados.Contains(d.Id)) && d.Grupo?.Acreditacion is { SinVigencia: true })
            .Select(d => (d.Grupo!.Acreditacion!.Id, d.Grupo.Acreditacion.Version)).DistinctBy(a => a.Id).ToList();

    private AnotarVigenciaEnBloque _anotarVigencia = default!;
    private ModalesAcreditacion _modalesAcreditacion = default!;

    /// <summary>El Documento y la acreditación que abre «Gestionar acreditación…» del menú de su fila (D-18).</summary>
    private (DocumentoListaDto Documento, IReadOnlyList<AcreditacionResumenDto> Acreditaciones)? _acreditacionAGestionar;

    private bool _panelAcreditacionVisible;

    /// <summary>La acreditación de la fila cuando el listado está agrupado por Plataforma CAE (una fila por acreditación); si no, <c>null</c>.</summary>
    private AcreditacionEnGrupoDto? AcreditacionDeLaFila(DocumentoListaDto documento) =>
        AgrupadaPorPlataforma ? documento.Grupo?.Acreditacion : null;

    /// <summary>
    /// «Gestionar acreditación…» enlaza con la ficha 360 de una Empresa o de un Trabajador (su pie, <c>GestionarEnPlataforma.RutaFicha</c>):
    /// para un Vehículo, un Cliente o un Proyecto no se ofrece, en vez de enlazar a una ficha que no es la suya.
    /// </summary>
    private static bool PuedeGestionarAcreditacion(DocumentoListaDto documento) =>
        documento.PropietarioId is not null && documento.Ambito is AmbitoAplicacion.Empresa or AmbitoAplicacion.Trabajador;

    /// <summary>
    /// Despacha la opción elegida en el menú «Acreditación ▾» de una fila (D-18) a los mismos diálogos y Commands que la pestaña Plataformas CAE.
    /// No decide ninguna autorización: cada Command comprueba la suya (D-3).
    /// </summary>
    private async Task ManejarAccionAcreditacionAsync(DocumentoListaDto documento, AccionAcreditacion accion)
    {
        if (documento.Grupo?.Acreditacion is not { } acreditacion) return;

        switch (accion)
        {
            case AccionAcreditacion.SubirVersionCorregida:
                await AbrirVersionCorregidaAsync(documento.Id);
                break;
            case AccionAcreditacion.MarcarSubido:
                await _modalesAcreditacion.MarcarSubidoAsync(acreditacion.Id, acreditacion.Version);
                break;
            case AccionAcreditacion.MarcarValidado:
                _modalesAcreditacion.AbrirValidado(acreditacion.Id, acreditacion.Version);
                break;
            case AccionAcreditacion.MarcarRechazado:
                _modalesAcreditacion.AbrirRechazo(acreditacion.Id, acreditacion.Version, NombreDeGrupo(documento.Grupo.Clave), documento.NombreEnPantalla, documento.PropietarioNombre);
                break;
            case AccionAcreditacion.AnotarVigencia:
                _anotarVigencia.Abrir([(acreditacion.Id, acreditacion.Version)], NombreDeGrupo(documento.Grupo.Clave));
                break;
            case AccionAcreditacion.Gestionar:
                _acreditacionAGestionar = (documento, [new AcreditacionResumenDto(acreditacion.Id, NombreDeGrupo(documento.Grupo.Clave), acreditacion.Estado, Version: acreditacion.Version)]);
                _panelAcreditacionVisible = true;
                break;
        }
    }

    /// <summary>
    /// Resumen de la cabecera de un grupo por vínculo, sin ceros: por Plataforma CAE, pendientes de subir, rechazados y
    /// sin vigencia; por Cliente empresarial, vencidos y urgentes. Todo sale del recuento del servidor, no de la página.
    /// </summary>
    private IReadOnlyList<ResumenEstadoGrupo> ResumenVisible(ResumenDeGrupoDocumental? resumen)
    {
        if (resumen is null) return [];
        var lineas = new List<ResumenEstadoGrupo>();
        void Anadir(int n, TonoBadge tono, string uno, string varios)
        {
            if (n > 0) lineas.Add(new ResumenEstadoGrupo(tono, Textos[n == 1 ? uno : varios, n].Value));
        }

        if (AgrupadaPorPlataforma)
        {
            Anadir(resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.PendienteDeSubir), TonoBadge.Advertencia, "GrupoPendienteUno", "GrupoPendientes");
            Anadir(resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.Rechazado), TonoBadge.Peligro, "GrupoRechazadoUno", "GrupoRechazados");
            Anadir(resumen.EnPlataforma.GetValueOrDefault(EstadoEnPlataformaFiltro.SinVigencia), TonoBadge.Neutro, "GrupoSinVigencia", "GrupoSinVigencia");
        }
        else
        {
            Anadir(resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.Vencido)), TonoBadge.Peligro, "GrupoVencidoUno", "GrupoVencidos");
            Anadir(resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.EnToleranciaMensual)), TonoBadge.Tolerancia, "GrupoMensualUno", "GrupoMensualVarios");
            Anadir(resumen.PorEstado.GetValueOrDefault(nameof(EstadoDocumento.Urgente)), TonoBadge.Advertencia, "GrupoUrgenteUno", "GrupoUrgentes");
        }

        return lineas;
    }

    /// <summary>Cabecera de un tipo (D-54): vencidos, urgentes y por vencer de sus Documentos, sin ceros.</summary>
    private IReadOnlyList<ResumenEstadoGrupo> ResumenDeTipo(IReadOnlyCollection<DocumentoListaDto> filas)
    {
        var lineas = new List<ResumenEstadoGrupo>();
        void Anadir(int n, TonoBadge tono, string uno, string varios)
        {
            if (n > 0) lineas.Add(new ResumenEstadoGrupo(tono, Textos[n == 1 ? uno : varios, n].Value));
        }

        Anadir(filas.Count(d => d.Estado is EstadoDocumento.Vencido or EstadoDocumento.EnTolerancia), TonoBadge.Peligro, "GrupoVencidoUno", "GrupoVencidos");
        Anadir(filas.Count(d => d.Estado == EstadoDocumento.EnToleranciaMensual), TonoBadge.Tolerancia, "GrupoMensualUno", "GrupoMensualVarios");
        Anadir(filas.Count(d => d.Estado == EstadoDocumento.Urgente), TonoBadge.Advertencia, "GrupoUrgenteUno", "GrupoUrgentes");
        Anadir(filas.Count(d => d.Estado == EstadoDocumento.Proximo), TonoBadge.Info, "GrupoProximoUno", "GrupoProximos");
        return lineas;
    }

    private static TonoBadge TonoEnPlataforma(AcreditacionEnGrupoDto acreditacion) =>
        EstadoAcreditacionUi.TonoEnPlataforma(acreditacion.Estado, acreditacion.SinVigencia);

    private string TextoEnPlataforma(AcreditacionEnGrupoDto acreditacion) => acreditacion.SinVigencia
        ? Textos["EstadoPlataformaSinVigencia"].Value
        : EstadoAcreditacionUi.TextoCapitalizado(acreditacion.Estado);

    private void AlternarGrupoPorVinculo(string clave)
    {
        if (AgrupadaPorTipo) _tiposElegidos[clave] = !GrupoAbierto(clave);
        else if (!_gruposPlegados.Add(clave)) _gruposPlegados.Remove(clave);
        var visibles = ElementosVisibles;
        _seleccionados.IntersectWith(visibles.Select(d => d.Id));
        if (_idEnfocado is { } enfocado && visibles.All(d => d.Id != enfocado)) _idEnfocado = null;
    }

    private string _estadoPlataformaFiltro = string.Empty;

    /// <summary>Solo el nombre exacto de un estado: ni números ni listas con coma, que Enum.TryParse aceptaría en silencio.</summary>
    private static string EstadoPlataformaValido(string? valor) =>
        valor is not null && Enum.GetNames<EstadoEnPlataformaFiltro>().Contains(valor, StringComparer.Ordinal) ? valor : string.Empty;

    private IReadOnlyList<OpcionEstado> OpcionesEstadoPlataforma =>
    [
        new(nameof(EstadoEnPlataformaFiltro.PendienteDeSubir), Textos["EstadoPlataformaPendienteDeSubir"].Value),
        new(nameof(EstadoEnPlataformaFiltro.Rechazado), Textos["EstadoPlataformaRechazado"].Value),
        new(nameof(EstadoEnPlataformaFiltro.SinVigencia), Textos["EstadoPlataformaSinVigencia"].Value),
    ];

    private string EtiquetaFiltroEstadoPlataforma =>
        Textos["ChipEstadoPlataforma", OpcionesEstadoPlataforma.FirstOrDefault(o => o.Valor == _estadoPlataformaFiltro)?.Texto ?? _estadoPlataformaFiltro].Value;

    private async Task CambiarEstadoPlataformaFiltroAsync(string valor)
    {
        _estadoPlataformaFiltro = EstadoPlataformaValido(valor);
        NavigationManager.ActualizarFiltroEnUrl(nameof(EstadoPlataforma), _estadoPlataformaFiltro);
        await RecargarAsync();
    }

    // --- «Vence en» (D-21) y «Pendiente de revisión IA» ---

    /// <summary>Los plazos de «Vence en» que ofrece el lienzo (Vence-en.dc.html), en días desde hoy: los mismos que la exportación.</summary>
    private static readonly IReadOnlyList<int> DiasVenceEn = ObtenerDocumentosQuery.PlazosVenceEnDias;

    /// <summary>Los días de «Vence en» como texto («30»), o vacío sin filtro. Es lo que viaja en la URL y en la vista recordada.</summary>
    private string _venceEnFiltro = string.Empty;

    /// <summary>«Pendiente de revisión IA» aplicado. Solo cuenta con rol de gestión documental: ver <see cref="RevisionIaActiva"/>.</summary>
    private bool _revisionIaFiltro;

    /// <summary>El usuario accede a la pestaña Revisión IA (gestión documental): solo él ve y usa «Pendiente de revisión IA».</summary>
    private bool _puedeGestionarDocumentos;

    /// <summary>
    /// Se pide el filtro. Se ofrece por el rol efectivo leído al iniciar la página, el mismo que usa el handler; si el rol cambia dentro
    /// del circuito, quien decide sigue siendo el handler, y tras cada carga <see cref="DescartarRevisionIaNoAplicada"/> lo apaga si el
    /// servidor no lo aplicó.
    /// </summary>
    private bool RevisionIaActiva => _revisionIaFiltro && _puedeGestionarDocumentos;

    /// <summary>
    /// La columna «Revisión IA» existe solo con el filtro aplicado (ver <see cref="RevisionIaActiva"/>) y si alguna fila de la página lleva
    /// confianza: con el filtro aplicado, toda fila de la cola la lleva. Lo segundo es defensa en profundidad: sin filtro no se pinta una
    /// columna vacía sobre un listado sin filtrar.
    /// </summary>
    private bool ColumnaRevisionIa => RevisionIaActiva && _elementosPagina.Any(d => d.ConfianzaRevisionIa is not null);

    /// <summary>
    /// El servidor ignoró «Pendiente de revisión IA» (<see cref="ResultadoPaginado{T}.FiltroRevisionIaAplicado"/>): las filas y los recuentos
    /// que llegaron son los del listado sin ese filtro, así que la pantalla deja de mostrarlo como aplicado. Sin chip, con la pastilla
    /// apagada, sin la columna y sin el parámetro en la URL; la vista recordada sigue a la URL, y «Guardar filtro» y «Exportar esta vista»
    /// leen <see cref="RevisionIaActiva"/>. No hace falta volver a cargar: lo que llegó ya es el listado sin el filtro.
    /// </summary>
    private bool _rolEfectivoLeido;

    /// <summary>
    /// Sin acceso a la cola (rol efectivo Cliente, Consulta o ninguno), un <c>?PendienteRevisionIa=1</c> que llegue por enlace, por la
    /// vista recordada o por un filtro guardado no se pide nunca, así que <see cref="DescartarRevisionIaNoAplicada"/> no correría tras
    /// la carga: se quita aquí, en cuanto se conoce el rol y en cada sincronización con la URL, para que ni la URL ni la vista recordada
    /// lo arrastren.
    /// </summary>
    private void DescartarRevisionIaSinAcceso()
    {
        if (_rolEfectivoLeido && _revisionIaFiltro && !_puedeGestionarDocumentos)
            DescartarRevisionIaNoAplicada();
    }

    private void DescartarRevisionIaNoAplicada()
    {
        _revisionIaFiltro = false;
        NavigationManager.ActualizarFiltroEnUrl(nameof(PendienteRevisionIa), RevisionIaEnUrl(false));
    }

    /// <summary>Solo el texto exacto de uno de los plazos que se ofrecen: ni ceros a la izquierda, ni signos, ni listas.</summary>
    private static string VenceEnValido(string? valor) =>
        valor is not null && DiasVenceEn.Any(d => d.ToString(CultureInfo.InvariantCulture) == valor) ? valor : string.Empty;

    private static bool RevisionIaValida(string? valor) => valor == "1";

    private static string RevisionIaEnUrl(bool activa) => activa ? "1" : string.Empty;

    private IReadOnlyList<OpcionEstado> OpcionesVenceEn => DiasVenceEn
        .Select(d => new OpcionEstado(d.ToString(CultureInfo.InvariantCulture), Textos["ListaVenceEnDias", d].Value))
        .ToList();

    private string EtiquetaFiltroVenceEn =>
        Textos["ChipVenceEn", OpcionesVenceEn.FirstOrDefault(o => o.Valor == _venceEnFiltro)?.Texto ?? _venceEnFiltro].Value;

    private int? VenceEnDiasPedido => int.TryParse(_venceEnFiltro, out var dias) ? dias : null;

    private async Task CambiarVenceEnFiltroAsync(string valor)
    {
        _venceEnFiltro = VenceEnValido(valor);
        NavigationManager.ActualizarFiltroEnUrl(nameof(VenceEn), _venceEnFiltro);
        await RecargarAsync();
    }

    private async Task CambiarRevisionIaFiltroAsync(bool activa)
    {
        _revisionIaFiltro = activa;
        NavigationManager.ActualizarFiltroEnUrl(nameof(PendienteRevisionIa), RevisionIaEnUrl(activa));
        await RecargarAsync();
    }

    private readonly HashSet<Guid> _documentosAbiertos = [];

    /// <summary>Documentos desplegados a los que se pidió «Ver los N restantes»: el resto enseña solo los primeros destinos.</summary>
    private readonly HashSet<Guid> _destinosCompletos = [];

    /// <summary>
    /// Las filas que se ven: sin agrupar, las de la página; agrupada, solo las de los grupos abiertos. La selección masiva,
    /// el foco y los atajos operan sobre estas, nunca sobre filas ocultas por un grupo plegado. Agrupada, van en el orden
    /// en que se pintan (el de <see cref="GruposDeLaPagina"/>): por vínculo, los grupos se ordenan por nombre y no por el
    /// orden de la página, y j/k tienen que bajar por la tabla, no saltar entre grupos.
    /// </summary>
    private List<DocumentoListaDto> ElementosVisibles =>
        Agrupada ? GruposDeLaPagina().Where(g => GrupoAbierto(g.Key)).SelectMany(g => g).ToList() : _elementosPagina;

    /// <summary>Abre o pliega un grupo; al plegarlo, sus filas dejan de estar seleccionadas y enfocadas.</summary>
    private void AlternarGrupo(string clave)
    {
        _gruposAbiertos.Alternar(clave);
        var visibles = ElementosVisibles;
        _seleccionados.IntersectWith(visibles.Select(d => d.Id));
        if (_idEnfocado is { } enfocado && visibles.All(d => d.Id != enfocado)) _idEnfocado = null;
    }
    private bool HayDestinos => _elementosPagina.Any(d => d.DestinosEnCentros is { Count: > 0 });

    private void AlternarDocumento(Guid id)
    {
        if (!_documentosAbiertos.Add(id))
        {
            _documentosAbiertos.Remove(id);
            _destinosCompletos.Remove(id);
        }
    }

    private void ExpandirTodos() => _documentosAbiertos.UnionWith(
        _elementosPagina.Where(d => d.DestinosEnCentros is { Count: > 0 }).Select(d => d.Id));

    private void ContraerTodos()
    {
        _documentosAbiertos.Clear();
        _destinosCompletos.Clear();
    }

    private string? MotivoDestino(DocumentoEnCentroListaDto destino, DocumentoListaDto documento) =>
        destino.EnToleranciaHasta is { } hasta
            ? Textos["ToleranciaHasta", hasta.ToString("dd/MM/yyyy")].Value
            : EstadoDocumentoUi.MotivoDeDocumento(destino.Estado, documento.FechaVencimiento, _hoy);

    private Task CambiarAgrupacionAsync(bool agrupar) =>
        CambiarAgrupacionAsync(agrupar ? AgrupacionListado.Ambito : AgrupacionListado.Ninguna);

    private async Task CambiarAgrupacionAsync(AgrupacionListado agrupacion)
    {
        _agrupacion = agrupacion;
        _gruposPlegados.Clear();
        _gruposPlegados.Add(ObtenerDocumentosQuery.GrupoSin);
        _tiposElegidos.Clear();
        // Al cambiar de agrupación la selección y el foco previos apuntarían a filas que ya no se ven.
        _seleccionados.Clear(); _idEnfocado = null;
        // La agrupación forma parte de la vista: viaja en la URL, y con ella la recuerda la vista recordada (D-19).
        NavigationManager.ActualizarFiltroEnUrl(AgrupacionDeLista.Parametro, Agrupaciones.ParaUrl(ClaveDeAgrupacion));
        await RecargarAsync();
    }
    private string _ambitoFiltro = string.Empty;
    private string _tipoFiltro = string.Empty;
    private string _plataformaFiltro = string.Empty;
    private string _propietarioFiltro = string.Empty;
    private IReadOnlyList<OpcionEstado> _opcionesTipo = [];
    private IReadOnlyList<OpcionEstado> _opcionesPlataforma = [];

    /// <summary>
    /// El slug de cada Plataforma CAE en uso, para su logotipo (<see cref="LogoPlataforma"/>): por Id para la cabecera del
    /// grupo, por nombre para la celda de la fila por tipo (la acreditación solo trae el nombre). Sin dato o sin logotipo,
    /// la pantalla pinta el icono genérico.
    /// </summary>
    private IReadOnlyDictionary<string, string> _codigoDePlataformaPorId = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> _codigoDePlataformaPorNombre = new Dictionary<string, string>();

    private string? LogoDePlataformaPorId(string clave) =>
        _codigoDePlataformaPorId.TryGetValue(clave, out var codigo) ? CaeManager.Web.Features.Dashboard.LogoPlataforma.Ruta(codigo) : null;

    private string? LogoDePlataformaPorNombre(string nombre) =>
        _codigoDePlataformaPorNombre.TryGetValue(nombre, out var codigo) ? CaeManager.Web.Features.Dashboard.LogoPlataforma.Ruta(codigo) : null;

    /// <summary>Un Id que llega de fuera (la URL, un filtro guardado): cadena vacía si no es un Guid.</summary>
    private static string IdValido(string? valor) =>
        Guid.TryParse(valor, out var id) ? id.ToString() : string.Empty;
    private string _estadoFiltro = string.Empty;

    /// <summary>Documentos por estado para la franja, sin el filtro de estado aplicado. <c>null</c> hasta la primera carga.</summary>
    private IReadOnlyDictionary<string, int>? _recuentosPorEstado;
    private IReadOnlyList<AvisoVencimientoEspecifico> _avisosEspecificos = [];
    private int _totalAvisosEspecificos;

    /// <summary>Día de negocio con el que la columna de estado cuenta los días del motivo; se fija en cada carga.</summary>
    private DateOnly _hoy = DiaDeNegocio.Hoy();

    /// <summary>
    /// El motivo bajo la pastilla de Estado de la fila. Con el relativo de la fecha ya en «Vence» («hace 88 días») no se
    /// repite en «Estado»; sí cuando «Vence» no lo muestra (ordenada por emisión, que pone la fecha de emisión) o no hay
    /// fecha que mostrar (Sin confirmar, que explica qué falta).
    /// </summary>
    private string? MotivoDeLaFila(DocumentoListaDto documento) =>
        _ordenVigenciaPorEmision || documento.Estado == EstadoDocumento.SinConfirmar
            ? EstadoDocumentoUi.MotivoDeDocumento(documento.Estado, documento.FechaVencimiento, _hoy)
            : null;

    private string SubtituloVencimiento(DocumentoListaDto documento)
    {
        if (_ordenVigenciaPorEmision)
            return Textos["ListaEmisionFecha", documento.FechaEmision.ToString("dd/MM/yyyy")].Value;

        var dias = documento.FechaVencimiento!.Value.DayNumber - _hoy.DayNumber;
        return dias switch
        {
            0 => Textos["ListaVenceHoy"].Value,
            -1 => Textos["ListaHaceUnDia"].Value,
            1 => Textos["ListaEnUnDia"].Value,
            < 0 => Textos["ListaHaceDias", -dias].Value,
            _ => Textos["ListaEnDias", dias].Value
        };
    }
    private bool _cargando = true;
    private bool _errorCarga;
    private int _totalElementos;

    private async ValueTask<GridItemsProviderResult<DocumentoListaDto>> ProveerElementosAsync(
        GridItemsProviderRequest<DocumentoListaDto> request)
    {
        if (_servirPaginaEnMemoria)
        {
            // Refresco de una fila tras guardar en la vista rápida (ver RefrescarFilaAsync).
            _servirPaginaEnMemoria = false;
            return GridItemsProviderResult.From(_elementosPagina.ToList(), _totalElementos);
        }

        if (_desechado)
            return GridItemsProviderResult.From(new List<DocumentoListaDto>(), 0);

        // Todo lo que define la pregunta —el número de carga y el token— se lee
        // ANTES del await. Leer _ciclo.Token después dejaría que un Dispose
        // intermedio lo hubiera desechado, y la lectura lanzaría
        // ObjectDisposedException en una continuación que nadie observa.
        var carga = ++_cargaVigente;

        // Dos motivos para cancelar, no uno: que la pantalla se retire (el
        // ciclo) y que la rejilla pida otra página, otro orden u otro filtro
        // (QuickGrid). Antes solo viajaba el del ciclo, así que la consulta ya
        // sustituida seguía trabajando en el servidor hasta terminar; su
        // resultado no se pintaba —de eso se encarga _cargaVigente— pero el
        // trabajo se hacía igual.
        using var cancelacion = CancellationTokenSource.CreateLinkedTokenSource(_ciclo.Token, request.CancellationToken);
        var token = cancelacion.Token;

        _cargando = true;
        _errorCarga = false;
        SoltarSeleccionDeLote();

        try
        {
            // Agrupada, se piden todas las filas filtradas: el tamaño de página no corta los grupos.
            var pagina = Agrupada ? 1 : (request.StartIndex / _paginacion.ItemsPerPage) + 1;
            _ultimaColumnaOrden = request.SortByColumn;
            _ultimoOrdenAscendente = request.SortByAscending;
            var (ordenarPor, descendente) = LecturaOrden.Leer(request);
            if (_orden.Anotar(ordenarPor, descendente))
                NavigationManager.ActualizarFiltroEnUrl("orden", _orden.EnUrl);
            // Orden de inicio: lo que más urge primero. En cuanto el usuario ordena por una columna, manda la suya.
            ordenarPor ??= ObtenerDocumentosQuery.OrdenPorSeveridad;
            (_ordenExportar, _descendenteExportar) = (ordenarPor, descendente);

            var ambitoFiltro = Enum.TryParse<AmbitoAplicacion>(_ambitoFiltro, out var ambito) ? ambito : (AmbitoAplicacion?)null;
            var estadosFiltro = SeleccionEstados.Separar<EstadoDocumento>(_estadoFiltro);
            var revisionIaPedida = RevisionIaActiva;

            var resultado = await Mediator.Send(new ObtenerDocumentosQuery(
                TrabajadorId: null,
                Ambito: ambitoFiltro,
                Busqueda: string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
                Estado: null,
                Pagina: pagina,
                TamanoPagina: TamanoPedido,
                PropietarioId: Guid.TryParse(_propietarioFiltro, out var entidadFiltro) ? entidadFiltro : null,
                OrdenarPor: ordenarPor,
                Descendente: descendente,
                Estados: estadosFiltro.Count == 0 ? null : estadosFiltro,
                ConRecuentosPorEstado: true,
                TipoDocumentoId: Guid.TryParse(_tipoFiltro, out var tipoFiltro) ? tipoFiltro : null,
                ProveedorPlataformaCaeId: Guid.TryParse(_plataformaFiltro, out var plataformaFiltro) ? plataformaFiltro : null,
                AgruparPorAmbito: _agruparPorAmbito,
                ConDestinosEnCentros: true,
                AgruparPor: AgrupacionPedida,
                EstadosEnPlataforma: Enum.TryParse<EstadoEnPlataformaFiltro>(_estadoPlataformaFiltro, out var estadoPlataforma)
                    ? [estadoPlataforma] : null,
                VenceEnDias: VenceEnDiasPedido,
                PendienteDeRevisionIa: revisionIaPedida)
            { ConAvisosDeEspecificos = true }, token);

            // La respuesta de un filtro ya abandonado no puede pisar el total,
            // las filas ni la selección de la pregunta que sí se está mirando.
            // QuickGrid descarta por su cuenta el resultado de un provider
            // superado, pero el estado de la página lo escribimos aquí.
            if (!EsVigente(carga))
                return GridItemsProviderResult.From(new List<DocumentoListaDto>(), 0);

            _totalElementos = resultado.TotalElementos;
            _recuentosPorEstado = resultado.RecuentosPorEstado;
            var paginaDocumentos = resultado as PaginaDeDocumentos;
            _avisosEspecificos = paginaDocumentos?.AvisosEspecificos ?? [];
            _totalAvisosEspecificos = paginaDocumentos?.TotalAvisosEspecificos ?? 0;
            _resumenPorGrupo = resultado.ResumenPorGrupo;
            _hoy = DiaDeNegocio.Hoy();
            if (revisionIaPedida && !resultado.FiltroRevisionIaAplicado)
                DescartarRevisionIaNoAplicada();

            var elementos = resultado.Elementos.ToList();
            _elementosPagina = elementos;
            if (AgrupadaPorTipo) CalcularTiposAbiertosPorDefecto(elementos);
            _documentosAbiertos.IntersectWith(elementos.Select(d => d.Id));
            _destinosCompletos.IntersectWith(_documentosAbiertos);
            SoltarSeleccionDeLote();
            _idEnfocado = null;

            return GridItemsProviderResult.From(elementos, resultado.TotalElementos);
        }
        catch (Exception) when (!EsVigente(carga))
        {
            // Una carga superada que falla no es un error de la vigente: no
            // puede tapar su resultado con el estado de error ni ensuciar el
            // log con un fallo de una pregunta que ya nadie hace.
            return GridItemsProviderResult.From(new List<DocumentoListaDto>(), 0);
        }
        catch (Exception ex)
        {
            // _errorCarga solo pinta un aviso genérico en la rejilla; sin este
            // log, un fallo al cargar la pantalla más usada del producto no
            // deja ningún rastro que permita diagnosticarlo después.
            Logger.LogError("Error al cargar la rejilla de documentos (StartIndex {StartIndex}). {Diagnostico}", request.StartIndex, DiagnosticoExcepcion.Describir(ex));

            _errorCarga = true;
            OlvidarListaFallida();
            return GridItemsProviderResult.From(new List<DocumentoListaDto>(), 0);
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

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await RecargarAsync();
    }

    private async Task CambiarAmbitoFiltroAsync(string valor)
    {
        _ambitoFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl(nameof(Ambito), valor);
        await RecargarAsync();
    }

    private async Task CambiarTipoFiltroAsync(string valor)
    {
        _tipoFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl(nameof(Tipo), valor);
        await RecargarAsync();
    }

    private async Task CambiarPlataformaFiltroAsync(string valor)
    {
        _plataformaFiltro = valor;
        NavigationManager.ActualizarFiltroEnUrl(nameof(Plataforma), valor);
        await RecargarAsync();
    }

    private async Task CambiarEntidadAsociadaAsync(EntidadAsociadaDocumentoDto? entidad)
    {
        _propietarioFiltro = entidad?.Id.ToString() ?? string.Empty;
        if (entidad is not null) _ambitoFiltro = entidad.Ambito.ToString();
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            [nameof(Propietario)] = _propietarioFiltro,
            [nameof(Ambito)] = _ambitoFiltro,
        });
        await RecargarAsync();
    }

    private async Task CambiarEstadoFiltroAsync(string? valor)
    {
        _estadoFiltro = valor ?? string.Empty;
        NavigationManager.ActualizarFiltroEnUrl(nameof(Estado), valor);
        await RecargarAsync();
    }

    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_estadoFiltro)
        || !string.IsNullOrWhiteSpace(_ambitoFiltro) || !string.IsNullOrWhiteSpace(_tipoFiltro)
        || !string.IsNullOrWhiteSpace(_plataformaFiltro) || !string.IsNullOrWhiteSpace(_propietarioFiltro)
        || !string.IsNullOrWhiteSpace(_estadoPlataformaFiltro)
        || !string.IsNullOrWhiteSpace(_venceEnFiltro) || RevisionIaActiva;

    /// <summary>
    /// Quita todos los filtros, y todos <b>también de la URL</b>. Hasta ahora
    /// solo se borraba <c>q</c>: <c>Estado</c> y <c>Ambito</c> se quedaban
    /// puestos y <see cref="OnParametersSet"/>, que re-sincroniza desde la URL,
    /// los devolvía en la siguiente pasada de parámetros. Pulsar "Quitar los
    /// filtros" con un estado documental elegido dejaba la lista igual de
    /// recortada. Mismo defecto que tenía Clientes, encontrado por la prueba
    /// por render: el trinquete de fuente solo mira que exista la rama.
    ///
    /// <para>
    /// Los tres van en una sola llamada por la razón que documenta el helper:
    /// cada <c>NavigateTo</c> lee la URL vigente y varias seguidas se pisan.
    /// </para>
    /// </summary>
    private async Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _estadoFiltro = string.Empty;
        _ambitoFiltro = string.Empty;
        _tipoFiltro = string.Empty;
        _plataformaFiltro = string.Empty;
        _propietarioFiltro = string.Empty;
        _estadoPlataformaFiltro = string.Empty;
        _venceEnFiltro = string.Empty;
        _revisionIaFiltro = false;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = null,
            [nameof(Estado)] = null,
            [nameof(Ambito)] = null,
            [nameof(Tipo)] = null,
            [nameof(Plataforma)] = null,
            [nameof(Propietario)] = null,
            [nameof(EstadoPlataforma)] = null,
            [nameof(VenceEn)] = null,
            [nameof(PendienteRevisionIa)] = null,
        });
        await RecargarAsync();
    }

    /// <summary>
    /// Vuelve a la página 1 y pide la lista UNA vez.
    /// <see cref="PaginationState.SetCurrentPageIndexAsync"/> no lleva guarda de
    /// igualdad: avisa a QuickGrid cambie o no la página, y QuickGrid recarga al
    /// recibir el aviso. Llamar además a <c>RefreshDataAsync</c> pedía dos veces
    /// lo mismo. Ver <c>Clientes.razor.cs</c> para el detalle del componente.
    /// </summary>
    private async Task RecargarAsync()
    {
        if (_grid is not null && _paginacion.CurrentPageIndex == 0)
            await _grid.RefreshDataAsync();
        else
            await _paginacion.SetCurrentPageIndexAsync(0);

        StateHasChanged();
    }

    // --- P3-31: selección múltiple ---

    private bool TodosSeleccionados =>
        ElementosVisibles.Count > 0 && ElementosVisibles.All(e => _seleccionados.Contains(e.Id));

    private void AlternarSeleccionTodos(bool marcar)
    {
        if (marcar)
            foreach (var elemento in ElementosVisibles) _seleccionados.Add(elemento.Id);
        else
            _seleccionados.Clear();
    }

    private void AlternarSeleccion(Guid id, bool marcado)
    {
        if (marcado) _seleccionados.Add(id);
        else _seleccionados.Remove(id);
    }

    // --- «Reclamar (n)» de la barra de lote (PR6a del lienzo «Documentos · listado sin pestañas») ---

    private bool _reclamacionVisible;
    private bool _preparandoReclamacion;
    private bool _reclamacionEnviada;
    private IReadOnlyList<LoteReclamacionAgrupadoDto>? _lotesReclamacion;

    /// <summary>
    /// Qué Documentos de la selección se pueden reclamar desde el listado: los de Trabajador vencidos (con tolerancia incluida) o por
    /// vencer (Urgente y Próximo, que se rotulan igual). El estado ya llega derivado del día de negocio (<c>DiaDeNegocio</c>) en la fila,
    /// igual que en el resto del listado. Los de Empresa, Vehículo y los vigentes, sin confirmar o sin caducidad no entran: la
    /// reclamación solo agrupa Documentos de Trabajador por Cliente. Tampoco uno específico, que se hizo para un Tenant TCE.
    /// Pública solo para poder probarla directamente.
    /// </summary>
    public static bool EsReclamableEnLote(DocumentoListaDto documento) =>
        documento.Ambito == AmbitoAplicacion.Trabajador
        && !documento.EsEspecifico
        && (EstadoDocumentoUi.HaVencido(documento.Estado) || documento.Estado is EstadoDocumento.Urgente or EstadoDocumento.Proximo);

    private List<Guid> IdsReclamablesSeleccionados() =>
        _elementosPagina.Where(d => _seleccionados.Contains(d.Id) && EsReclamableEnLote(d)).Select(d => d.Id).Distinct().ToList();

    private int ReclamablesSeleccionados => IdsReclamablesSeleccionados().Count;

    /// <summary>
    /// Calcula los lotes con la misma consulta que Alertas (Trabajadores de Empresa a su Empresa empleadora, los de Subcontrata a su
    /// Cliente) y los recorta a lo seleccionado: no amplía nada, y cada tarjeta se envía con el Command de siempre, que vuelve a
    /// validar documentos, alcance y destinatarios. Lo que la consulta no trae (sin Asignación activa a un Centro con gestión CAE, fuera
    /// de la ventana de reclamación, ya renovado o fuera de la Cartera del Gestor CAE) se avisa, no se reclama a otro. Si no queda
    /// ningún lote, el cajón no se abre: solo el aviso, con la selección intacta.
    /// </summary>
    private async Task AbrirReclamacionLoteAsync()
    {
        if (_preparandoReclamacion || _desechado)
            return;

        var ids = IdsReclamablesSeleccionados();
        if (ids.Count == 0)
            return;

        var token = _ciclo.Token;
        var contexto = _contextoVigente;
        // Cambiar de página, de orden o de tamaño de página no cambia el contexto, pero recarga la lista y suelta la selección:
        // el número de carga es lo que lo delata, y el cajón no se abre sobre una selección que ya no está.
        var carga = _cargaVigente;
        _preparandoReclamacion = true;

        try
        {
            var autorizados = await Mediator.Send(
                new ObtenerLoteReclamacionPorFiltroQuery(new FiltroLoteDocumental(AmbitoAplicacion.Trabajador, [], null), PorEmpresaEmpleadora: true),
                token);
            // Una carga pedida antes de pulsar puede acabar después: lo pedido tiene que seguir marcado.
            if (!ContextoSigueSiendo(contexto) || !EsVigente(carga) || !ids.All(_seleccionados.Contains))
                return;

            var pedidos = ids.ToHashSet();
            var lotes = autorizados
                .Select(l => l with { Documentos = l.Documentos.Where(d => pedidos.Contains(d.DocumentoId)).ToList(), PendientesSinFecha = null })
                .Where(l => l.Documentos.Count > 0)
                .ToList();
            var cubiertos = lotes.SelectMany(l => l.Documentos).Select(d => d.DocumentoId).Distinct().Count();

            // Sin ningún lote no hay nada que revisar: el cajón diría «Nada que reclamar a esta Empresa», que aquí confunde. Solo el
            // aviso de los no cubiertos, y la selección queda como estaba para que el Gestor CAE decida qué hacer con ella.
            if (lotes.Count > 0)
            {
                _lotesReclamacion = lotes;
                _reclamacionEnviada = false;
                _reclamacionVisible = true;
            }

            if (cubiertos < ids.Count)
                ToastService.Mostrar(Textos["ToastReclamarLoteFuera", ids.Count - cubiertos, ids.Count].Value, TonoToast.Advertencia);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // La página se retiró mientras se preparaba: no hay nada que decir.
        }
        catch (Exception)
        {
            if (ContextoSigueSiendo(contexto))
                ToastService.Mostrar(Textos["ToastReclamarLoteError"].Value, TonoToast.Error);
        }
        finally
        {
            if (ContextoSigueSiendo(contexto))
                _preparandoReclamacion = false;
        }
    }

    // El cajón avisa tras cada lote enviado, pero puede quedar otro por revisar: la selección se suelta al cerrarlo, no antes.
    private void AlEnviarseReclamacion() => _reclamacionEnviada = true;

    private void CambiarReclamacionVisible(bool visible)
    {
        if (visible)
            return;

        _reclamacionVisible = false;
        _lotesReclamacion = null;
        if (_reclamacionEnviada)
        {
            _reclamacionEnviada = false;
            _seleccionados.Clear();
        }
    }

    private async Task ConfirmarEliminarLoteAsync()
    {
        if (_eliminandoLote || _desechado)
            return;

        // Se lee todo antes del await, y el número de pedidos se guarda: sin él
        // no hay forma de distinguir después «hizo todo lo pedido» de «hizo
        // parte», porque el DTO solo dice cuántos borró.
        var pedidos = _seleccionados.ToList();
        var token = _ciclo.Token;
        var contexto = _contextoVigente;

        // Una selección vacía no se manda: el validador la rechazaría y el
        // fallo acabaría presentado como «no pudimos eliminar», que sugiere una
        // avería donde solo había un lote que se quedó sin filas —p. ej. porque
        // la lista se recargó con la modal abierta.
        if (pedidos.Count == 0)
        {
            _confirmarEliminarLoteVisible = false;
            return;
        }

        _eliminandoLote = true;

        try
        {
            var resultado = await Mediator.Send(new EliminarDocumentosCommand(pedidos), token);

            // Un Result fallido no traía DTO: leer .Valor sin mirar esto
            // reventaba, y la excepción acababa en el catch de abajo con un
            // texto genérico que se comía el motivo que dio el servidor.
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            var dto = resultado.Valor;
            var completo = dto.Eliminados == pedidos.Count && dto.Errores.Count == 0;

            // FS-09: el aviso ofrece «Deshacer» sobre los que sí cayeron. Sin él, la
            // única salida era pedir a un Administrador del Tenant que los recuperase
            // uno a uno desde Auditoría, pantalla que el resto de roles no abre.
            IReadOnlyList<Guid> eliminados = dto.IdsEliminados ?? [];

            // Tres desenlaces, no dos. Un lote que borró MENOS de lo pedido no
            // es un éxito aunque no traiga ni un error: la lista de errores no
            // es la medida de lo hecho, el recuento sí. Y cero borrados no es
            // un logro que anunciar en tono de éxito.
            ToastService.Mostrar(
                completo
                    ? $"{dto.Eliminados} documento(s) eliminado(s)."
                    : dto.Eliminados == 0
                        ? $"No se eliminó ningún documento de los {pedidos.Count} seleccionados.{DetalleDeErrores(dto.Errores)}"
                        : $"{dto.Eliminados} de {pedidos.Count} eliminado(s); el resto sigue en la lista.{DetalleDeErrores(dto.Errores)}",
                completo ? TonoToast.Exito : dto.Eliminados == 0 ? TonoToast.Error : TonoToast.Advertencia,
                eliminados.Count > 0 ? Textos["ToastAccionDeshacer"].Value : null,
                eliminados.Count > 0 ? () => DeshacerEliminarLoteAsync(eliminados) : null);

            // Se retiran solo las fichas de los que cayeron (IdsEliminados); un
            // superviviente conserva la suya, con su edición sin guardar si la tenía.
            if (dto.Eliminados > 0)
                WorkspaceService.RetirarSiEstaAbierto(EntidadWorkspace.Documento, dto.IdsEliminados ?? pedidos);

            // El aviso se da siempre (la baja ocurrió y quien la pidió tiene que poder
            // deshacerla), pero la pantalla solo se toca si sigue siendo la misma: el
            // contexto se comprueba DESPUÉS del await, no solo en el finally. Aquí además se
            // vaciaba la selección, que al cambiar de contexto ya es la que
            // acaba de hacer quien está mirando ahora.
            if (ContextoSigueSiendo(contexto))
            {
                _seleccionados.Clear();
                _confirmarEliminarLoteVisible = false;
                await RecargarAsync();
            }
        }
        catch (Exception)
        {
            ToastService.Mostrar("No pudimos eliminar los documentos seleccionados. Intenta nuevamente.", TonoToast.Error);
        }
        finally
        {
            if (ContextoSigueSiendo(contexto))
                _eliminandoLote = false;
        }
    }

    /// <summary>
    /// FS-09 (auditoría UX de flujos sin salida, 2026-09-24): «Deshacer» del aviso
    /// de una eliminación en lote. Restaura los que el lote sí eliminó, uno a uno
    /// con <see cref="RestaurarDocumentoCommand"/>.
    /// </summary>
    private bool _restaurandoLote;

    private async Task DeshacerEliminarLoteAsync(IReadOnlyList<Guid> ids)
    {
        if (_desechado || _restaurandoLote)
            return;

        _restaurandoLote = true;
        var token = _ciclo.Token;

        try
        {
            var r = await RestauracionEnLote.RestaurarAsync(ids, id => Mediator.Send(new RestaurarDocumentoCommand(id), token));

            ToastService.Mostrar(
                r.Errores.Count == 0
                    ? Textos["ToastLoteRestaurados", r.Restaurados].Value
                    : Textos["ToastLoteRestauradosConErrores", r.Restaurados, r.Errores.Count, string.Join(" ", r.Errores)].Value,
                r.Errores.Count == 0 ? TonoToast.Exito : TonoToast.Advertencia);

            if (r.Restaurados > 0)
                await RecargarAsync();
        }
        finally
        {
            _restaurandoLote = false;
        }
    }

    /// <summary>
    /// Los motivos que dio el servidor, si los dio. El handler devuelve mensajes
    /// ya redactados y sin Id, así que no se pueden atribuir a una fila
    /// concreta: se muestran tal cual, que es más de lo que dice callarlos.
    /// </summary>
    private static string DetalleDeErrores(IReadOnlyList<string> errores) =>
        errores.Count == 0 ? string.Empty : " " + string.Join(" ", errores);

    // --- P3-31: atajos de teclado j/k/x/Enter ---

    private string ObtenerClaseFila(DocumentoListaDto item)
    {
        var tinte = item.Estado switch
        {
            EstadoDocumento.Faltante or EstadoDocumento.Vencido => "fila-tintada-peligro",
            EstadoDocumento.Urgente or EstadoDocumento.EnToleranciaMensual => "fila-tintada-aviso",
            _ => null,
        };
        var foco = item.Id == _idEnfocado ? "fila-enfocada" : null;
        // «fila-pulsable»: un clic en la fila abre la vista rápida. QuickGrid no deja poner @onclick en
        // el <tr>: lo atiende el oyente delegado de atajos-lista.js, que pulsa «.nombre-abre-vista-rapida».
        return string.Join(' ', new[] { "fila-pulsable", foco, tinte }.Where(c => c is not null));
    }

    private async Task ManejarAtajoAsync(string tecla)
    {
        var visibles = ElementosVisibles;
        if (visibles.Count == 0) return;

        switch (tecla)
        {
            // j/k recorren Documentos, no filas: agrupada por vínculo, un Documento repite fila y el foco no avanzaría.
            case "j":
                {
                    var ids = visibles.Select(e => e.Id).Distinct().ToList();
                    var indiceActual = _idEnfocado is null ? -1 : ids.IndexOf(_idEnfocado.Value);
                    _idEnfocado = ids[Math.Min(indiceActual + 1, ids.Count - 1)];
                    break;
                }
            case "k":
                {
                    var ids = visibles.Select(e => e.Id).Distinct().ToList();
                    var indiceActual = _idEnfocado is null ? 0 : ids.IndexOf(_idEnfocado.Value);
                    _idEnfocado = ids[Math.Max(indiceActual - 1, 0)];
                    break;
                }
            case "x":
                if (_cargando || _errorCarga) break; // no hay una lista vigente a la vista sobre la que marcar
                if (_idEnfocado is { } idAlternar)
                    AlternarSeleccion(idAlternar, !_seleccionados.Contains(idAlternar));
                break;
            case "Enter":
                if (_idEnfocado is { } idAbrir)
                {
                    // Enter abre la vista previa (el panel del documento), como el propietario de la fila.
                    await AbrirPanelAsync(idAbrir);
                }
                break;
        }

        StateHasChanged();
    }

    // --- Patrón único de lista (Project-Hydra-Negocio/tecnico/CONTRATO-PATRON-PANTALLA-LISTA-2026-09-28.md) ---

    /// <summary>
    /// Propietario de la fila, clic en la fila y Enter sobre la fila enfocada: la vista previa (pieza 6). En
    /// Documentos es el panel del Context Workspace, que ya existe; el contrato prohíbe sumarle un drawer.
    /// </summary>
    private Task AbrirPanelAsync(Guid id, string pestana = "informacion")
    {
        var nombre = _elementosPagina.FirstOrDefault(e => e.Id == id)?.NombreEnPantalla
            ?? _avisosEspecificos.FirstOrDefault(a => a.Id == id)?.Documento;
        return nombre is null
            ? Task.CompletedTask
            : WorkspaceService.AbrirAsync(EntidadWorkspace.Documento, id, nombre, pestana);
    }

    /// <summary>Pestaña de la vista rápida a la que lleva la ventana de la celda «Plataformas».</summary>
    private const string PestanaValidacion = "validacion";

    /// <summary>
    /// Primera fila de la página (contando desde cero) en la que la ventana de «Plataformas» se abre hacia
    /// arriba. La tabla va en un envoltorio que desplaza en horizontal y que, por eso, recorta en vertical:
    /// una ventana que sobresale por debajo de la tabla le mete desplazamiento vertical propio, y una que
    /// sobresale por arriba queda recortada sin forma de alcanzarla. Con seis filas y la cabecera por
    /// encima caben los 280 px que el panel mide como mucho.
    /// </summary>
    private const int PrimeraFilaConVentanaHaciaArriba = 6;

    private VentanaContextoColocacion ColocacionVentanaPlataformas(Guid id) =>
        _elementosPagina.FindIndex(e => e.Id == id) >= PrimeraFilaConVentanaHaciaArriba
            ? VentanaContextoColocacion.ArribaCentro
            : VentanaContextoColocacion.AbajoCentro;

    private void AbrirGuardarFiltro()
    {
        _mensajeErrorFiltro = null;
        _mostrarGuardarFiltro = true;
    }

    private IReadOnlyList<OpcionEstado> OpcionesFiltrosGuardados =>
        _filtrosGuardados.Select(f => new OpcionEstado(f.Id.ToString(), f.Nombre)).ToList();

    private string EtiquetaFiltroBusqueda => Textos["ChipBusqueda", _busqueda].Value;

    private string EtiquetaFiltroTipo =>
        Textos["ChipTipo", _opcionesTipo.FirstOrDefault(o => o.Valor == _tipoFiltro)?.Texto ?? Textos["ChipOpcionDesconocida"].Value].Value;

    private string EtiquetaFiltroPlataforma =>
        Textos["ChipPlataforma", _opcionesPlataforma.FirstOrDefault(o => o.Valor == _plataformaFiltro)?.Texto ?? Textos["ChipOpcionDesconocida"].Value].Value;

    private string EtiquetaFiltroAmbito =>
        Textos["ChipAmbito", _ambitoFiltro == nameof(AmbitoAplicacion.Cliente) ? Textos["ChipAmbitoCliente"].Value : _ambitoFiltro].Value;

    /// <summary>«N documentos»; con filtros, dice que el número es el de los que coinciden.</summary>
    private string TextoConteo
    {
        get
        {
            var uno = _totalElementos == 1;
            var clave = HayFiltrosActivos
                ? (uno ? "ConteoUnoFiltrado" : "ConteoVariosFiltrado")
                : (uno ? "ConteoUno" : "ConteoVarios");
            return Textos[clave, _totalElementos].Value;
        }
    }

    // --- P3-31: filtros guardados ---

    private async Task AplicarFiltroGuardadoAsync(string idTexto)
    {
        if (!Guid.TryParse(idTexto, out var id)) return;

        var filtro = _filtrosGuardados.FirstOrDefault(f => f.Id == id);
        if (filtro is null) return;

        FiltrosDocumentosJson? valores;
        try
        {
            valores = JsonSerializer.Deserialize<FiltrosDocumentosJson>(filtro.ValoresJson);
        }
        catch (JsonException)
        {
            // Un JSON que no encaja (p. ej. «VenceEnDias» como texto) es un filtro que no se puede aplicar, no un fallo de la pantalla.
            return;
        }
        if (valores is null) return;

        _busqueda = valores.Busqueda ?? string.Empty;
        _ambitoFiltro = valores.Ambito ?? string.Empty;
        _estadoFiltro = EstadosValidos(valores.Estado);
        _tipoFiltro = IdValido(valores.Tipo);
        _plataformaFiltro = IdValido(valores.Plataforma);
        _propietarioFiltro = IdValido(valores.Propietario);
        // Un filtro guardado antes de D-19 no trae «Estado en la plataforma»: queda sin ese filtro.
        _estadoPlataformaFiltro = EstadoPlataformaValido(valores.EstadoPlataforma);
        // «Vence en» se guarda como días y se aplica desde hoy; uno guardado antes de D-21 no lo trae y queda sin él. Igual
        // «Pendiente de revisión IA».
        _venceEnFiltro = VenceEnValido(valores.VenceEnDias?.ToString(CultureInfo.InvariantCulture));
        _revisionIaFiltro = valores.RevisionIa == true;
        // Igual: uno guardado antes de D-19 no trae la agrupación y se aplica sin agrupar. Una clave que ya no existe cae
        // también en «sin agrupar». Cambiar de agrupación reinicia los grupos abiertos, como al restaurar la vista recordada.
        _agrupacion = AgrupacionDeLaUrl(valores.Agrupar);
        _gruposPlegados.Clear();
        _gruposPlegados.Add(ObtenerDocumentosQuery.GrupoSin);
        _tiposElegidos.Clear();

        // Todos van también a la URL, y en una sola llamada. Sin esto, el
        // filtro guardado duraba hasta la siguiente pasada de parámetros:
        // OnParametersSet re-sincroniza desde la URL, que seguía con los
        // filtros de antes, y los devolvía encima de lo recién aplicado. Es el
        // mismo defecto que tenía "Quitar los filtros".
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = valores.Busqueda,
            [nameof(Estado)] = valores.Estado,
            [nameof(Ambito)] = valores.Ambito,
            [nameof(Tipo)] = _tipoFiltro,
            [nameof(Plataforma)] = _plataformaFiltro,
            [nameof(Propietario)] = _propietarioFiltro,
            [nameof(EstadoPlataforma)] = _estadoPlataformaFiltro,
            [nameof(VenceEn)] = _venceEnFiltro,
            [nameof(PendienteRevisionIa)] = RevisionIaEnUrl(RevisionIaActiva),
            [AgrupacionDeLista.Parametro] = Agrupaciones.ParaUrl(ClaveDeAgrupacion),
        });
        await RecargarAsync();
    }

    // --- Vista recordada (pieza compartida VistaRecordadaDeListado) ---

    /// <summary>
    /// Lista blanca de los parámetros de VISTA de la URL del listado principal: lo que recuerda y restaura
    /// la vista recordada (<see cref="VistaRecordadaDeListado"/>), con la grafía con la que esta página los
    /// escribe; la búsqueda libre (<c>q</c>) es de la vista pero no se recuerda. No son vista <c>Pestana</c> ni los enlaces profundos (<see cref="DocumentoId"/>,
    /// <see cref="TipoDocumentoId"/>…). Desde D-19 (2026-11-13) también son vista «Estado en la plataforma» y la agrupación
    /// (<c>agrupar</c>). Los filtros guardados de esta pantalla son anteriores a la pieza compartida y conservan su propio
    /// JSON (<see cref="FiltrosDocumentosJson"/>), con «Estado en la plataforma» y la agrupación (campos opcionales: uno antiguo los quita) pero sin el orden de columna.
    /// </summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista =
        ["q", nameof(Estado), nameof(Ambito), nameof(Tipo), nameof(Plataforma), nameof(EstadoPlataforma), nameof(VenceEn),
            nameof(PendienteRevisionIa), nameof(Propietario), "orden", AgrupacionDeLista.Parametro];

    private readonly ConexionVistaRecordada _vistaRecordada = new();

    /// <summary>
    /// La vista recordada (o la de inicio, al restablecer) define la vista entera: lo que no trae se quita.
    /// Cada valor pasa por la misma validación que el de la URL en <see cref="OnParametersSet"/> (un estado
    /// que ya no existe o un Id que no es Guid se ignoran). La URL se escribe en una sola navegación y se
    /// recarga aquí.
    /// </summary>
    private async Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        _busqueda = vista.GetValueOrDefault("q") ?? string.Empty;
        _estadoFiltro = EstadosValidos(vista.GetValueOrDefault(nameof(Estado)));
        _ambitoFiltro = vista.GetValueOrDefault(nameof(Ambito)) ?? string.Empty;
        _tipoFiltro = IdValido(vista.GetValueOrDefault(nameof(Tipo)));
        _plataformaFiltro = IdValido(vista.GetValueOrDefault(nameof(Plataforma)));
        _estadoPlataformaFiltro = EstadoPlataformaValido(vista.GetValueOrDefault(nameof(EstadoPlataforma)));
        _venceEnFiltro = VenceEnValido(vista.GetValueOrDefault(nameof(VenceEn)));
        _revisionIaFiltro = RevisionIaValida(vista.GetValueOrDefault(nameof(PendienteRevisionIa)));
        _propietarioFiltro = IdValido(vista.GetValueOrDefault(nameof(Propietario)));
        var cambiaElOrden = LeerOrden(vista.GetValueOrDefault("orden"));
        // Misma lectura que la de la URL: una clave que ya no existe cae en «sin agrupar», nunca en una agrupación a medias.
        _agrupacion = AgrupacionDeLaUrl(vista.GetValueOrDefault(AgrupacionDeLista.Parametro));
        _gruposPlegados.Clear();
        _gruposPlegados.Add(ObtenerDocumentosQuery.GrupoSin);
        _tiposElegidos.Clear();
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            [nameof(Estado)] = _estadoFiltro,
            [nameof(Ambito)] = _ambitoFiltro,
            [nameof(Tipo)] = _tipoFiltro,
            [nameof(Plataforma)] = _plataformaFiltro,
            [nameof(EstadoPlataforma)] = _estadoPlataformaFiltro,
            [nameof(VenceEn)] = _venceEnFiltro,
            [nameof(PendienteRevisionIa)] = RevisionIaEnUrl(RevisionIaActiva),
            [nameof(Propietario)] = _propietarioFiltro,
            ["orden"] = _orden.EnUrl,
            [AgrupacionDeLista.Parametro] = Agrupaciones.ParaUrl(ClaveDeAgrupacion),
        });

        // Con otro orden la rejilla se remonta en el siguiente render y pide ella los datos:
        // refrescar además la saliente sería pedirlos dos veces.
        if (cambiaElOrden && _paginacion.CurrentPageIndex == 0)
            StateHasChanged();
        else
            await RecargarAsync();
    }

    /// <summary>
    /// P1-E2b: el modal «Guardar filtro» abre siempre con el nombre vacío, así que hay algo
    /// que perder en cuanto se ha escrito uno. Lo lee el ModalFormulario (guardián de la X, Escape, el fondo y «Cancelar», y aviso de
    /// navegación); cerrado (también tras guardar) nunca.
    /// </summary>
    private bool HayCambiosSinGuardar => _mostrarGuardarFiltro && !string.IsNullOrWhiteSpace(_nombreFiltroNuevo);

    private void CerrarModalGuardarFiltro(bool visible)
    {
        _mostrarGuardarFiltro = visible;
        if (!visible)
        {
            // Cancelar descarta el nombre: reabrir el modal sin tocarlo no es un cambio.
            _nombreFiltroNuevo = string.Empty;
            _mensajeErrorFiltro = null;
        }
    }

    private async Task GuardarFiltroActualAsync()
    {
        // Sin guarda, dos clics —o un clic mientras el botón todavía se estaba
        // deshabilitando— guardaban dos filtros con el mismo nombre.
        if (_guardandoFiltro || _desechado) return;
        if (string.IsNullOrWhiteSpace(_nombreFiltroNuevo)) return;

        var nombre = _nombreFiltroNuevo;
        var token = _ciclo.Token;
        var contexto = _contextoVigente;

        var valoresJson = JsonSerializer.Serialize(new FiltrosDocumentosJson(
            string.IsNullOrWhiteSpace(_busqueda) ? null : _busqueda,
            string.IsNullOrWhiteSpace(_ambitoFiltro) ? null : _ambitoFiltro,
            string.IsNullOrWhiteSpace(_estadoFiltro) ? null : _estadoFiltro,
            string.IsNullOrWhiteSpace(_tipoFiltro) ? null : _tipoFiltro,
            string.IsNullOrWhiteSpace(_plataformaFiltro) ? null : _plataformaFiltro,
            string.IsNullOrWhiteSpace(_propietarioFiltro) ? null : _propietarioFiltro,
            string.IsNullOrWhiteSpace(_estadoPlataformaFiltro) ? null : _estadoPlataformaFiltro,
            Agrupaciones.ParaUrl(ClaveDeAgrupacion),
            VenceEnDiasPedido,
            RevisionIaActiva ? true : null));

        _guardandoFiltro = true;
        _mensajeErrorFiltro = null;

        try
        {
            var resultado = await Mediator.Send(
                new GuardarFiltroCommand(PantallasConFiltrosGuardados.Documentos, nombre, valoresJson), token);

            if (resultado.EsFallido)
            {
                // Como el resto del guardado: solo si el contexto sigue siendo el que lo pidió (otro contexto reinició el modal).
                if (ContextoSigueSiendo(contexto))
                    _mensajeErrorFiltro = resultado.Error.Mensaje;
                return;
            }

            var guardados = await Mediator.Send(new ObtenerFiltrosGuardadosQuery(PantallasConFiltrosGuardados.Documentos), token);
            ToastService.Mostrar("Filtro guardado.", TonoToast.Exito);

            // La pantalla solo se toca si sigue siendo la misma: el contexto se
            // comprueba DESPUÉS del await, no solo en el finally. El nombre a medio
            // escribir y la modal abierta pueden ser ya de otra operación.
            if (ContextoSigueSiendo(contexto))
            {
                _filtrosGuardados = guardados;
                _mostrarGuardarFiltro = false;
                _nombreFiltroNuevo = string.Empty;
            }
        }
        finally
        {
            if (ContextoSigueSiendo(contexto))
                _guardandoFiltro = false;
        }
    }

    private void PedirEliminarFiltroGuardado(string idTexto) =>
        _filtroGuardadoAEliminar = _filtrosGuardados.FirstOrDefault(f => f.Id.ToString() == idTexto);

    private async Task ConfirmarEliminarFiltroGuardadoAsync()
    {
        if (_desechado || _eliminandoFiltroGuardado || _filtroGuardadoAEliminar is not { } filtro)
            return;

        var token = _ciclo.Token;
        _eliminandoFiltroGuardado = true;
        try
        {
            var resultado = await Mediator.Send(new EliminarFiltroGuardadoCommand(filtro.Id), token);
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
        catch (Exception) when (!token.IsCancellationRequested)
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
        ["ambito"] = _ambitoFiltro,
        ["estado"] = _estadoFiltro,
        ["tipo"] = _tipoFiltro,
        ["plataforma"] = _plataformaFiltro,
        ["propietario"] = _propietarioFiltro,
        ["estadoPlataforma"] = _estadoPlataformaFiltro,
        ["venceEn"] = _venceEnFiltro,
        ["pendienteRevisionIa"] = RevisionIaEnUrl(RevisionIaActiva),
        ["agrupar"] = _agruparPorAmbito ? "ambito" : null,
        ["orden"] = _ordenExportar,
        ["desc"] = _descendenteExportar ? "true" : null,
    };
}
