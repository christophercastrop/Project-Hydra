using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.InformacionDelCentro.Pages;

/// <summary>
/// Información del Centro (tarjeta 15): lista de documentos por Centro con el acuse de las Empresas contratistas y su panel de
/// detalle, y la publicación del Tenant TCE (B-29, PR 3): «Añadir documento» publica la v1 y «Editar documento» lleva a «Revisar
/// la publicación» y al modal que publica la versión nueva con el plazo fijo de <see cref="PlazoAcuseDias"/> días (D-14). La
/// lista se calcula en memoria sobre <see cref="IInformacionDelCentro"/>; si la lectura falla, la pantalla lo dice.
/// </summary>
public partial class InformacionDelCentroPagina : IDisposable
{
    private const string ConPendientes = "Pendientes";
    private const string AlDia = "AlDia";

    private const int PlazoAcuseDias = CaeManager.Domain.Inbound.InformacionCentro.DocumentoInformacionCentro.PlazoAcuseDias;

    [Inject] private IInformacionDelCentro Servicio { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;
    [Inject] private IPresupuestoMemoriaDocumentos PresupuestoMemoria { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosComunes> TextosArchivo { get; set; } = default!;

    private static readonly IReadOnlyList<(TipoInformacion Tipo, string Etiqueta)> Tipos =
    [
        (TipoInformacion.InformacionRiesgos, "Información de riesgos"),
        (TipoInformacion.MedidasEmergencia, "Medidas de emergencia"),
        (TipoInformacion.OtraInstruccion, "Otra instrucción"),
    ];

    // Formulario del cajón: alta (_edicion null) o versión nueva de _edicion.
    private bool _drawerVisible;
    private bool _modalVisible;
    private bool _guardando;
    private DocumentoInformacionCentroVista? _edicion;
    private IReadOnlyList<CentroInformacion>? _centros;
    private bool _errorCentros;
    private string _centroForm = string.Empty;
    private string _tituloForm = string.Empty;
    private TipoInformacion _tipoForm = TipoInformacion.InformacionRiesgos;
    private ModalidadInformacion _modalidadForm = ModalidadInformacion.Firmado;
    private string _cambioForm = string.Empty;
    private ArchivoInformacion? _archivo;

    // El PDF elegido se retiene con su reserva del presupuesto de memoria (compartido entre Tenants) hasta publicarlo,
    // sustituirlo, cerrar el cajón o el modal, o desmontar la página.
    private ArchivoSubidoReservado? _lectura;
    private int _seleccionArchivo;
    private bool _desechado;
    private string? _errTitulo;
    private string? _errPdf;
    private string? _errCambio;
    private string? _errorFormulario;
    private string? _errorPublicar;

    private IReadOnlyList<DocumentoInformacionCentro>? _todos;
    private IReadOnlyList<DocumentoInformacionCentro> _visibles = [];
    private IReadOnlyList<OpcionFranjaEstado> _opcionesAcuse =
    [
        new("Con acuses pendientes", TonoBadge.Advertencia, ConPendientes),
        new("Al día", TonoBadge.Exito, AlDia),
    ];
    private readonly IReadOnlyList<OpcionEstado> _opcionesModalidad =
        [new(nameof(ModalidadInformacion.Firmado), "Firmado"), new(nameof(ModalidadInformacion.Leido), "Leído")];
    private bool _cargando = true;
    private bool _errorCarga;
    private string _busqueda = string.Empty;
    private string _centro = string.Empty;
    private string _modalidad = string.Empty;
    private string? _acuse;
    private Guid? _seleccionId;

    private bool HayDatos => !_cargando && !_errorCarga && _todos is not null;

    private DateOnly Hoy => DiaDeNegocio.De(Reloj.GetUtcNow());

    private bool HayErroresDeCampo => _errTitulo is not null || _errPdf is not null || _errCambio is not null;

    private bool HayCambiosFormulario =>
        _archivo is not null || _tituloForm.Trim().Length > 0 || _cambioForm.Trim().Length > 0;

    private string SubtituloDrawer => _edicion is { } ed
        ? $"{ed.Nombre} · {ed.Version} · {ed.Centro}"
        : $"{CentroElegido?.Nombre ?? string.Empty} · se publica como v1";

    private string? MotivoSinCentro => _edicion is not null || _centros is null && !_errorCentros
        ? null
        : _errorCentros ? "No se pudo cargar la información del Centro" : _centros!.Count == 0 ? "No hay Centros dados de alta." : null;

    private CentroInformacion? CentroElegido => (_centros ?? []).FirstOrDefault(c => c.Id.ToString() == _centroForm);

    private DocumentoInformacionCentro? Seleccionado =>
        _visibles.FirstOrDefault(d => d.Id == _seleccionId) ?? _visibles.FirstOrDefault();

    private IReadOnlyList<OpcionEstado> OpcionesCentro =>
        (_todos ?? []).Select(d => d.Centro).Distinct().OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new OpcionEstado(c, c)).ToList();

    private IReadOnlyDictionary<string, int> Recuentos
    {
        get
        {
            var baseSinAcuse = (_todos ?? []).Where(CumpleBusqueda).Where(CumpleCentro).Where(CumpleModalidad).ToList();
            return new Dictionary<string, int>
            {
                [ConPendientes] = baseSinAcuse.Count(d => d.Pendiente),
                [AlDia] = baseSinAcuse.Count(d => !d.Pendiente),
            };
        }
    }

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        try
        {
            _todos = await Servicio.ListarAsync(null);
            _errorCarga = _todos is null;
            Recalcular();
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    // Con acuses pendientes primero (maqueta), después el orden del servicio.
    private void Recalcular()
    {
        var acuses = SeleccionEstados.Separar(_acuse);
        _visibles = (_todos ?? [])
            .Where(CumpleBusqueda).Where(CumpleCentro).Where(CumpleModalidad)
            .Where(d => acuses.Count == 0 || acuses.Contains(d.Pendiente ? ConPendientes : AlDia))
            .Select((d, i) => (d, i))
            .OrderByDescending(x => x.d.Pendiente).ThenBy(x => x.i)
            .Select(x => x.d)
            .ToList();
    }

    private bool CumpleBusqueda(DocumentoInformacionCentro d) =>
        string.IsNullOrWhiteSpace(_busqueda)
        || d.Nombre.Contains(_busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || d.Centro.Contains(_busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase);

    private bool CumpleCentro(DocumentoInformacionCentro d) => _centro.Length == 0 || d.Centro == _centro;

    private bool CumpleModalidad(DocumentoInformacionCentro d) => _modalidad.Length == 0 || d.Modalidad.ToString() == _modalidad;

    private Task BuscarAsync(string texto)
    {
        _busqueda = texto ?? string.Empty;
        Recalcular();
        return Task.CompletedTask;
    }

    private void Cambiar(Action cambio)
    {
        cambio();
        Recalcular();
    }

    private Task LimpiarAsync()
    {
        _busqueda = string.Empty;
        _centro = _modalidad = string.Empty;
        _acuse = null;
        Recalcular();
        return Task.CompletedTask;
    }

    private void Elegir(DocumentoInformacionCentro documento) => _seleccionId = documento.Id;

    private async Task AbrirAlta()
    {
        LimpiarFormulario();
        _edicion = null;
        _drawerVisible = true;
        if (_centros is null)
        {
            _centros = await Servicio.CentrosAsync();
            _errorCentros = _centros is null;
        }

        // El Centro filtrado, por su Id, si el filtro señala uno solo; si no, el primero.
        var filtrados = _centro.Length == 0 ? [] : (_todos ?? []).Where(d => d.Centro == _centro).Select(d => d.CentroId).Distinct().ToList();
        var centros = _centros ?? [];
        _centroForm = ((filtrados.Count == 1 ? centros.FirstOrDefault(c => c.Id == filtrados[0]) : null) ?? centros.FirstOrDefault())?.Id.ToString()
            ?? string.Empty;
    }

    private void AbrirEdicion(DocumentoInformacionCentro documento)
    {
        LimpiarFormulario();
        _edicion = new DocumentoInformacionCentroVista(documento);
        _drawerVisible = true;
    }

    private void LimpiarFormulario()
    {
        _tituloForm = _cambioForm = string.Empty;
        _tipoForm = TipoInformacion.InformacionRiesgos;
        _modalidadForm = ModalidadInformacion.Firmado;
        SoltarArchivo();
        _errTitulo = _errPdf = _errCambio = _errorFormulario = _errorPublicar = null;
    }

    private async Task ElegirArchivoAsync(InputFileChangeEventArgs e)
    {
        // El anterior se suelta ANTES de leer el nuevo: retenido, la lectura esperaría a la memoria de esta misma página.
        SoltarArchivo();
        _errPdf = null;
        var seleccion = _seleccionArchivo;
        var archivo = e.File;
        if (archivo.Size > LimitesArchivoSubido.TamanoMaximoBytes)
        {
            _errPdf = TextosArchivo["ArchivoSubidoSuperaMaximo", archivo.Name, LimitesArchivoSubido.TamanoMaximoMb].Value;
            return;
        }

        ArchivoSubidoReservado lectura;
        try
        {
            lectura = await ArchivoSubidoReservado.LeerAsync(archivo, PresupuestoMemoria);
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            _errPdf = PresupuestoMemoriaAgotadoException.MensajeUsuario;
            return;
        }
        catch (IOException)
        {
            _errPdf = TextosArchivo["ArchivoSubidoNoLeido", archivo.Name].Value;
            return;
        }

        // Otra elección, el cierre del cajón o el desmontaje llegaron mientras se leía: esta lectura ya no vale.
        if (_desechado || seleccion != _seleccionArchivo)
        {
            lectura.Dispose();
            return;
        }

        _lectura = lectura;
        _archivo = new ArchivoInformacion(lectura.Contenido, archivo.Name);
    }

    /// <summary>Suelta el PDF elegido y su reserva, e invalida cualquier lectura en vuelo.</summary>
    private void SoltarArchivo()
    {
        _seleccionArchivo++;
        _archivo = null;
        _lectura?.Dispose();
        _lectura = null;
    }

    // Cerrar el cajón (sin pasar al modal) o el modal descarta el PDF elegido y devuelve su memoria.
    private void SoltarSiSeCerro()
    {
        if (!_drawerVisible && !_modalVisible)
            SoltarArchivo();
    }

    public void Dispose()
    {
        _desechado = true;
        SoltarArchivo();
        GC.SuppressFinalize(this);
    }

    // Un mensaje por campo, junto a su campo (maqueta).
    private bool Validar()
    {
        _errTitulo = _edicion is null && string.IsNullOrWhiteSpace(_tituloForm) ? "Falta el título." : null;
        _errPdf = _archivo is null ? "Falta el documento PDF." : null;
        _errCambio = _edicion is not null && string.IsNullOrWhiteSpace(_cambioForm) ? "Cuenta qué cambia en la versión nueva." : null;
        return !HayErroresDeCampo;
    }

    private async Task GuardarDrawerAsync()
    {
        // Guarda de reentrada: una publicación en curso no se lanza dos veces.
        if (_guardando)
            return;

        _errorFormulario = null;
        if (!Validar())
            return;

        if (_edicion is not null)
        {
            // «Revisar la publicación»: el modal confirma la versión nueva con su plazo.
            _errorPublicar = null;
            _drawerVisible = false;
            _modalVisible = true;
            return;
        }

        if (CentroElegido is not { } centro)
            return;

        _guardando = true;
        try
        {
            var resultado = await Servicio.PublicarAsync(centro.Id, _tituloForm, _tipoForm, _modalidadForm, _archivo!);
            if (!resultado.Exito)
            {
                _errorFormulario = resultado.Error;
                return;
            }

            _drawerVisible = false;
            SoltarArchivo();
            _seleccionId = resultado.Id;
            await CargarAsync();
            var n = _todos?.FirstOrDefault(d => d.Id == resultado.Id)?.EmpresasTotal ?? 0;
            ToastService.Mostrar(n == 0
                ? "Documento añadido en la v1."
                : $"Documento añadido en la v1. Se pide el acuse a {n} {(n == 1 ? "Empresa contratista" : "Empresas contratistas")}.", TonoToast.Exito);
        }
        finally
        {
            _guardando = false;
        }
    }

    private async Task PublicarVersionAsync()
    {
        if (_guardando || _edicion is not { } ed || _archivo is null)
            return;

        _guardando = true;
        _errorPublicar = null;
        try
        {
            var resultado = await Servicio.PublicarVersionAsync(ed.Id, ed.Token, _archivo, _cambioForm);
            if (!resultado.Exito)
            {
                _errorPublicar = resultado.Error;
                return;
            }

            _modalVisible = false;
            SoltarArchivo();
            _seleccionId = ed.Id;
            await CargarAsync();
            var n = ed.EmpresasTotal;
            ToastService.Mostrar(n == 0
                ? $"{ed.VersionNueva} publicada."
                : $"{ed.VersionNueva} publicada. {(n == 1 ? "La Empresa contratista tiene" : $"Las {n} Empresas contratistas tienen")} hasta el {MascaraFecha.Formatear(Hoy.AddDays(PlazoAcuseDias))} para el nuevo acuse.",
                TonoToast.Exito);
        }
        finally
        {
            _guardando = false;
        }
    }

    /// <summary>El documento que se edita, fijado al abrir el cajón: la lista puede recargarse sin cambiar lo que se publica.</summary>
    private sealed record DocumentoInformacionCentroVista(
        Guid Id, string Nombre, string Centro, string Version, string VersionNueva, Guid Token, int EmpresasTotal)
    {
        public DocumentoInformacionCentroVista(DocumentoInformacionCentro d)
            : this(d.Id, d.Nombre, d.Centro, d.Version, d.VersionNueva, d.Token, d.EmpresasTotal)
        {
        }
    }

    private static string TextoAcuse(DocumentoInformacionCentro d) =>
        d.Pendiente
            ? $"{d.EmpresasAlDia} de {d.EmpresasTotal} {(d.Modalidad == ModalidadInformacion.Firmado ? "firmaron" : "leyeron")}"
            : "Todas al día";
}
