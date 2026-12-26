using CaeManager.Domain.Common;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using HuellaArchivoAlmacenado = CaeManager.Application.Common.Archivos.HuellaArchivoAlmacenado;
using LecturaAlmacenadaParaAnalisis = CaeManager.Application.Common.Archivos.LecturaAlmacenadaParaAnalisis;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Queries.DetectarCamposDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectosParaSelector;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Commands.AsignarAliasTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Documentos.Recursos;
using CaeManager.Web.Features.Documentos.Recursos;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Features.Documentos.Components;

public partial class DrawerGestionDocumento : ComponentBase
{
    private const int MaximoArchivosPorSubida = 20;

    /// <summary>
    /// Veces el tamaño de lo que se lee que el alta individual tiene a la vez en memoria:
    /// el mismo factor que la lectura de la Subida múltiple, compartido para que no se
    /// desalineen (los originales, el PDF unificado y lo que la conversión o la IA derivan
    /// de ellos). Se reserva del presupuesto del proceso (<see cref="IPresupuestoMemoriaDocumentos"/>)
    /// antes de cargar (seguimiento de S-C-3, OWASP API4:2023, ASVS 4.0.3 V12.1.1).
    /// </summary>
    private const int FactorMemoriaLectura = Pages.SubidaMasiva.FactorMemoriaLectura;

    /// <summary>
    /// Lo que la detección IA, que es opcional, espera hueco en el presupuesto antes de
    /// omitirse; la lectura espera la máxima del presupuesto.
    /// </summary>
    private static readonly TimeSpan EsperaMaximaReservaDeteccion = TimeSpan.FromSeconds(2);

    /// <summary>Se dispara tras crear o renovar con éxito — el host decide qué recargar (rejilla, acordeón…).</summary>
    [Parameter] public EventCallback OnGuardado { get; set; }

    /// <summary>Se dispara al cerrar el cajón sin guardar (Escape, aspa, clic fuera): el host limpia el enlace profundo de la URL.</summary>
    [Parameter] public EventCallback OnCerrado { get; set; }

    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];
    private IReadOnlyList<ClienteSelectorDto> _clientesDisponibles = [];
    private IReadOnlyList<EmpresaSelectorDto> _empresasDisponibles = [];
    private IReadOnlyList<VehiculoSelectorDto> _vehiculosDisponibles = [];
    private IReadOnlyList<ProyectoSelectorDto> _proyectosDisponibles = [];
    private IReadOnlyList<TipoDocumentoListaDto> _tiposDisponibles = [];

    private bool _drawerVisible;
    private Guid? _editandoId;
    private Guid _versionEditando;
    private string _ambitoAplicacion = nameof(AmbitoAplicacion.Trabajador);
    private string _trabajadorId = string.Empty;
    private string _clienteId = string.Empty;
    private string _empresaId = string.Empty;
    private string _vehiculoId = string.Empty;
    private string _proyectoId = string.Empty;
    private string _propietarioNombreSoloLectura = string.Empty;
    private string _tipoDocumentoId = string.Empty;
    private string _tipoDocumentoNombreSoloLectura = string.Empty;
    private bool _tipoDocumentoAplicaVencimientoAutomaticoEdit;
    private string _fechaEmision = string.Empty;
    private DateOnly? _fechaEmisionOriginal;
    private string _fechaVencimientoManual = string.Empty;

    /// <summary>
    /// El vencimiento manual tiene un texto que no es una fecha entera: entonces entrega «», y «» aquí se guardaría como
    /// «sin vencimiento» (o lo borraría al renovar). Guardar se bloquea mientras sea true; el campo recién creado vuelve a
    /// avisar su estado, así que no queda una marca obsoleta si se destruye (otro tipo de documento) y se vuelve a crear.
    /// </summary>
    private bool _vencimientoManualNoValido;

    /// <summary>La fecha de emisión tiene un texto que no es una fecha entera (ver BloquearGuardadoSiVencimientoNoValido).</summary>
    private bool _emisionNoValida;
    private bool _noCaduca;

    /// <summary>Con lo que se abrió el Documento, para decir en el comando si alguien cambió su vencimiento.</summary>
    private (string Fecha, bool NoCaduca) _vencimientoAlAbrir;
    private string? _glosarioDescripcion;
    private string? _glosarioCriteriosValidacion;
    private string? _glosarioSeSolicitaA;
    private string? _glosarioObservaciones;
    private string? _archivoUrl;

    /// <summary>
    /// Clave de un archivo ya escrito en almacenamiento que todavía no tiene
    /// Documento que lo posea. El drawer guarda el blob al seleccionar el
    /// archivo, no al enviar el formulario, así que entre ambos momentos
    /// existe un archivo sin fila propietaria: cerrar el drawer, elegir otro
    /// archivo o abandonar el circuito lo dejaba en disco para siempre, sin
    /// nada que lo referenciara y por tanto fuera del alcance de la
    /// retención y de cualquier purga RGPD.
    ///
    /// Se distingue de <see cref="_archivoUrl"/> a propósito: al editar, ese
    /// campo lleva el archivo que el Documento YA tiene, y borrar ese sí
    /// sería destruir datos vivos. Solo se descarta lo que subió esta sesión
    /// del drawer y ningún comando llegó a adoptar.
    /// </summary>
    private string? _archivoUrlSubidoSinAdoptar;

    /// <summary>
    /// El archivo que el Documento ya tenía al abrir el formulario (null al crear). Una
    /// subida que descarta la anterior y luego falla vuelve aquí, no a la clave ya borrada.
    /// </summary>
    private string? _archivoUrlDelDocumento;

    /// <summary>
    /// El último archivo elegido no llegó a adjuntarse (formato, tamaño, firma, conversión
    /// o almacenamiento). Mientras siga así no se guarda: guardar ahora crearía o renovaría
    /// el Documento sin el archivo que el Gestor CAE cree haber subido (hallazgo de pruebas
    /// del 21-10: el documento quedaba sin archivo y contaba como al día).
    /// </summary>
    private bool _archivoNoAdjuntado;

    /// <summary>
    /// Se unieron varios archivos y alguno lleva firma electrónica, o no se sabe: el PDF unido no la conserva. Mientras la
    /// persona no lo confirme, el unido espera en el almacén sin adjuntar: <see cref="_archivoNoAdjuntado"/> bloquea Guardar y lo
    /// que ya estuviera adjunto no se toca, porque cancelar la unión vuelve a ello.
    /// </summary>
    private UnionSinConfirmar? _unionSinConfirmar;

    /// <param name="BloqueadoAntes">Antes de elegir estos archivos ya había otro que no se adjuntó.</param>
    private sealed record UnionSinConfirmar(
        string ArchivoUrl, IReadOnlyList<ArchivoAdjuntoVista> Archivos, string Aviso, bool BloqueadoAntes);

    /// <summary>
    /// Los archivos de la última subida que sí se adjuntó (nombre y tamaño de lo que eligió el
    /// Gestor CAE; varios se combinaron en un PDF). Solo se enseñan mientras
    /// <see cref="_archivoUrlSubidoSinAdoptar"/> apunte a esa subida.
    /// </summary>
    private IReadOnlyList<ArchivoAdjuntoVista> _archivosElegidos = [];

    /// <summary>
    /// Lo que la zona de subida enseña como adjunto: null (zona vacía) si no hay archivo o el
    /// último elegido no se adjuntó; la lista de lo subido en esta sesión del formulario; o, al
    /// editar sin elegir otro, el archivo que el Documento ya tenía.
    /// </summary>
    private IReadOnlyList<ArchivoAdjuntoVista>? ArchivosAdjuntosVista
    {
        get
        {
            if (_archivoUrl is null || _archivoNoAdjuntado) return null;
            if (_archivoUrlSubidoSinAdoptar is not null && _archivosElegidos.Count > 0) return _archivosElegidos;
            return [new ArchivoAdjuntoVista(TextosDrawerGestionDocumento.Texto("ArchivoActualDelDocumento"), null, "PDF")];
        }
    }

    private string? AvisoCombinacionArchivos =>
        _archivoUrlSubidoSinAdoptar is not null && _archivosElegidos.Count > 1 && ArchivosAdjuntosVista is not null
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, TextosDrawerGestionDocumento.Texto("ArchivosCombinados"), _archivosElegidos.Count)
            : null;

    private bool _subiendoArchivo;
    private bool _detectandoCampos;
    private string? _aliasSugerido;
    private Guid? _trabajadorIdParaAliasSugerido;
    private bool _asignandoAliasSugerido;
    private bool _confirmarTipoSospechosoVisible;
    private string _tipoSospechosoDetectadoNombre = string.Empty;
    private string _tipoSospechosoSeleccionadoNombre = string.Empty;
    private string _comentarios = string.Empty;
    // P1-E2: el formulario tal como quedó al abrir el drawer (ya preseleccionado). Es la
    // referencia de HayCambiosSinGuardar; null mientras no hay formulario abierto.
    private string? _instantaneaAlAbrir;
    private bool _guardando;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    private bool _confirmarVigenciaAnteriorVisible;
    private bool _procesandoConfirmacionVigencia;

    // «Guardar y siguiente»: lo que queda por abrir de la serie con la que la ficha abrió el
    // formulario, en el orden de su lista. Vacío fuera de una serie y en su último documento.
    private IReadOnlyList<PasoSerieDocumento> _pasosPendientes = [];
    // Con qué botón se pidió guardar: sobrevive a la pregunta de «vigencia anterior».
    private bool _seguirTrasGuardar;

    private bool HaySiguiente => _pasosPendientes.Count > 0;

    private const string ClaveGuardar = "Guardar";
    private const string ClaveGuardarYSiguiente = "GuardarYSiguiente";

    private string TextoGuardarPrimario => TextosDrawerGestionDocumento.Texto(HaySiguiente ? ClaveGuardarYSiguiente : ClaveGuardar);

    /// <summary>
    /// El alias (nombre con el que el trabajador firma o está dado de alta
    /// en plataformas externas) se incluye en el texto buscable para que
    /// escribirlo también lo encuentre — la identidad real para el
    /// pre-relleno automático siempre se verifica por DNI, nunca por este
    /// texto (ver DetectarCamposDocumentoQuery).
    /// </summary>
    private IReadOnlyList<OpcionBuscable> OpcionesTrabajadores => EtiquetasSelectorTrabajador.Construir(_trabajadoresDisponibles, aliasSiempre: true, empleadorSiempre: true)
        .Select(e => new OpcionBuscable(e.Id.ToString(), e.Texto))
        .ToList();

    /// <summary>
    /// Solo los tipos de documento sin vencimiento automático piden una
    /// fecha de vencimiento a mano: los automáticos la calculan a partir de la
    /// vigencia en meses. La fecha propia de un Documento, si no es la
    /// calculada, se ve y se corrige en su ficha.
    /// </summary>
    private bool RequiereVencimientoManual =>
        _editandoId is null
            ? _tiposDisponibles.FirstOrDefault(t => t.Id.ToString() == _tipoDocumentoId) is { AplicaVencimientoAutomatico: false }
            : !_tipoDocumentoAplicaVencimientoAutomaticoEdit;

    private bool TieneGlosario =>
        !string.IsNullOrWhiteSpace(_glosarioDescripcion)
        || !string.IsNullOrWhiteSpace(_glosarioCriteriosValidacion)
        || !string.IsNullOrWhiteSpace(_glosarioSeSolicitaA)
        || !string.IsNullOrWhiteSpace(_glosarioObservaciones);

    public async Task AbrirCrearAsync()
    {
        // Abrir de uno en uno termina cualquier serie anterior: AbrirSerieAsync la fija después.
        _pasosPendientes = [];

        // Reabrir el drawer sin haber pasado por el cierre (lo hacen las
        // pantallas que lo abren directamente) no debe heredar el archivo de
        // la sesión anterior: se descarta antes de reiniciar el formulario.
        await DescartarArchivoSinAdoptarAsync();

        _ambitoAplicacion = nameof(AmbitoAplicacion.Trabajador);
        _trabajadoresDisponibles = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera));
        _tiposDisponibles = await Mediator.Send(new ObtenerTiposDocumentoQuery(AmbitoAplicacion: AmbitoAplicacion.Trabajador, ParaAltaNueva: true));

        _editandoId = null;
        _trabajadorId = string.Empty;
        _clienteId = string.Empty;
        _empresaId = string.Empty;
        _vehiculoId = string.Empty;
        _proyectoId = string.Empty;
        _tipoDocumentoId = string.Empty;
        _fechaEmision = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _fechaEmisionOriginal = null;
        _fechaVencimientoManual = string.Empty;
        _vencimientoManualNoValido = false; _emisionNoValida = false;
        _noCaduca = false;
        _archivoUrl = null;
        _archivoUrlDelDocumento = null;
        _archivoNoAdjuntado = false;
        _archivosElegidos = [];
        _comentarios = string.Empty;
        _glosarioDescripcion = null;
        _glosarioCriteriosValidacion = null;
        _glosarioSeSolicitaA = null;
        _glosarioObservaciones = null;
        _aliasSugerido = null;
        _trabajadorIdParaAliasSugerido = null;
        _confirmarTipoSospechosoVisible = false;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    /// <summary>
    /// Los cuatro "Abrir*" son la API pública que Documentos.razor y
    /// AcordeonAsignacionesCentro.razor invocan vía @ref (item 3 del backlog:
    /// gestionar in situ) — cada uno termina en StateHasChanged() explícito
    /// porque el render automático de Blazor tras un evento solo alcanza al
    /// componente que declaró el @onclick (el padre), nunca a este hijo cuyo
    /// estado interno se muta desde fuera. Sin esto el drawer no se abre: el
    /// campo cambia, pero nada le pide a ESTE componente que vuelva a pintar.
    /// </summary>
    public async Task AbrirCrearParaFaltanteAsync(Guid trabajadorId, Guid tipoDocumentoId)
    {
        await AbrirCrearAsync();
        if (_trabajadoresDisponibles.Any(t => t.Id == trabajadorId))
            _trabajadorId = trabajadorId.ToString();
        else
            // Fuera del catálogo con alcance (la cartera del Gestor CAE, o un Id que no existe):
            // no se preselecciona, y se dice en vez de dejar el selector vacío sin explicación.
            // Mismo texto para los dos casos, igual que el comando: no revela si existe fuera.
            _mensajeErrorFormulario = TextosDrawerGestionDocumento.Texto("TrabajadorPreseleccionadoNoEncontrado");
        CambiarTipoDocumento(tipoDocumentoId.ToString());
        // La preselección la hace la pantalla que abre, no quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    /// <summary>
    /// «Subir documento» de una ficha de Trabajador sin documento al que apuntar: alta con el
    /// trabajador ya elegido y el tipo por elegir en el propio drawer (D-06/D-22). Fuera del
    /// catálogo con alcance no se preselecciona y se dice, igual que el alta para un faltante.
    /// </summary>
    public async Task AbrirCrearParaTrabajadorAsync(Guid trabajadorId)
    {
        await AbrirCrearAsync();
        if (_trabajadoresDisponibles.Any(t => t.Id == trabajadorId))
            _trabajadorId = trabajadorId.ToString();
        else
            _mensajeErrorFormulario = TextosDrawerGestionDocumento.Texto("TrabajadorPreseleccionadoNoEncontrado");
        // La preselección la hace la pantalla que abre, no quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    /// <summary>
    /// «Subir documento» de la cabecera de Empresa 360: alta con el ámbito Empresa y la Empresa ya elegidos, y el
    /// tipo por elegir en el propio drawer. Fuera del catálogo del selector no se preselecciona, igual que
    /// <see cref="AbrirCrearParaFaltanteEmpresaAsync"/>.
    /// </summary>
    public async Task AbrirCrearParaEmpresaAsync(Guid empresaId)
    {
        await AbrirCrearAsync();
        await CambiarAmbitoAsync(nameof(AmbitoAplicacion.Empresa));
        if (_empresasDisponibles.Any(e => e.Id == empresaId))
            _empresaId = empresaId.ToString();
        else
            _mensajeErrorFormulario = TextosDrawerGestionDocumento.Texto("EmpresaPreseleccionadaNoEncontrada");
        // La preselección la hace la pantalla que abre, no quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    public async Task AbrirCrearParaFaltanteEmpresaAsync(Guid empresaId, Guid tipoDocumentoId)
    {
        await AbrirCrearAsync();
        await CambiarAmbitoAsync(nameof(AmbitoAplicacion.Empresa));
        if (_empresasDisponibles.Any(e => e.Id == empresaId))
            _empresaId = empresaId.ToString();
        CambiarTipoDocumento(tipoDocumentoId.ToString());
        // La preselección la hace la pantalla que abre, no quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    /// <summary>
    /// «+ Subir documento» de la pestaña Documentación de Vehículo 360: alta con el
    /// ámbito y el vehículo ya elegidos. Fuera del catálogo del selector no se
    /// preselecciona, igual que <see cref="AbrirCrearParaFaltanteEmpresaAsync"/>.
    /// </summary>
    public async Task AbrirCrearParaVehiculoAsync(Guid vehiculoId)
    {
        await AbrirCrearAsync();
        await CambiarAmbitoAsync(nameof(AmbitoAplicacion.Vehiculo));
        if (_vehiculosDisponibles.Any(v => v.Id == vehiculoId))
            _vehiculoId = vehiculoId.ToString();
        // La preselección la hace la pantalla que abre, no quien mira: no cuenta como cambio.
        FijarInstantaneaFormulario();
        StateHasChanged();
    }

    /// <summary>
    /// ¿Hay algo que este drawer pueda abrir para una incidencia documental? Hace falta el
    /// Documento, o el Tipo de documento junto con de quién falta (Trabajador o Empresa). Los
    /// listados lo preguntan antes de ofrecer la incidencia como pulsable: una fila que no abre
    /// nada no se pinta como botón.
    /// </summary>
    public static bool PuedeCorregirIncidencia(Guid? documentoId, Guid? tipoDocumentoId, Guid? trabajadorId, Guid? empresaId) =>
        documentoId is not null || (tipoDocumentoId is not null && (trabajadorId is not null || empresaId is not null));

    /// <summary>
    /// Corregir una incidencia documental desde donde se ve (ventana de contexto de un listado),
    /// sin navegar: con Documento abre su renovación —que también confirma una vigencia sin
    /// confirmar—; sin él, el alta del que falta con el propietario y el tipo ya elegidos. Un
    /// único punto de entrada para que cada listado no repita esta bifurcación. No decide
    /// permisos: lo que se guarde pasa por el comando, con su autorización y su alcance.
    /// </summary>
    public Task AbrirParaIncidenciaAsync(Guid? documentoId, Guid? tipoDocumentoId, Guid? trabajadorId, Guid? empresaId) =>
        (documentoId, tipoDocumentoId, trabajadorId, empresaId) switch
        {
            ({ } documento, _, _, _) => AbrirEditarAsync(documento),
            (null, { } tipo, { } trabajador, _) => AbrirCrearParaFaltanteAsync(trabajador, tipo),
            (null, { } tipo, null, { } empresa) => AbrirCrearParaFaltanteEmpresaAsync(empresa, tipo),
            _ => Task.CompletedTask,
        };

    public Task AbrirEditarAsync(Guid id, int saltosAlVigente = 0) => AbrirEditarInternoAsync(id, saltosAlVigente);

    /// <summary>
    /// «Renovar» o «Subir» desde la lista de una ficha 360 (FICHAS-360, Tanda 2): abre
    /// <paramref name="actual"/> y recuerda el resto de <paramref name="serie"/> —los documentos con
    /// problema de esa lista, en el orden en que la lista los muestra— para ofrecer «Guardar y
    /// siguiente». El siguiente es el que va detrás de <paramref name="actual"/>; al llegar al final
    /// se sigue por los de delante, porque también siguen con problema. Si <paramref name="actual"/>
    /// no es de la serie (una fila que no pide «Renovar» ni «Subir», como un «Por vencer» que aún no es urgente), se abre
    /// solo ese documento: sin «Guardar y siguiente» ni encadenar el resto.
    /// <para>
    /// La serie es la foto de la lista al abrir: guardar un documento recarga la ficha, pero no
    /// reordena lo que queda por recorrer.
    /// </para>
    /// </summary>
    public async Task AbrirSerieAsync(IReadOnlyList<PasoSerieDocumento> serie, PasoSerieDocumento actual)
    {
        var unicos = serie.Distinct().ToList();
        var posicion = unicos.IndexOf(actual);
        var resto = posicion < 0
            ? []
            : unicos.Skip(posicion + 1).Concat(unicos.Take(posicion)).ToList();

        if (await AbrirPasoAsync(actual, alAvanzar: false))
            _pasosPendientes = resto;
        StateHasChanged();
    }

    /// <summary>
    /// ¿Se abrió el formulario? Un Documento que ya no existe, o del historial sin vigente al que saltar, no. Y
    /// <paramref name="alAvanzar"/>, tampoco el alta de uno que falta cuyo propietario no se pudo preseleccionar (fuera
    /// del catálogo con alcance): quien pulsó esa fila ve el aviso, pero a quien llega desde el documento anterior no se
    /// le deja delante un formulario que no puede guardar y que le cortaría el resto de la serie.
    /// </summary>
    private async Task<bool> AbrirPasoAsync(PasoSerieDocumento paso, bool alAvanzar)
    {
        if (paso.DocumentoId is { } documentoId)
            return await AbrirEditarInternoAsync(documentoId, 0);

        var tipoDocumentoId = paso.TipoDocumentoId ?? Guid.Empty;
        if (paso.TrabajadorId is { } trabajadorId)
        {
            await AbrirCrearParaFaltanteAsync(trabajadorId, tipoDocumentoId);
            return !alAvanzar || _trabajadorId.Length > 0;
        }

        if (paso.EmpresaId is { } empresaId)
        {
            await AbrirCrearParaFaltanteEmpresaAsync(empresaId, tipoDocumentoId);
            return !alAvanzar || _empresaId.Length > 0;
        }

        return false;
    }

    private async Task<bool> AbrirEditarInternoAsync(Guid id, int saltosAlVigente)
    {
        // Mismo motivo que en AbrirCrearAsync — y aquí importa más, porque a
        // continuación _archivoUrl pasa a ser el archivo que el Documento ya
        // tiene, que no se debe descartar nunca.
        await DescartarArchivoSinAdoptarAsync();

        var documento = await Mediator.Send(new ObtenerDocumentoPorIdQuery(id));
        if (documento is null)
        {
            ToastService.Mostrar("No encontramos este documento. Puede que ya se haya eliminado.", TonoToast.Error);
            return false;
        }

        // Historial (D8 del diseño del documento efectivo): un enlace a un Id que otro documento sustituyó (porque se
        // renovó) no abre el formulario sobre el historial —es inmutable—, avisa y abre el vigente. El tope evita un
        // bucle si los datos fueran incoherentes.
        if (documento.SustitutoId is { } vigenteId && saltosAlVigente < 5)
        {
            ToastService.Mostrar(TextosDrawerGestionDocumento.Texto("HistorialAbreVigente"), TonoToast.Info);
            return await AbrirEditarInternoAsync(vigenteId, saltosAlVigente + 1);
        }

        if (documento.SustitutoId is not null)
        {
            ToastService.Mostrar(TextosDrawerGestionDocumento.Texto("HistorialNoEditable"), TonoToast.Error);
            return false;
        }

        // Abrir de uno en uno termina cualquier serie anterior: AbrirSerieAsync la fija después.
        _pasosPendientes = [];
        _editandoId = documento.Id;
        _versionEditando = documento.Version;
        _ambitoAplicacion = documento.Ambito.ToString();
        _propietarioNombreSoloLectura = documento.PropietarioNombre;
        _tipoDocumentoNombreSoloLectura = documento.TipoDocumentoNombre;
        _tipoDocumentoAplicaVencimientoAutomaticoEdit = documento.TipoDocumentoAplicaVencimientoAutomatico;
        // Corregir el mismo registro conserva las fechas; subir un archivo nuevo las reinicia.
        _fechaEmision = documento.FechaEmision.ToString("yyyy-MM-dd");
        _fechaEmisionOriginal = documento.FechaEmision;
        _fechaVencimientoManual = documento.FechaVencimiento?.ToString("yyyy-MM-dd") ?? string.Empty;
        _vencimientoManualNoValido = false; _emisionNoValida = false;
        // Renovar sin tocar la vigencia no puede perder la confirmación de
        // «no caduca»: se precarga y viaja de vuelta en el comando.
        _noCaduca = documento.EstadoVigencia == EstadoVigenciaDocumento.NoCaduca;
        _vencimientoAlAbrir = (_fechaVencimientoManual, _noCaduca);
        _archivoUrl = documento.ArchivoUrl;
        _archivoUrlDelDocumento = documento.ArchivoUrl;
        _archivoNoAdjuntado = false;
        _archivosElegidos = [];
        _comentarios = documento.Comentarios ?? string.Empty;
        _glosarioDescripcion = documento.TipoDocumentoDescripcion;
        _glosarioCriteriosValidacion = documento.TipoDocumentoCriteriosValidacion;
        _glosarioSeSolicitaA = documento.TipoDocumentoSeSolicitaA;
        _glosarioObservaciones = documento.TipoDocumentoObservaciones;
        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = null;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
        StateHasChanged();
        return true;
    }

    private async Task CambiarAmbitoAsync(string valor)
    {
        _ambitoAplicacion = valor;
        _trabajadorId = string.Empty;
        _clienteId = string.Empty;
        _empresaId = string.Empty;
        _vehiculoId = string.Empty;
        _proyectoId = string.Empty;
        _aliasSugerido = null;
        _trabajadorIdParaAliasSugerido = null;

        var ambito = Enum.Parse<AmbitoAplicacion>(valor);

        if (ambito == AmbitoAplicacion.Cliente && _clientesDisponibles.Count == 0)
            _clientesDisponibles = await Mediator.Send(new ObtenerClientesParaSelectorQuery());
        else if (ambito == AmbitoAplicacion.Empresa && _empresasDisponibles.Count == 0)
            _empresasDisponibles = await Mediator.Send(new ObtenerEmpresasParaSelectorQuery());
        else if (ambito == AmbitoAplicacion.Vehiculo && _vehiculosDisponibles.Count == 0)
            _vehiculosDisponibles = await Mediator.Send(new ObtenerVehiculosParaSelectorQuery());
        else if (ambito == AmbitoAplicacion.Proyecto && _proyectosDisponibles.Count == 0)
            _proyectosDisponibles = await Mediator.Send(new ObtenerProyectosParaSelectorQuery());

        _tiposDisponibles = await Mediator.Send(new ObtenerTiposDocumentoQuery(AmbitoAplicacion: ambito, ParaAltaNueva: true));
        CambiarTipoDocumento(string.Empty);
    }

    private void CambiarTipoDocumento(string valor)
    {
        _tipoDocumentoId = valor;

        var tipo = _tiposDisponibles.FirstOrDefault(t => t.Id.ToString() == valor);
        _glosarioDescripcion = tipo?.Descripcion;
        _glosarioCriteriosValidacion = tipo?.CriteriosValidacion;
        _glosarioSeSolicitaA = tipo?.SeSolicitaA;
        _glosarioObservaciones = tipo?.Observaciones;

        // Con un tipo de vencimiento automático el campo de vencimiento ya no existe, pero su marca se conserva: si se vuelve
        // a un tipo manual, el campo recreado nace con ella y su aviso (CampoFecha.NoValido), en vez de nacer vacío y sin
        // marca y dejar guardar el Documento sin el vencimiento que se estaba escribiendo. La guarda de Guardar solo la
        // aplica con un tipo que use el campo. El aviso del formulario sí se quita si ya no queda ninguna fecha a la vista
        // que corregir. La emisión no se toca: su campo sigue ahí.
        if (!RequiereVencimientoManual && !_emisionNoValida && _mensajeErrorFormulario == Comunes["CampoFechaCorregirAntes"])
            _mensajeErrorFormulario = null;
    }

    /// <summary>
    /// P1-E2: único punto de verdad de «hay cambios» en este drawer. Lo lee
    /// AvisoCambiosSinGuardar para detener la salida de la página que lo aloja; con el
    /// drawer cerrado (también tras guardar) nunca hay nada que perder. Subir un archivo
    /// cambia _archivoUrl, así que también cuenta; y mientras la subida está en curso
    /// (lectura, conversión, almacenamiento) _archivoUrl aún no ha cambiado, así que la
    /// subida en curso cuenta por sí misma. Un vencimiento a medias no cambia el valor del formulario («»), pero es
    /// texto que se pierde al salir.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        _drawerVisible
        && (_subiendoArchivo
            || _unionSinConfirmar is not null
            || (_vencimientoManualNoValido && RequiereVencimientoManual)
            || _emisionNoValida
            || (_instantaneaAlAbrir is not null && InstantaneaFormulario() != _instantaneaAlAbrir));

    private string InstantaneaFormulario() => string.Join('\u001f',
        _ambitoAplicacion, _trabajadorId, _clienteId, _empresaId, _vehiculoId, _proyectoId,
        _tipoDocumentoId, _fechaEmision, _fechaVencimientoManual, _noCaduca, _archivoUrl, _comentarios);

    private void FijarInstantaneaFormulario() => _instantaneaAlAbrir = InstantaneaFormulario();

    private async Task CerrarDrawerAsync(bool visible)
    {
        // Cerrar sin guardar abandona el archivo que se hubiera subido ya. Con un
        // guardado en curso no: el comando puede estar adoptándolo en este momento, y
        // borrarlo dejaría un Documento apuntando a un archivo que ya no existe (si el
        // guardado falla, queda un huérfano, que es el mal menor).
        if (!visible && !_guardando)
            await DescartarArchivoSinAdoptarAsync();

        _drawerVisible = visible;

        if (!visible && OnCerrado.HasDelegate)
            await OnCerrado.InvokeAsync();
    }

    /// <summary>
    /// Borra el archivo subido que ningún comando llegó a adoptar. Es
    /// best-effort: si el borrado falla se registra la huella del archivo huérfano
    /// y el ID del Tenant propietario si figura en la clave.
    ///
    /// Compensa el fallo y el abandono, no la caída del proceso entre la
    /// escritura del blob y el commit: para eso hace falta staging durable
    /// con TTL y un recolector — decisión de arquitectura pendiente, ver el
    /// informe del Módulo 2.
    /// </summary>
    private async Task DescartarArchivoSinAdoptarAsync()
    {
        var huerfanos = new[] { _unionSinConfirmar?.ArchivoUrl, _archivoUrlSubidoSinAdoptar }.OfType<string>().ToList();
        _unionSinConfirmar = null;
        _archivoUrlSubidoSinAdoptar = null;
        foreach (var huerfano in huerfanos)
            await EliminarHuerfanoAsync(huerfano);
    }

    private async Task EliminarHuerfanoAsync(string huerfano)
    {
        try
        {
            await AlmacenamientoArchivos.EliminarAsync(huerfano);
        }
        catch (Exception ex)
        {
            var huella = HuellaArchivoAlmacenado.Calcular(huerfano, out var tenantPropietarioId);
            Logger.LogError(
                "Quedó un archivo huérfano en almacenamiento al descartar una subida. " +
                "Tenant propietario {TenantId}, huella {HuellaArchivo}. " +
                "No tiene Documento propietario, así que la retención no lo alcanza. {Diagnostico}",
                tenantPropietarioId, huella, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private void CopiarFechaEmisionAVencimiento() => _fechaVencimientoManual = _fechaEmision;

    /// <summary>Si el usuario cambia el trabajador a mano, la sugerencia de alias detectada para el anterior deja de tener sentido.</summary>
    private void CambiarTrabajadorSeleccionado(string valor)
    {
        _trabajadorId = valor;
        if (valor != _trabajadorIdParaAliasSugerido?.ToString())
            _aliasSugerido = null;
    }

    private async Task AceptarAliasSugeridoAsync()
    {
        if (_aliasSugerido is null || _trabajadorIdParaAliasSugerido is not { } trabajadorId
            || _trabajadorId != trabajadorId.ToString())
            return;

        _asignandoAliasSugerido = true;
        try
        {
            var resultado = await Mediator.Send(new AsignarAliasTrabajadorCommand(trabajadorId, _aliasSugerido));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar("Alias añadido al trabajador.", TonoToast.Exito);
            _aliasSugerido = null;
        }
        finally
        {
            _asignandoAliasSugerido = false;
        }
    }

    /// <summary>
    /// Acepta PDF, JPG, PNG y Word (.docx). Las imágenes y los Word se
    /// convierten a PDF automáticamente (Word vía LibreOffice headless, ver
    /// <see cref="ConversorArchivosPdf"/>); si se seleccionan varios archivos
    /// a la vez (p. ej. varias fotos de las páginas de un mismo documento),
    /// se combinan en un único PDF multipágina antes de guardarse — nunca se
    /// adjunta más de un archivo por Documento.
    /// </summary>
    private async Task ManejarArchivoSeleccionadoAsync(InputFileChangeEventArgs e)
    {
        // Con un guardado en curso el formulario está a punto de cerrarse o de cargar el siguiente
        // documento de la serie: un archivo elegido ahora acabaría adjunto al documento equivocado.
        // Con una unión sin confirmar, primero se decide esa.
        if (_guardando || _unionSinConfirmar is not null) return;

        if (e.FileCount == 0) return;

        var bloqueadoAntes = _archivoNoAdjuntado;

        // Hasta que el almacén confirme, lo elegido no está adjunto: cualquier salida
        // anticipada o excepción de aquí abajo deja el formulario sin poder guardarse.
        _archivoNoAdjuntado = true;

        // GetMultipleFiles lanza por encima del máximo: se avisa en vez de dejar escapar la excepción.
        if (e.FileCount > MaximoArchivosPorSubida)
        {
            ToastService.Mostrar(string.Format(System.Globalization.CultureInfo.CurrentCulture, TextosDrawerGestionDocumento.Texto("DemasiadosArchivos"), MaximoArchivosPorSubida), TonoToast.Error);
            return;
        }

        var archivos = e.GetMultipleFiles(MaximoArchivosPorSubida);

        foreach (var archivo in archivos)
        {
            if (!ConversorArchivosPdf.EsPdf(archivo.Name)
                && !ConversorArchivosPdf.EsImagen(archivo.Name)
                && !ConversorArchivosPdf.EsWord(archivo.Name))
            {
                ToastService.Mostrar($"\"{archivo.Name}\" no es un PDF, JPG, PNG ni Word (.docx).", TonoToast.Error);
                return;
            }

            if (archivo.Size > LimitesArchivoSubido.TamanoMaximoBytes)
            {
                ToastService.Mostrar($"\"{archivo.Name}\" supera los 10 MB.", TonoToast.Error);
                return;
            }
        }

        _subiendoArchivo = true;
        StateHasChanged();

        ReservaMemoriaDocumentos? reserva = null;
        try
        {
            // El presupuesto se resuelve al subir, no al montar: el drawer vive dentro de
            // muchas pantallas y de sus tests, y solo este paso carga documentos en memoria.
            // Dentro del try: si faltara, el finally sigue soltando _subiendoArchivo.
            var presupuesto = Servicios.GetRequiredService<IPresupuestoMemoriaDocumentos>();

            // Nada se carga hasta tener hueco para los originales y todo lo que la conversión
            // deriva de ellos. Si no lo hay dentro de la espera máxima, el archivo no se
            // adjunta y se avisa con el mismo mensaje que la Subida múltiple.
            reserva = await presupuesto.ReservarAsync(archivos.Sum(archivo => archivo.Size) * FactorMemoriaLectura);

            var contenidos = new List<(byte[] Contenido, string NombreArchivo)>();
            foreach (var archivo in archivos)
            {
                await using var flujo = archivo.OpenReadStream(LimitesArchivoSubido.TamanoMaximoBytes);
                using var memoria = new MemoryStream();
                await flujo.CopyToAsync(memoria);
                contenidos.Add((memoria.ToArray(), archivo.Name));
            }

            // La comprobación de arriba solo mira el nombre — un archivo
            // renombrado a mano pasaría ese filtro. Esta mira los primeros
            // bytes del contenido real antes de convertirlo o guardarlo.
            foreach (var (contenido, nombreArchivo) in contenidos)
            {
                if (!ValidadorFirmaArchivo.EsDocumentoValido(contenido, nombreArchivo))
                {
                    ToastService.Mostrar(
                        $"\"{nombreArchivo}\" no es realmente un PDF, JPG, PNG ni Word (.docx) — su contenido no coincide con la extensión.",
                        TonoToast.Error);
                    return;
                }
            }

            // La reserva de la lectura se calculó con el tamaño comprimido, que no acota lo que cuesta
            // decodificar una imagen: se amplía con el coste que declaran sus dimensiones antes de
            // convertir (OWASP API4:2023, ASVS 4.0.3 V12.1.1 y V5.2.1). Sin hueco falla cerrado con el
            // mismo aviso que la lectura, y el finally de abajo devuelve la reserva de la lectura.
            byte[] pdfUnificado;
            string? avisoFirmas;
            using (var decodificacion = ConversorArchivosPdf.ReservarDecodificacion(presupuesto, reserva, contenidos))
            {
                var unificado = await ConversorArchivosPdf.UnificarAsync(contenidos, ConversorWordPdf,
                    Servicios.GetRequiredService<ICombinadorPdfSubida>(), reserva, decodificacion);
                pdfUnificado = unificado.Contenido;
                avisoFirmas = TextosUnionArchivosSubidos.AvisoDeFirmas([.. archivos.Select(archivo => archivo.Name)], unificado.Firmas);
            }

            // Desde aquí solo hace falta el PDF unificado: los originales se sueltan ya.
            contenidos.Clear();

            if (avisoFirmas is null)
            {
                // Elegir un segundo archivo sustituye la clave del primero: si no
                // se descarta aquí, el primero se queda en almacenamiento sin que
                // nada vuelva a nombrarlo.
                await DescartarArchivoSinAdoptarAsync();
                // La clave anterior ya no existe: si el almacén falla ahora, el formulario no
                // puede seguir apuntando a ella.
                _archivoUrl = _archivoUrlDelDocumento;
            }

            // La reserva de la lectura se devuelve antes de guardar, como la vista previa de
            // la Subida múltiple: el almacenamiento reserva por su cuenta el claro y el
            // cifrado que carga (DiskFileStorageService.GuardarAsync), y si esta siguiera
            // retenida —con varias páginas puede ocupar casi todo el presupuesto— el guardado
            // esperaría a la reserva de este mismo formulario hasta rechazarse. Mientras se
            // guarda, el PDF unificado que retiene el formulario es la única copia que el
            // presupuesto no cuenta.
            reserva.Dispose();
            reserva = null;

            using var flujoPdf = new MemoryStream(pdfUnificado);
            var archivoUrl = await AlmacenamientoArchivos.GuardarAsync(flujoPdf, "documento.pdf");
            var elegidos = archivos.Select(archivo => new ArchivoAdjuntoVista(archivo.Name, archivo.Size)).ToList();
            // Lo que estuviera adjunto sigue en su sitio, y la detección de campos espera también a que se confirme.
            if (avisoFirmas is not null)
                _unionSinConfirmar = new UnionSinConfirmar(archivoUrl, elegidos, avisoFirmas, bloqueadoAntes);
            else
                AdjuntarArchivoSubido(archivoUrl, elegidos);

            // El formulario se cerró mientras se subía (la X, o salir confirmando el aviso de
            // cambios sin guardar): nadie va a adoptar este archivo.
            if (!_drawerVisible)
            {
                await DescartarArchivoSinAdoptarAsync();
                return;
            }

            if (avisoFirmas is null && DetectaCamposAlAdjuntar)
            {
                // La detección IA deriva del PDF texto, páginas rasterizadas y su base64: se
                // reserva de nuevo, ya sin el guardado en curso. Es de mejor esfuerzo, como
                // la propia detección: sin hueco, el archivo ya está adjunto y los campos se
                // rellenan a mano. Por eso espera menos que la reserva de la lectura: el
                // archivo ya está adjunto y Guardar sigue deshabilitado mientras espera.
                try
                {
                    using var esperaCorta = new CancellationTokenSource(EsperaMaximaReservaDeteccion);
                    reserva = await presupuesto.ReservarAsync((long)pdfUnificado.Length * FactorMemoriaLectura, esperaCorta.Token);
                }
                catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or OperationCanceledException)
                {
                    Logger.LogWarning("Sin hueco en el presupuesto de memoria de documentos: se omite la detección automática de campos.");
                    return;
                }

                // Mientras esperaba hueco se pudo cerrar el formulario: ya no hay campos que sugerir.
                if (!_drawerVisible)
                    return;

                await DetectarCamposAsync(pdfUnificado);
            }
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            // Sin hueco para leer o para guardar: el archivo no se adjunta (el bloqueo de
            // _archivoNoAdjuntado sigue) y se avisa con el mismo mensaje que la Subida múltiple.
            var textos = Servicios.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>();
            ToastService.Mostrar(textos["ErrorSinEspacio"], TonoToast.Error);
        }
        catch (ConversionWordPdfOcupadaException)
        {
            // Transitorio y esperado: el aviso dice qué hacer, no es un fallo del archivo.
            var textos = Servicios.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>();
            ToastService.Mostrar(textos["ErrorConversionOcupada"], TonoToast.Advertencia);
        }
        catch (Exception ex)
        {
            Logger.LogError("Fallo al procesar el archivo subido en Documentos {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar("No pudimos procesar el archivo. Intenta nuevamente.", TonoToast.Error);
        }
        finally
        {
            reserva?.Dispose();
            _subiendoArchivo = false;
        }
    }

    private bool DetectaCamposAlAdjuntar => _editandoId is null && _ambitoAplicacion == nameof(AmbitoAplicacion.Trabajador);

    /// <summary>El archivo ya guardado queda adjunto. Al renovar, las fechas del archivo anterior dejan de valer.</summary>
    private void AdjuntarArchivoSubido(string archivoUrl, IReadOnlyList<ArchivoAdjuntoVista> elegidos)
    {
        _archivoUrl = archivoUrl;
        _archivoUrlSubidoSinAdoptar = archivoUrl;
        _archivosElegidos = elegidos;
        QuitarBloqueoArchivoNoAdjuntado();
        if (_editandoId is not null)
        {
            _fechaEmision = string.Empty;
            _fechaVencimientoManual = string.Empty;
        }
    }

    /// <summary>
    /// «Unir igualmente»: el PDF unido queda adjunto y sustituye al que se hubiera subido antes. La detección de campos lo vuelve a leer del almacén, porque el formulario
    /// no lo retiene en memoria mientras se decide, y es de mejor esfuerzo como en una subida sin aviso.
    /// </summary>
    private async Task ConfirmarUnionSinFirmasAsync()
    {
        if (_unionSinConfirmar is not { } union) return;

        var sustituido = _archivoUrlSubidoSinAdoptar;
        _unionSinConfirmar = null;
        AdjuntarArchivoSubido(union.ArchivoUrl, union.Archivos);

        _subiendoArchivo = true;
        try
        {
            if (sustituido is not null)
                await EliminarHuerfanoAsync(sustituido);
            if (!DetectaCamposAlAdjuntar || !_drawerVisible) return;

            using var esperaCorta = new CancellationTokenSource(EsperaMaximaReservaDeteccion);
            using var lectura = await LecturaAlmacenadaParaAnalisis.LeerAsync(AlmacenamientoArchivos,
                Servicios.GetRequiredService<IPresupuestoMemoriaDocumentos>(), union.ArchivoUrl, esperaCorta.Token);
            if (_drawerVisible)
                await DetectarCamposAsync(lectura.Contenido);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Se omite la detección automática de campos tras unir los archivos. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            _subiendoArchivo = false;
        }
    }

    /// <summary>
    /// No se unen: se borra el PDF unido. Si ya había un archivo adjunto (subido antes o, al renovar, el del Documento), sigue
    /// adjunto; si no, el formulario queda como con cualquier archivo que no se adjuntó.
    /// </summary>
    private async Task DescartarUnionSinConfirmarAsync()
    {
        if (_unionSinConfirmar is not { } union) return;

        _unionSinConfirmar = null;
        if (!union.BloqueadoAntes && _archivoUrl is not null)
            QuitarBloqueoArchivoNoAdjuntado();
        await EliminarHuerfanoAsync(union.ArchivoUrl);
    }

    /// <summary>
    /// Mejor esfuerzo, mismo criterio que la detección de trabajadores/
    /// verificación IA de <see cref="CrearDocumentoCommand"/>: si la IA no
    /// está disponible o no encuentra una sugerencia fiable, el alta
    /// manual sigue funcionando exactamente igual que antes — nunca se
    /// bloquea ni se fuerza la selección, solo se ahorra el trabajo cuando
    /// hay una coincidencia clara. El usuario conserva ambos campos
    /// editables y puede corregir la sugerencia antes de guardar.
    /// </summary>
    private async Task DetectarCamposAsync(byte[] contenidoPdf)
    {
        _detectandoCampos = true;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(
                new DetectarCamposDocumentoQuery(contenidoPdf, "documento.pdf", AmbitoAplicacion.Trabajador));

            if (resultado.EsFallido)
                return;

            var deteccion = resultado.Valor;
            var huboSugerencia = false;

            if (deteccion.TipoDocumentoId is { } tipoDetectadoId
                && _tiposDisponibles.FirstOrDefault(t => t.Id == tipoDetectadoId) is { } tipoDetectadoDto)
            {
                if (string.IsNullOrEmpty(_tipoDocumentoId))
                {
                    CambiarTipoDocumento(tipoDetectadoId.ToString());
                    huboSugerencia = true;
                }
                else if (_tipoDocumentoId != tipoDetectadoId.ToString())
                {
                    // El usuario ya había elegido un tipo antes de subir el
                    // archivo — no se lo pisamos en silencio (huboSugerencia
                    // del alias/trabajador sí puede seguir, esto es aparte).
                    _tipoSospechosoDetectadoNombre = tipoDetectadoDto.Nombre;
                    _tipoSospechosoSeleccionadoNombre = _tiposDisponibles.FirstOrDefault(t => t.Id.ToString() == _tipoDocumentoId)?.Nombre ?? "el tipo seleccionado";
                    _confirmarTipoSospechosoVisible = true;
                }
            }

            if (deteccion.TrabajadorId is { } trabajadorDetectadoId
                && _trabajadoresDisponibles.Any(t => t.Id == trabajadorDetectadoId))
            {
                _trabajadorId = trabajadorDetectadoId.ToString();
                huboSugerencia = true;

                if (deteccion.AliasSugerido is not null)
                {
                    _aliasSugerido = deteccion.AliasSugerido;
                    _trabajadorIdParaAliasSugerido = trabajadorDetectadoId;
                }
            }

            if (huboSugerencia)
                ToastService.Mostrar("Detectamos automáticamente el trabajador y/o el tipo de documento — revisa antes de guardar.", TonoToast.Info);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("No se pudo completar la detección automática de campos al subir un Documento. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            _detectandoCampos = false;
        }
    }

    /// <summary>
    /// Al renovar, si la nueva fecha de emisión es anterior a la que ya
    /// tenía el documento probablemente se subió el archivo equivocado —
    /// se pide confirmación explícita en vez de guardar directamente.
    /// </summary>
    private Task GuardarAsync() => GuardarAsync(seguir: HaySiguiente);

    /// <summary>«Guardar» a secas cuando el primario es «Guardar y siguiente»: guarda, cierra y deja la serie.</summary>
    private Task GuardarSinSeguirAsync() => _guardando ? Task.CompletedTask : GuardarAsync(seguir: false);

    private async Task GuardarAsync(bool seguir)
    {
        _seguirTrasGuardar = seguir;

        if (BloquearGuardadoSiArchivoNoAdjuntado()) return;
        if (BloquearGuardadoSiVencimientoNoValido()) return;

        if (_editandoId is not null
            && _fechaEmisionOriginal is not null
            && DateOnly.TryParse(_fechaEmision, out var nuevaFecha)
            && nuevaFecha < _fechaEmisionOriginal)
        {
            _confirmarVigenciaAnteriorVisible = true;
            return;
        }

        await GuardarInternoAsync();
    }

    private async Task ConfirmarGuardarConVigenciaAnteriorAsync()
    {
        _procesandoConfirmacionVigencia = true;
        try
        {
            await GuardarInternoAsync();
        }
        finally
        {
            _procesandoConfirmacionVigencia = false;
            _confirmarVigenciaAnteriorVisible = false;
        }
    }

    /// <summary>
    /// Tras un guardado ya confirmado: la ficha recarga su lista y el formulario carga el siguiente
    /// de la serie sin cerrarse. Un paso que ya no se puede abrir (se eliminó entretanto) se salta;
    /// si no queda ninguno, se cierra como «Guardar». Un fallo aquí no es un fallo del guardado, así
    /// que no se enseña como tal ni deja a la vista el formulario del documento ya guardado, cuya
    /// versión quedó atrás: se cierra y se dice.
    /// </summary>
    private async Task SeguirConElSiguienteAsync(IReadOnlyList<PasoSerieDocumento> pendientes)
    {
        try
        {
            if (OnGuardado.HasDelegate)
                await OnGuardado.InvokeAsync();

            for (var i = 0; i < pendientes.Count; i++)
            {
                if (!await AbrirPasoAsync(pendientes[i], alAvanzar: true)) continue;

                _pasosPendientes = pendientes.Skip(i + 1).ToList();
                return;
            }

            _pasosPendientes = [];
            _mensajeErrorFormulario = null;
            _drawerVisible = false;
        }
        catch (Exception ex)
        {
            Logger.LogError("El documento se guardó, pero no se pudo abrir el siguiente de la serie. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _pasosPendientes = [];
            _drawerVisible = false;
            ToastService.Mostrar(TextosDrawerGestionDocumento.Texto("SiguienteNoDisponible"), TonoToast.Error);
        }
    }

    /// <summary>
    /// Con el último archivo elegido sin adjuntar, guardar persistiría el Documento sin el
    /// archivo (o, al renovar, con el anterior y fechas nuevas) y diría «creado» junto al
    /// error de la subida. Se para aquí y solo se enseña el error.
    /// </summary>
    private bool BloquearGuardadoSiArchivoNoAdjuntado()
    {
        if (!_archivoNoAdjuntado) return false;

        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = TextosDrawerGestionDocumento.Texto("GuardarSinArchivoAdjuntado");
        return true;
    }

    /// <summary>Un archivo que sí entra, o descartar a propósito el que falló: el aviso del bloqueo deja de aplicar.</summary>
    private void QuitarBloqueoArchivoNoAdjuntado()
    {
        _archivoNoAdjuntado = false;
        if (_mensajeErrorFormulario == TextosDrawerGestionDocumento.Texto("GuardarSinArchivoAdjuntado"))
            _mensajeErrorFormulario = null;
    }

    /// <summary>
    /// Salida explícita del bloqueo sin perder lo escrito: se olvida el archivo que falló y el
    /// formulario vuelve al archivo que el Documento tenía al abrirlo (ninguno, al crear). Es
    /// una decisión visible del Gestor CAE, no el guardado silencioso de antes.
    /// </summary>
    private async Task DescartarArchivoNoAdjuntadoAsync()
    {
        // Un archivo anterior que sí se subió (y que el fallo no llegó a sustituir) tampoco se
        // va a adoptar ya: si no se borra aquí, guardar lo dejaría huérfano.
        await DescartarArchivoSinAdoptarAsync();
        _archivoUrl = _archivoUrlDelDocumento;
        _archivosElegidos = [];
        QuitarBloqueoArchivoNoAdjuntado();
    }

    /// <summary>
    /// «Quitar» de la zona de subida: mismo efecto que «seguir sin archivo» tras un fallo, pero
    /// pedido a propósito sobre un archivo que sí se adjuntó. Con un guardado o una subida en
    /// curso no se toca nada (la zona ya los deshabilita).
    /// </summary>
    private async Task QuitarArchivoAdjuntoAsync()
    {
        if (_guardando || _subiendoArchivo) return;
        await DescartarArchivoNoAdjuntadoAsync();
    }

    /// <summary>
    /// Un vencimiento a medias o ilegible llega como «»: guardarlo crearía el Documento sin vencimiento (o borraría el que
    /// tenía al renovar) sin que nadie lo decidiera. Solo cuenta si el tipo pide el vencimiento a mano, que es cuando el
    /// campo existe.
    /// </summary>
    /// <remarks>
    /// La emisión a medias también: ya llega como «» (Guardar la rechazaría y el vencimiento automático no se calcula de la
    /// emisión anterior), y la marca da el aviso de corregirla antes de llegar ahí.
    /// </remarks>
    private bool BloquearGuardadoSiVencimientoNoValido()
    {
        if (!_emisionNoValida && (!_vencimientoManualNoValido || !RequiereVencimientoManual)) return false;

        _erroresCampo = new Dictionary<string, string>();
        _mensajeErrorFormulario = Comunes["CampoFechaCorregirAntes"];
        return true;
    }

    // Al volver a ser una fecha entera (o quedar vacía), el aviso de un envío anterior ya no es cierto.
    private void AlCambiarEmisionNoValida(bool noValida)
    {
        _emisionNoValida = noValida;
        if (!noValida && (!_vencimientoManualNoValido || !RequiereVencimientoManual) && _mensajeErrorFormulario == Comunes["CampoFechaCorregirAntes"])
            _mensajeErrorFormulario = null;
    }

    private void AlCambiarVencimientoManualNoValido(bool noValido)
    {
        _vencimientoManualNoValido = noValido;
        if (!noValido && !_emisionNoValida && _mensajeErrorFormulario == Comunes["CampoFechaCorregirAntes"])
            _mensajeErrorFormulario = null;
    }

    private async Task GuardarInternoAsync()
    {
        if (BloquearGuardadoSiArchivoNoAdjuntado()) return;
        if (BloquearGuardadoSiVencimientoNoValido()) return;

        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            if (!DateOnly.TryParse(_fechaEmision, out var fechaEmision))
            {
                _mensajeErrorFormulario = "Introduce una fecha de emisión válida.";
                return;
            }

            DateOnly? fechaVencimientoManual = RequiereVencimientoManual && DateOnly.TryParse(_fechaVencimientoManual, out var fv)
                ? fv
                : null;
            var noCaduca = RequiereVencimientoManual && _noCaduca;
            if (fechaVencimientoManual is not null && noCaduca)
            {
                _mensajeErrorFormulario = TextosVigenciaDocumento.Texto("ErrorFechaYNoCaduca");
                return;
            }

            var comentarios = string.IsNullOrWhiteSpace(_comentarios) ? null : _comentarios;
            string? mensajeError;

            if (_editandoId is null)
            {
                var ambito = Enum.Parse<AmbitoAplicacion>(_ambitoAplicacion);
                var propietarioId = ambito switch
                {
                    AmbitoAplicacion.Trabajador => _trabajadorId,
                    AmbitoAplicacion.Cliente => _clienteId,
                    AmbitoAplicacion.Vehiculo => _vehiculoId,
                    AmbitoAplicacion.Proyecto => _proyectoId,
                    _ => _empresaId
                };

                if (!Guid.TryParse(propietarioId, out var idPropietario))
                {
                    _mensajeErrorFormulario = ambito switch
                    {
                        AmbitoAplicacion.Trabajador => "Selecciona un trabajador.",
                        AmbitoAplicacion.Cliente => "Selecciona un Cliente.",
                        AmbitoAplicacion.Vehiculo => "Selecciona un vehículo.",
                        AmbitoAplicacion.Proyecto => "Selecciona un proyecto.",
                        _ => "Selecciona una empresa."
                    };
                    return;
                }

                if (!Guid.TryParse(_tipoDocumentoId, out var tipoDocumentoId))
                {
                    _mensajeErrorFormulario = "Selecciona un tipo de documento.";
                    return;
                }

                var resultado = await Mediator.Send(new CrearDocumentoCommand(
                    TrabajadorId: ambito == AmbitoAplicacion.Trabajador ? idPropietario : null,
                    ClienteId: ambito == AmbitoAplicacion.Cliente ? idPropietario : null,
                    EmpresaId: ambito == AmbitoAplicacion.Empresa ? idPropietario : null,
                    VehiculoId: ambito == AmbitoAplicacion.Vehiculo ? idPropietario : null,
                    ProyectoId: ambito == AmbitoAplicacion.Proyecto ? idPropietario : null,
                    TipoDocumentoId: tipoDocumentoId,
                    FechaEmision: fechaEmision,
                    FechaVencimientoManual: fechaVencimientoManual,
                    ArchivoUrl: _archivoUrl,
                    Comentarios: comentarios,
                    NoCaduca: noCaduca));
                mensajeError = resultado.EsFallido ? resultado.Error.Mensaje : null;
            }
            else
            {
                var resultado = await Mediator.Send(
                    new RenovarDocumentoCommand(_editandoId.Value, fechaEmision, fechaVencimientoManual, _archivoUrl, comentarios, _versionEditando,
                        NoCaduca: noCaduca, VencimientoSinTocar: _vencimientoAlAbrir == (_fechaVencimientoManual, _noCaduca)));
                mensajeError = resultado.EsFallido ? resultado.Error.Mensaje : null;
            }

            if (mensajeError is not null)
            {
                _mensajeErrorFormulario = mensajeError;
                return;
            }

            // El comando confirmó: el archivo ya tiene Documento propietario y
            // deja de ser candidato a descarte.
            var conArchivoNuevo = _archivoUrlSubidoSinAdoptar is not null;
            _archivoUrlSubidoSinAdoptar = null;

            // Sin archivo nuevo se corrigio el mismo registro: no se dice "renovado".
            ToastService.Mostrar(
                _editandoId is null ? "Documento creado correctamente."
                : conArchivoNuevo ? "Documento renovado correctamente."
                : TextosDrawerGestionDocumento.Texto("ToastDocumentoActualizado"),
                TonoToast.Exito);

            var pendientes = _seguirTrasGuardar ? _pasosPendientes : [];
            if (pendientes.Count == 0)
            {
                _pasosPendientes = [];
                _drawerVisible = false;
                if (OnGuardado.HasDelegate)
                    await OnGuardado.InvokeAsync();
                return;
            }

            // Lo guardado ya no es un cambio pendiente: mientras la ficha recarga y llega el
            // siguiente, cerrar no tiene nada por lo que preguntar.
            FijarInstantaneaFormulario();
            await SeguirConElSiguienteAsync(pendientes);
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _mensajeErrorFormulario = "No pudimos guardar los cambios. Intenta nuevamente en unos segundos.";
        }
        finally
        {
            _guardando = false;
        }
    }
}
