using Microsoft.JSInterop;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Visitas.Commands;
using CaeManager.Application.Visitas.Commands.EnviarPaqueteAcreditacionVisita;
using CaeManager.Application.Visitas.Commands.MarcarDocumentacionGestionada;
using CaeManager.Application.Visitas.Commands.QuitarMarcaDocumentacionGestionada;
using CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita;
using CaeManager.Application.Visitas.Commands.MarcarNotificadoCliente;
using CaeManager.Application.Visitas.Commands.ReactivarVisita;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ObtenerAvisoVisita;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Visitas;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Visitas.Pages;

/// <summary>
/// Visita 360, primer incremento («con lo que ya viaja»). Compone con las MISMAS consultas y
/// comandos que el Drawer «Detalle de la visita» del listado —mismo alcance y misma RLS— la
/// tarjeta de identidad, las pestañas y el lateral. El Drawer se conserva como
/// consulta rápida desde «Ver».
///
/// <para>
/// <b>Qué se carga depende de la rama</b>, igual que en el Drawer: cancelada, nada más; el
/// Centro requiere gestión CAE, la documentación y —solo si se gestiona por correo— la
/// solicitud; el Centro no requiere gestión CAE, el aviso. La rama «requiere gestión CAE y
/// no se gestiona por correo» se ve como hoy (solo la comprobación previa): distinguir
/// plataforma de «sin canal» necesita los canales del Centro, que este detalle no trae.
/// </para>
///
/// <para>
/// <b>Rol Consulta</b> (decisión del 2026-10-08): conserva «Copiar solicitud» y «Copiar
/// aviso». «Enviar por correo» y «Descargar ZIP» no se le pintan, y quien lo decide de verdad
/// es <see cref="ObtenerPaqueteDocumentalVisitaQuery"/>, que le niega el zip.
/// </para>
/// </summary>
public partial class VisitaDetalle : CaeManager.Web.Components.PaginaInteractiva
{
    internal const string PestanaComprobacion = "comprobacion";
    internal const string PestanaPaquete = "paquete";
    internal const string PestanaAviso = "aviso";
    internal const string PestanaFicha = "ficha";
    internal const string PestanaHistorial = "historial";

    [Parameter] public Guid VisitaId { get; set; }

    /// <summary>Pestaña activa, en la URL (sin parámetro = la primera de la rama).</summary>
    [Parameter, SupplyParameterFromQuery(Name = "pestana")] public string? Pestana { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private DetalleVisitaDto? _detalle;
    private bool _cargando = true;
    private bool _error;
    /// <summary>
    /// La consulta devolvió null: la ficha no está en el Tenant activo (o no existe; es el mismo estado, § 4.5).
    /// No es un fallo transitorio, así que no lleva «Reintentar»: lo pinta <c>FichaNoEncontrada</c>.
    /// </summary>
    private bool _noEncontrada;
    private DrawerGestionDocumento? _drawerGestion;

    private Task CorregirDocumentoAsync(DocumentoVisitaItemDto item) =>
        _puedeEscribir && CompruebaDocumentacion && _documentacion is { } documentacion
            ? _drawerGestion?.AbrirParaIncidenciaAsync(item.DocumentoId, item.TipoDocumentoId, item.TrabajadorId,
                item.TrabajadorId is null ? documentacion.EmpresaId : null) ?? Task.CompletedTask
            : Task.CompletedTask;

    private async Task DocumentoGuardadoAsync()
    {
        if (CompruebaDocumentacion)
            await CargarDocumentacionAsync();
        // Lo que se acaba de renovar puede entrar ya en el paquete.
        if (EsPorCorreo)
            await CargarSolicitudCorreoAsync(_cargaDetalle);
    }

    /// <summary>
    /// Visita que esta instancia tiene cargada: Blazor reutiliza la instancia al pasar de una
    /// Visita a otra y al cambiar la pestaña en la URL; solo lo primero recarga.
    /// </summary>
    private Guid? _visitaCargada;

    // Abrir otra Visita mientras la anterior aún carga: la respuesta que llegue tarde no
    // puede pintar la Visita equivocada (mismo contador que el Drawer del listado).
    private int _cargaDetalle;
    private int _cargaDocumentacion;

    private DocumentacionVisitaDto? _documentacion;
    private bool _cargandoDocumentacion;
    private bool _errorDocumentacion;

    private AvisoVisitaDto? _aviso;
    private bool _cargandoAviso;
    private string? _errorAviso;

    private SolicitudAccesoCorreoDto? _solicitudCorreo;
    private bool _cargandoSolicitudCorreo;
    private string? _errorSolicitudCorreo;

    private bool _preparandoEnvioPaquete;
    private string? _avisoEnvioPaquete;
    private bool _composerPaqueteVisible;
    private AdjuntoParaEnviarDto? _adjuntoPaquete;
    // Lo que dejó fuera el ZIP adjunto, dicho por el propio ZIP: una lectura aparte podría no coincidir con él.
    private LoQueNoViaja? _fueraDelAdjunto;

    private bool _marcandoNotificado;
    private bool _marcandoDocumentacionGestionada;
    [Inject] private IJSRuntime InteropFirmas { get; set; } = default!;
    private (Guid Id, Guid Version, DateOnly DiaPreparacion, RevisionFirmas? Revision)? _visitaDelPaquete;
    private bool _editarVisible;
    private bool _editarContactoVisible;

    private static bool TieneContacto(DetalleVisitaDto visita) =>
        !string.IsNullOrWhiteSpace(visita.ContactoNombre) || !string.IsNullOrWhiteSpace(visita.ContactoTelefono)
        || !string.IsNullOrWhiteSpace(visita.ContactoCorreo);

    /// <summary>
    /// Recomendaciones de la Visita: solo las que salen de la documentación ya cargada y de las fechas
    /// (<see cref="RecomendacionesVisita"/>). Lista vacía = la sección no se pinta.
    /// </summary>
    private IReadOnlyList<RecomendacionVisita> Recomendaciones(DocumentacionVisitaDto documentacion) =>
        _detalle is { } visita
            ? RecomendacionesVisita.Calcular(documentacion, visita.EmpresaRazonSocial, visita.FechaInicio, visita.FechaFin, Hoy, visita.EstaCancelada)
            : [];

    private string TextoRecomendacion(RecomendacionVisita recomendacion)
    {
        var tipos = string.Join(", ", recomendacion.TiposDocumento);
        var fecha = recomendacion.Fecha?.ToString("dd/MM/yyyy") ?? string.Empty;
        return recomendacion.Tipo switch
        {
            TipoRecomendacionVisita.DocumentacionPendiente => Textos["RecomendacionDocumentacionPendiente", recomendacion.Sujeto, tipos],
            TipoRecomendacionVisita.DocumentacionVencida => Textos["RecomendacionDocumentacionVencida", recomendacion.Sujeto, tipos],
            TipoRecomendacionVisita.VenceAntesDeLaEntrada => Textos["RecomendacionVenceAntesDeLaEntrada", recomendacion.Sujeto, tipos, fecha],
            TipoRecomendacionVisita.VencidoEnTolerancia => Textos["RecomendacionVencidoEnTolerancia", recomendacion.Sujeto, tipos, fecha],
            TipoRecomendacionVisita.YaVencido => Textos["RecomendacionYaVencido", recomendacion.Sujeto, tipos, fecha],
            _ => Textos["RecomendacionVenceDuranteLaVisita", recomendacion.Sujeto, tipos, fecha],
        };
    }

    private bool _visorVisible;
    private Guid _visorDocumentoId;
    private string _visorTitulo = string.Empty;

    private bool _confirmarCancelarVisible;
    private string _motivoCancelacion = string.Empty;
    private bool _cancelando;

    private bool _confirmarReactivarVisible;
    private string _motivoReactivacion = string.Empty;
    private bool _reactivando;
    private bool _deshaciendoCancelacion;

    private bool _confirmarReaperturaVisible;
    private string _motivoReapertura = string.Empty;
    private bool _reabriendo;

    private string _pestana = PestanaComprobacion;
    private IReadOnlySet<string> _estadosMarcados = new HashSet<string>();
    private readonly HashSet<string> _gruposPlegados = [];

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
        [new BreadcrumbElemento(Textos["TituloPagina"]), new BreadcrumbElemento(_detalle?.CentroNombre ?? "…")];

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            NavigationManager.NavigateTo("/visitas");
    }

    /// <summary>
    /// Mismo criterio que <c>SoloConEscritura</c>: los roles con escritura. Solo decide qué se
    /// pinta; quien autoriza es cada comando y, para el paquete, su consulta.
    /// </summary>
    private bool _puedeEscribir;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    protected override async Task OnInitializedAsync()
    {
        if (EstadoAutenticacion is not null)
        {
            var usuario = (await EstadoAutenticacion).User;
            _puedeEscribir = CaeManager.Infrastructure.Identity.Roles.ConEscrituraCsv.Split(',').Any(usuario.IsInRole);
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_visitaCargada != VisitaId)
        {
            _visitaCargada = VisitaId;
            await CargarAsync();
        }

        AdoptarPestana();
    }

    // ---------------------------------------------------------------- Ramas

    private bool EsCancelada => _detalle is { EstaCancelada: true };
    private bool EsSinGestionCae => _detalle is { CentroRequiereGestionCae: false };
    private bool EsPorCorreo => _detalle is { CentroRequiereGestionCae: true, CentroGestionadoPorCorreo: true };

    /// <summary>Con gestión CAE y sin cancelar: la única rama que comprueba documentación.</summary>
    private bool CompruebaDocumentacion => _detalle is { EstaCancelada: false, CentroRequiereGestionCae: true };

    /// <summary>La antelación solo existe con tramo calculado y sin cancelar; es la única caja de «Ficha».</summary>
    private bool HayAntelacion => _detalle is { EstaCancelada: false, Tramo: not null };

    /// <summary>
    /// Las pestañas de la rama de la visita y, la última, «Ficha» cuando tiene alguna caja que
    /// enseñar: una pestaña vacía no se pinta.
    /// </summary>
    private IReadOnlyList<PestanaDefinicion> Pestanas =>
    [
        .. PestanasDeLaRama,
        .. HayAntelacion ? [new PestanaDefinicion(PestanaFicha, Comunes["PestanaFicha"])] : Array.Empty<PestanaDefinicion>(),
        new PestanaDefinicion(PestanaHistorial, Textos["Visita360PestanaHistorial"])
    ];

    private IReadOnlyList<PestanaDefinicion> PestanasDeLaRama
    {
        get
        {
            if (EsSinGestionCae)
                return [new PestanaDefinicion(PestanaAviso, Textos["SubtituloAvisoVisita"])];

            var comprobacion = new PestanaDefinicion(PestanaComprobacion, Textos["SubtituloComprobacionPrevia"])
            {
                Contador = CompruebaDocumentacion && _documentacion is { } documentacion
                    ? new ContadorPestana(
                        Visitas.TotalTrabajadores(documentacion),
                        Textos["Visita360ContadorTrabajadores", Visitas.TotalTrabajadores(documentacion)],
                        EnAlerta: documentacion.Trabajadores.Any(t => NoPuedeAcreditarse(t.Documentacion)))
                    : null
            };

            return EsPorCorreo
                ? [comprobacion, new PestanaDefinicion(PestanaPaquete, Textos["Visita360PestanaPaquete"])]
                : [comprobacion];
        }
    }

    private void AdoptarPestana()
    {
        var validas = Pestanas.Select(p => p.Id).ToList();
        _pestana = Pestana is { } pedida && validas.Contains(pedida) ? pedida : validas[0];
    }

    private void CambiarPestana(string pestana)
    {
        _pestana = pestana;
        var primera = Pestanas[0].Id;
        NavigationManager.ActualizarFiltroEnUrl("pestana", pestana == primera ? null : pestana, estadoHistorial: null);
    }

    // ---------------------------------------------------------------- Carga

    private async Task CargarAsync()
    {
        var carga = ++_cargaDetalle;
        ++_cargaDocumentacion;
        _cargando = true;
        _error = false;
        _noEncontrada = false;
        // Ningún motivo escrito para una versión anterior se aplica a la ficha nueva.
        CerrarReapertura();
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
        _estadosMarcados = new HashSet<string>();

        try
        {
            var detalle = await Mediator.Send(new ObtenerDetalleVisitaQuery(VisitaId));
            if (carga != _cargaDetalle)
                return;

            // No encontrada y fuera de alcance se ven igual que un fallo de carga: la pantalla
            // no revela si la Visita existe en otra organización.
            if (detalle is null)
            {
                _noEncontrada = true;
                return;
            }

            _detalle = detalle;
            AdoptarPestana();
            _cargando = false;
            StateHasChanged();

            if (detalle.EstaCancelada)
            {
                // FS-11: sin acciones operativas que cargar para una cancelada.
            }
            else if (detalle.CentroRequiereGestionCae)
            {
                if (detalle.CentroGestionadoPorCorreo)
                    await CargarSolicitudCorreoAsync(carga);
                if (carga == _cargaDetalle)
                    await CargarDocumentacionAsync();
            }
            else
                await CargarAvisoAsync(carga);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (carga == _cargaDetalle)
                _error = true;
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargando = false;
        }
    }

    private async Task CargarAvisoAsync(int carga)
    {
        _cargandoAviso = true;
        try
        {
            var resultado = await Mediator.Send(new ObtenerAvisoVisitaQuery(VisitaId));
            if (carga != _cargaDetalle) return;

            if (resultado.EsFallido)
                _errorAviso = resultado.Error.Mensaje;
            else
                _aviso = resultado.Valor;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

    /// <summary>No consta nada que el paquete deje fuera; un archivo que no se abre solo se sabe al armarlo. Con la solicitud sin cargar, fallida o releyéndose no consta.</summary>
    private bool PaqueteViajaEntero =>
        !_cargandoSolicitudCorreo && _solicitudCorreo is not null && Visitas.AvisoFueraDelPaquete(_solicitudCorreo, Textos) is null;

    private async Task CargarSolicitudCorreoAsync(int carga)
    {
        _cargandoSolicitudCorreo = true;
        try
        {
            var resultado = await Mediator.Send(new ObtenerSolicitudAccesoCorreoQuery(VisitaId));
            if (carga != _cargaDetalle) return;

            // Al releerla tras guardar un documento, un fallo no deja a la vista la anterior.
            _errorSolicitudCorreo = resultado.EsFallido ? resultado.Error.Mensaje : null;
            _solicitudCorreo = resultado.EsFallido ? null : resultado.Valor;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (carga == _cargaDetalle)
                (_solicitudCorreo, _errorSolicitudCorreo) = (null, null);
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargandoSolicitudCorreo = false;
        }
    }

    private async Task CargarDocumentacionAsync()
    {
        var carga = ++_cargaDocumentacion;
        _cargandoDocumentacion = true;
        _errorDocumentacion = false;
        _documentacion = null;

        try
        {
            var documentacion = await Mediator.Send(new ObtenerDocumentacionVisitaQuery(VisitaId));
            if (carga == _cargaDocumentacion)
                _documentacion = documentacion;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

    // ---------------------------------------------------------------- Cabecera

    /// <summary>Día de negocio (Europe/Madrid) de la carga de la página.</summary>
    private static DateOnly Hoy => DiaDeNegocio.Hoy();

    private static string TextoFechas(DateOnly inicio, DateOnly fin) =>
        inicio == fin ? inicio.ToString("dd/MM/yyyy") : $"{inicio:dd/MM/yyyy} – {fin:dd/MM/yyyy}";

    private string TextoPlazo(DetalleVisitaDto visita)
    {
        // Una Visita de varios días que acaba hoy: «termina hoy» dice más que «en curso».
        if (visita.FechaFin == Hoy && visita.FechaInicio != Hoy)
            return Textos["Visita360PlazoTerminaHoy"].Value;

        var (plazo, dias) = AntelacionVisitaUi.Plazo(visita.FechaInicio, visita.FechaFin, Hoy);
        return plazo switch
        {
            PlazoVisita.Hoy => Textos["PlazoHoy"].Value,
            PlazoVisita.Manana => Textos["PlazoManana"].Value,
            PlazoVisita.EnDias => Textos["PlazoEnDias", dias].Value,
            PlazoVisita.EnCurso => Textos["PlazoEnCurso"].Value,
            _ => Textos["PlazoFinalizada"].Value
        };
    }

    private string TextoOrigen(OrigenVisita origen) => origen switch
    {
        OrigenVisita.Correo => Textos["OrigenCorreo"].Value,
        OrigenVisita.WhatsApp => Textos["OrigenWhatsApp"].Value,
        OrigenVisita.Manual => Textos["OrigenManual"].Value,
        _ => Textos["OrigenPlataforma"].Value
    };

    // ---------------------------------------------------------------- Anillo

    /// <summary>
    /// El anillo y el resumen cuentan la documentación del propio Trabajador hasta el último día
    /// de la Visita, con la misma regla que el listado y su panel.
    /// </summary>
    public static bool EstaListo(SeccionDocumentacionDto documentacion) =>
        DocumentacionExigidaEnVisita.EstaListo(documentacion);

    private void QuitarFiltrosEstados() => _estadosMarcados = new HashSet<string>();

    private bool HayFiltrosActivos => _estadosMarcados.Count > 0;

    /// <summary>Algún documento exigido vencido o sin presentar: lo que pone en alerta el contador.</summary>
    public static bool NoPuedeAcreditarse(SeccionDocumentacionDto documentacion) =>
        documentacion.Documentos.Any(EsIncidencia);

    private static bool EsIncidencia(DocumentoVisitaItemDto documento) =>
        documento.Estado is EstadoDocumento.Vencido or EstadoDocumento.Faltante;

    private (int Listos, int Total, int Porcentaje)? Anillo
    {
        get
        {
            if (!CompruebaDocumentacion || _documentacion is not { } documentacion || Visitas.TotalTrabajadores(documentacion) is not (> 0 and var total))
                return null;

            var listos = documentacion.Trabajadores.Count(t => EstaListo(t.Documentacion));
            return (listos, total, (int)Math.Round(listos * 100d / total, MidpointRounding.AwayFromZero));
        }
    }

    // ---------------------------------------------------------------- Comprobación previa

    /// <summary>Un grupo de la lista: la documentación de la Empresa o la de un Trabajador que entra.</summary>
    private sealed record GrupoComprobacion(
        string Id, string Nombre, string Empleador, EstadoDocumento PeorEstado,
        IReadOnlyList<DocumentoVisitaItemDto> Documentos, IReadOnlyList<DocumentoVisitaItemDto> Visibles);

    private static string ClaveEstado(EstadoDocumento estado) => EstadoDocumentoVisitaUi.Clave(estado);

    private IEnumerable<DocumentoVisitaItemDto> TodosLosDocumentos(DocumentacionVisitaDto documentacion) =>
        documentacion.Empresa.Documentos.Concat(documentacion.Trabajadores.SelectMany(t => t.Documentacion.Documentos));

    /// <summary>Un contador por estado presente, del peor al mejor, con el vocabulario de las páginas 360.</summary>
    private IReadOnlyList<OpcionEstadoRecuento> OpcionesEstado(DocumentacionVisitaDto documentacion) =>
        TodosLosDocumentos(documentacion)
            .GroupBy(d => ClaveEstado(d.Estado))
            .OrderBy(g => g.Min(d => SeveridadEstadoDocumento.Rango(d.Estado)))
            .Select(g => new OpcionEstadoRecuento(g.Key, EstadoDocumentoVisitaUi.Texto(g.First().Estado, Textos), g.Count()))
            .ToList();

    private bool Visible(DocumentoVisitaItemDto documento) =>
        _estadosMarcados.Count == 0 || _estadosMarcados.Contains(ClaveEstado(documento.Estado));

    private static int ContarVisibles(IReadOnlyList<GrupoComprobacion> grupos) => grupos.Sum(g => g.Visibles.Count);

    /// <summary>
    /// La Empresa y cada Trabajador, del peor estado al mejor; a igualdad, el orden por
    /// apellidos que trae la consulta (OrderBy es estable). Con un filtro marcado, el grupo
    /// que se queda sin filas no se pinta.
    /// </summary>
    private IReadOnlyList<GrupoComprobacion> Grupos(DocumentacionVisitaDto documentacion)
    {
        var empresa = _detalle?.EmpresaRazonSocial ?? string.Empty;
        var grupos = documentacion.Trabajadores
            .Select(t => new GrupoComprobacion(
                t.TrabajadorId.ToString(), t.NombreCompleto, t.EmpleadorNombre, Visitas.EstadoParaLaVisita(t.Documentacion),
                t.Documentacion.Documentos, t.Documentacion.Documentos.Where(Visible).ToList()))
            .Append(new GrupoComprobacion(
                "empresa", Textos["SeccionDocumentacionEmpresa"], empresa, Visitas.EstadoParaLaVisita(documentacion.Empresa),
                documentacion.Empresa.Documentos, documentacion.Empresa.Documentos.Where(Visible).ToList()))
            .OrderBy(g => SeveridadEstadoDocumento.Rango(g.PeorEstado));

        return (_estadosMarcados.Count == 0 ? grupos : grupos.Where(g => g.Visibles.Count > 0)).ToList();
    }

    /// <summary>
    /// Tiene algo pendiente el Trabajador que no está «listo» (<see cref="EstaListo"/>) y el eliminado, que no se puede
    /// comprobar, como en el listado y su panel, para que
    /// el resumen y el anillo de la cabecera cuenten lo mismo. No dice «no puede entrar»: la pantalla sabe el estado de los documentos, no lo
    /// que decide el control de acceso del Centro.
    /// </summary>
    private string? ResumenComprobacion(DocumentacionVisitaDto documentacion)
    {
        var total = Visitas.TotalTrabajadores(documentacion);
        if (total == 0)
            return null;

        var pendientes = total - documentacion.Trabajadores.Count(t => EstaListo(t.Documentacion));

        if (pendientes == 0)
            return total == 1
                ? Textos["ResumenSinPendientesUno"].Value
                : Textos["ResumenSinPendientesVarios", total].Value;

        return pendientes == 1
            ? Textos["ResumenPendientesUno", total].Value
            : Textos["ResumenPendientesVarios", pendientes, total].Value;
    }

    private string DetalleDocumento(DocumentoVisitaItemDto documento) => Visitas.TextoNoLlegaAlFinal(documento, Textos) ?? documento switch
    {
        // Un «Faltante» con Documento es el que no cubre el requisito (p. ej. una renuncia): existe, pero no lo acredita.
        { Estado: EstadoDocumento.Faltante, DocumentoId: not null } => Textos["Visita360FilaNoAcredita"].Value,
        { Estado: EstadoDocumento.Faltante } => Textos["Visita360FilaSinDocumento"].Value,
        { Estado: EstadoDocumento.SinCaducidad } => Textos["Visita360FilaNoCaduca"].Value,
        { FechaVencimiento: null } => Textos["Visita360FilaSinFecha"].Value,
        { FechaVencimiento: { } fecha } when fecha < Hoy => Textos["Visita360FilaVencio", fecha].Value,
        { FechaVencimiento: { } fecha } => Textos["Visita360FilaVence", fecha].Value
    };

    private void AlternarGrupo(string id, bool abierto)
    {
        if (abierto)
            _gruposPlegados.Remove(id);
        else
            _gruposPlegados.Add(id);
    }

    /// <summary>
    /// Igual que el Drawer: un documento con archivo abre el visor en la misma pantalla; sin
    /// archivo va a editarlo; un hueco lleva al alta con el propietario y el tipo ya elegidos.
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

    // ---------------------------------------------------------------- Solicitud, aviso y paquete

    /// <summary>Lo que se pega en el correo: asunto en la primera línea y el cuerpo debajo; los destinatarios se muestran aparte.</summary>
    private static string TextoSolicitudParaCopiar(SolicitudAccesoCorreoDto solicitud) =>
        solicitud.Asunto + "\n\n" + solicitud.Cuerpo;

    private static string TextoAvisoParaCopiar(AvisoVisitaDto aviso) =>
        aviso.Asunto + "\n\n" + aviso.Cuerpo;

    private static string RutaPaqueteDocumental(Guid visitaId) => $"/visitas/{visitaId}/paquete-documental.zip";

    /// <summary>
    /// «Enviar por correo»: construye el paquete con la misma consulta que la descarga
    /// (<see cref="ObtenerPaqueteDocumentalVisitaQuery"/>: comprueba el acceso de gestión al Centro y el rol,
    /// selecciona qué viaja y registra el acceso a documentos sensibles) y abre el
    /// compositor. Si el ZIP supera lo que admite un correo, no abre nada: avisa con la descarga
    /// como alternativa.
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
                AvisarDelEnvio(resultado.Error.Mensaje);
                return;
            }

            var paquete = resultado.Valor;
            if (paquete.Contenido.LongLength > LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)
            {
                AvisarDelEnvio(Textos["PaqueteDemasiadoGrandeParaCorreo",
                    MegabytesParaMostrar(paquete.Contenido.LongLength),
                    MegabytesParaMostrar(LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)].Value);
                return;
            }

            // A quién nombra el correo puede haber cambiado desde que se abrió la ficha: se relee con el ZIP.
            var solicitud = await Mediator.Send(new ObtenerSolicitudAccesoCorreoQuery(detalle.Id));
            if (carga != _cargaDetalle) return;
            if (solicitud.EsFallido)
            {
                AvisarDelEnvio(solicitud.Error.Mensaje);
                return;
            }

            _solicitudCorreo = solicitud.Valor;
            _fueraDelAdjunto = paquete.Fuera;
            _adjuntoPaquete = new AdjuntoParaEnviarDto(paquete.NombreArchivo, "application/zip", paquete.Contenido);
            _visitaDelPaquete = (detalle.Id, detalle.Version, paquete.DiaPreparacion, paquete.Revision);
            _composerPaqueteVisible = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (carga == _cargaDetalle)
                AvisarDelEnvio(Textos["ErrorEnviarPaquetePorCorreo"].Value);
        }
        finally
        {
            _preparandoEnvioPaquete = false;
        }
    }

    /// <summary>
    /// El aviso vive junto a los botones de la pestaña «Paquete de acreditación»; «Enviar por
    /// correo» también está en la cabecera, así que desde otra pestaña se dice además con un toast.
    /// </summary>
    private void AvisarDelEnvio(string mensaje)
    {
        _avisoEnvioPaquete = mensaje;
        if (_pestana != PestanaPaquete)
            ToastService.Mostrar(mensaje, TonoToast.Error);
    }

    /// <summary>Redondeo hacia arriba a un decimal: un ZIP de 3,01 MB no puede mostrarse como «3 MB» junto a un tope de 3 MB.</summary>
    private static string MegabytesParaMostrar(long bytes) =>
        (Math.Ceiling(bytes / (1024d * 1024d) * 10) / 10).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);

    // ---------------------------------------------------------------- Marcar como notificada

    /// <summary>
    /// Mismo comando que el interruptor del listado: solo cambia la marca, no envía ningún
    /// aviso. Si falla, se recarga la Visita para que lo que se ve sea lo que hay.
    /// </summary>
    private async Task AlternarNotificadoAsync()
    {
        if (_detalle is not { EstaCancelada: false } detalle || _marcandoNotificado || _confirmarReaperturaVisible)
            return;

        var notificado = !detalle.NotificadoCliente;
        _marcandoNotificado = true;

        try
        {
            var resultado = await Mediator.Send(new MarcarNotificadoClienteCommand(detalle.Id, notificado, detalle.Version));
            if (resultado.EsFallido)
            {
                if (resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
                    ToastService.Mostrar(Textos["ConflictoMarcaVisita"], TonoToast.Error);
                else
                    ToastService.MostrarError(resultado.Error);
                await CargarAsync();
                return;
            }

            // La página se vuelve a leer, no se retoca en memoria: marcar «Avisada» renueva la
            // versión de la Visita, y con la anterior «Enviar por correo» y «Marcar documentación
            // gestionada» chocarían como si otra persona la hubiera cambiado.
            await CargarAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorNotificacion"], TonoToast.Error);
            await CargarAsync();
        }
        finally
        {
            _marcandoNotificado = false;
        }
    }

    // ---------------------------------------------------------------- Documentación gestionada

    /// <summary>
    /// El compositor no envía un mensaje suelto: envía el paquete de ESTA Visita, y el comando de
    /// Application la deja con la documentación gestionada. Viajan el Id y la versión de la Visita
    /// para la que se preparó el paquete, no los de la que esté abierta al pulsar «Enviar».
    /// </summary>
    private async Task<Result<Guid>> EnviarPaqueteDeLaVisitaAsync(EnviarMensajeNuevoCommand mensaje)
    {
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

        // La Visita cambió desde que se preparó el paquete: la página se vuelve a leer para que
        // el siguiente «Enviar por correo» prepare el paquete de la Visita como está ahora.
        if (resultado.EsFallido && resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
            await CargarAsync();

        return resultado;
    }

    /// <summary>
    /// Deshace la marca. Mismo trato que al marcar: viaja la versión de la página y, salga bien
    /// o mal, la Visita se vuelve a leer.
    /// </summary>
    private async Task QuitarMarcaDocumentacionGestionadaAsync()
    {
        if (_detalle is not { EstaCancelada: false } detalle || _marcandoDocumentacionGestionada)
            return;

        // «Deshacer» en el aviso sigue accesible por encima del diálogo.
        if (_confirmarReaperturaVisible)
        {
            ToastService.Mostrar(Textos["DeshacerDuranteReapertura"], TonoToast.Error);
            return;
        }

        _marcandoDocumentacionGestionada = true;
        try
        {
            var resultado = await Mediator.Send(new QuitarMarcaDocumentacionGestionadaCommand(detalle.Id, detalle.Version));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                ToastService.Mostrar(Textos["ToastMarcaDocumentacionGestionadaQuitada"], TonoToast.Exito);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorQuitarMarcaDocumentacionGestionada"], TonoToast.Error);
        }
        finally
        {
            _marcandoDocumentacionGestionada = false;
        }

        await CargarAsync();
    }

    /// <summary>
    /// Salida manual de «Por gestionar». Lleva la versión con la que se abrió la página: si
    /// alguien añadió o quitó un Trabajador mientras tanto, el servidor lo rechaza. Tanto si sale
    /// bien como si falla, la Visita se vuelve a leer.
    /// </summary>
    private async Task MarcarDocumentacionGestionadaAsync()
    {
        if (_detalle is not { EstaCancelada: false } detalle || _marcandoDocumentacionGestionada || _confirmarReaperturaVisible)
            return;

        _marcandoDocumentacionGestionada = true;
        try
        {
            var resultado = await Mediator.Send(new MarcarDocumentacionGestionadaCommand(detalle.Id, detalle.Version));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                // Maqueta «Flujos 06 Visitas», «Éxito · gestionada»: el aviso ofrece Deshacer, que quita la marca.
                // La página reutiliza la instancia al cambiar de Visita: Deshacer solo actúa sobre la misma.
                ToastService.Mostrar(Textos["ToastDocumentacionGestionada"], TonoToast.Exito,
                    Textos["ToastAccionDeshacer"].Value,
                    () => _detalle?.Id == detalle.Id ? QuitarMarcaDocumentacionGestionadaAsync() : Task.CompletedTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorDocumentacionGestionada"], TonoToast.Error);
        }
        finally
        {
            _marcandoDocumentacionGestionada = false;
        }

        await CargarAsync();
    }

    private string TextoDocumentacionGestionada(DetalleVisitaDto detalle) =>
        detalle.DocumentacionGestionadaEnUtc is { } gestionadaEn
            ? Textos["DetalleDocumentacionGestionadaEl", DiaDeNegocio.De(gestionadaEn)].Value
            : Textos["BadgeDocumentacionPorGestionar"].Value;

    // ---------------------------------------------------------------- Reabrir el expediente, cancelar, deshacer y reactivar

    /// <summary>
    /// Regla del 2026-09-29 (toda pérdida de edición pregunta): un diálogo de confirmación con
    /// un «Motivo» escrito pregunta antes de descartarlo. Solo cuenta con el diálogo
    /// abierto, y un motivo en blanco no es nada escrito.
    /// </summary>
    private static bool HayMotivoSinConfirmar(bool dialogoAbierto, string motivo) =>
        dialogoAbierto && !string.IsNullOrWhiteSpace(motivo);

    private bool HayMotivoEnAlgunDialogo() =>
        HayMotivoSinConfirmar(_confirmarCancelarVisible, _motivoCancelacion)
        || HayMotivoSinConfirmar(_confirmarReactivarVisible, _motivoReactivacion)
        || HayMotivoSinConfirmar(_confirmarReaperturaVisible, _motivoReapertura);

    private void CerrarDialogosDescartando()
    {
        _confirmarCancelarVisible = false;
        _confirmarReactivarVisible = false;
        CerrarReapertura();
    }

    private bool MotivoReaperturaValido =>
        !string.IsNullOrWhiteSpace(_motivoReapertura) && _motivoReapertura.Length <= Visita.LongitudMaximaMotivo;

    private string? ErrorMotivoReapertura => _motivoReapertura.Length > Visita.LongitudMaximaMotivo
        ? Textos["MotivoReaperturaLargo", Visita.LongitudMaximaMotivo].Value
        : null;

    // El menú sigue abierto mientras se guarda una marca. La recarga que le sigue
    // descartaría sin preguntar un motivo escrito entretanto para la versión anterior.
    private bool PuedeAbrirReapertura =>
        _puedeEscribir && _detalle is { PuedeReabrirExpediente: true }
        && !_marcandoNotificado && !_marcandoDocumentacionGestionada && !_reabriendo;

    private void AbrirReapertura()
    {
        if (!PuedeAbrirReapertura || _confirmarReaperturaVisible)
            return;

        _motivoReapertura = string.Empty;
        _confirmarReaperturaVisible = true;
    }

    private void CerrarReapertura()
    {
        _confirmarReaperturaVisible = false;
        _motivoReapertura = string.Empty;
    }

    private async Task ConfirmarReaperturaAsync()
    {
        if (_reabriendo || !_confirmarReaperturaVisible || !MotivoReaperturaValido
            || !_puedeEscribir || _detalle is not { PuedeReabrirExpediente: true } detalle)
            return;

        _reabriendo = true;
        try
        {
            var resultado = await Mediator.Send(new ReabrirExpedienteVisitaCommand(
                detalle.Id, detalle.Version, _motivoReapertura));
            if (!ReferenceEquals(detalle, _detalle))
                return;

            if (resultado.EsFallido)
            {
                // Si la reevaluación falló, la transacción se deshizo y se puede reintentar con el mismo motivo.
                if (resultado.Error.Codigo == "Visita.ReaperturaNoEvaluada")
                {
                    ToastService.Mostrar(Textos["ReaperturaNoEvaluada"], TonoToast.Error);
                    return;
                }

                if (resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
                    ToastService.Mostrar(Textos["ConflictoReapertura"], TonoToast.Error);
                else
                    ToastService.MostrarError(resultado.Error);
                await CargarAsync();
                return;
            }

            // El comando puede haber vuelto a sellar el expediente en la misma transacción.
            ToastService.Mostrar(Textos["ToastExpedienteReevaluado"], TonoToast.Exito);
            await CargarAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(detalle, _detalle))
                ToastService.Mostrar(Textos["ToastErrorReapertura"], TonoToast.Error);
        }
        finally
        {
            _reabriendo = false;
        }
    }

    private void AbrirCancelar()
    {
        _motivoCancelacion = string.Empty;
        _confirmarCancelarVisible = true;
    }

    private async Task ConfirmarCancelarAsync()
    {
        _cancelando = true;

        try
        {
            var resultado = await Mediator.Send(new CancelarVisitaCommand(VisitaId, _motivoCancelacion));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
            }
            else
            {
                // FS-11: el aviso ofrece deshacer, que es reactivarla sin motivo y con la
                // versión que dejó la cancelación (el recibo), no con la que la página tenga luego.
                var recibo = resultado.Valor;
                ToastService.Mostrar(Textos["ToastCancelada"], TonoToast.Exito,
                    Textos["ToastAccionDeshacer"].Value, () => DeshacerCancelarAsync(recibo));
                _confirmarCancelarVisible = false;
                await CargarAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorCancelar"], TonoToast.Error);
        }
        finally
        {
            _cancelando = false;
        }
    }

    /// <summary>
    /// «Deshacer» del aviso de cancelar (FS-11): reactiva sin motivo y con la versión del recibo
    /// de la cancelación. Si alguien cambió la Visita entretanto, el comando lo rechaza y el
    /// aviso lo dice en vez de pisar ese cambio.
    /// </summary>
    private async Task DeshacerCancelarAsync(VisitaCanceladaDto recibo)
    {
        if (_deshaciendoCancelacion) return;
        _deshaciendoCancelacion = true;

        try
        {
            var resultado = await Mediator.Send(new ReactivarVisitaCommand(recibo.Id, recibo.VersionResultante));
            if (resultado.EsFallido)
                ToastService.MostrarError(resultado.Error);
            else
                ToastService.Mostrar(Textos["ToastReactivada"], TonoToast.Exito);

            // También con error: un rechazo por versión significa que la Visita cambió y la página no lo sabe.
            if (_visitaCargada == recibo.Id)
            {
                await CargarAsync();
                StateHasChanged();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorReactivar"], TonoToast.Error);
        }
        finally
        {
            _deshaciendoCancelacion = false;
        }
    }

    private void AbrirReactivar()
    {
        _motivoReactivacion = string.Empty;
        _confirmarReactivarVisible = true;
    }

    private async Task ConfirmarReactivarAsync()
    {
        if (_detalle is not { } detalle)
            return;

        _reactivando = true;

        try
        {
            var resultado = await Mediator.Send(new ReactivarVisitaCommand(detalle.Id, detalle.Version, _motivoReactivacion));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);

                // La Visita cambió desde que se vio: se cierra el diálogo y se recarga para que lo
                // que se ve (y la versión que se enviará la próxima vez) sea lo que hay.
                if (resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
                {
                    _confirmarReactivarVisible = false;
                    await CargarAsync();
                }
            }
            else
            {
                ToastService.Mostrar(Textos["ToastReactivada"], TonoToast.Exito);
                _confirmarReactivarVisible = false;
                await CargarAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastService.Mostrar(Textos["ToastErrorReactivar"], TonoToast.Error);
        }
        finally
        {
            _reactivando = false;
        }
    }
}
