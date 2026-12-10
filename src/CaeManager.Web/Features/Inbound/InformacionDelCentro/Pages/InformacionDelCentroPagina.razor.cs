using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.Inbound.InformacionDelCentro.Recursos;
using CaeManager.Web.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.InformacionDelCentro.Pages;

/// <summary>
/// Información del Centro (tarjeta 15): lista de documentos por Centro con el acuse de las Empresas contratistas y su panel de
/// detalle, y la publicación del Tenant TCE (B-29, PR 3): «Añadir documento» publica la v1 y «Editar documento» lleva a «Revisar
/// la publicación» y al modal que publica la versión nueva con el plazo fijo de <see cref="PlazoAcuseDias"/> días (D-14). La
/// lista se calcula en memoria sobre <see cref="IInformacionDelCentro"/>; si la lectura falla, la pantalla lo dice. La
/// publicación solo se ofrece a quien puede publicar (<see cref="CentrosParaPublicar.PuedePublicar"/>).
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
    [Inject] private IStringLocalizer<TextosComunes> Comunes { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosInformacionDelCentro> Textos { get; set; } = default!;

    private static readonly IReadOnlyList<(TipoInformacion Tipo, string Clave)> Tipos =
    [
        (TipoInformacion.InformacionRiesgos, "TipoRiesgos"),
        (TipoInformacion.MedidasEmergencia, "TipoEmergencia"),
        (TipoInformacion.OtraInstruccion, "TipoOtra"),
    ];

    // Formulario del cajón: alta (_edicion null) o versión nueva de _edicion.
    private bool _drawerVisible;
    private bool _modalVisible;
    private bool _guardando;
    private DocumentoInformacionCentroVista? _edicion;
    private CentrosParaPublicar? _publicacion;
    private bool _errorCentros;
    private string _centroForm = string.Empty;
    private string _tituloForm = string.Empty;
    private TipoInformacion _tipoForm = TipoInformacion.InformacionRiesgos;
    private ModalidadInformacion _modalidadForm = ModalidadInformacion.Firmado;
    private string _cambioForm = string.Empty;
    private ArchivoInformacion? _archivo;

    // Cada apertura del cajón y cada cierre cuentan una generación del formulario: un guardado que termina tras cerrar (con la X)
    // y abrir otro formulario no toca el nuevo (Codex, ronda 1): ni lo cierra ni suelta su PDF ni le pone su error.
    private int _formulario;

    // El PDF elegido se retiene con su reserva del presupuesto de memoria (compartido entre Tenants) hasta sustituirlo, cerrar
    // el cajón o el modal, o desmontar la página. Mientras se publica, la reserva pasa a la publicación y dura hasta que el
    // Command vuelve, porque hasta entonces el Command retiene los mismos bytes (Codex, ronda 3): cerrar, elegir otro PDF o
    // desmontar durante la publicación ya no la sueltan antes de tiempo. Si la publicación falla y el PDF sigue elegido en el
    // mismo formulario, la reserva vuelve a él; si no, se suelta. La lectura espera con _enVuelo, que cancelan la X, otra
    // elección y el desmontaje.
    private ReservaMemoriaDocumentos? _reserva;
    private CancellationTokenSource? _enVuelo;
    private int _seleccionArchivo;
    private bool _desechado;
    private string? _errTitulo;
    private string? _errPdf;
    private string? _errCambio;
    private string? _errorFormulario;
    private string? _errorPublicar;

    private IReadOnlyList<DocumentoInformacionCentro>? _todos;
    private IReadOnlyList<DocumentoInformacionCentro> _visibles = [];
    private bool _cargando = true;
    private bool _errorCarga;
    private string _busqueda = string.Empty;
    private string _centro = string.Empty;
    private string _modalidad = string.Empty;
    private string? _acuse;
    private Guid? _seleccionId;

    private bool HayDatos => !_cargando && !_errorCarga && _todos is not null;

    // Sin documentos, el vacío de «ningún Centro ha publicado»; con documentos y nada visible, el vacío por filtro.
    private bool HayFiltrosActivos =>
        _busqueda.Trim().Length > 0 || _centro.Length > 0 || _modalidad.Length > 0 || !string.IsNullOrEmpty(_acuse);

    private bool PuedePublicar => _publicacion?.PuedePublicar == true;

    // «Editar documento» solo para un documento de un Centro en el que la Query deja publicar (Codex, ronda 2).
    private bool PuedeEditar(DocumentoInformacionCentro d) => PuedePublicar && _publicacion!.Centros.Any(c => c.Id == d.CentroId);

    private DateOnly Hoy => DiaDeNegocio.De(Reloj.GetUtcNow());

    private IReadOnlyList<OpcionFranjaEstado> OpcionesAcuse =>
    [
        new(Textos["ConAcusesPendientes"], TonoBadge.Advertencia, ConPendientes),
        new(Textos["AlDia"], TonoBadge.Exito, AlDia),
    ];

    private IReadOnlyList<OpcionEstado> OpcionesModalidad =>
        [new(nameof(ModalidadInformacion.Firmado), Textos["Firmado"]), new(nameof(ModalidadInformacion.Leido), Textos["Leido"])];

    private bool HayErroresDeCampo => _errTitulo is not null || _errPdf is not null || _errCambio is not null;

    private bool HayCambiosFormulario =>
        _archivo is not null || _tituloForm.Trim().Length > 0 || _cambioForm.Trim().Length > 0;

    private string SubtituloDrawer => _edicion is { } ed
        ? $"{ed.Nombre} · {ed.Version} · {ed.Centro}"
        : Textos["SubtituloAlta", CentroElegido?.Nombre ?? string.Empty];

    private string? MotivoSinCentro => _edicion is not null || _publicacion is null && !_errorCentros
        ? null
        : _errorCentros ? Textos["ErrorCentros"].Value : _publicacion!.Centros.Count == 0 ? Textos["SinCentros"].Value : null;

    // Guarda: un modal sin PDF retenido no tiene nada que publicar. «Publicar versión nueva» se deshabilita y el motivo se ve en
    // el modal; se cierra y se vuelve a «Editar documento». Tras un rechazo el PDF conserva su reserva (Codex, ronda 3), así que
    // hoy ningún camino deja el modal sin PDF. Texto aprobado por Chris el 2026-12-10.
    private string? MotivoSinPdf => _archivo is null
        ? Textos["VuelveAElegirPdf", Textos["EditarDocumento"].Value].Value
        : null;

    private CentroInformacion? CentroElegido => (_publicacion?.Centros ?? []).FirstOrDefault(c => c.Id.ToString() == _centroForm);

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

    protected override async Task OnInitializedAsync()
    {
        await CargarAsync();
        await CargarCentrosAsync();
    }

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

    // «Reintentar» de la lista vuelve a leer también los Centros si su lectura había fallado (Codex, ronda 3).
    private async Task ReintentarAsync()
    {
        await CargarAsync();
        if (_errorCentros)
            await CargarCentrosAsync();
    }

    private async Task CargarCentrosAsync()
    {
        _publicacion = await Servicio.CentrosAsync();
        _errorCentros = _publicacion is null;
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

    private void ElegirTipo(string valor) => _tipoForm = Enum.Parse<TipoInformacion>(valor);

    private async Task AbrirAlta()
    {
        LimpiarFormulario();
        _edicion = null;
        _drawerVisible = true;
        if (_publicacion is null)
            await CargarCentrosAsync();

        // El Centro filtrado, por su Id, si el filtro señala uno solo; si no, el primero.
        var filtrados = _centro.Length == 0 ? [] : (_todos ?? []).Where(d => d.Centro == _centro).Select(d => d.CentroId).Distinct().ToList();
        var centros = _publicacion?.Centros ?? [];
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
        _formulario++;
        _tituloForm = _cambioForm = string.Empty;
        _tipoForm = TipoInformacion.InformacionRiesgos;
        _modalidadForm = ModalidadInformacion.Firmado;
        SoltarArchivo();
        _errTitulo = _errPdf = _errCambio = _errorFormulario = _errorPublicar = null;
    }

    private async Task ElegirArchivoAsync(InputFileChangeEventArgs e)
    {
        // El anterior se suelta ANTES de leer el nuevo (retenido, la lectura esperaría a la memoria de esta misma página), y su
        // lectura en vuelo se cancela: no sigue en la cola del presupuesto ni lee un archivo que ya se ha descartado.
        SoltarArchivo();
        _errPdf = null;
        var seleccion = _seleccionArchivo;
        var archivo = e.File;
        if (archivo.Size > LimitesArchivoSubido.TamanoMaximoBytes)
        {
            _errPdf = Comunes["ArchivoSubidoSuperaMaximo", archivo.Name, LimitesArchivoSubido.TamanoMaximoMb].Value;
            return;
        }

        var ciclo = EmpezarEspera();
        ArchivoSubidoReservado lectura;
        try
        {
            lectura = await ArchivoSubidoReservado.LeerAsync(archivo, PresupuestoMemoria, ciclo.Token);
        }
        catch (OperationCanceledException) when (ciclo.IsCancellationRequested)
        {
            return;
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            if (seleccion == _seleccionArchivo)
                _errPdf = PresupuestoMemoriaAgotadoException.MensajeUsuario;
            return;
        }
        catch (IOException)
        {
            if (seleccion == _seleccionArchivo)
                _errPdf = Comunes["ArchivoSubidoNoLeido", archivo.Name].Value;
            return;
        }
        finally
        {
            TerminarEspera(ciclo);
        }

        // Otra elección, el cierre del cajón o el desmontaje llegaron mientras se leía: esta lectura ya no vale.
        if (_desechado || seleccion != _seleccionArchivo)
        {
            lectura.Dispose();
            return;
        }

        _reserva = lectura.Reserva;
        _archivo = new ArchivoInformacion(lectura.Contenido, archivo.Name);
    }

    private CancellationTokenSource EmpezarEspera()
    {
        var ciclo = new CancellationTokenSource();
        _enVuelo = ciclo;
        return ciclo;
    }

    private void TerminarEspera(CancellationTokenSource ciclo)
    {
        if (ReferenceEquals(_enVuelo, ciclo))
            _enVuelo = null;
        ciclo.Dispose();
    }

    /// <summary>Suelta el PDF elegido y su reserva, y cancela e invalida cualquier lectura o nueva reserva en vuelo.</summary>
    private void SoltarArchivo()
    {
        _seleccionArchivo++;
        _enVuelo?.Cancel();
        _enVuelo = null;
        _archivo = null;
        SoltarReserva();
    }

    private void SoltarReserva()
    {
        _reserva?.Dispose();
        _reserva = null;
    }

    /// <summary>
    /// La reserva del PDF pasa del formulario a la publicación: desde aquí solo la suelta <see cref="DevolverReserva"/>, cuando el
    /// Command ha vuelto y ya no retiene los bytes (Codex, ronda 3).
    /// </summary>
    private ReservaMemoriaDocumentos? TomarReserva()
    {
        var reserva = _reserva;
        _reserva = null;
        return reserva;
    }

    /// <summary>
    /// Con el Command ya de vuelta: si falló y el mismo PDF sigue elegido en el formulario, la reserva vuelve a él (sin reservar
    /// de nuevo); si se publicó, o el PDF se cambió, se cerró el formulario o se desmontó la página, se suelta.
    /// </summary>
    private void DevolverReserva(ReservaMemoriaDocumentos? reserva, ArchivoInformacion archivo, int seleccion, bool publicado)
    {
        if (!publicado && !_desechado && seleccion == _seleccionArchivo && ReferenceEquals(_archivo, archivo) && _reserva is null)
        {
            _reserva = reserva;
            return;
        }

        reserva?.Dispose();
    }
    // Cerrar el cajón (sin pasar al modal) o el modal descarta el PDF elegido, devuelve su memoria y cierra el formulario.
    private void SoltarSiSeCerro()
    {
        if (!_drawerVisible && !_modalVisible)
        {
            _formulario++;
            SoltarArchivo();
        }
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
        _errTitulo = _edicion is null && string.IsNullOrWhiteSpace(_tituloForm) ? Textos["FaltaTitulo"].Value : null;
        _errPdf = _archivo is null ? Textos["FaltaPdf"].Value : null;
        _errCambio = _edicion is not null && string.IsNullOrWhiteSpace(_cambioForm) ? Textos["FaltaCambio"].Value : null;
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

        if (CentroElegido is not { } centro || _archivo is not { } archivo)
            return;

        _guardando = true;
        var formulario = _formulario;
        var seleccion = _seleccionArchivo;
        var reserva = TomarReserva();
        try
        {
            ResultadoPublicacion resultado;
            var publicado = false;
            try
            {
                resultado = await Servicio.PublicarAsync(centro.Id, _tituloForm, _tipoForm, _modalidadForm, archivo);
                publicado = resultado.Exito;
            }
            finally
            {
                DevolverReserva(reserva, archivo, seleccion, publicado);
            }

            var mismoFormulario = formulario == _formulario;
            if (!resultado.Exito)
            {
                if (mismoFormulario)
                    _errorFormulario = resultado.Error;
                return;
            }

            if (mismoFormulario)
            {
                _drawerVisible = false;
                SoltarArchivo();
            }

            _seleccionId = resultado.Id;
            await CargarAsync();
            // Sin cifra de Empresas contratistas: la publicación no la fija, y la de la recarga puede ser otra (Codex, ronda 2).
            ToastService.Mostrar(Textos["ToastAlta"], TonoToast.Exito);
        }
        finally
        {
            _guardando = false;
        }
    }

    private async Task PublicarVersionAsync()
    {
        if (_guardando || _edicion is not { } ed || _archivo is not { } archivo)
            return;

        _guardando = true;
        _errorPublicar = null;
        var formulario = _formulario;
        var seleccion = _seleccionArchivo;
        var reserva = TomarReserva();
        try
        {
            ResultadoPublicacion resultado;
            var publicado = false;
            try
            {
                resultado = await Servicio.PublicarVersionAsync(ed.Id, ed.Token, archivo, _cambioForm);
                publicado = resultado.Exito;
            }
            finally
            {
                DevolverReserva(reserva, archivo, seleccion, publicado);
            }

            var mismoFormulario = formulario == _formulario;
            if (!resultado.Exito)
            {
                if (mismoFormulario)
                    _errorPublicar = resultado.Error;
                // Un conflicto (otra persona publicó) deja la versión y el token vistos viejos: la lista se recarga para que
                // «Editar documento» parta de la vigente.
                await CargarAsync();
                return;
            }

            if (mismoFormulario)
            {
                _modalVisible = false;
                SoltarArchivo();
            }

            _seleccionId = ed.Id;
            await CargarAsync();
            ToastService.Mostrar(ToastVersionPublicada(ed, resultado.Id), TonoToast.Exito);
        }
        finally
        {
            _guardando = false;
        }
    }

    // La versión que creó el propio Command (su Id), aunque la recarga traiga otra más nueva publicada por otra persona; sin
    // cifra de Empresas contratistas, que la publicación no fija (Codex, ronda 2). Sin la recarga, la que se iba a publicar:
    // el token de concurrencia garantiza que es esa.
    private string ToastVersionPublicada(DocumentoInformacionCentroVista ed, Guid versionId)
    {
        var propia = _todos?.FirstOrDefault(d => d.Id == ed.Id)?.Versiones.FirstOrDefault(v => v.Id == versionId);
        return Textos["ToastVersion", propia?.Version ?? ed.VersionNueva].Value;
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

    private string EtiquetaModalidad(ModalidadInformacion modalidad) =>
        Textos[modalidad == ModalidadInformacion.Firmado ? "Firmado" : "Leido"];

    private string AvisoPendientes(DocumentoInformacionCentro d)
    {
        var faltan = d.EmpresasTotal - d.EmpresasAlDia;
        var clave = (d.Modalidad == ModalidadInformacion.Firmado, faltan == 1) switch
        {
            (true, true) => "PendientesFirmaUna",
            (true, false) => "PendientesFirmaVarias",
            (false, true) => "PendientesLecturaUna",
            (false, false) => "PendientesLecturaVarias",
        };
        return Textos[clave, faltan, d.Version, MascaraFecha.Formatear(d.Fecha)];
    }

    private string TextoAcuse(DocumentoInformacionCentro d) =>
        d.Pendiente
            ? Textos[d.Modalidad == ModalidadInformacion.Firmado ? "AcuseParcialFirma" : "AcuseParcialLectura", d.EmpresasAlDia, d.EmpresasTotal]
            : Textos["TodasAlDia"];
}
