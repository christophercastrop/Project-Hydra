using System.Globalization;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Empresas.Queries.ObtenerCentrosConActividadDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Plantillas.Commands.ConfirmarPlantillaDocumentoVersion;
using CaeManager.Application.Plantillas.Commands.CrearPlantillaDocumento;
using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Application.Plantillas.Commands.GuardarElementosPlantilla;
using CaeManager.Application.Plantillas.Commands.IniciarLoteGeneracionDocumentos;
using CaeManager.Application.Plantillas.Commands.ProcesarItemLoteGeneracion;
using CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla;
using CaeManager.Application.Plantillas.Queries.ObtenerLoteGeneracionDocumentos;
using CaeManager.Application.Plantillas.Queries.ObtenerLotesEnCursoDeVersion;
using CaeManager.Application.Plantillas.Queries.ObtenerPlantillaDocumentoVersion;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Plantillas.Pages;

public partial class ConfigurarPlantilla : CaeManager.Web.Components.PaginaInteractiva, IAsyncDisposable
{
    private const double AnchoPorDefectoCampo = 150;
    private const double AltoPorDefectoCampo = 22;

    [Parameter] public Guid? PlantillaDocumentoVersionId { get; set; }

    private readonly string _idContenedor = $"editor-plantilla-{Guid.NewGuid():N}";
    private DotNetObjectReference<ConfigurarPlantilla>? _referencia;
    private IJSObjectReference? _modulo;
    private bool _moduloIniciado;
    private Task<IJSObjectReference>? _tareaModulo;
    private int _generacionContenedor;

    private sealed class PaginaEditor
    {
        public required int NumeroPagina { get; init; }
        public required string ImagenBase64 { get; init; }
        public required double AnchoPuntos { get; init; }
        public required double AltoPuntos { get; init; }
    }

    private sealed class ElementoEditor
    {
        public required int IdLocal { get; init; }

        /// <summary>Id real de <c>PlantillaElemento</c> — null para un elemento añadido en el editor que aún no se ha guardado. Necesario para <see cref="GenerarDocumentoIndividualCommand.ValoresManuales"/>.</summary>
        public Guid? IdReal { get; init; }
        public TipoElementoPlantilla Tipo { get; set; }
        public int Pagina { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Ancho { get; set; }
        public double Alto { get; set; }
        public string EtiquetaVisible { get; set; } = string.Empty;
        public FuenteDatoPlantilla? FuenteDato { get; set; }
        public string? ValorConstante { get; set; }
        public string? Formato { get; set; }
        public bool Obligatorio { get; set; }
        public RolFirmantePlantilla? RolFirmante { get; set; }
        public string? NombreCampoAcroForm { get; set; }
    }

    // Formulario de alta — solo en modo creación (sin PlantillaDocumentoVersionId en la ruta).
    private string _nombre = string.Empty;
    private string _descripcion = string.Empty;
    private string? DescripcionParaGuardar => string.IsNullOrWhiteSpace(_descripcion) ? null : _descripcion;
    private AmbitoAplicacion _ambitoAplicacion = AmbitoAplicacion.Trabajador;
    private FormatoOrigenPlantilla _formatoOrigenSeleccionado = FormatoOrigenPlantilla.PdfConCampos;
    private Guid? _centroId;
    private Guid? _clienteId;
    private Guid? _tipoDocumentoId;
    private byte[]? _archivoSeleccionado;
    private string? _nombreArchivoSeleccionado;

    /// <summary>
    /// Lo que el PDF elegido en el alta descuenta del presupuesto de memoria del proceso mientras
    /// <see cref="_archivoSeleccionado"/> lo retiene (no es transitorio: dura hasta que se pulse Crear). Se suelta al
    /// sustituir el archivo, al crear la plantilla, al abrir una versión existente y al desmontar la página
    /// (OWASP API4:2023, ASVS 4.0.3 V12.1.1).
    ///
    /// <para>
    /// Es una retención deliberada: se acepta que un PDF elegido y no creado ocupe presupuesto, y a cambio, si el
    /// presupuesto no da, la selección falla con aviso en vez de agotar la memoria del proceso. Sigue sin haber un límite
    /// por usuario: el tope es el presupuesto compartido entre todos los Tenants, y quien elige PDFs sin crear puede
    /// ocuparlo hasta que se agote para los demás (seguimiento aparte).
    /// </para>
    /// </summary>
    private ReservaMemoriaDocumentos? _reservaArchivoSeleccionado;

    /// <summary>Generación de la selección: una lectura que termina con otra ya vigente (o con la página cerrada) se descarta.</summary>
    private int _seleccionArchivo;
    private bool _creando;
    private IReadOnlyList<CentroSelectorDto> _centrosDisponibles = [];
    private IReadOnlyList<ClienteSelectorDto> _clientesDisponibles = [];
    private IReadOnlyList<TipoDocumentoListaDto> _tiposDocumentoDisponibles = [];

    // Editor — una vez creada (o al reabrir un borrador existente).
    private Guid? _versionIdActual;
    private Guid _documentoId;
    private string _nombrePlantilla = string.Empty;
    private FormatoOrigenPlantilla _formatoOrigen;
    private EstadoConfiguracionPlantilla _estadoConfiguracion;
    private List<PaginaEditor> _paginas = [];
    private List<ElementoEditor> _elementos = [];
    private int _siguienteIdLocal = 1;
    private int? _idLocalSeleccionado;
    private bool _cargandoEditor;
    private bool _guardando;
    private bool _confirmando;
    private bool _errorCarga;

    /// <summary>
    /// La versión o su plantilla no están en el Tenant activo (o no existen; es el mismo estado, § 4.5). No es un
    /// fallo transitorio, así que no lleva «Reintentar»: lo pinta <c>FichaNoEncontrada</c>.
    /// </summary>
    private bool _noEncontrada;

    /// <summary>
    /// El PDF guardado de esta versión no se puede abrir: repetirlo da lo mismo, así que en vez de «Reintentar» se ofrece subir
    /// otro. Solo lo descubre una versión guardada antes de que se comprobara al subirla, o un PDF que se abre y no se puede pintar.
    /// </summary>
    private bool _archivoIlegible;

    /// <summary>Con <see cref="_archivoIlegible"/>: el PDF pasó de los límites al mostrarlo, pero no consta dañado.</summary>
    private bool _archivoReintentable;
    private bool _sustituyendoArchivo;

    /// <summary>
    /// Versión que la ruta pidió cargar. Se fija ANTES del primer await de la
    /// carga —a diferencia de <see cref="_versionIdActual"/>, que solo existe
    /// cuando el editor ya está montado—: así un repintado con la misma ruta
    /// mientras la carga está en vuelo no dispara una segunda carga, y
    /// «Reintentar» sabe qué volver a pedir tras un fallo.
    /// </summary>
    private Guid? _versionSolicitada;

    /// <summary>
    /// Número de la última carga del editor. Se captura ANTES del
    /// <c>await</c> y, al volver, solo se escribe estado si sigue siendo la
    /// vigente y la página sigue viva: una carga superada (cambio de versión en
    /// la ruta, «Reintentar», alta recién creada) no pisa a la actual. Mismo
    /// patrón que PlantillasTab y Empresas.
    /// </summary>
    private int _cargaVigente;

    /// <summary>
    /// Se cancela al retirarse la página: la consulta, la lectura del PDF o el
    /// guardado en curso dejan de trabajar para nadie. Mismo patrón que
    /// PlantillasTab.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    /// <summary>Campo cuya eliminación espera confirmación (diálogo «Eliminar este campo»).</summary>
    private int? _idLocalPendienteEliminar;

    /// <summary>Diálogo «Confirmar la plantilla»: confirmar es irreversible (ADR-010 § 2.3).</summary>
    private bool _dialogoConfirmarVisible;

    // Públicas, no internas: CaeManager.Web no tiene InternalsVisibleTo — mismo
    // motivo que ComprobarRecuentoDePaginas (ver su doc-comment).
    public const string TextoDescripcionEditable =
        "Coloca cada campo sobre el PDF y di de dónde sale su dato. Mientras no la confirmes, esta versión no genera documentos.";

    public const string TextoDescripcionConfirmada =
        "Versión confirmada e inmutable: es la fuente de verdad determinista para generar. Para cambiar algo, se crea una versión nueva.";

    /// <summary>El alta (/plantillas/nueva) mientras todavía no se ha creado la versión.</summary>
    private bool EsAlta => PlantillaDocumentoVersionId is null && _versionIdActual is null;

    /// <summary>Hay una versión montada en el editor (ni alta, ni cargando, ni en error).</summary>
    private bool EnEditor => !EsAlta && _versionIdActual is not null && !_cargandoEditor && !_errorCarga && !_noEncontrada && !_archivoIlegible;

    private string TituloPagina => EsAlta
        ? "Nueva plantilla"
        : string.IsNullOrWhiteSpace(_nombrePlantilla) ? "Plantilla" : _nombrePlantilla;

    private string TextoPaginas => _paginas.Count == 1 ? "1 página" : $"{_paginas.Count} páginas";

    /// <summary>Antes el badge pintaba el nombre del enum: «PendienteRevision». Mismos rótulos que el catálogo.</summary>
    private static string TextoEstado(EstadoConfiguracionPlantilla estado) => estado switch
    {
        EstadoConfiguracionPlantilla.Borrador => "Borrador",
        EstadoConfiguracionPlantilla.PendienteRevision => "Pendiente de revisión",
        EstadoConfiguracionPlantilla.Confirmada => "Confirmada",
        _ => estado.ToString()
    };

    /// <summary>Mismos rótulos que el catálogo (PlantillasTab): el enum no lleva tildes.</summary>
    private static string TextoAmbito(AmbitoAplicacion ambito) => ambito switch
    {
        AmbitoAplicacion.Vehiculo => "Vehículo",
        _ => ambito.ToString()
    };

    private static string TextoFormato(FormatoOrigenPlantilla formato) => formato switch
    {
        FormatoOrigenPlantilla.PdfConCampos => "PDF con campos (AcroForm)",
        FormatoOrigenPlantilla.PdfVisual => "PDF visual (posición a mano)",
        _ => formato.ToString()
    };

    /// <summary>Mismos rótulos que el selector «Tipo» del panel.</summary>
    private static string TextoTipo(TipoElementoPlantilla tipo) => tipo switch
    {
        TipoElementoPlantilla.Checkbox => "Casilla",
        TipoElementoPlantilla.Constante => "Texto fijo",
        _ => tipo.ToString()
    };

    private static string TextoAccesibleCaja(ElementoEditor elemento) =>
        $"Campo {elemento.EtiquetaVisible}, tipo {TextoTipo(elemento.Tipo)}{(elemento.Obligatorio ? ", obligatorio" : string.Empty)}";

    /// <summary>La respuesta es de la carga vigente y la página sigue viva.</summary>
    private bool EsVigente(int carga) => !_desechado && carga == _cargaVigente;

    // Generación individual (PR7) — solo cuando la versión está Confirmada.
    private Guid? _ownerIdGeneracion;
    private Guid? _centroIdGeneracion;
    private readonly Dictionary<Guid, string> _valoresManualesPorIdReal = [];
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];
    private IReadOnlyList<EmpresaSelectorDto> _empresasDisponibles = [];
    private bool _opcionesGeneracionCargadas;
    private bool _generando;
    private Guid? _documentoGeneradoId;

    /// <summary>DEC-5 (2026-09-02): los obligatorios que resolvieron vacíos en la última generación individual. El toast se va solo; esto se queda junto al enlace al PDF.</summary>
    private IReadOnlyList<string> _camposObligatoriosVacios = [];

    /// <summary>DEC-32 (REC-115): valores presentes que el campo (radio o checkbox) no reconoció en la última generación individual — misma idea que <see cref="_camposObligatoriosVacios"/>, categoría distinta.</summary>
    private IReadOnlyList<AvisoValorNoReconocidoDto> _valoresNoReconocidos = [];

    // Generación en lote (PR8) — solo AmbitoAplicacion.Trabajador (ADR-010 § 3).
    private sealed class ItemLoteEstado
    {
        public required Guid ItemId { get; init; }
        public required Guid TrabajadorId { get; init; }
        public required string TrabajadorNombre { get; init; }
        public EstadoItemGeneracion Estado { get; set; } = EstadoItemGeneracion.Pendiente;
        public string? Error { get; set; }
    }

    private bool _modoLote;
    private readonly HashSet<Guid> _trabajadoresSeleccionadosLote = [];
    private List<ItemLoteEstado> _itemsLote = [];
    private bool _procesandoLote;

    // Los lotes de esta versión que se quedaron con documentos por generar: se ofrecen para continuarlos.
    private IReadOnlyList<LoteEnCursoDto> _lotesEnCurso = [];
    private int TotalCompletadosLote => _itemsLote.Count(i => i.Estado == EstadoItemGeneracion.Completado);
    private int TotalConAvisosLote => _itemsLote.Count(i => i.Estado == EstadoItemGeneracion.CompletadoConAvisos);
    private int TotalFallidosLote => _itemsLote.Count(i => i.Estado == EstadoItemGeneracion.Fallido);

    /// <summary>Cuenta los tres estados terminales: contar solo completados y fallidos dejaba el progreso corto en cuanto un ítem salía con avisos.</summary>
    private int TotalProcesadosLote => _itemsLote.Count(i => i.Estado != EstadoItemGeneracion.Pendiente);

    private ElementoEditor? ElementoSeleccionado =>
        _idLocalSeleccionado is { } id ? _elementos.FirstOrDefault(e => e.IdLocal == id) : null;

    protected override async Task OnInitializedAsync()
    {
        _centrosDisponibles = await Mediator.Send(new ObtenerCentrosParaSelectorQuery(ConContratistaPrincipal: true));
        _clientesDisponibles = await Mediator.Send(new ObtenerClientesParaSelectorQuery());
        await CargarTiposDocumentoAsync();

        // El alta arranca aquí (OnParametersSetAsync no carga nada sin versión):
        // lo que la pantalla deja puesto de partida no es un cambio de quien edita.
        if (EsAlta)
            FijarInstantaneaFormulario();
    }

    private async Task CargarTiposDocumentoAsync()
    {
        _tiposDocumentoDisponibles = await Mediator.Send(new ObtenerTiposDocumentoQuery(AmbitoAplicacion: _ambitoAplicacion, ParaAltaNueva: true));
        if (_tipoDocumentoId is { } id && _tiposDocumentoDisponibles.All(t => t.Id != id))
            _tipoDocumentoId = null;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (PlantillaDocumentoVersionId == _versionSolicitada) return;

        if (PlantillaDocumentoVersionId is not { } versionId)
        {
            // Vuelta al alta con la misma instancia: la carga que hubiera en
            // vuelo deja de ser la vigente y no puede montar el editor encima.
            _versionSolicitada = null;
            _versionIdActual = null;
            _cargaVigente++;
            _procesandoLote = false;
            _cargandoEditor = false;
            _errorCarga = false;
            _noEncontrada = false;
            _archivoIlegible = false;
            // El editor anterior ya no se muestra: sus páginas dejan de retenerse.
            SoltarReservasEditor();
            _paginas = [];
            FijarInstantaneaFormulario();
            return;
        }

        await CargarVersionExistenteAsync(versionId);
    }

    private Task ReintentarAsync() =>
        _versionSolicitada is { } versionId ? CargarVersionExistenteAsync(versionId) : Task.CompletedTask;

    private async Task CargarVersionExistenteAsync(Guid versionId)
    {
        if (_desechado)
            return;

        var carga = ++_cargaVigente;
        // La generación de la versión anterior se detiene sola al dejar de ser vigente.
        _procesandoLote = false;
        _versionSolicitada = versionId;
        _cargandoEditor = true;
        _errorCarga = false;
        _noEncontrada = false;
        _archivoIlegible = false;

        // Se abre una versión existente: el PDF elegido en el alta, si lo hubo, ya no tiene a dónde ir.
        SoltarArchivoSeleccionado();

        // Las páginas de la versión anterior se sueltan ANTES de leer la nueva: si se retuvieran mientras la lectura
        // espera hueco, recargar o reintentar esperaría a la memoria de esta misma instancia.
        SoltarReservasEditor();
        _paginas = [];
        StateHasChanged();

        LecturaAlmacenadaParaAnalisis? lectura = null;
        try
        {
            var resultado = await Mediator.Send(new ObtenerPlantillaDocumentoVersionQuery(versionId), _ciclo.Token);
            if (!EsVigente(carga))
                return;

            if (resultado.EsFallido)
            {
                if (resultado.Error.Codigo is "Plantilla.VersionNoEncontrada" or "Plantilla.NoEncontrada")
                    _noEncontrada = true;
                else
                    _errorCarga = true;
                return;
            }

            var detalle = resultado.Valor;

            // No pasa por IRegistroAccesoDocumentoSensibleService (DEC-36,
            // HO-099-01 § 6-7): esto es el PDF en blanco de PlantillaDocumento
            // ("formulario reutilizable a partir del cual se generan
            // documentos"), que un Administrador configura — no un Documento
            // relleno de una persona concreta.
            // La copia del PDF sigue reservada en el presupuesto de memoria mientras se inicia el editor
            // (rasterizar y detectar derivan de ella); el flujo del almacenamiento solo retiene la suya
            // mientras está abierto (OWASP API4:2023, ASVS 4.0.3 V12.1.1).
            lectura = await LecturaAlmacenadaParaAnalisis.LeerAsync(
                AlmacenamientoArchivos, PresupuestoMemoria, detalle.ArchivoOriginalUrl, _ciclo.Token);

            if (!EsVigente(carga))
                return;

            await IniciarEditorAsync(
                carga, versionId, detalle.PlantillaDocumentoId, detalle.NombrePlantilla, detalle.AmbitoAplicacion, detalle.FormatoOrigen,
                detalle.EstadoConfiguracion, lectura.Contenido, lectura.Reserva, ElementosIniciales(detalle));
        }
        catch (EntradaPdfRetenidaException retenida)
        {
            // El proceso que abría el PDF puede seguir con él: lo reservado no se devuelve hasta que conste que terminó.
            retenida.RetenerHastaQueTermine(lectura);
            lectura = null;
            if (EsVigente(carga))
            {
                _errorCarga = true;
                Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
            }
        }
        catch (Exception) when (!EsVigente(carga))
        {
            // Una carga superada (o cancelada al retirarse la página) que falla
            // no es un error de la vigente: no puede tapar su resultado.
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            // Saturación transitoria del proceso, no un fallo de la plantilla: se avisa y se puede reintentar.
            _errorCarga = true;
            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            lectura?.Dispose();
            if (EsVigente(carga))
            {
                _cargandoEditor = false;
                StateHasChanged();
            }
        }
    }

    private List<ElementoEditor> ElementosIniciales(PlantillaDocumentoVersionDetalleDto detalle) =>
        detalle.Elementos.Select(e => new ElementoEditor
        {
            IdLocal = _siguienteIdLocal++,
            IdReal = e.Id,
            Tipo = e.Tipo,
            Pagina = e.Pagina,
            X = e.X,
            Y = e.Y,
            Ancho = e.Ancho,
            Alto = e.Alto,
            EtiquetaVisible = e.EtiquetaVisible,
            FuenteDato = e.FuenteDato,
            ValorConstante = e.ValorConstante,
            Formato = e.Formato,
            Obligatorio = e.Obligatorio,
            RolFirmante = e.RolFirmante,
            NombreCampoAcroForm = e.NombreCampoAcroForm,
        }).ToList();

    private async Task ManejarArchivoSeleccionadoAsync(InputFileChangeEventArgs e)
    {
        if (_desechado)
            return;

        // El archivo anterior se suelta ANTES de leer el nuevo: si siguiera reservado mientras la lectura espera hueco,
        // sustituirlo esperaría a la memoria de esta misma página.
        SoltarArchivoSeleccionado();
        _nombreArchivoSeleccionado = null;
        var seleccion = _seleccionArchivo;
        var archivo = e.File;

        if (archivo.Size > LimitesArchivoSubido.TamanoMaximoBytes)
        {
            Toasts.Mostrar(TextosArchivo["ArchivoSubidoSuperaMaximo", archivo.Name, LimitesArchivoSubido.TamanoMaximoMb].Value, TonoToast.Error);
            return;
        }

        ArchivoSubidoReservado lectura;
        try
        {
            lectura = await ArchivoSubidoReservado.LeerAsync(archivo, PresupuestoMemoria, _ciclo.Token);
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            // Saturación transitoria del proceso: el archivo no se retiene y se puede volver a elegir.
            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
            return;
        }
        catch (OperationCanceledException) when (_desechado)
        {
            return;
        }
        catch (IOException)
        {
            Toasts.Mostrar(TextosArchivo["ArchivoSubidoNoLeido", archivo.Name].Value, TonoToast.Error);
            return;
        }

        if (_desechado || seleccion != _seleccionArchivo)
        {
            lectura.Dispose();
            return;
        }

        _archivoSeleccionado = lectura.Contenido;
        _reservaArchivoSeleccionado = lectura.Reserva;
        _nombreArchivoSeleccionado = archivo.Name;
    }

    /// <summary>Suelta el PDF elegido y su reserva, e invalida cualquier lectura en vuelo.</summary>
    private void SoltarArchivoSeleccionado()
    {
        _seleccionArchivo++;
        _archivoSeleccionado = null;
        _reservaArchivoSeleccionado?.Dispose();
        _reservaArchivoSeleccionado = null;
    }

    /// <summary>
    /// Vuelve a retener el PDF tras un intento de creación que no llegó a crear la plantilla. Sin hueco, el archivo se
    /// descarta con aviso (hay que volver a elegirlo) en vez de quedar retenido sin contar.
    /// </summary>
    private async Task RetenerArchivoSeleccionadoAsync(byte[] contenido, int seleccion)
    {
        ReservaMemoriaDocumentos reserva;
        try
        {
            // Sin token: _ciclo se cancela y se desecha con la página, y su Token ya no se puede leer entonces. La espera
            // está acotada por el propio presupuesto y, si la página se desecha mientras tanto, abajo se devuelve.
            if (_desechado)
                return;

            reserva = await PresupuestoMemoria.ReservarAsync(contenido.Length);
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            if (!_desechado && seleccion == _seleccionArchivo)
            {
                _nombreArchivoSeleccionado = null;
                Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
            }

            return;
        }

        if (_desechado || seleccion != _seleccionArchivo)
        {
            reserva.Dispose();
            return;
        }

        _archivoSeleccionado = contenido;
        _reservaArchivoSeleccionado = reserva;
    }

    private bool PuedeCrear =>
        !_creando && !string.IsNullOrWhiteSpace(_nombre) && _archivoSeleccionado is { Length: > 0 } && _tipoDocumentoId is not null;

    private async Task CrearPlantillaAsync()
    {
        if (!PuedeCrear || _archivoSeleccionado is null || _tipoDocumentoId is not { } tipoDocumentoId) return;

        _creando = true;
        StateHasChanged();
        Guid? versionCreadaId = null;
        ReservaMemoriaDocumentos? reservaContenido = null;

        // El almacenamiento reserva por su cuenta el claro y el cifrado del guardado (DiskFileStorageService.GuardarAsync):
        // si la reserva del PDF elegido siguiera retenida, el guardado esperaría a esta misma página (y, con una petición
        // mayor en cola entre las dos, se bloquearían hasta rechazarse). Se suelta antes de crear; mientras tanto el PDF
        // solo vive en esta variable local, la misma ventana que el alta individual de documento. Si no se llega a crear,
        // se vuelve a retener abajo.
        var contenidoPdf = _archivoSeleccionado;
        var seleccionAlCrear = _seleccionArchivo;
        _archivoSeleccionado = null;
        _reservaArchivoSeleccionado?.Dispose();
        _reservaArchivoSeleccionado = null;

        try
        {
            var resultado = await Mediator.Send(new CrearPlantillaDocumentoCommand(
                _nombre, _ambitoAplicacion, _formatoOrigenSeleccionado, tipoDocumentoId, contenidoPdf,
                _nombreArchivoSeleccionado ?? "plantilla.pdf", DescripcionParaGuardar, _centroId, _clienteId));

            if (resultado.EsFallido)
            {
                Toasts.MostrarError(resultado.Error);
                return;
            }

            // La ruta pasará a /plantillas/{id}/editar (NavigateTo de abajo):
            // marcarla ya como solicitada evita que OnParametersSetAsync la
            // vuelva a cargar desde el servidor sobre el editor recién montado.
            var carga = ++_cargaVigente;
            _versionSolicitada = resultado.Valor.PlantillaDocumentoVersionId;
            versionCreadaId = resultado.Valor.PlantillaDocumentoVersionId;

            // El PDF elegido ya está en memoria desde que se seleccionó: mientras se inicia el editor (rasterizar y
            // detectar derivan de él) se reserva del presupuesto del proceso. Después de crear, no durante: el guardado
            // reserva por su cuenta y esperaría a esta reserva (OWASP API4:2023, ASVS 4.0.3 V12.1.1).
            reservaContenido = await PresupuestoMemoria.ReservarAsync(
                contenidoPdf.Length * (long)LecturaAlmacenadaParaAnalisis.FactorMemoriaAnalisis);
            await IniciarEditorAsync(
                carga, resultado.Valor.PlantillaDocumentoVersionId, resultado.Valor.PlantillaDocumentoId, _nombre, _ambitoAplicacion,
                _formatoOrigenSeleccionado, EstadoConfiguracionPlantilla.Borrador, contenidoPdf, reservaContenido, []);

            Navigation.NavigateTo($"/plantillas/{resultado.Valor.PlantillaDocumentoVersionId}/editar", replace: true);
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException)
        {
            if (ex is EntradaPdfRetenidaException retenida)
            {
                retenida.RetenerHastaQueTermine(reservaContenido);
                reservaContenido = null;
            }

            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);

            // La plantilla ya se creó: se lleva a su editor, que la carga desde el servidor y deja reintentar,
            // en vez de dejar un editor sin páginas sobre una versión existente.
            if (versionCreadaId is { } creadaId)
            {
                _versionSolicitada = null;
                _versionIdActual = null;
                Navigation.NavigateTo($"/plantillas/{creadaId}/editar", replace: true);
            }
        }
        finally
        {
            reservaContenido?.Dispose();

            // Creada la plantilla, el PDF vive en el servidor y el editor lo recarga de ahí: ya no se retiene. Si no se creó,
            // el formulario sigue ofreciendo Crear y el archivo vuelve a contarse.
            // Con la página ya desechada durante el Send no hay nada que retener (y _ciclo ya no se puede leer).
            if (versionCreadaId is null)
            {
                if (!_desechado)
                    await RetenerArchivoSeleccionadoAsync(contenidoPdf, seleccionAlCrear);
            }
            else
            {
                SoltarArchivoSeleccionado();
            }

            _creando = false;
        }
    }

    /// <summary>
    /// Rasteriza cada página (fondo del editor) y, si la versión todavía no
    /// tiene ningún elemento, ejecuta la detección inicial (PR4) y la
    /// persiste de inmediato — es "la IA propone", el guardado explícito
    /// que sigue (botón "Guardar cambios"/"Confirmar") es "el humano revisa
    /// y confirma" (ADR-010 § 2.4).
    /// </summary>
    private async Task IniciarEditorAsync(
        int carga, Guid versionId, Guid documentoId, string nombrePlantilla, AmbitoAplicacion ambitoAplicacion, FormatoOrigenPlantilla formatoOrigen,
        EstadoConfiguracionPlantilla estadoConfiguracion, byte[] contenidoPdf, ReservaMemoriaDocumentos reserva, List<ElementoEditor> elementosExistentes)
    {
        if (!EsVigente(carga))
            return;

        _versionIdActual = versionId;
        _documentoId = documentoId;
        _nombrePlantilla = nombrePlantilla;
        _ambitoAplicacion = ambitoAplicacion;
        _formatoOrigen = formatoOrigen;
        _estadoConfiguracion = estadoConfiguracion;
        _elementos = elementosExistentes;
        // Las páginas anteriores del editor (otra versión en la misma instancia) dejan de retenerse.
        SoltarReservasEditor();
        _paginas = [];
        _idLocalSeleccionado = null;
        ReiniciarEstadoDeGeneracion();

        try
        {
            if (await RasterizarPaginasAsync(contenidoPdf, carga) is not { } paginas)
            {
                // El PDF no se puede abrir: ni detectar ni generar llegarían a nada, y volverían a intentarlo solos.
                if (EsVigente(carga))
                    _archivoIlegible = true;
                return;
            }

            _paginas = paginas;

            if (_elementos.Count == 0 && estadoConfiguracion == EstadoConfiguracionPlantilla.Borrador)
                await EjecutarDeteccionInicialAsync(carga, versionId, formatoOrigen, contenidoPdf, reserva);

            if (estadoConfiguracion == EstadoConfiguracionPlantilla.Confirmada && EsVigente(carga))
                await CargarOpcionesGeneracionAsync(carga);
        }
        catch when (EsVigente(carga))
        {
            // Si la detección o las opciones fallan con las páginas ya creadas, el editor se muestra con el error de
            // carga y no con las páginas: se sueltan con sus reservas en vez de retenerlas hasta cerrar la página.
            // Solo lo hace la carga vigente: una superada (otra carga, volver al alta o cerrar la página) ya perdió sus
            // páginas cuando la sustituyeron, y soltar aquí liberaría las de la carga que montó las suyas después.
            SoltarReservasEditor();
            _paginas = [];
            throw;
        }

        // Con la versión ya montada (y la detección inicial, que se persiste al
        // momento, ya aplicada): lo que el servidor tiene es el punto de partida.
        // En el alta esto ocurre antes del NavigateTo a /editar, que así no pregunta.
        if (EsVigente(carga))
            FijarInstantaneaFormulario();
    }

    /// <summary>
    /// Lo que se genera pertenece a UNA versión. Al cargar otra en la misma
    /// instancia (navegación mejorada entre /plantillas/{id}/editar) quedaban
    /// aquí el documento generado antes, sus avisos y las opciones del ámbito
    /// anterior: la versión nueva enseñaba el enlace y los avisos de la vieja.
    /// </summary>
    private void ReiniciarEstadoDeGeneracion()
    {
        _opcionesGeneracionCargadas = false;
        _documentoGeneradoId = null;
        _camposObligatoriosVacios = [];
        _valoresNoReconocidos = [];
        _ownerIdGeneracion = null;
        _centroIdGeneracion = null;
        _centrosConTrabajadoresDelPropietario = new HashSet<Guid>();
        _trabajadoresDisponibles = [];
        _empresasDisponibles = [];
        _valoresManualesPorIdReal.Clear();
        _trabajadoresSeleccionadosLote.Clear();
        _itemsLote = [];
        _lotesEnCurso = [];
        _procesandoLote = false;
    }

    private async Task CargarOpcionesGeneracionAsync(int carga)
    {
        if (_opcionesGeneracionCargadas) return;
        _opcionesGeneracionCargadas = true;

        switch (_ambitoAplicacion)
        {
            case AmbitoAplicacion.Trabajador:
                var trabajadores = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera), _ciclo.Token);
                if (!EsVigente(carga)) return;
                _trabajadoresDisponibles = trabajadores;
                var lotesEnCurso = await Mediator.Send(new ObtenerLotesEnCursoDeVersionQuery(_versionIdActual!.Value), _ciclo.Token);
                if (!EsVigente(carga)) return;
                _lotesEnCurso = lotesEnCurso;
                break;
            case AmbitoAplicacion.Empresa:
                var empresas = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery(), _ciclo.Token);
                if (!EsVigente(carga)) return;
                _empresasDisponibles = empresas;
                break;
                // Cliente reutiliza _clientesDisponibles, ya cargado en OnInitializedAsync.
        }
    }

    /// <summary>Los Centros donde la Empresa propietaria tiene Trabajadores asignados, aunque la Empresa del Centro sea otra.</summary>
    private IReadOnlySet<Guid> _centrosConTrabajadoresDelPropietario = new HashSet<Guid>();

    /// <summary>
    /// Los Centros que corresponden al propietario elegido, con la misma regla que GenerarDocumentoIndividualCommandHandler:
    /// los de la Empresa o donde trabaja, o los del Cliente empresarial como titular o contratista principal. En el ámbito
    /// Trabajador no se filtra: lo decide su Asignación activa, y el lote comparte un Centro entre varios Trabajadores.
    /// </summary>
    private IEnumerable<CentroSelectorDto> CentrosParaGenerar => _ambitoAplicacion switch
    {
        AmbitoAplicacion.Empresa => _centrosDisponibles.Where(c =>
            _ownerIdGeneracion is { } id && (c.EmpresaId == id || _centrosConTrabajadoresDelPropietario.Contains(c.Id))),
        AmbitoAplicacion.Cliente => _centrosDisponibles.Where(c =>
            _ownerIdGeneracion is { } id && (c.ClienteEmpresarialId == id || c.ContratistaPrincipalId == id)),
        _ => _centrosDisponibles
    };

    private bool FaltaElegirPropietarioDelCentro =>
        _ambitoAplicacion is AmbitoAplicacion.Empresa or AmbitoAplicacion.Cliente && _ownerIdGeneracion is null;

    /// <summary>El Centro elegido era del propietario anterior: se vacía con él y se ofrecen los del nuevo.</summary>
    private async Task CambiarPropietarioDelCentroAsync(string valor)
    {
        _ownerIdGeneracion = Guid.TryParse(valor, out var id) ? id : null;
        _centroIdGeneracion = null;
        _centrosConTrabajadoresDelPropietario = new HashSet<Guid>();
        if (_ambitoAplicacion != AmbitoAplicacion.Empresa || _ownerIdGeneracion is not { } empresaId)
            return;

        var carga = _cargaVigente;
        try
        {
            var centros = await Mediator.Send(new ObtenerCentrosConActividadDeEmpresaQuery(empresaId), _ciclo.Token);
            // Otra Empresa u otra versión elegidas mientras tanto: esta respuesta ya no es de lo que se ve.
            if (EsVigente(carga) && _ownerIdGeneracion == empresaId)
                _centrosConTrabajadoresDelPropietario = centros.Select(c => c.Id).ToHashSet();
        }
        catch (Exception)
        {
            // Sin esa lectura siguen los Centros de la propia Empresa y no se pierde lo escrito.
            if (EsVigente(carga) && _ownerIdGeneracion == empresaId)
                Toasts.Mostrar(TextosDocumentos["PlantillasCentrosNoCargados"].Value, TonoToast.Error);
        }
    }

    private bool PuedeGenerar => !_generando && _ownerIdGeneracion is not null;

    private async Task GenerarDocumentoAsync()
    {
        if (!PuedeGenerar || _versionIdActual is not { } versionId || _ownerIdGeneracion is not { } ownerId) return;

        _generando = true;
        _documentoGeneradoId = null;
        _camposObligatoriosVacios = [];
        _valoresNoReconocidos = [];
        StateHasChanged();

        try
        {
            // Lo que se envía, tomado antes del await: lo que se cambie mientras se genera no ha
            // llegado al servidor y tiene que seguir contando como cambio.
            var enviado = ValoresFormulario();
            var valoresManuales = _valoresManualesPorIdReal
                .Where(par => !string.IsNullOrWhiteSpace(par.Value))
                .ToDictionary(par => par.Key, par => par.Value);

            var resultado = await Mediator.Send(new GenerarDocumentoIndividualCommand(
                versionId, ownerId, _centroIdGeneracion, valoresManuales.Count == 0 ? null : valoresManuales));

            if (resultado.EsFallido)
            {
                Toasts.MostrarError(resultado.Error);
                return;
            }

            _documentoGeneradoId = resultado.Valor.DocumentoId;
            _instantanea.Fijar(enviado);
            _camposObligatoriosVacios = resultado.Valor.CamposObligatoriosVacios;
            _valoresNoReconocidos = resultado.Valor.ValoresNoReconocidos;

            // DEC-5 (propietario, 2026-09-02): se genera igual, pero con aviso
            // visible — bloquear rompería lotes enteros por un campo. DEC-32
            // (REC-115) añade la segunda categoría: un valor que el campo no
            // reconoció, distinta de un obligatorio vacío.
            if (_camposObligatoriosVacios.Count > 0 || _valoresNoReconocidos.Count > 0)
            {
                var avisos = new List<string>();
                if (_camposObligatoriosVacios.Count > 0)
                    avisos.Add($"sin dato en: {string.Join(", ", _camposObligatoriosVacios)}");
                if (_valoresNoReconocidos.Count > 0)
                    avisos.Add($"valores no reconocidos en: {string.Join(", ", _valoresNoReconocidos.Select(a => a.EtiquetaCampo))}");

                Toasts.Mostrar($"Documento generado, pero {string.Join("; ", avisos)}.", TonoToast.Advertencia);
            }
            else
                Toasts.Mostrar("Documento generado.", TonoToast.Exito);
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException)
        {
            // Saturación transitoria: no se generó nada y el formulario conserva lo escrito.
            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
        }
        finally
        {
            _generando = false;
        }
    }

    private void CambiarValorManual(Guid idElemento, string valor) => _valoresManualesPorIdReal[idElemento] = valor;

    private void AlternarTrabajadorLote(Guid trabajadorId, bool marcado)
    {
        if (marcado) _trabajadoresSeleccionadosLote.Add(trabajadorId);
        else _trabajadoresSeleccionadosLote.Remove(trabajadorId);
    }

    private bool LoteSuperaTope =>
        _trabajadoresSeleccionadosLote.Count > IniciarLoteGeneracionDocumentosCommandValidator.MaximoTrabajadoresPorLote;

    private string MensajeLoteSuperaTope =>
        IniciarLoteGeneracionDocumentosCommandValidator.MensajeSuperaTopeTrabajadores(_trabajadoresSeleccionadosLote.Count);

    private bool PuedeGenerarLote => !_procesandoLote && _trabajadoresSeleccionadosLote.Count > 0 && !LoteSuperaTope;

    /// <summary>
    /// IniciarLoteGeneracionDocumentosCommand crea el lote y sus items de una
    /// vez (ya consultables por Query aunque la página se recargue); el
    /// bucle que sigue —ProcesarItemLoteGeneracionCommand uno a uno— es la
    /// ejecución síncrona-inmediata que ADR-010 § 2.6 nombra como opción por
    /// defecto del MVP, con progreso en vivo dentro de este mismo circuito.
    /// </summary>
    private async Task GenerarLoteAsync()
    {
        if (!PuedeGenerarLote || _versionIdActual is not { } versionId) return;

        var carga = _cargaVigente;
        _procesandoLote = true;
        _itemsLote = [];
        StateHasChanged();

        try
        {
            var enviado = ValoresFormulario();
            var valoresManuales = _valoresManualesPorIdReal
                .Where(par => !string.IsNullOrWhiteSpace(par.Value))
                .ToDictionary(par => par.Key, par => par.Value);

            var trabajadorIds = _trabajadoresSeleccionadosLote.ToList();
            var resultado = await Mediator.Send(new IniciarLoteGeneracionDocumentosCommand(
                versionId, trabajadorIds, _centroIdGeneracion, valoresManuales.Count == 0 ? null : valoresManuales));
            if (!EsVigente(carga)) return;

            if (resultado.EsFallido)
            {
                Toasts.MostrarError(resultado.Error);
                return;
            }

            _itemsLote = resultado.Valor.ItemIds.Select((itemId, indice) => new ItemLoteEstado
            {
                ItemId = itemId,
                TrabajadorId = trabajadorIds[indice],
                TrabajadorNombre = _trabajadoresDisponibles.FirstOrDefault(t => t.Id == trabajadorIds[indice])?.NombreCompleto ?? "—",
            }).ToList();
            // El lote ya está creado con los valores enviados: lo que falta es solo procesarlo.
            _instantanea.Fijar(enviado);
            StateHasChanged();

            await ProcesarPendientesDelLoteAsync(resultado.Valor.LoteId, carga);
        }
        catch (FluentValidation.ValidationException ex)
        {
            // El servidor rechazó el lote entero (p. ej. el tope de Trabajadores); no nació ningún lote.
            Toasts.Mostrar(string.Join(" ", ex.Errors.Select(e => e.ErrorMessage)), TonoToast.Error);
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            // Red de seguridad: cada elemento ya registra la saturación como fallo propio
            // (ProcesarItemLoteGeneracionCommandHandler); aquí solo llega si ocurre fuera de ellos.
            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
        }
        finally
        {
            if (EsVigente(carga))
                _procesandoLote = false;
        }
    }

    /// <summary>
    /// Retoma un lote que se quedó a medias: enseña su progreso y genera solo los documentos pendientes. Los que ya
    /// estaban hechos no se vuelven a enviar, y si otra pestaña está con el mismo lote, el servidor no repite ninguno
    /// (ProcesarItemLoteGeneracionCommandHandler).
    /// </summary>
    private async Task ContinuarLoteAsync(LoteEnCursoDto lote)
    {
        if (_procesandoLote || _desechado) return;

        var carga = _cargaVigente;
        _procesandoLote = true;
        try
        {
            var progreso = await Mediator.Send(new ObtenerLoteGeneracionDocumentosQuery(lote.LoteId), _ciclo.Token);
            if (!EsVigente(carga)) return;
            if (progreso.EsFallido)
            {
                Toasts.MostrarError(progreso.Error);
                return;
            }

            _lotesEnCurso = _lotesEnCurso.Where(l => l.LoteId != lote.LoteId).ToList();
            _itemsLote = progreso.Valor.Items.Select(i => new ItemLoteEstado
            {
                ItemId = i.ItemId,
                TrabajadorId = i.TrabajadorId,
                TrabajadorNombre = i.TrabajadorNombreCompleto,
                Estado = i.Estado,
                Error = i.Error,
            }).ToList();

            // Pasar a la vista de lote lo hace la pantalla, no quien la usa: no cuenta como cambio sin guardar.
            var sinCambios = !HayCambiosSinGuardar;
            _modoLote = true;
            if (sinCambios)
                FijarInstantaneaFormulario();
            StateHasChanged();

            await ProcesarPendientesDelLoteAsync(lote.LoteId, carga);
        }
        finally
        {
            if (EsVigente(carga))
                _procesandoLote = false;
        }
    }

    /// <summary>
    /// Genera uno a uno los pendientes de <see cref="_itemsLote"/>. Se detiene al salir de la página o al cargar otra
    /// versión: lo que falte queda pendiente y se ofrece al volver.
    /// </summary>
    private async Task ProcesarPendientesDelLoteAsync(Guid loteId, int carga)
    {
        string? rechazo = null;
        foreach (var item in _itemsLote.Where(i => i.Estado == EstadoItemGeneracion.Pendiente).ToList())
        {
            if (!EsVigente(carga)) return;
            var resultadoItem = await Mediator.Send(new ProcesarItemLoteGeneracionCommand(item.ItemId));
            if (!EsVigente(carga)) return;
            var progreso = await Mediator.Send(new ObtenerLoteGeneracionDocumentosQuery(loteId));
            if (!EsVigente(carga)) return;
            if (progreso.EsExitoso)
            {
                var actualizado = progreso.Valor.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                if (actualizado is not null)
                {
                    item.Estado = actualizado.Estado;
                    item.Error = actualizado.Error;
                }
            }
            else if (resultadoItem.EsFallido)
            {
                item.Estado = EstadoItemGeneracion.Fallido;
                item.Error = resultadoItem.Error.Mensaje;
            }

            // Rechazado sin llegar a marcarse: sigue pendiente en el servidor y hay que decirlo.
            if (item.Estado == EstadoItemGeneracion.Pendiente && resultadoItem.EsFallido)
                rechazo = resultadoItem.Error.Mensaje;

            StateHasChanged();
        }

        var pendientes = _itemsLote.Count(i => i.Estado == EstadoItemGeneracion.Pendiente);
        if (rechazo is not null && pendientes > 0)
        {
            Toasts.Mostrar(TextosDocumentos["PlantillasLoteSinTerminar", pendientes, _itemsLote.Count, rechazo].Value, TonoToast.Error);
            return;
        }

        Toasts.Mostrar(
            $"Lote terminado: {TotalCompletadosLote} generado(s), {TotalConAvisosLote} con avisos, {TotalFallidosLote} con error.",
            TotalFallidosLote == 0 && TotalConAvisosLote == 0 ? TonoToast.Exito : TonoToast.Advertencia);
    }

    /// <summary>
    /// Las páginas para el fondo del editor, o <c>null</c> si el PDF no se puede abrir. Vacía si se abre pero alguna página no se
    /// puede pintar (es demasiado grande): el editor funciona sin fondo. El PDF lo subió alguien, así que nunca se abre aquí:
    /// medirlo y pintarlo van a un proceso aparte.
    /// </summary>
    private async Task<List<PaginaEditor>?> RasterizarPaginasAsync(byte[] contenidoPdf, int carga)
    {
        var medidas = await MedidorPaginas.MedirAsync(contenidoPdf, _ciclo.Token);
        if (medidas.EsFallido)
        {
            MarcarReintentable(medidas.Error.Codigo == ErroresPlantillaPdf.TiempoAgotado);
            return null;
        }

        var paginas = new List<PaginaEditor>();
        // Aparte de las del campo hasta terminar: con la espera de cada vuelta, otra carga puede haber montado ya las suyas.
        var reservas = new List<ReservaMemoriaDocumentos>();
        try
        {
            while (paginas.Count < medidas.Valor.Count)
            {
                var pendientes = Enumerable.Range(paginas.Count, medidas.Valor.Count - paginas.Count).ToList();
                foreach (var imagen in await Rasterizador.RasterizarAsync(contenidoPdf, pendientes, anchoPixeles: null, _ciclo.Token))
                {
                    if (!EsVigente(carga))
                        throw new OperationCanceledException();
                    if (imagen.EsFallido)
                    {
                        Soltar();
                        if (imagen.Error.Codigo != ErroresLecturaPdf.LimiteSuperado)
                            return [];
                        // Medirlo fue bien: no está dañado, solo cuesta demasiado convertirlo.
                        MarcarReintentable(true);
                        return null;
                    }

                    var imagenBase64 = Convert.ToBase64String(imagen.Valor);

                    // El editor retiene el base64 de todas las páginas mientras está abierto: cada una se reserva al
                    // generarse, sin esperar (esperar reteniendo las anteriores se esperaría a sí mismo) y sin recortar.
                    // Si no cabe, el editor no se abre y se avisa de la saturación (OWASP API4:2023, ASVS 4.0.3 V12.1.1).
                    if (!PresupuestoMemoria.TryReservar(imagenBase64.Length * (long)sizeof(char), out var retenida))
                        throw new PresupuestoMemoriaAgotadoException();
                    reservas.Add(retenida);

                    var medida = medidas.Valor[paginas.Count];
                    paginas.Add(new PaginaEditor
                    {
                        NumeroPagina = paginas.Count + 1,
                        ImagenBase64 = imagenBase64,
                        // El ancho/alto se toma del PDF, no de la imagen: el PNG no trae una resolución fiable (XImage cae a
                        // 96 dpi aunque se convirtió a 150), y desplazaba el estampado un ~1,56x respecto al PDF.
                        AnchoPuntos = medida.AnchoPuntos,
                        AltoPuntos = medida.AltoPuntos,
                    });
                }
            }
        }
        catch
        {
            Soltar();
            throw;
        }

        _reservasEditor.AddRange(reservas);
        return paginas;

        void Soltar() => reservas.ForEach(r => r.Dispose());

        void MarcarReintentable(bool reintentable)
        {
            if (EsVigente(carga))
                _archivoReintentable = reintentable;
        }
    }

    /// <summary>Sube otro PDF para una plantilla cuyo archivo no se puede abrir: nace una versión nueva, que se abre aquí mismo.</summary>
    private async Task SustituirArchivoAsync(InputFileChangeEventArgs e)
    {
        if (_desechado || _sustituyendoArchivo)
            return;

        if (e.File.Size > LimitesArchivoSubido.TamanoMaximoBytes)
        {
            Toasts.Mostrar(TextosArchivo["ArchivoSubidoSuperaMaximo", e.File.Name, LimitesArchivoSubido.TamanoMaximoMb].Value, TonoToast.Error);
            return;
        }

        var carga = _cargaVigente;
        var plantillaId = _documentoId;
        _sustituyendoArchivo = true;
        ArchivoSubidoReservado? lectura = null;
        try
        {
            lectura = await ArchivoSubidoReservado.LeerAsync(e.File, PresupuestoMemoria, _ciclo.Token);
            var resultado = await Mediator.Send(new AgregarVersionPlantillaCommand(plantillaId, lectura.Contenido, e.File.Name)
            {
                ReservaEntrada = lectura.Reserva
            }, _ciclo.Token);
            if (!EsVigente(carga))
                return;

            if (resultado.EsFallido)
                Toasts.MostrarError(resultado.Error);
            else
                Navigation.NavigateTo($"/plantillas/{resultado.Valor.PlantillaDocumentoVersionId}/editar", replace: true);
        }
        catch (OperationCanceledException) when (_desechado)
        {
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException)
        {
            if (ex is EntradaPdfRetenidaException retenida)
                retenida.RetenerHastaQueTermine(lectura?.Reserva.Transferir());

            Toasts.Mostrar(PresupuestoMemoriaAgotadoException.MensajeUsuario, TonoToast.Error);
        }
        catch (IOException)
        {
            Toasts.Mostrar(TextosArchivo["ArchivoSubidoNoLeido", e.File.Name].Value, TonoToast.Error);
        }
        finally
        {
            lectura?.Dispose();
            _sustituyendoArchivo = false;
        }
    }

    /// <summary>Páginas del editor (base64) que esta instancia retiene del presupuesto de memoria mientras está abierto.</summary>
    private readonly List<ReservaMemoriaDocumentos> _reservasEditor = [];

    private void SoltarReservasEditor()
    {
        foreach (var reserva in _reservasEditor)
            reserva.Dispose();
        _reservasEditor.Clear();
    }

    private async Task EjecutarDeteccionInicialAsync(int carga, Guid versionId, FormatoOrigenPlantilla formatoOrigen, byte[] contenidoPdf, ReservaMemoriaDocumentos reserva)
    {
        var deteccion = await Mediator.Send(new DetectarCamposPlantillaCommand(versionId, contenidoPdf, formatoOrigen)
        { ReservaEntrada = reserva }, _ciclo.Token);
        if (!EsVigente(carga)) return;

        if (deteccion.EsFallido)
        {
            // Si el PDF no se pudo leer, evitar que parezca un PDF sin campos.
            if (deteccion.Error.Codigo is ErroresPlantillaPdf.ArchivoNoValido or ErroresPlantillaPdf.TiempoAgotado)
                Toasts.MostrarError(deteccion.Error);
            else if (LimitesLecturasIa.EsUnLimite(deteccion.Error))
                Toasts.Mostrar(deteccion.Error.Mensaje, TonoToast.Advertencia);
            return;
        }

        if (deteccion.Valor.Count == 0) return;

        _elementos = deteccion.Valor.Select(c => new ElementoEditor
        {
            IdLocal = _siguienteIdLocal++,
            Tipo = c.Tipo,
            Pagina = c.Pagina,
            X = c.X,
            Y = c.Y,
            Ancho = c.Ancho,
            Alto = c.Alto,
            EtiquetaVisible = c.EtiquetaVisible,
            FuenteDato = c.FuenteDatoSugerida,
            NombreCampoAcroForm = c.NombreCampoAcroForm,
        }).ToList();

        // «La IA propone» se persiste en silencio: si falla, las cajas siguen
        // en pantalla y el siguiente «Guardar cambios» lo dirá.
        await GuardarElementosAsync(avisarExito: false, avisarFallo: false);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_paginas.Count == 0 || !EnEditor)
        {
            // Sin editor visible el contenedor del lienzo no existe (carga, error, alta): el siguiente que se pinte es
            // un elemento nuevo, sin los eventos de arrastre, y hay que iniciarlo de nuevo. Cambiar de generación
            // invalida cualquier inicio que siga esperando la importación del módulo para el contenedor anterior.
            if (_moduloIniciado)
            {
                _moduloIniciado = false;
                _generacionContenedor++;
            }

            return;
        }

        if (_moduloIniciado) return;

        _moduloIniciado = true;
        var generacion = _generacionContenedor;
        _referencia ??= DotNetObjectReference.Create(this);

        // Una sola importación del módulo por instancia, aunque varios renders la esperen a la vez.
        var tareaModulo = _tareaModulo ??= JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/editorPlantilla.js").AsTask();
        IJSObjectReference modulo;
        try
        {
            modulo = await tareaModulo;
        }
        catch
        {
            if (ReferenceEquals(_tareaModulo, tareaModulo))
                _tareaModulo = null;
            if (generacion == _generacionContenedor)
                _moduloIniciado = false;
            throw;
        }

        _modulo ??= modulo;

        if (_desechado)
        {
            // La página se cerró mientras se importaba: DisposeAsync no vio el módulo y lo suelta quien lo recibe.
            await SoltarModuloAsync(modulo);
            return;
        }

        // Tras la espera, solo inicia quien sigue siendo el contenedor vigente: un render sin editor entre medias lo
        // destruyó y el siguiente ya pidió su propio inicio. Así `iniciar` no se llama dos veces para el mismo elemento.
        if (generacion != _generacionContenedor || !_moduloIniciado || _paginas.Count == 0 || !EnEditor)
            return;

        await _modulo.InvokeVoidAsync("iniciar", _referencia, _idContenedor);
    }

    [JSInvokable]
    public void ActualizarPosicionAsync(int idLocal, double x, double y, double ancho, double alto)
    {
        // Una versión confirmada es inmutable: aunque llegue la invocación, no
        // se mueve nada. El JS ya no la lanza (data-editable), pero la guarda
        // vive aquí porque esta es la puerta de entrada.
        if (_desechado || !PuedeEditar) return;

        var elemento = _elementos.FirstOrDefault(e => e.IdLocal == idLocal);
        if (elemento is null) return;

        elemento.X = x;
        elemento.Y = y;
        elemento.Ancho = ancho;
        elemento.Alto = alto;
        StateHasChanged();
    }

    private void SeleccionarElemento(int idLocal) => _idLocalSeleccionado = idLocal;

    /// <summary>La caja es role="button": Intro y Espacio la seleccionan, como haría un botón.</summary>
    private void SeleccionarConTeclado(KeyboardEventArgs e, int idLocal)
    {
        if (PuedeEditar && e.Key is "Enter" or " ")
            SeleccionarElemento(idLocal);
    }

    private void AnadirElemento()
    {
        var primeraPagina = _paginas.FirstOrDefault()?.NumeroPagina ?? 1;
        var nuevo = new ElementoEditor
        {
            IdLocal = _siguienteIdLocal++,
            Tipo = TipoElementoPlantilla.Texto,
            Pagina = primeraPagina,
            X = 20,
            Y = 20,
            Ancho = AnchoPorDefectoCampo,
            Alto = AltoPorDefectoCampo,
            EtiquetaVisible = "Nuevo campo",
        };
        _elementos.Add(nuevo);
        _idLocalSeleccionado = nuevo.IdLocal;
    }

    /// <summary>
    /// Lleva la caja a otra página del PDF. Si no cabe donde estaba, porque las páginas pueden medir distinto, se arrima al
    /// borde: fuera de la hoja no se podría volver a coger.
    /// </summary>
    private void CambiarPaginaDelCampo(ElementoEditor elemento, string valor)
    {
        if (!PuedeEditar || !int.TryParse(valor, out var numero)
            || _paginas.FirstOrDefault(p => p.NumeroPagina == numero) is not { } pagina)
            return;

        elemento.Pagina = numero;
        elemento.X = Math.Clamp(elemento.X, 0, Math.Max(0, pagina.AnchoPuntos - elemento.Ancho));
        elemento.Y = Math.Clamp(elemento.Y, 0, Math.Max(0, pagina.AltoPuntos - elemento.Alto));
    }

    private enum MedidaCampo { Izquierda, Arriba, Ancho, Alto }

    private static readonly MedidaCampo[] Medidas = Enum.GetValues<MedidaCampo>();

    /// <summary>Los mismos mínimos que aplica <c>editorPlantilla.js</c> al arrastrar la esquina.</summary>
    private static double MinimoDe(MedidaCampo medida) => medida switch
    {
        MedidaCampo.Ancho => 15,
        MedidaCampo.Alto => 12,
        _ => 0,
    };

    private static string TextoDeMedida(ElementoEditor elemento, MedidaCampo medida) => (medida switch
    {
        MedidaCampo.Izquierda => elemento.X,
        MedidaCampo.Arriba => elemento.Y,
        MedidaCampo.Ancho => elemento.Ancho,
        _ => elemento.Alto,
    }).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Mueve o cambia de tamaño la caja sin puntero, con el límite de la hoja que también aplica el arrastre.</summary>
    private void CambiarMedidaDelCampo(ElementoEditor elemento, MedidaCampo medida, string? valor)
    {
        if (!PuedeEditar || !double.TryParse(valor, NumberStyles.Float, CultureInfo.InvariantCulture, out var puntos)
            || !double.IsFinite(puntos) || _paginas.FirstOrDefault(p => p.NumeroPagina == elemento.Pagina) is not { } pagina)
            return;

        var tope = medida switch
        {
            MedidaCampo.Izquierda => pagina.AnchoPuntos - elemento.Ancho,
            MedidaCampo.Arriba => pagina.AltoPuntos - elemento.Alto,
            MedidaCampo.Ancho => pagina.AnchoPuntos - elemento.X,
            _ => pagina.AltoPuntos - elemento.Y,
        };
        var minimo = MinimoDe(medida);
        var ajustado = Math.Clamp(puntos, minimo, Math.Max(minimo, tope));
        switch (medida)
        {
            case MedidaCampo.Izquierda: elemento.X = ajustado; break;
            case MedidaCampo.Arriba: elemento.Y = ajustado; break;
            case MedidaCampo.Ancho: elemento.Ancho = ajustado; break;
            case MedidaCampo.Alto: elemento.Alto = ajustado; break;
        }
    }

    private void EliminarElemento(int idLocal)
    {
        _elementos.RemoveAll(e => e.IdLocal == idLocal);
        if (_idLocalSeleccionado == idLocal)
            _idLocalSeleccionado = null;
    }

    /// <summary>
    /// «Eliminar campo» ya no quita la caja al primer clic: pide confirmación
    /// (Editor Plantilla TALVEG.dc.html). La baja sigue siendo local hasta
    /// «Guardar cambios».
    /// </summary>
    private void PedirEliminarElemento(int idLocal) => _idLocalPendienteEliminar = idLocal;

    private void CerrarDialogoEliminar(bool visible)
    {
        if (!visible) _idLocalPendienteEliminar = null;
    }

    private void ConfirmarEliminarElemento()
    {
        if (_idLocalPendienteEliminar is { } idLocal)
            EliminarElemento(idLocal);

        _idLocalPendienteEliminar = null;
    }

    private bool PuedeEditar => _estadoConfiguracion != EstadoConfiguracionPlantilla.Confirmada;

    public const string MensajeFalloGuardado =
        "No pudimos guardar los cambios. Lo que has editado sigue en pantalla: vuelve a intentarlo.";

    public const string MensajeFalloConfirmacion = "No pudimos confirmar la plantilla. Vuelve a intentarlo.";

    /// <summary>
    /// «Guardar cambios». No se guarda mientras se confirma: la confirmación
    /// ya guarda antes, y un segundo guardado en paralelo competiría con ella.
    /// </summary>
    private async Task GuardarDesdeBotonAsync()
    {
        if (_confirmando) return;

        await GuardarElementosAsync(avisarExito: true, avisarFallo: true);
    }

    /// <summary>
    /// Envía la lista completa de cajas (el comando sustituye todos los
    /// elementos de la versión). Tres desenlaces, y ninguno toca lo tecleado:
    /// éxito; rechazo del servidor (versión inexistente o ya confirmada), con
    /// su mensaje; y excepción, con <see cref="MensajeFalloGuardado"/>. No hay
    /// conflicto de concurrencia que distinguir: el comando no lleva versión
    /// de fila. Devuelve si se guardó, para que confirmar no siga adelante
    /// sobre un guardado fallido.
    /// </summary>
    private async Task<bool> GuardarElementosAsync(bool avisarExito, bool avisarFallo)
    {
        // La bandera se levanta antes del primer await: un doble clic encuentra
        // el guardado en curso y no envía un segundo comando.
        if (_desechado || _versionIdActual is not { } versionId || _guardando) return false;

        _guardando = true;
        if (avisarExito) StateHasChanged();

        try
        {
            // La instantánea de lo que se envía se compone antes del await: los controles
            // siguen editables mientras se guarda, y lo que cambie entonces no llega al
            // servidor, así que tras el éxito tiene que seguir contando como cambio.
            var enviado = ValoresFormulario();
            var dtos = _elementos.Select(e => new ElementoPlantillaEntradaDto(
                e.Tipo, e.Pagina, e.X, e.Y, e.Ancho, e.Alto, e.EtiquetaVisible, e.FuenteDato,
                e.ValorConstante, e.Formato, e.Obligatorio, e.RolFirmante, e.NombreCampoAcroForm)).ToList();

            var resultado = await Mediator.Send(new GuardarElementosPlantillaCommand(versionId, dtos), _ciclo.Token);
            if (_desechado) return false;

            if (resultado.EsFallido)
            {
                if (avisarFallo) Toasts.MostrarError(resultado.Error);
                return false;
            }

            _estadoConfiguracion = EstadoConfiguracionPlantilla.PendienteRevision;
            _instantanea.Fijar(enviado);
            if (avisarExito) Toasts.Mostrar("Cambios guardados.", TonoToast.Exito);
            return true;
        }
        catch (Exception) when (_desechado)
        {
            return false;
        }
        catch (Exception)
        {
            // Antes la excepción subía sin capturar y tumbaba el circuito, con
            // lo tecleado dentro.
            if (avisarFallo) Toasts.Mostrar(MensajeFalloGuardado, TonoToast.Error);
            return false;
        }
        finally
        {
            _guardando = false;
        }
    }

    private void PedirConfirmar()
    {
        if (_confirmando || _guardando || _elementos.Count == 0) return;

        _dialogoConfirmarVisible = true;
    }

    private void CerrarDialogoConfirmar(bool visible)
    {
        if (!visible && !_confirmando) _dialogoConfirmarVisible = false;
    }

    /// <summary>
    /// «Sí, confirmar» del diálogo: guarda primero y solo confirma si el
    /// guardado salió bien. Antes confirmaba igualmente tras un guardado
    /// fallido, y la versión quedaba inmutable con los elementos anteriores:
    /// lo tecleado se perdía sin aviso.
    /// </summary>
    private async Task ConfirmarAsync()
    {
        if (_desechado || _versionIdActual is not { } versionId || _confirmando || _guardando) return;

        // La carga vigente al empezar. Comprobar solo _desechado no bastaba: si
        // durante el guardado se navega a otra versión (la página sigue viva,
        // solo cambia el parámetro de ruta), se confirmaba la versión vieja y
        // se navegaba al catálogo desde la nueva, que el usuario estaba viendo.
        var carga = _cargaVigente;

        _confirmando = true;
        StateHasChanged();

        try
        {
            if (!await GuardarElementosAsync(avisarExito: false, avisarFallo: true))
                return;

            if (!EsVigente(carga)) return;

            var resultado = await Mediator.Send(new ConfirmarPlantillaDocumentoVersionCommand(versionId), _ciclo.Token);
            if (!EsVigente(carga)) return;

            if (resultado.EsFallido)
            {
                Toasts.MostrarError(resultado.Error);
                return;
            }

            Toasts.Mostrar("Plantilla confirmada.", TonoToast.Exito);
            Navigation.NavigateTo("/plantillas");
        }
        catch (Exception) when (_desechado)
        {
        }
        catch (Exception)
        {
            Toasts.Mostrar(MensajeFalloConfirmacion, TonoToast.Error);
        }
        finally
        {
            _confirmando = false;
            _dialogoConfirmarVisible = false;
        }
    }

    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// P1-E2b: si hay algo escrito en la página que se perdería al salir: los datos del
    /// alta, la configuración de los campos (incluidas las cajas movidas sobre el PDF)
    /// o, en una versión confirmada, lo preparado para generar. Lo lee
    /// AvisoCambiosSinGuardar al navegar. Guardar, confirmar y generar refijan la
    /// instantánea antes de su propia navegación.
    /// </summary>
    private bool HayCambiosSinGuardar => !_cargandoEditor && !_errorCarga && !_noEncontrada && !_archivoIlegible && _instantanea.Difiere(ValoresFormulario());

    private object?[] ValoresFormulario() =>
    [
        _nombre, DescripcionParaGuardar, _ambitoAplicacion, _tipoDocumentoId, _formatoOrigenSeleccionado, _centroId, _clienteId,
        _nombreArchivoSeleccionado,
        _elementos.Select(DescribirElemento).ToList(),
        _modoLote, _ownerIdGeneracion, _centroIdGeneracion, _trabajadoresSeleccionadosLote.ToList(),
        _valoresManualesPorIdReal.Where(par => !string.IsNullOrEmpty(par.Value)).Select(par => $"{par.Key}={par.Value}").ToList(),
    ];

    private static string DescribirElemento(ElementoEditor e) => string.Join('|',
        e.IdLocal, e.Tipo, e.Pagina,
        e.X.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Y.ToString(System.Globalization.CultureInfo.InvariantCulture),
        e.Ancho.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Alto.ToString(System.Globalization.CultureInfo.InvariantCulture),
        e.EtiquetaVisible, e.FuenteDato, e.ValorConstante, e.Formato, e.Obligatorio, e.RolFirmante, e.NombreCampoAcroForm);

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    public async ValueTask DisposeAsync()
    {
        if (_desechado)
            return;

        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
        SoltarReservasEditor();
        SoltarArchivoSeleccionado();

        await SoltarModuloAsync(_modulo);

        _referencia?.Dispose();
    }

    private bool _moduloSoltado;

    /// <summary>Suelta el módulo JS una sola vez, lo haga DisposeAsync o la importación que terminó después de cerrar la página.</summary>
    private async ValueTask SoltarModuloAsync(IJSObjectReference? modulo)
    {
        if (modulo is null || _moduloSoltado)
            return;

        _moduloSoltado = true;
        try
        {
            await modulo.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }
}
