using CaeManager.Application.Common;
using System.Globalization;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Inbound.Validacion.Pages;

public partial class ValidacionDocumento : IDisposable
{
    private enum ModoVeredicto
    {
        Ninguno,
        Rechazando,
        Incompleto
    }

    private sealed record DecisionEnPlazo(VeredictoRegistrado Veredicto, Guid DocumentoId, string Nombre, string Texto)
    {
        /// <summary>Cuándo subió su aviso al sitio de otro que se ha ido.</summary>
        public DateTimeOffset? MovidoEn { get; set; }
    }

    [Parameter] public Guid Id { get; set; }

    [Inject] private IServicioValidacionInbound Servicio { get; set; } = default!;
    [Inject] private ColaEnCursoValidacion ColaEnCurso { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private ToastService Toast { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;

    // El segundo de más deja que el servidor y la base, con su reloj, también den el plazo por vencido.
    private static readonly TimeSpan PlazoAplicacion = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1);

    // El servicio y las sugerencias usan el valor en castellano. Solo se traduce la etiqueta visible.
    private static readonly (string Valor, string Etiqueta)[] MotivosRechazo =
    [
        ("Documento ilegible", "MotivoIlegible"),
        ("Documento equivocado", "MotivoEquivocado"),
        ("Datos erróneos", "MotivoDatos"),
        ("Fuera de vigencia", "MotivoFueraVigencia"),
        ("Firma o sello ausente", "MotivoFirma"),
        ("Formato no admitido", "MotivoFormato"),
        ("Otro", "Otro"),
    ];

    private static (string Valor, string Etiqueta)[] Faltas => SolicitudMarcarIncompleto.Faltas;

    private static readonly (string Clave, string Etiqueta)[] FiltrosEntidad =
    [
        ("", "Todos"),
        (nameof(EntidadValidable.Empresa), "EtiquetaEmpresa"),
        (nameof(EntidadValidable.Trabajador), "Trabajadores"),
        (nameof(EntidadValidable.Vehiculo), "Vehiculos")
    ];

    private readonly HashSet<Guid> _resueltos = [];
    // Los resueltos cuya decisión ya no está en plazo: firme o comprobada. La siguiente cola leída manda sobre ellos, porque la
    // pantalla dura más que una decisión y el mismo documento puede volver a la cola (una revalidación, un Deshacer sin respuesta).
    private readonly HashSet<Guid> _porSoltar = [];
    private readonly HashSet<Guid> _destinos = [];

    private DocumentoAValidar? _doc;
    private ConclusionAptitud? _conclusion;
    // La huella del archivo descargado cuando se eligió la conclusión: si cambia, la conclusión se borra.
    private string? _huellaConclusion;
    // La del archivo descargado que conoce la pantalla. Sin ella no se puede elegir la conclusión.
    private string? _huellaDescargada;
    // En los documentos sin conclusión, la del último archivo que se entregó a la pantalla: con ella va cada decisión.
    private string? _huellaVista;
    private string? _huellaConfirmada;
    private int _eleccionesRechazadas;
    private IDisposable? _avisoDescarga;
    private ColaValidacion? _cola;
    private IReadOnlyList<Guid> _ids = [];
    private Guid _cargadoId;
    private (Guid Destino, bool ReutilizarCola)? _avance;
    private bool _cargando = true;
    private bool _error;
    private bool _terminado;
    private bool _resuelto;
    /// <summary>Parte de la clave del visor: sube cuando lo que enseña puede no ser ya el original, por un conflicto, porque el servidor rechaza la huella del certificado examinado o porque a la pantalla se le ha entregado otro archivo.</summary>
    private int _conflictos;
    /// <summary>La huella del archivo que enseña el visor, o nulo si todavía no se le ha entregado ninguno.</summary>
    private string? _huellaVisor;
    private bool _plazoDeshacerVencido;
    private AplicacionVeredicto? _aplicacion;

    // Un plazo por veredicto, aparte del aviso visible: registrar o deshacer otro no toca los demás.
    private readonly Dictionary<Guid, CancellationTokenSource> _plazos = [];

    // Cuántos veredictos se han comprobado y con cuántos se empezó a leer la cola que se ve: si difieren, está atrasada.
    private int _comprobados;
    private int _comprobadosEnCola;
    private bool _enviando;

    private ModoVeredicto _modo;
    // Nace vacío: el motivo lo elige la persona (o lo trae una sugerencia válida del documento).
    private string _motivo = string.Empty;
    private string _falta = string.Empty;
    private string _explicacion = string.Empty;
    // El texto que puso la pantalla. Mientras la explicación sea esa, no hay nada de la persona que perder.
    private string _textoPropuesto = string.Empty;
    // Mientras se relee tras un conflicto el formulario no está, pero lo escrito se va a recuperar.
    private bool _borradorEnRecarga;
    // Lo que se iba a hacer cuando se preguntó «¿Descartar cambios?».
    private ModoVeredicto? _trasDescartar;
    private AtajosValidacion? _atajos;
    // Recién abierto: en cuanto se pinta, la pantalla y el foco van a él.
    private bool _llevarAlFormulario;

    private bool _confirmandoValidar;
    // Si la confirmación abierta ya avisaba de que el documento está vencido: puede vencer con ella a la vista.
    private bool _vencimientoAvisado;
    // Al cambiar, la confirmación se monta de nuevo: el foco vuelve a empezar donde diga ConfirmacionSoloConBoton.
    private int _versionConfirmacion;
    private bool _ayudaAtajos;
    private bool _pasarAlSiguiente = true;
    // Las decisiones que todavía se pueden deshacer, de la más antigua a la más reciente. Cada una lleva su documento: al pasar
    // al siguiente puede haber varias a la vez y ninguna es del documento que se ve.
    private readonly List<DecisionEnPlazo> _enPlazo = [];

    private int _pagina;
    private VersionAnterior? _anterior;
    private bool _criterioExpandido;
    private static readonly int[] SinOpcionesTamano = [];
    private bool _selectorAbierto;
    private string _busquedaPendientes = string.Empty;
    private string _filtroEntidad = string.Empty;
    private ElementReference _campoBusquedaPendientes;
    private bool _enfocarBuscador;
    private ElementReference _botonPendientes;
    private bool _devolverFocoAlBoton;

    private int _indice => Math.Max(0, _ids.ToList().IndexOf(Id));

    private Guid? AnteriorId => Vecino(-1);

    private Guid? SiguienteId => Vecino(1);

    // Adónde se va con J, K, «Anterior» o «Siguiente», y si el documento cargado se abrió así: puede ser de paso.
    private Guid? _pasandoA;
    private bool _alPasar;
    // El documento al que se ha pedido ir y que la pantalla todavía no ha recibido.
    private Guid? _pedido;
    // Cuántas veces se ha cargado la ficha: el mismo Id no basta para saber que es la misma si se ha ido y vuelto.
    private int _cargas;

    // Tras un conflicto se relee el documento y el campo en el que se escribía desaparece: hasta que vuelve con su texto y con
    // el foco, lo que se teclea no son atajos ni se pasa a otro documento. Se cuentan: otro conflicto puede llegar antes de que
    // acabe de recuperarse el anterior.
    private int _recuperaciones;
    private bool _recuperandoBorrador => _recuperaciones > 0;

    private CancellationTokenSource? _lectura;
    private bool _errorSelector;
    private bool _desechada;
    private int _paginaSolicitada;

    // Sin documento cargado, con la cola terminada o con un veredicto en vuelo no se actúa: los atajos de teclado
    // siguen vivos aunque los botones se oculten, así que la guarda vive aquí y no en el marcado.
    private FallosValidacionInbound _fallos;

    private static readonly (FallosValidacionInbound Codigo, string Texto)[] Criterios =
    [
        (FallosValidacionInbound.Identidad, "FallaIdentidad"),
        (FallosValidacionInbound.TipoDocumento, "FallaTipo"),
        (FallosValidacionInbound.Emision, "FallaEmision"),
        (FallosValidacionInbound.Vencimiento, "FallaVencimiento"),
        (FallosValidacionInbound.FirmaOSello, "FallaFirma"),
        (FallosValidacionInbound.Integridad, "FallaIntegridad"),
        (FallosValidacionInbound.Legibilidad, "FallaLegibilidad"),
        (FallosValidacionInbound.CriterioDelRequisito, "FallaRequisito")
    ];

    // Un identificador no leído no indica una discrepancia. La lectura real todavía puede ser manual.
    private bool IdentidadDistintaLeida => _doc?.DatosAVerificar.Any(d =>
        d.Campo is "identificador" or "dni" or "nie" or "cif" &&
        (d.Resultado == ResultadoLectura.ConError || (!string.IsNullOrWhiteSpace(d.ValorDocumento)
            && !string.Equals(d.ValorFicha.Trim(), d.ValorDocumento.Trim(), StringComparison.OrdinalIgnoreCase)))) == true;

    private FallosValidacionInbound Fallos => IdentidadDistintaLeida ? _fallos | FallosValidacionInbound.Identidad : _fallos;
    private bool DifiereIdentidad => (Fallos & FallosValidacionInbound.Identidad) != 0;
    private RevisionValidacionInbound Revision(bool confirma = false) => new(Fallos, confirma && DifiereIdentidad);

    private void MarcarFallo(Guid documento, FallosValidacionInbound fallo, bool marcado)
    {
        if (documento != Id || !PuedeActuar || _confirmandoValidar) return;
        _fallos = marcado ? _fallos | fallo : _fallos & ~fallo;
    }

    private bool PuedeActuar => _doc is not null && !_resuelto && !_cargando && !_terminado && !_error && !_enviando;

    // D-12: quien subió la versión no la valida. El servidor lo vuelve a decidir
    // al registrar la evidencia o el veredicto previo.
    private bool PuedeIniciarValidacion => PuedeActuar && _doc is { Propio: false } && !FechaMala && !FaltaArchivo;
    private static readonly MotivoDevolucionCertificado[] MotivosDevolucion = Enum.GetValues<MotivoDevolucionCertificado>();
    private MotivoDevolucionCertificado? _devolucion;
    private bool _noDiceNoApto;
    private bool _devuelto;
    private bool PuedeDevolver => PuedeActuar && _doc is { SoloConclusionAptitud: true, Propio: false, DevolucionAbierta: true }
        && !FechasInvertidas && LecturaConfirmada && _conclusion is null && !_confirmandoValidar;

    private static string TextoMotivoDevolucion(MotivoDevolucionCertificado motivo) => motivo switch
    {
        MotivoDevolucionCertificado.FechaEmision => "DevolverEmision",
        MotivoDevolucionCertificado.FechaVencimiento => "DevolverVencimiento",
        MotivoDevolucionCertificado.AmbasFechas => "DevolverAmbas",
        _ => throw new ArgumentOutOfRangeException(nameof(motivo))
    };

    private async Task DevolverAsync()
    {
        if (!PuedeDevolver || _doc is not { } doc || _devolucion is not { } motivo || !_noDiceNoApto) return;
        var solicitud = new SolicitudDevolverCertificado(doc.Id, motivo, doc.Emision, doc.Vencimiento, _huellaDescargada, true) { Revision = Revision() };
        await Registrar(() => Servicio.DevolverCertificadoAsync(solicitud), _ => TextosValidacion["CertificadoDevuelto"].Value);
    }

    private bool LecturaConfirmada => _huellaConfirmada is not null
        && _huellaConfirmada == (_doc is { SoloConclusionAptitud: true } ? _huellaDescargada : _huellaVista);
    private bool PuedeValidar => PuedeIniciarValidacion && !FaltaConclusion && LecturaConfirmada;
    // El veredicto conserva ambas fechas y exige que el vencimiento no preceda a la emisión, incluso al rechazar.
    private bool FechasInvertidas => _doc is { Emision: { } emision, Vencimiento: { } vencimiento } && vencimiento < emision;
    private bool PuedeRechazarOMarcarIncompleto => PuedeActuar && _doc is { SoloConclusionAptitud: false } && !FechasInvertidas && !FaltaArchivo;
    // No se decide sin haber recibido el archivo entero, por el visor o descargándolo. El certificado tiene su propia regla.
    private bool FaltaArchivo => _doc is { SoloConclusionAptitud: false } && _huellaVista is null;
    private bool FaltaConclusion => _doc is { SoloConclusionAptitud: true } && _conclusion is null;

    private IReadOnlyList<PaginaDocumento> PaginasVisibles => _anterior?.Paginas ?? _doc?.Paginas ?? [];

    private ResultadoLectura Lectura => _doc is null
        ? ResultadoLectura.Correcto
        : LogicaValidacionInbound.Peor(_doc.DatosAVerificar.Select(d => d.Resultado).Concat(_doc.Chequeos.Select(c => c.Resultado)));

    private IReadOnlyList<(string Etiqueta, string Nota, ResultadoLectura Resultado)> Problemas =>
        _doc is null
            ? []
            : [.. _doc.DatosAVerificar.Where(d => d.Resultado != ResultadoLectura.Correcto).Select(d => (d.Etiqueta, d.Nota ?? TextoIa(d.Resultado), d.Resultado)),
               .. _doc.Chequeos.Where(c => c.Resultado != ResultadoLectura.Correcto).Select(c => (c.Etiqueta, c.Detalle ?? TextoIa(c.Resultado), c.Resultado))];

    private string TituloPagina => $"{TextosValidacion["ValidarDocumento"]} — {Marca.Nombre}";
    private string TextoBotonCriterio => _criterioExpandido ? TextosValidacion["VerMenos"] : TextosValidacion["VerTodo"];

    private string TextoEntidad(EntidadValidable entidad) => LogicaValidacionInbound.Texto(entidad, TextosValidacion);

    private string TextoProcedencia(string texto) =>
        texto == "Empresa contratista" ? TextosValidacion["EmpresaContratista"] : texto;

    private string TextoIa(ResultadoLectura resultado) => LogicaValidacionInbound.TextoIa(resultado, TextosValidacion);

    private string TextoCentros(IReadOnlyList<string> centros) => centros.Count > 1
        ? TextosValidacion["VariosCentros", centros.Count]
        : LogicaValidacionInbound.TextoCentros(centros);

    private string TextoCentrosLargo(IReadOnlyList<string> centros) => centros.Count > 1
        ? TextosValidacion["UltimoCentro", string.Join(", ", centros.Take(centros.Count - 1)), centros[^1]]
        : LogicaValidacionInbound.TextoCentrosLargo(centros);

    private string TextoVigencia(int meses) => LogicaValidacionInbound.TextoVigencia(meses, TextosValidacion);

    private string TituloConfirmacion => _conclusion is { } conclusion
        ? TextosValidacion["ValidarConConclusion", TextosValidacion[conclusion.ToString()].Value]
        : DocumentoVencido
            ? TextosValidacion["DocumentoVencidoTitulo"]
            : Lectura == ResultadoLectura.ConError
                ? TextosValidacion["ErroresDocumento"]
                : TextosValidacion["DatosSinDetectar"];

    private int Recuento(ResultadoLectura resultado) =>
        _doc is null ? 0 : _doc.DatosAVerificar.Count(d => d.Resultado == resultado) + _doc.Chequeos.Count(c => c.Resultado == resultado);

    // Sin ningún dato leído (nada del documento y ningún chequeo) no hay lectura que resumir: cero afectados, «Sin lectura con IA».
    private bool SinLectura => _doc is { Chequeos.Count: 0 } doc
        && doc.DatosAVerificar.All(d => d.Resultado == ResultadoLectura.SinDetectar && d.ValorDocumento is null);

    private int DatosAfectados => Lectura == ResultadoLectura.Correcto || SinLectura ? 0 : Recuento(Lectura);

    private string? MotivoLectura
    {
        get
        {
            if (SinLectura) return null;
            var correctos = TextosValidacion["Correctos", Recuento(ResultadoLectura.Correcto)].Value;
            var sinDetectar = Lectura == ResultadoLectura.ConError ? Recuento(ResultadoLectura.SinDetectar) : 0;
            return sinDetectar > 0 ? $"{correctos} · {TextosValidacion["SinDetectar", sinDetectar]}" : correctos;
        }
    }

    private bool FechaMala => TextoFechaMala is not null;

    // Un documento vencido se puede validar, con aviso y confirmación expresa. El día del vencimiento aún está en vigor.
    private bool DocumentoVencido => _doc?.Vencimiento is { } vencimiento && vencimiento < DiaDeNegocio.Hoy();

    // Lo que no se deshace o ya está vencido se confirma con el botón: el foco no empieza en él.
    private bool ConfirmacionSoloConBoton => DifiereIdentidad || _doc is { SoloConclusionAptitud: true } || DocumentoVencido;

    private string MensajeConfirmacion
    {
        get
        {
            var mensaje = TextosValidacion[_doc is { SoloConclusionAptitud: true } ? "AyudaTranscripcion" : "RevisarLectura"].Value;
            if (DifiereIdentidad) mensaje = $"{TextosValidacion["AvisoIdentidad"].Value} {mensaje}";
            return DocumentoVencido
                ? $"{TextosValidacion["VencidoEl", LogicaValidacionInbound.TextoFecha(_doc!.Vencimiento)].Value} {mensaje}"
                : mensaje;
        }
    }

    private string? TextoFechaMala
    {
        get
        {
            if (_doc?.Emision is not { } emision) return null;
            if (emision > DiaDeNegocio.Hoy()) return TextosValidacion["EmisionFutura"];
            if (FechasInvertidas) return TextosValidacion["VencimientoAnterior"];
            return null;
        }
    }

    /// <summary>El certificado ya validado: la conclusión se borra de la pantalla y no se vuelve a pedir ni se enseña.</summary>
    private bool ConclusionGuardada => _resuelto && !_devuelto && _doc is { SoloConclusionAptitud: true };

    private string ClaseAyuda => ConclusionGuardada ? "ok" : _doc is { Propio: true } ? "" : Lectura switch
    {
        ResultadoLectura.Correcto when !DocumentoVencido => "ok",
        ResultadoLectura.ConError => "error",
        _ => "aviso"
    };

    private string TextoAyuda
    {
        get
        {
            if (_resuelto && _devuelto) return TextosValidacion["CertificadoDevuelto"];
            if (ConclusionGuardada) return TextosValidacion["ConclusionRegistrada"];
            if (_modo == ModoVeredicto.Rechazando) return TextosValidacion["AyudaRechazar"];
            if (_modo == ModoVeredicto.Incompleto) return TextosValidacion["AyudaIncompleto"];
            if (_doc is { Propio: true }) return TextosValidacion["SubidoPorTi"];
            if (FechaMala) return TextosValidacion["AyudaFecha"];
            if (FaltaArchivo) return TextosValidacion["AyudaEsperaArchivo"];
            if (!LecturaConfirmada && (_doc is { SoloConclusionAptitud: false } || _huellaDescargada is not null))
                return TextosValidacion["AbrirEnVisor"];
            if (_doc is { SoloConclusionAptitud: true })
                return TextosValidacion[FaltaConclusion && _huellaDescargada is not null ? "AyudaElegirConclusion" : "AyudaValidarCertificado"];
            return Lectura switch
            {
                ResultadoLectura.Correcto => TextosValidacion[DocumentoVencido ? "AyudaVencido" : "AyudaCorrecto"],
                ResultadoLectura.ConError => TextosValidacion["AyudaErrores"],
                _ => TextosValidacion["AyudaSinDetectar"]
            };
        }
    }

    /// <summary>Por qué no se puede pulsar «Validar documento». <c>null</c> si se puede, o si solo se está esperando una respuesta.</summary>
    private string? MotivoSinValidar => PuedeActuar && !PuedeValidar && _modo == ModoVeredicto.Ninguno ? TextoAyuda : null;

    /// <summary>Por qué no se puede rechazar ni marcar incompleto, si no depende de lo que haga el Gestor CAE en la pantalla.</summary>
    private string? MotivoSoloValidar =>
        !PuedeActuar || PuedeRechazarOMarcarIncompleto ? null
        : _doc is { SoloConclusionAptitud: true } ? TextosValidacion["SoloSePuedeValidar"].Value
        : FechasInvertidas ? TextosValidacion["FechasInvertidas"].Value
        // Si a «Validar documento» le falta lo mismo, ya está dicho.
        : MotivoSinValidar == TextosValidacion["AyudaEsperaArchivo"].Value ? null
        : TextosValidacion["AyudaEsperaArchivo"].Value;

    private string? SiguienteTexto
    {
        get
        {
            if (SiguienteId is not { } siguiente) return null;
            var resumen = _errorSelector ? null : _cola?.Resumen(siguiente);
            return resumen is null ? TextosValidacion["SiguienteDocumento"] : $"{resumen.Titular} · {resumen.Requerimiento}";
        }
    }

    private IReadOnlyList<DocumentoPorValidar> Pendientes =>
        _cola?.Documentos.Where(d => !_resueltos.Contains(d.Id)).ToList() ?? [];

    private IReadOnlyList<Guid> IdsSinFiltroDelSelector => _cola?.IdsSinFiltroDelSelector ?? _cola?.Ids ?? [];

    private int TotalPorValidar => _ids.Count == 0 && !_resuelto ? 1 : _ids.Count(x => !_resueltos.Contains(x));

    private (string Titulo, string Detalle) FinDelRecorrido()
    {
        var pendientes = IdsSinFiltroDelSelector.Count(x => !_resueltos.Contains(x));
        if (pendientes == 0)
            return (TextosValidacion["ColaTerminada"], TextosValidacion["ColaTerminadaDetalle"]);

        return (TextosValidacion["RecorridoTerminado"], pendientes == 1
            ? TextosValidacion["QuedaUnDocumento"]
            : TextosValidacion["QuedanDocumentos", pendientes]);
    }

    private Guid? PrimerPendiente(Guid? excluir = null) =>
        _ids.Where(x => x != excluir && !_resueltos.Contains(x)).Select(x => (Guid?)x).FirstOrDefault();

    // El panel se declara diálogo: al abrirlo, el foco pasa a su buscador; al cerrarlo con Esc, vuelve al botón.
    private void AlternarSelector() => _enfocarBuscador = _selectorAbierto = !_selectorAbierto;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            // El elemento mide el texto en el navegador, también al cambiar de documento o de ancho.
            // Si el módulo no carga, el botón sigue disponible para abrir cualquier criterio.
            try { await JsCriterio.InvokeVoidAsync("import", "./js/criterio-validacion.js"); }
            catch (Exception ex) when (ex is JSDisconnectedException or JSException) { }
        }

        if (_llevarAlFormulario)
        {
            _llevarAlFormulario = false;
            if (_atajos is not null)
                await _atajos.LlevarAlFormularioAsync(_modo == ModoVeredicto.Rechazando ? "vd-formulario-rechazo" : "vd-formulario-incompleto");
        }

        ElementReference? destino = _enfocarBuscador && _selectorAbierto ? _campoBusquedaPendientes
            : _devolverFocoAlBoton ? _botonPendientes : null;
        if (destino is not { } elemento) return;
        _enfocarBuscador = _devolverFocoAlBoton = false;
        // Mover el foco es una comodidad: si el navegador ya no está, no debe tumbar la pantalla.
        try { await elemento.FocusAsync(); }
        catch (Exception ex) when (ex is JSDisconnectedException or JSException) { }
    }

    private bool TextoRetocado => _modo != ModoVeredicto.Ninguno
        && !string.IsNullOrWhiteSpace(_explicacion) && _explicacion != _textoPropuesto;

    private bool HayBorradorQuePerder => _borradorEnRecarga || (_doc is not null && TextoRetocado);

    private void ActualizarRecorrido(bool conservarAbierto = false)
    {
        var autorizados = IdsSinFiltroDelSelector;
        if (_resuelto || (conservarAbierto && !autorizados.Contains(Id)))
        {
            var restantes = autorizados.ToHashSet();
            _ids = [.. _ids.Where(x => x == Id || restantes.Contains(x))];
            return;
        }
        var enCurso = ColaEnCurso.Ids;
        var orden = enCurso.Contains(Id) ? enCurso.Intersect(autorizados) : autorizados;
        _ids = [.. orden.Where(x => x == Id || !_resueltos.Contains(x))];
    }

    private void BuscarPendientes(ChangeEventArgs cambio)
    {
        _busquedaPendientes = cambio.Value?.ToString() ?? string.Empty;
        FiltrarPendientes();
    }

    private void CambiarEntidad(string entidad)
    {
        _filtroEntidad = entidad;
        FiltrarPendientes();
    }

    private ConsultaCola ConsultaSelector(int numero) => new(Numero: numero, DocumentoAbierto: Id,
        Filtros: new FiltrosCola(_busquedaPendientes,
            Entidad: Enum.TryParse<EntidadValidable>(_filtroEntidad, out var entidad) ? entidad : null));

    private void FiltrarPendientes()
    {
        if (_cola is null || _errorSelector) return;
        _lectura?.Cancel();
        _cola = LogicaValidacionInbound.Paginar(_cola, ConsultaSelector(1), _cola.Ahora);
    }

    private Task ReintentarSelectorAsync() => CambiarPaginaAsync(_paginaSolicitada);

    /// <summary>
    /// Tras comprobar un veredicto, la cola leída sustituye a la de pantalla. No interrumpe una carga, una lectura ni un envío
    /// en curso, que la llaman al terminar, ni quita el documento abierto, que puede tener un borrador.
    /// </summary>
    private async Task PonerColaAlDiaAsync()
    {
        if (_desechada || _cola is null || _errorSelector || _cargando || _enviando || _lectura is not null
            || _comprobadosEnCola == _comprobados) return;
        StateHasChanged();
        await CambiarPaginaAsync(_cola.Numero, conservarAbierto: true);
        if (!_desechada) StateHasChanged();
    }

    private async Task CambiarPaginaAsync(int numero, bool conservarAbierto = false)
    {
        _lectura?.Cancel();
        using var lectura = _lectura = new CancellationTokenSource();
        _paginaSolicitada = numero;
        var comprobados = _comprobados;
        var porSoltar = _porSoltar.ToList();
        var filtros = (_busquedaPendientes, _filtroEntidad);
        try
        {
            var respuesta = await Servicio.ObtenerColaAsync(ConsultaSelector(numero), lectura.Token);
            if (lectura.IsCancellationRequested) return;
            _errorSelector = respuesta.Valor is null;
            if (respuesta.Valor is not { } leida) return;
            // Con el selector en error, cambiar el filtro no filtra en local ni cancela el reintento: se aplica al llegar.
            _cola = filtros == (_busquedaPendientes, _filtroEntidad)
                ? leida
                : LogicaValidacionInbound.Paginar(leida, ConsultaSelector(1), leida.Ahora);
            _comprobadosEnCola = comprobados;
            SoltarResueltos(porSoltar);
            ActualizarRecorrido(conservarAbierto);
            if (!_ids.Contains(Id)) _doc = null;
            // La ficha conserva el borrador; la marca de nueva versión sigue a la última lectura autorizada.
            else if (_cola?.Resumen(Id) is { } resumen && _doc is not null)
                _doc = _doc with { EsNuevaVersion = resumen.EsNuevaVersion };
        }
        catch (Exception)
        {
            if (!lectura.IsCancellationRequested) _errorSelector = true;
        }
        finally
        {
            if (_lectura == lectura) _lectura = null;
        }

        await PonerColaAlDiaAsync();
    }

    public void Dispose()
    {
        _desechada = true;
        _avisoDescarga?.Dispose();
        _lectura?.Cancel();
        // Cerrada la pantalla, el veredicto se aplica en la siguiente lectura de la cola.
        foreach (var plazo in _plazos.Values.ToList()) plazo.Cancel();
    }

    protected override void OnInitialized() =>
        _avisoDescarga = Servicio.AlCambiarDescarga(() => _ = InvokeAsync(ActualizarDescargaAsync));

    protected override async Task OnParametersSetAsync()
    {
        _pedido = null;
        if (_cargadoId == Id && _doc is not null) return;
        _criterioExpandido = _ayudaAtajos = _llevarAlFormulario = false;
        if (_avance?.Destino != Id) _avance = null;
        _cargadoId = Id;
        await CargarAsync();
    }

    private Task CargarAsync() => CargarAsync(null);

    private async Task CargarAsync(Action? alCargar)
    {
        _cargas++;
        _lectura?.Cancel();
        using var lectura = _lectura = new CancellationTokenSource();
        _alPasar = _pasandoA == Id;
        _pasandoA = null;
        _errorSelector = false;
        _cargando = true;
        _error = false;
        _terminado = false;
        _devuelto = false;
        _resuelto = false;
        _plazoDeshacerVencido = false;
        _aplicacion = null;
        _doc = null;
        ReiniciarFormulario();
        try
        {
            _busquedaPendientes = _filtroEntidad = string.Empty;
            if (_avance is { ReutilizarCola: true } && _cola is not null)
            {
                _avance = null;
                _cola = LogicaValidacionInbound.Paginar(_cola, new(Localizar: Id), _cola.Ahora);
            }
            else
            {
                // Se conserva también la alternativa por si queda fuera de la página de destino.
                var automatico = _avance is not null;
                var comprobados = _comprobados;
                var porSoltar = _porSoltar.ToList();
                var alternativa = automatico ? SiguienteId ?? PrimerPendiente(Id) : null;
                var colaRespuesta = await Servicio.ObtenerColaAsync(new(Localizar: Id, DocumentoAbierto: alternativa), lectura.Token);
                if (lectura.IsCancellationRequested) return;
                _avance = null;
                _cola = colaRespuesta.Valor;
                _comprobadosEnCola = comprobados;
                if (_cola is not null) SoltarResueltos(porSoltar);
                if (automatico && _cola is not null && !IdsSinFiltroDelSelector.Contains(Id))
                {
                    var posteriores = _ids.SkipWhile(x => x != Id).Skip(1).ToHashSet();
                    _ids = [.. _ids.Intersect(IdsSinFiltroDelSelector).Where(x => !_resueltos.Contains(x))];
                    if (_ids.Count == 0)
                    {
                        _terminado = true;
                        return;
                    }

                    var siguiente = _ids.FirstOrDefault(posteriores.Contains, _ids[0]);
                    _avance = (siguiente, true);
                    IrA(siguiente, reemplazar: true);
                    return;
                }

                ActualizarRecorrido();
                if (_cola is not null && !_ids.Contains(Id)) return;
            }

            // Si también desaparece el candidato al reutilizar la cola, se muestra como no disponible sin reintentar.
            var respuesta = await Servicio.ObtenerDocumentoAsync(Id, lectura.Token);
            if (lectura.IsCancellationRequested) return;
            _doc = respuesta.Valor;
            await ActualizarDescargaAsync();
        }
        catch (Exception)
        {
            if (!lectura.IsCancellationRequested) _error = true;
        }
        finally
        {
            if (_lectura == lectura)
            {
                _lectura = null;
                if (!lectura.IsCancellationRequested && _avance is not { ReutilizarCola: true })
                {
                    _cargando = false;
                    if (!_desechada && !_error && _doc is not null) alCargar?.Invoke();
                    await PonerColaAlDiaAsync();
                }
            }
        }
    }

    private static string? Contiene((string Valor, string Etiqueta)[] opciones, string valor) =>
        opciones.FirstOrDefault(o => o.Valor == valor).Valor;

    private void ReiniciarFormulario()
    {
        BorrarConclusion();
        _fallos = FallosValidacionInbound.Ninguno;
        _huellaDescargada = null;
        _huellaVisor = null;
        _huellaVista = null;
        _huellaConfirmada = null;
        _modo = ModoVeredicto.Ninguno;
        _motivo = string.Empty;
        _falta = string.Empty;
        _explicacion = string.Empty;
        _textoPropuesto = string.Empty;
        _trasDescartar = null;
        _destinos.Clear();
        _pagina = 0;
        _anterior = null;
        _confirmandoValidar = false;
        _selectorAbierto = false;
    }

    private Guid? Vecino(int paso)
    {
        var lista = _ids.Where(x => x == Id || !_resueltos.Contains(x)).ToList();
        var posicion = lista.IndexOf(Id);
        if (posicion < 0) return null;
        var destino = posicion + paso;
        return destino >= 0 && destino < lista.Count ? lista[destino] : null;
    }

    private void IrAnterior() => PasarA(AnteriorId);

    private void IrSiguiente() => PasarA(SiguienteId);

    private void IrA(Guid id, bool reemplazar = false)
    {
        _pedido = id;
        Navegacion.NavigateTo($"/inbound/validacion/{id}", replace: reemplazar);
    }

    private void PasarA(Guid? destino)
    {
        // Con un veredicto en vuelo no se navega: el resultado volvería a un documento que ya no se ve.
        if (_enviando || _recuperandoBorrador || destino is not { } id) return;
        _pasandoA = id;
        IrA(id);
    }

    private void AbrirPendiente(Guid id)
    {
        _selectorAbierto = false;
        if (!_enviando) IrA(id);
    }

    private void AlternarDestino(Guid id, bool marcado)
    {
        if (marcado) _destinos.Add(id);
        else _destinos.Remove(id);
    }

    private void VerAnterior(VersionAnterior version)
    {
        _anterior = version;
        _pagina = 0;
    }

    private void VolverAlActual()
    {
        _anterior = null;
        _pagina = 0;
    }

    // Con el foco dentro del visor los atajos no llegan a la pantalla: el botón que lo sigue lo trae aquí.
    private ElementReference _decision;

    private async Task EnfocarDecisionAsync()
    {
        try
        {
            await _decision.FocusAsync();
        }
        catch (Exception error) when (error is JSException or JSDisconnectedException or TaskCanceledException)
        {
            // El botón ya no está o el navegador se ha ido: mover el foco es una comodidad.
        }
    }

    private static string EstiloCaja(CajaDato caja) =>
        string.Create(CultureInfo.InvariantCulture, $"left:{caja.X * 100:0.##}%;top:{caja.Y * 100:0.##}%;width:{caja.Ancho * 100:0.##}%;height:{caja.Alto * 100:0.##}%");

    // La caja trae la clave del campo; el nombre que se lee es el del dato o el chequeo con esa clave.
    private string NombreCampo(CajaDato caja) =>
        _doc?.DatosAVerificar.FirstOrDefault(d => string.Equals(d.Campo, caja.Campo, StringComparison.OrdinalIgnoreCase))?.Etiqueta
        ?? _doc?.Chequeos.FirstOrDefault(c => string.Equals(c.Campo, caja.Campo, StringComparison.OrdinalIgnoreCase))?.Etiqueta
        ?? caja.Campo;

    // La página recorta lo que sobresale: junto al borde superior o derecho el nombre se coloca hacia dentro.
    private static string ClaseNombreCaja(CajaDato caja) =>
        "vd-caja-nombre" + (caja.Y < 0.05 ? " vd-caja-nombre-debajo" : "") + (caja.X > 0.6 ? " vd-caja-nombre-derecha" : "");

    private string TextoVeredicto(VeredictoRegistrado veredicto) => veredicto.Veredicto switch
    {
        VeredictoValidacion.Validado => TextosValidacion["Validado"],
        VeredictoValidacion.Rechazado => TextosValidacion["Rechazado"],
        _ => TextosValidacion["MarcadoIncompleto"]
    };

    private void BorrarConclusion()
    {
        _devolucion = null;
        _noDiceNoApto = false;
        _conclusion = null;
        _huellaConclusion = null;
    }

    private void RenovarVisor()
    {
        _conflictos++;
        _huellaVisor = null;
    }

    private Task AnotarLoQueEnsenaElVisorAsync(Guid documentoId, int visor, string huella)
    {
        // De otro documento o de un visor que ya se ha renovado: no dice nada del que se ve.
        if (_desechada || _doc?.Id != documentoId || visor != _conflictos) return Task.CompletedTask;
        _huellaVisor = huella;
        // Mientras se le entregaba ha podido empezar otra descarga con otro archivo.
        return ActualizarDescargaAsync();
    }

    /// <summary>
    /// Sigue al archivo entregado. En un certificado, si es otro o deja de haberlo, la conclusión elegida no vale. En los demás, si
    /// es otro, se avisa, se cierra la confirmación de Validar y se conserva lo escrito para Rechazar o Marcar incompleto.
    /// </summary>
    private async Task ActualizarDescargaAsync()
    {
        if (_desechada || _doc is not { } doc) return;
        // En los demás documentos no se mira la descargada: conserva la anterior mientras llega otra, y el visor que la pide se renovaría sin parar.
        var huella = doc.SoloConclusionAptitud ? await Servicio.ObtenerHuellaDescargadaAsync(doc.Id) : null;
        var pedida = await Servicio.ObtenerHuellaPedidaAsync(doc.Id);
        var entregada = doc.SoloConclusionAptitud ? huella : await Servicio.ObtenerHuellaEntregadaAsync(doc.Id);
        var confirmada = entregada is not null && await Servicio.LecturaConfirmadaAsync(doc.Id, entregada) ? entregada : null;
        if (_desechada || _doc?.Id != doc.Id) return;
        if (_huellaConfirmada != confirmada)
        {
            _huellaConfirmada = confirmada;
            StateHasChanged();
        }
        // El visor enseña un archivo que no es el último entregado: se renueva para no decidir mirándolo. Un certificado vuelve a «Ver
        // certificado»; los demás se piden otra vez.
        // Se compara con lo que enseña él, y no con la descarga anterior: si el archivo nuevo lo ha pedido el propio visor, se queda.
        // Sin huella no se sabe que sea otro: pasa tras el veredicto o si el documento sale de la cola, y ahí se puede seguir viendo.
        if (_huellaVisor is { } vista && ((pedida is not null && pedida != vista) || (huella is not null && huella != vista)))
        {
            RenovarVisor();
            StateHasChanged();
        }

        if (!doc.SoloConclusionAptitud)
        {
            ActualizarArchivoVisto(entregada);
            return;
        }

        if (huella == _huellaDescargada) return;
        _fallos = FallosValidacionInbound.Ninguno;
        _huellaDescargada = huella;
        _devolucion = null;
        _noDiceNoApto = false;
        if (_conclusion is not null)
        {
            BorrarConclusion();
            // Con un envío en vuelo decide su respuesta, que ya lleva la conclusión y su huella.
            if (!_enviando)
            {
                _confirmandoValidar = false;
                Toast.Mostrar(TextosValidacion["CertificadoNoExaminado"]);
            }
        }

        StateHasChanged();
    }

    private void ActualizarArchivoVisto(string? entregada)
    {
        if (entregada is not { } huella || huella == _huellaVista) return;
        var esOtro = _huellaVista is not null;
        if (esOtro) _fallos = FallosValidacionInbound.Ninguno;
        _huellaVista = huella;
        // El primero solo habilita los botones. Con un envío en vuelo decide su respuesta, que ya lleva la huella anterior.
        if (!esOtro || _enviando)
        {
            StateHasChanged();
            return;
        }

        // La explicación escrita se conserva: la persona la revisa con el archivo nuevo.
        if (_confirmandoValidar || _modo != ModoVeredicto.Ninguno) Toast.Mostrar(TextosValidacion["ArchivoNuevo"]);
        _confirmandoValidar = false;
        StateHasChanged();
    }

    /// <param name="descargada">La versión con la que se pintó el selector en que se eligió, no la que haya ahora.</param>
    public async Task ElegirConclusionAsync(string? valor, Guid documentoId, string? descargada)
    {
        if (_doc?.Id != documentoId) return;
        BorrarConclusion();
        if (!Enum.TryParse<ConclusionAptitud>(valor, out var conclusion)) return;
        var actual = await Servicio.ObtenerHuellaDescargadaAsync(documentoId);
        if (_desechada || _doc?.Id != documentoId) return;
        if (descargada is null || descargada != actual || descargada != _huellaDescargada)
        {
            _eleccionesRechazadas++;
            Toast.Mostrar(TextosValidacion["CertificadoNoExaminado"]);
            await ActualizarDescargaAsync();
            return;
        }

        _conclusion = conclusion;
        _huellaConclusion = descargada;
    }

    // La transcripción es firme y siempre se confirma.
    private async Task ValidarPulsado()
    {
        // El atajo tampoco valida con el formulario de rechazar o de marcar incompleto abierto.
        if (!PuedeValidar || _modo != ModoVeredicto.Ninguno) return;
        if (_doc is { SoloConclusionAptitud: true } certificado)
        {
            var huella = await Servicio.ObtenerHuellaDescargadaAsync(certificado.Id);
            if (_doc?.Id != certificado.Id || !PuedeValidar) return;
            if (huella is null || huella != _huellaConclusion)
            {
                BorrarConclusion();
                Toast.Mostrar(TextosValidacion["CertificadoNoExaminado"]);
                return;
            }
        }

        if (ConfirmacionSoloConBoton || Lectura != ResultadoLectura.Correcto)
        {
            _vencimientoAvisado = DocumentoVencido;
            _confirmandoValidar = true;
            return;
        }

        await EnviarValidarAsync(confirmado: false);
    }

    private Task ConfirmarValidarAsync()
    {
        if (!PuedeValidar || !_confirmandoValidar) return Task.CompletedTask;
        // Ha vencido desde que se abrió el diálogo: se abre otra vez, ya con el aviso y sin el foco en «Validar documento».
        if (DocumentoVencido && !_vencimientoAvisado)
        {
            _vencimientoAvisado = true;
            _versionConfirmacion++;
            return Task.CompletedTask;
        }

        return EnviarValidarAsync(confirmado: true);
    }

    private async Task EnviarValidarAsync(bool confirmado)
    {
        if (_doc is null || _enviando) return;
        await Registrar(
            () => Servicio.ValidarAsync(new SolicitudValidar(_doc.Id, _doc.Emision, _doc.Vencimiento, confirmado, [.. _destinos], _conclusion, _huellaConclusion, _huellaVista) { Revision = Revision(confirmado), IdentidadVista = _doc.IdentidadVista }),
            // La conclusión médica queda firme; el veredicto ordinario aún se puede deshacer y se aplica después.
            confirmado ? registrado => TextosValidacion[!registrado.Deshacible ? "ConclusionRegistrada"
                : registrado.SeAplicaSolo ? "ValidadoConfirmadoSeAplicaSolo" : "ValidadoConfirmado"].Value : null);
    }

    // Rechazar y Marcar incompleto piden doble pulsación: la primera abre el formulario; la segunda confirma.
    private async Task RechazarPulsado()
    {
        if (!PuedeRechazarOMarcarIncompleto) return;
        if (_modo != ModoVeredicto.Rechazando)
        {
            CambiarModo(ModoVeredicto.Rechazando);
            return;
        }

        if (Contiene(MotivosRechazo, _motivo) is null)
        {
            Toast.Mostrar(TextosValidacion["EligeMotivo"]);
            return;
        }

        if (string.IsNullOrWhiteSpace(_explicacion))
        {
            Toast.Mostrar(TextosValidacion["ExplicaCorreccion"]);
            return;
        }

        await Registrar(
            () => Servicio.RechazarAsync(new SolicitudRechazar(_doc!.Id, _motivo, _explicacion.Trim(), _doc.Emision, _doc.Vencimiento, _huellaVista) { Revision = Revision() }),
            null);
    }

    private async Task IncompletoPulsado()
    {
        if (!PuedeRechazarOMarcarIncompleto) return;
        if (_modo != ModoVeredicto.Incompleto)
        {
            CambiarModo(ModoVeredicto.Incompleto);
            return;
        }

        if (SolicitudMarcarIncompleto.EtiquetaDe(_falta) is not { } etiqueta)
        {
            Toast.Mostrar(TextosValidacion["EligeFalta"]);
            return;
        }

        if (string.IsNullOrWhiteSpace(_explicacion))
        {
            Toast.Mostrar(TextosValidacion["ExplicaFalta"]);
            return;
        }

        var solicitud = new SolicitudMarcarIncompleto(_doc!.Id, _falta, _explicacion.Trim(), _doc.Emision, _doc.Vencimiento, _huellaVista) { Revision = Revision() };
        await Registrar(() => Servicio.MarcarIncompletoAsync(solicitud),
            etiqueta == "Otro" ? null : _ => $"{TextosValidacion["MarcadoIncompleto"]}. {TextosValidacion[etiqueta]}");
    }

    private void CancelarModo() => CambiarModo(ModoVeredicto.Ninguno);

    // Toda pérdida de lo escrito pregunta: cerrar el formulario o cambiar a otro con texto de la persona.
    private void CambiarModo(ModoVeredicto modo)
    {
        if (TextoRetocado)
        {
            _trasDescartar = modo;
            return;
        }

        AbrirModo(modo);
    }

    private void DescartarTexto()
    {
        if (_trasDescartar is not { } modo) return;
        _trasDescartar = null;
        AbrirModo(modo);
    }

    // El formulario se abre más arriba que los botones, que van fijos: sin llevar hasta él la pantalla y el foco, no se ve que
    // haya aparecido.
    private void AbrirModo(ModoVeredicto modo)
    {
        AplicarModo(modo);
        _llevarAlFormulario = modo != ModoVeredicto.Ninguno;
    }

    private void SeguirEditando() => _trasDescartar = null;

    // Al salir de la ficha ya ha preguntado el aviso común: no se vuelve a preguntar.
    private void DescartarAlSalir()
    {
        _trasDescartar = null;
        _borradorEnRecarga = false;
        AplicarModo(ModoVeredicto.Ninguno);
    }

    private void AplicarModo(ModoVeredicto modo)
    {
        _modo = modo;
        _llevarAlFormulario = false;
        _falta = string.Empty;
        _motivo = modo == ModoVeredicto.Rechazando
            ? Contiene(MotivosRechazo, _doc?.MotivoRechazoSugerido ?? string.Empty) ?? string.Empty
            : string.Empty;
        _textoPropuesto = modo == ModoVeredicto.Ninguno ? string.Empty
            : _doc?.ExplicacionSugerida is { Length: > 0 } sugerida ? sugerida : TextoPropuesto(_motivo);
        _explicacion = _textoPropuesto;
    }

    // Sin el nombre del titular: la explicación es texto libre que se guarda.
    private string TextoPropuesto(string motivo) => motivo switch
    {
        "Documento ilegible" => TextosValidacion["TextoIlegible"],
        "Documento equivocado" => TextosValidacion["TextoEquivocado", _doc?.Requerimiento ?? string.Empty],
        "Datos erróneos" => TextosValidacion["TextoDatos"],
        "Fuera de vigencia" => TextosValidacion["TextoFueraVigencia"],
        "Firma o sello ausente" => TextosValidacion["TextoFirma"],
        "Formato no admitido" => TextosValidacion["TextoFormato"],
        _ => string.Empty
    };

    private async Task ElegirMotivoAsync(string motivo)
    {
        if (_modo != ModoVeredicto.Rechazando || !PuedeRechazarOMarcarIncompleto) return;
        var propuesto = TextoPropuesto(motivo);
        if (!TextoRetocado) _explicacion = propuesto;
        _textoPropuesto = propuesto;
        _motivo = motivo;
        await EnfocarExplicacionAsync();
    }

    private async Task EnfocarExplicacionAsync()
    {
        // El texto tiene que estar pintado antes de llevar el foco a su final, y al pulsar un botón no se pinta hasta que su
        // manejador cede el paso.
        StateHasChanged();
        await Task.Yield();
        if (_atajos is not null)
            await _atajos.EnfocarAlFinalAsync(_modo == ModoVeredicto.Rechazando ? "vd-explicacion-rechazo" : "vd-explicacion-incompleto");
    }

    // Ctrl+Intro desde el texto: pasa por las mismas comprobaciones que los demás atajos. Una tecla mantenida no repite el envío.
    private Task TeclaEnExplicacionAsync(KeyboardEventArgs tecla) =>
        tecla is { Key: "Enter", Repeat: false, AltKey: false, IsComposing: false } && (tecla.CtrlKey || tecla.MetaKey)
            ? ManejarAtajoAsync(AtajoEnviarRechazo)
            : Task.CompletedTask;

    private async Task Registrar(Func<Task<RespuestaValidacion<VeredictoRegistrado>>> enviar, Func<VeredictoRegistrado, string>? textoEspecial)
    {
        if (_enviando || _cargando || _desechada) return;
        _enviando = true;
        var recargar = false;
        bool pasarAlSiguiente;
        // El documento del veredicto se fija antes del await: si el Gestor CAE navega mientras la petición vuela, el veredicto
        // es de este documento y no del que tenga delante cuando vuelva.
        var documentoId = Id;
        var carga = _cargas;
        var nombre = $"{_doc!.Titular} · {_doc.Requerimiento}";
        if (_doc.ContratoAccesoId is { } contrato)
            nombre += $" · {string.Join(", ", _doc.Centros)} · {TextosValidacion["ReferenciaContrato", contrato.ToString("N")[^8..]]}";
        try
        {
            _lectura?.Cancel();
            var respuesta = await enviar();
            if (!respuesta.Disponible)
            {
                Toast.Mostrar(TextosValidacion["ValidacionNoDisponible"]);
                return;
            }

            if (respuesta.Valor is not { } registrado)
            {
                recargar = respuesta.EsConflicto;
                if (respuesta.RepetirConclusion && !_desechada && documentoId == Id)
                {
                    // El certificado examinado no es el original de ahora: el visor deja de enseñarlo y vuelve a ofrecer «Ver certificado».
                    BorrarConclusion();
                    RenovarVisor();
                }
                Toast.Mostrar(respuesta.Mensaje ?? TextosValidacion["ErrorVeredicto"]);
                return;
            }

            var texto = textoEspecial?.Invoke(registrado) ?? TextoVeredicto(registrado);
            if (registrado.Deshacible)
            {
                var decision = new DecisionEnPlazo(registrado, documentoId, nombre, texto);
                _enPlazo.Add(decision);
                _ = ComprobarAlVencerAsync(decision);
            }
            else
            {
                // Veredicto firme, sin plazo de Deshacer: se dice y basta.
                Toast.Mostrar(texto);
            }
            _resueltos.Add(documentoId);
            if (registrado.Deshacible) _porSoltar.Remove(documentoId);
            else _porSoltar.Add(documentoId);

            // Si ya está en otro documento, el aviso de Deshacer queda con el veredicto y no se toca el estado del que ve.
            if (_desechada || documentoId != Id || carga != _cargas) return;

            // Decidido, ya no hay texto que perder ni pregunta que contestar.
            DescartarAlSalir();
            BorrarConclusion();
            _devuelto = _doc is { SoloConclusionAptitud: true } && registrado.Veredicto == VeredictoValidacion.Rechazado;
            _resuelto = true;
            _selectorAbierto = false;

            pasarAlSiguiente = _pasarAlSiguiente;
            if (pasarAlSiguiente)
            {
                // Desde un enlace a la última fila pueden quedar pendientes anteriores.
                var siguiente = SiguienteId ?? PrimerPendiente();
                if (siguiente is { } id)
                {
                    _avance = (id, false);
                    IrA(id);
                    return;
                }
            }
        }
        finally
        {
            _enviando = false;
            if (!_desechada && documentoId == Id) _confirmandoValidar = false;
            if (recargar && !_desechada && documentoId == Id)
            {
                RenovarVisor();
                var borrador = (Modo: _modo, _motivo, _falta, _explicacion, _textoPropuesto);
                var recuperado = false;
                var conBorrador = borrador.Modo is ModoVeredicto.Rechazando or ModoVeredicto.Incompleto;
                if (conBorrador) _recuperaciones++;
                _borradorEnRecarga = TextoRetocado;
                try
                {
                    await CargarAsync(() =>
                    {
                        if (_doc?.Id != documentoId || !PuedeRechazarOMarcarIncompleto || !conBorrador) return;
                        (_modo, _motivo, _falta, _explicacion, _textoPropuesto) = borrador;
                        recuperado = true;
                    });
                    if (recuperado && !_desechada && documentoId == Id) await EnfocarExplicacionAsync();
                }
                finally
                {
                    if (conBorrador) _recuperaciones--;
                    // Con otro conflicto en vuelo, el borrador sigue sin volver.
                    if (_recuperaciones == 0) _borradorEnRecarga = false;
                }
            }
            await PonerColaAlDiaAsync();
        }

        // Al ponerse al día la cola se ha podido pasar a otro: la relectura que sigue cancelaría su carga.
        if (_desechada || documentoId != Id || carga != _cargas) return;
        // Durante la recarga ya se puede navegar y registrar otra decisión.
        StateHasChanged();
        await CambiarPaginaAsync(_cola?.Numero ?? 1);
        if (_desechada || documentoId != Id || carga != _cargas || !_resuelto) return;
        if (pasarAlSiguiente) _terminado = true;
    }

    private async Task DeshacerAsync(DecisionEnPlazo decision)
    {
        if (!_enPlazo.Contains(decision)) return;
        if (_plazos.Remove(decision.Veredicto.VeredictoId, out var plazo)) await plazo.CancelAsync();
        var cargaInterrumpida = _cargando && _lectura is not null ? Id : (Guid?)null;
        _lectura?.Cancel();
        var respuesta = await Servicio.DeshacerAsync(decision.Veredicto.VeredictoId);
        RetirarAviso(decision);
        if (!respuesta.Aceptada)
        {
            Toast.Mostrar(!respuesta.Disponible ? TextosValidacion["DeshacerSinConfirmar"] : respuesta.Mensaje ?? TextosValidacion["ErrorDeshacer"]);
            if (!_desechada && cargaInterrumpida == Id && _doc is null)
                await CargarAsync();
            // El rechazo no dice si la decisión se aplicó: se comprueba.
            await ComprobarAsync(decision);
            return;
        }

        _resueltos.Remove(decision.DocumentoId);
        if (_desechada) return;
        // Con el paso a otro ya pedido, la dirección es la suya aunque se siga viendo este.
        var destino = _pedido ?? Id;
        _avance = null;
        _pasandoA = null;
        if (destino != decision.DocumentoId || decision.DocumentoId != Id) IrA(decision.DocumentoId);
        if (decision.DocumentoId != Id) return;
        _terminado = false;
        _resuelto = false;
        await CargarAsync();
    }

    private async Task ComprobarAlVencerAsync(DecisionEnPlazo decision)
    {
        if (_desechada) return;
        using var plazo = new CancellationTokenSource();
        _plazos[decision.Veredicto.VeredictoId] = plazo;
        try
        {
            var espera = decision.Veredicto.EfectivoDesdeUtc is { } fin
                ? fin.AddSeconds(1) - Reloj.GetUtcNow()
                : PlazoAplicacion;
            // Aunque la respuesta ya llegue vencida, primero se termina de registrar la decisión en pantalla.
            if (espera > TimeSpan.Zero)
                await Task.Delay(espera, Reloj, plazo.Token);
            else
                await Task.Yield();
            plazo.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _plazos.Remove(decision.Veredicto.VeredictoId);
        }

        await ComprobarAsync(decision);
    }

    /// <summary>Aplica un veredicto vencido y enseña en qué quedó según el servidor: en su documento, o con su nombre si ya se ve otro.</summary>
    private async Task ComprobarAsync(DecisionEnPlazo decision)
    {
        if (_desechada) return;
        var aplicacion = await Servicio.AplicarVencidoAsync(decision.Veredicto.VeredictoId);
        if (_desechada) return;
        RetirarAviso(decision);
        // Descartado, el documento puede volver a la cola para decidirlo otra vez.
        if (aplicacion == AplicacionVeredicto.Descartado) _resueltos.Remove(decision.DocumentoId);
        if (_resueltos.Contains(decision.DocumentoId)) _porSoltar.Add(decision.DocumentoId);
        _comprobados++;
        if (decision.DocumentoId == Id && _resuelto && !_terminado && _doc is not null) _aplicacion = aplicacion;
        else Toast.Mostrar($"{decision.Nombre}. {TextoAplicacion(aplicacion)}");
        StateHasChanged();
        await PonerColaAlDiaAsync();
    }

    /// <summary>
    /// Deja de apartar los documentos cuya decisión ya no estaba en plazo al pedir la cola que acaba de llegar: si están en ella, hay
    /// que decidirlos otra vez. El que se ve sigue apartado hasta que se pase a otro.
    /// </summary>
    private void SoltarResueltos(List<Guid> porSoltarAlPedirla)
    {
        foreach (var id in porSoltarAlPedirla)
            if (id != Id && _porSoltar.Remove(id)) _resueltos.Remove(id);
    }

    private string TextoAplicacion(AplicacionVeredicto aplicacion) => aplicacion switch
    {
        AplicacionVeredicto.Aplicado => TextosValidacion["DecisionAplicada"],
        AplicacionVeredicto.Pendiente => TextosValidacion["DecisionSinAplicar"],
        AplicacionVeredicto.Descartado => TextosValidacion["DecisionDescartada"],
        _ => TextosValidacion["DecisionSinComprobar"]
    };

    private void CerrarAviso(DecisionEnPlazo decision)
    {
        if (_resuelto && decision.DocumentoId == Id) _plazoDeshacerVencido = true;
        RetirarAviso(decision);
    }

    // Al irse un aviso, el de abajo sube a su sitio: lo que se pulsa justo entonces (el segundo clic de un doble clic, o uno que ya
    // iba hacia el que ha vencido) no era para él.
    private static readonly TimeSpan EsperaTrasRetirarAviso = TimeSpan.FromMilliseconds(600);

    private void RetirarAviso(DecisionEnPlazo decision)
    {
        var sitio = _enPlazo.IndexOf(decision);
        if (sitio < 0) return;
        _enPlazo.RemoveAt(sitio);
        foreach (var deAbajo in _enPlazo.Skip(sitio)) deAbajo.MovidoEn = Reloj.GetUtcNow();
    }

    private bool EstaEnSuSitio(DecisionEnPlazo decision) =>
        decision.MovidoEn is not { } movido || Reloj.GetUtcNow() - movido >= EsperaTrasRetirarAviso;

    private const string AtajoEnviarRechazo = "EnviarRechazo";
    private AvisoCambiosSinGuardar? _avisoSalida;

    private async Task ManejarAtajoAsync(string tecla)
    {
        // La pregunta de salir puede estar abierta y sin pintar: mientras se contesta, ninguna tecla decide.
        if (_recuperandoBorrador || _avisoSalida is { Preguntando: true }) return;

        if (_ayudaAtajos)
        {
            if (tecla is "Escape" or "EscapeEnDialogo" or "?") _ayudaAtajos = false;
            return;
        }

        // Con la confirmación de Validar abierta, los atajos solo la cierran. Se confirma con un clic o con Intro en el botón que
        // tenga el foco («Validar documento», o el de salir si es un certificado); atajos-validacion-inbound.js frena ahí Espacio y
        // la tecla mantenida, para que pulsar dos veces no la salte sin haberla leído.
        if (_confirmandoValidar)
        {
            if (tecla is "Escape" or "EscapeEnDialogo") _confirmandoValidar = false;
            return;
        }

        // Escape con un diálogo modal abierto es del diálogo.
        if (tecla == "EscapeEnDialogo") return;

        // Con «Pendientes» abierto el teclado es del selector.
        if (_selectorAbierto)
        {
            if (tecla == "Escape")
            {
                _selectorAbierto = false;
                _devolverFocoAlBoton = true;
            }
            return;
        }

        // La pregunta de descartar se contesta en su diálogo.
        if (_trasDescartar is not null) return;

        if (_modo == ModoVeredicto.Rechazando && int.TryParse(tecla, out var numero) && numero >= 1 && numero <= MotivosRechazo.Length)
        {
            await ElegirMotivoAsync(MotivosRechazo[numero - 1].Valor);
            return;
        }

        switch (tecla)
        {
            case "Espacio" or "v":
                await ValidarPulsado();
                break;
            case "r":
            case AtajoEnviarRechazo when _modo == ModoVeredicto.Rechazando:
                await RechazarPulsado();
                break;
            case "i":
                await IncompletoPulsado();
                break;
            case "j":
                IrSiguiente();
                break;
            case "k":
                IrAnterior();
                break;
            case "?":
                _ayudaAtajos = true;
                break;
            case "Escape":
                // Mientras se relee no hay formulario que cancelar.
                if (!_cargando) CancelarModo();
                break;
        }
    }
}
