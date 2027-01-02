using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Importacion.Commands.RegistrarHistorialImportacion;
using CaeManager.Application.Importacion.Queries;
using CaeManager.Application.Importacion.Queries.ObtenerHistorialImportaciones;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Features.Importacion.Pages;

public partial class Importacion : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase, IDisposable
{
    // Ninguna plantilla puede declarar más que lo que ArchivoSubidoReservado lee (LimitesArchivoSubido.TamanoMaximoBytes):
    // un tope mayor anunciaría un tamaño que la lectura rechazaría. La CAE completa admitía 20 MB y queda en el menor de
    // los dos (T8b H3); el resto ya estaba por debajo.
    private const long TamanoMaximoCaeCompletaBytes = LimitesArchivoSubido.TamanoMaximoBytes;
    private const long TamanoMaximoPlantillaBytes = 5 * 1024 * 1024;
    private const string IdPlantillaClientes = "clientes";
    private const string IdPlantillaCombinada = "combinada";

    /// <param name="NombreIcono">Icono del catálogo (Icono.razor) de la tarjeta, el del mockup.</param>
    /// <param name="ClaveTitulo">Clave en <c>TextosImportacion</c> del título de la tarjeta.</param>
    /// <param name="ClaveNombreCorto">
    /// Clave del nombre de la plantilla en «Continuar con …»: el mockup lo corta en el
    /// primer « (» o «:» (<c>title.split(' (')[0].split(':')[0]</c>). La zona
    /// de soltar sigue usando el título entero (<see cref="DefinicionPlantilla.ClaveTitulo"/>),
    /// como pinta el mockup «Importar Combinado».
    /// </param>
    /// <param name="ClaveDescripcion">Clave en <c>TextosImportacion</c> de la descripción de la tarjeta.</param>
    /// <param name="NombreHistorial">
    /// Se persiste en HistorialImportacion.Plantilla: es dato, no interfaz, y
    /// por eso no se localiza.
    /// </param>
    private sealed record DefinicionPlantilla(
        string Id, string NombreIcono, string ClaveTitulo, string ClaveNombreCorto, string ClaveDescripcion, string? RutaPlantillaBlanco,
        long TamanoMaximoBytes, string NombreHistorial);

    /// <summary>
    /// Copy y orden fieles al array TEMPLATES del mockup real (Importar
    /// datos TALVEG.dc.html). "cae" es la única sin plantilla en blanco —
    /// decisión ya tomada en la Importacion.razor anterior a este wizard
    /// ("procesa un archivo ya existente", no una plantilla propia) y que
    /// este wizard no cambia, solo hereda. Su descripción tampoco es ya la
    /// del mockup — ver el comentario junto a "cae" — por el mismo motivo
    /// que la de Clientes: dice lo que la plantilla hace hoy, no lo que
    /// hacía antes de Fase 10.
    /// NombreHistorial es el label corto que exige HistorialImportacion.Plantilla
    /// (varchar(50), ver HistorialImportacionConfiguration) — Titulo es copy de UI
    /// fiel al mockup y no tiene ese límite; "Combinada: Cliente + Empresas +
    /// Centros + Trabajadores" por sí solo ya son 54 caracteres.
    /// </summary>
    private static readonly IReadOnlyList<DefinicionPlantilla> Plantillas =
    [
        // La descripción NO es la del mockup («Para arrancar una cartera
        // entera»): Centros_Plataformas es a la vez Cliente y Centro (ver
        // ClosedXmlImportacionParser), y desde Fase 10 Cliente exige CIF y
        // Centro exige Empresa — datos que este libro no recoge. Por eso
        // EjecutarImportacionCommandHandler nunca da de alta un Cliente
        // empresarial ni un Centro nuevos desde aquí, solo reutiliza los que
        // ya existan (mismo motivo que la Plantilla de Clientes, más abajo).
        // "CAE completa" reimporta una cartera CAE que ya existe en otro
        // sitio, no da de alta una cartera nueva — para eso está "combinada",
        // la única de las cuatro que sí recoge CIF y Empresa. El análisis sigue
        // listando esas altas (REC-106: corregirlo allí exige extender
        // PlanImportacionDto sin romper el emparejamiento posicional de
        // Centros_Plataformas con Asignaciones ni la causal de Asignación que
        // exige DCR-12, ver Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis); el paso «Revisar plan» las
        // saca de TotalACrear y las muestra como «No se creará»
        // (AltasClienteCentroQueNoSeHaran), igual que en la de Clientes.
        new("cae", "importar", "PlantillaCaeTitulo", "PlantillaCaeNombreCorto", "PlantillaCaeDescripcion",
            null, TamanoMaximoCaeCompletaBytes, "CAE completa"),
        // La descripción NO es la del mockup («Solo clientes con sus datos
        // fiscales y de contacto»): la plantilla no recoge CIF, que es el dato
        // fiscal, y por eso EjecutarImportacionCommandHandler omite toda fila
        // cuyo Cliente empresarial o Centro no exista ya. Se dice lo que hace.
        new(IdPlantillaClientes, "clientes", "PlantillaClientesTitulo", "PlantillaClientesTitulo", "PlantillaClientesDescripcion",
            "/clientes/plantilla.xlsx", TamanoMaximoPlantillaBytes, "Clientes"),
        // El título dice «Clientes», el rótulo de pantalla del Cliente empresarial (decisión
        // de rótulo del 2026-10-09): la hoja «Clientes» crea Empresas en ese papel.
        new(IdPlantillaCombinada, "empresas", "PlantillaCombinadaTitulo", "PlantillaCombinadaNombreCorto", "PlantillaCombinadaDescripcion",
            "/clientes/plantilla-combinada.xlsx", TamanoMaximoPlantillaBytes, "Combinada"),
        new("documentos", "documentos", "PlantillaDocumentosTitulo", "PlantillaDocumentosTitulo", "PlantillaDocumentosDescripcion",
            "/documentos/plantilla.xlsx", TamanoMaximoPlantillaBytes, "Documentos")
    ];

    /// <param name="Nombre">Nombre de la hoja en el libro: contrato del archivo, no se localiza.</param>
    /// <param name="Columnas">Rótulos de cabecera que escribe GenerarPlantilla: contrato del archivo, no se localizan.</param>
    /// <param name="ClaveRegla">Clave en <c>TextosImportacion</c> de la regla que el lector aplica a la hoja.</param>
    private sealed record HojaCombinada(int Numero, string Nombre, IReadOnlyList<string> Columnas, string ClaveRegla);

    /// <summary>
    /// Las cuatro hojas de la Combinada en el orden en que las lee
    /// ClosedXmlPlantillaCombinadaService.AnalizarAsync (Clientes → Empresas →
    /// Centros → Trabajadores), con los rótulos de cabecera que escribe su
    /// GenerarPlantilla —el test ImportarDatosGen2 las compara con la plantilla
    /// real generada— y la regla que el lector aplica a cada una: CIF válido
    /// (AnalizarClientes), asociación descartada con aviso y Empresa creada
    /// igual (AnalizarEmpresas), Cliente y Empresa obligatorios y resueltos
    /// (AnalizarCentros), documento con dígito de control y Empresa resuelta
    /// (AnalizarTrabajadores). Si el lector cambia una regla, este texto va con él.
    /// </summary>
    private static readonly IReadOnlyList<HojaCombinada> HojasCombinada =
    [
        new(1, NombreHojaClientes, ["Razón social", "CIF", "Crítico (C/N)", ColumnasAltaContraparte.Cnae, ColumnasAltaContraparte.OrganizacionSpa], "ReglaHojaClientes"),
        new(2, "Empresas", ["Razón social", "Clientes asociados (separados por ;)"], "ReglaHojaEmpresas"),
        new(3, "Centros", ["Nombre", "Cliente", "Empresa", "Código", "Dirección", "Contacto", "Contrato vigente hasta"], "ReglaHojaCentros"),
        new(4, "Trabajadores", ["Nombre", "Apellidos", "DNI", "Empresa", "Fecha de nacimiento", "Email"], "ReglaHojaTrabajadores")
    ];

    /// <summary>Claves en <c>TextosImportacion</c> de los nombres de los cinco pasos, en orden.</summary>
    private static readonly IReadOnlyList<string> ClavesPasos =
        ["PasoElegirPlantilla", "PasoAnalizar", "PasoRevisarPlan", "PasoConfirmar", "PasoReporte"];

    // Contrato del archivo, no interfaz: nombres de hoja y marcas que el lector
    // compara con el contenido del libro. Los textos de pantalla que los citan
    // los reciben como argumento para que una traducción no los toque.
    private const string NombreHojaClientes = "Clientes";
    private const string NombreHojaCentrosPlataformas = "Centros_Plataformas";
    private const string MarcadorFilaEjemplo = "EJEMPLO";
    private const string ColumnaCriticoCorta = "Crítico";
    private const string ValorCriticoSi = "C";

    private const string IdPlantillaDocumentos = "documentos";
    private const string NombreHojaDocumentos = "Documentos";
    private const string RutaSubidaMultiple = "/documentos/subida-masiva";

    /// <summary>Qué hará la escritura con la fila; lo usan los filtros del plan (<see cref="FiltroPlan"/>).</summary>
    private enum TipoFilaPlan { Crear, NoSeCrea, Aviso, Omitir }

    /// <summary>Fila unificada de plan, proyectada desde PlanImportacionDto o PlanImportacionCombinadaDto — ver ProyectarFilas.</summary>
    private sealed record FilaPlan(string Entidad, string Accion, TonoBadge Tono, string Motivo, TipoFilaPlan Tipo);

    /// <summary>Filtros del plan del mockup «Importar Documentos»: Todas / Se crearán / Se omitirán.</summary>
    private enum FiltroPlan { Todas, Crear, Omitir }

    private static readonly IReadOnlyList<FiltroPlan> FiltrosPlan = [FiltroPlan.Todas, FiltroPlan.Crear, FiltroPlan.Omitir];

    /// <summary>Extensión del archivo subido para el log (S-D-7): acotada, sin el nombre.</summary>
    private static string ExtensionParaLog(string nombreArchivo)
    {
        // Lista cerrada: una extensión arbitraria podría ser parte del nombre
        // («Juan Perez.Garcia Lopez»).
        var extension = Path.GetExtension(nombreArchivo).ToLowerInvariant();
        return extension is ".xlsx" or ".xlsm" or ".xls" or ".csv" ? extension : "otra";
    }

    private static string ClaveFiltroPlan(FiltroPlan filtro) => filtro switch
    {
        FiltroPlan.Crear => "FiltroPlanCrear",
        FiltroPlan.Omitir => "FiltroPlanOmitir",
        _ => "FiltroPlanTodas"
    };

    private FiltroPlan _filtroPlan = FiltroPlan.Todas;

    private IReadOnlyList<FilaPlan> FilasFiltradas()
    {
        var filas = ProyectarFilas();
        return _filtroPlan switch
        {
            FiltroPlan.Crear => [.. filas.Where(f => f.Tipo == TipoFilaPlan.Crear)],
            FiltroPlan.Omitir => [.. filas.Where(f => f.Tipo == TipoFilaPlan.Omitir)],
            _ => filas
        };
    }

    private sealed record ColumnaPlantilla(string Nombre, string Ejemplo, bool Obligatoria);

    /// <summary>
    /// Columnas de la hoja «Documentos», en el orden y con los rótulos que
    /// escribe ClosedXmlPlantillaDocumentosService.GenerarPlantilla —el test
    /// ImportarDocumentosGen2Tests las compara con la plantilla real—, con su
    /// fila de ejemplo. Las tres son obligatorias: sin DNI el lector deja de
    /// leer, y sin tipo o fecha la fila se omite con su motivo.
    /// </summary>
    private static readonly IReadOnlyList<ColumnaPlantilla> ColumnasPlantillaDocumentos =
    [
        new("DNI", "12345678Z", true),
        new("Tipo de documento", "Certificado de aptitud médica", true),
        new("Fecha de emisión", "01/01/2026", true)
    ];

    /// <summary>
    /// Columnas de la hoja «Clientes», en el orden y con los rótulos que
    /// escribe ClosedXmlPlantillaClientesService.GenerarPlantilla — el test
    /// ImportarClientesGen2Tests las compara con la plantilla real generada,
    /// así que un cambio de un lado sin el otro cae en rojo. Solo el nombre es
    /// obligatorio: el lector omite, con su motivo, la fila que no lo trae.
    /// </summary>
    private static readonly IReadOnlyList<ColumnaPlantilla> ColumnasPlantillaClientes =
    [
        new("Cliente / Centro", "Refrielectric S.L.", true),
        new("Crítico (C/N)", "N", false),
        new("Dirección", "Calle Ejemplo 1, Ciudad", false),
        new("Contacto", "Nombre Apellidos — email@ejemplo.com", false)
    ];

    [Inject] private LimitadorAnalisisImportacion Limitador { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<Importacion> Logger { get; set; } = default!;
    [Inject] private IPlantillaCaeCompletaConfigurada PlantillaCaeCompleta { get; set; } = default!;
    [Inject] private IPresupuestoMemoriaDocumentos PresupuestoMemoria { get; set; } = default!;

    /// <summary>M-43: la plantilla CAE completa sin hojas de Trabajadores configuradas no puede importarse.</summary>
    private bool PlantillaActualBloqueada => PlantillaActual.Id == "cae" && !PlantillaCaeCompleta.EstaConfigurada;

    [SupplyParameterFromQuery(Name = "plantilla")]
    private string? PlantillaInicial { get; set; }

    [SupplyParameterFromQuery(Name = "flujo")]
    private string? FlujoInicial { get; set; }

    /// <summary>
    /// <c>?vista=estructura</c> abre el Paso 1 · Estructura (plantilla maestra, incremento I-2). Sin él, la pantalla es la de
    /// siempre (plantillas clásicas y su Historial): la vista nueva no sustituye a la vieja hasta que el Paso 1 la cubra entera.
    /// Es contexto de navegación, no de autorización: la autoriza la página (<c>ConCargaMasivaCsv</c>) y, en cada acción, Application.
    /// </summary>
    [SupplyParameterFromQuery(Name = "vista")]
    private string? VistaInicial { get; set; }

    // Integrada en Configuración los enlaces relativos (?vista=…) apuntarían a la página anfitriona, que no los conoce.
    private bool MostrarNavegacionVistas => !IntegradaEnConfiguracion && !EsImportacionDocumentos && !DesdeClientes;

    private bool EsVistaEstructura => MostrarNavegacionVistas && string.Equals(VistaInicial, "estructura", StringComparison.Ordinal);

    private int _step = 1;
    private int _pasoMaximoAlcanzado = 1;
    private string _plantillaId = "cae";
    private bool _plantillaElegida;

    /// <summary>
    /// Plantilla con la que se llegó desde Clientes: sus enlaces «Importar
    /// clientes» e «Importación combinada», o los marcadores
    /// /clientes/importar y /clientes/importar-combinado, que redirigen aquí
    /// (H-1). Con ella la página ofrece la vuelta a Clientes y, mientras siga
    /// elegida, se titula como su mockup («Importar Clientes» o «Importar
    /// Combinado»). <c>null</c> si no se llegó desde Clientes. Es contexto de
    /// navegación, no de autorización.
    /// </summary>
    private string? _plantillaDesdeClientes;

    private bool DesdeClientes => _plantillaDesdeClientes is not null;

    // Cada análisis y cada carga del historial se numera antes de su primer
    // await; la respuesta que vuelve con un número que ya no es el vigente se
    // tira. Sin esto, el análisis de un archivo anterior que tarde más que el
    // del siguiente pintaría su plan —y confirmaría ESE plan— bajo el nombre
    // del archivo nuevo.
    private int _versionAnalisis;
    private int _versionHistorial;

    // Cancela lo que la página tenga en vuelo al retirarla (análisis e
    // historial). La importación NO lo recibe: una escritura ya enviada se deja
    // terminar y registrar en el historial en vez de cortarla a medias.
    private readonly CancellationTokenSource _ciclo = new();

    // Token del análisis vigente, ligado a _ciclo; DescartarAnalisis lo cancela para que el descartado devuelva su hueco.
    private CancellationTokenSource? _cicloAnalisis;
    private bool _desechada;

    protected override void OnInitialized()
    {
        if (EsImportacionDocumentos)
        {
            _plantillaId = "documentos";
            _step = 2;
            _pasoMaximoAlcanzado = 2;
            _pasoEnfocado = 2;
            return;
        }

        if (PlantillaInicial is not null && Plantillas.Any(p => p.Id == PlantillaInicial))
            _plantillaId = PlantillaInicial;

        if (PlantillaInicial is IdPlantillaClientes or IdPlantillaCombinada)
            _plantillaDesdeClientes = PlantillaInicial;
    }

    private bool EsPlantillaClientes => _plantillaId == IdPlantillaClientes;

    private bool EsPlantillaCombinada => _plantillaId == IdPlantillaCombinada;

    private bool EsPlantillaDocumentos => _plantillaId == IdPlantillaDocumentos;

    /// <summary>
    /// El libro no trae la hoja «Documentos». ClosedXmlPlantillaDocumentosService
    /// lo dice con un único omitido de esa hoja en la fila 0 y devuelve el plan
    /// vacío; ninguna fila de datos tiene número 0 (los datos empiezan en la 2).
    /// </summary>
    private bool DocumentosSinHoja => EsPlantillaDocumentos && _planSimple is { } ps
        && ps.Documentos.Count == 0 && ps.Omitidos.Count == 1
        && ps.Omitidos[0] is { Hoja: NombreHojaDocumentos, Fila: 0 };

    /// <summary>
    /// La hoja existe y se leyó, pero no había ni una fila con DNI aparte de la
    /// de ejemplo: el plan no trae nada, ni altas ni omitidos ni avisos.
    /// </summary>
    private bool DocumentosSinFilas => EsPlantillaDocumentos && _planSimple is { } ps
        && ps.Documentos.Count == 0 && ps.Omitidos.Count == 0 && ps.Advertencias.Count == 0;

    // La entrada explícita de /documentos/importar abre el flujo documental
    // directamente en el paso de archivo. ?plantilla=documentos conserva el
    // paso 1 con la plantilla preseleccionada, igual que las demás plantillas.
    private bool EsImportacionDocumentos => !IntegradaEnConfiguracion &&
        PlantillaInicial == "documentos" && FlujoInicial == "documentos";

    /// <summary>
    /// Entradilla del mockup «Importar Combinado», con el apellido que el
    /// mockup no pone: lo que crea la hoja «Clientes» son Clientes empresariales.
    /// </summary>
    private RenderFragment EntradillaCombinada => builder => builder.AddContent(0, Textos["EntradillaCombinada"].Value);

    private string TextoSinNadaNuevo
    {
        get
        {
            var n = TotalReutilizados;
            return n == 1 ? Textos["SinNadaNuevoUno"].Value : Textos["SinNadaNuevoVarios", n].Value;
        }
    }

    private string ClaseVistaPlan(bool arbol) =>
        arbol == _vistaArbolPlan ? "vista-plan-importacion vista-plan-importacion-activa" : "vista-plan-importacion";

    /// <summary>Se llegó desde Clientes con la Combinada y sigue elegida: cabecera del mockup «Importar Combinado».</summary>
    private bool EsCombinadaDesdeClientes => _plantillaDesdeClientes == IdPlantillaCombinada && _plantillaId == IdPlantillaCombinada;

    private string TituloPagina =>
        EsImportacionDocumentos ? Textos["TituloImportarDocumentos"].Value
        : _plantillaDesdeClientes is not null && _plantillaDesdeClientes == _plantillaId
            ? _plantillaId == IdPlantillaClientes ? Textos["TituloImportarClientes"].Value : Textos["TituloImportacionCombinada"].Value
            : Textos["TituloImportarDatos"].Value;

    // Mismas vistas del paso 3 que el mockup «Importar Combinado»: el árbol
    // de lo que se va a crear (por defecto) o la lista plana de ProyectarFilas.
    private bool _vistaArbolPlan = true;

    /// <summary>
    /// Registros del plan de la Combinada que ya existen (el YaExiste del DTO,
    /// en sus cuatro listas): no son altas ni descartes, se reutilizan y, sin
    /// «Reemplazar», solo se completa lo vacío. Las plantillas simples no los
    /// cuentan: ninguna actualiza nada.
    /// </summary>
    private int TotalReutilizados => _planCombinada is { } pc
        ? pc.Clientes.Count(c => c.YaExiste) + pc.Empresas.Count(e => e.YaExiste)
            + pc.Centros.Count(c => c.YaExiste) + pc.Trabajadores.Count(t => t.YaExiste)
        : 0;

    /// <summary>
    /// El archivo se leyó entero y todo lo que trae ya existe: ni altas, ni
    /// avisos, ni omitidos. No es un archivo vacío (eso daría 0 reutilizados).
    /// </summary>
    private bool CombinadaSinNadaNuevo => _planCombinada is not null && TotalACrear == 0
        && TotalAdvertencias == 0 && TotalOmitidos == 0 && TotalReutilizados > 0;

    /// <summary>
    /// Alcance real de «Reemplazar» según EjecutarImportacionCombinadaCommandHandler:
    /// un dato del archivo distinto sustituye al que había (ResolverTexto, y
    /// en el Cliente empresarial razón social y Crítico tal como vengan). Una fila de Empresas que
    /// se omite por un Cliente empresarial ausente deja intactas sus Relaciones Empresariales.
    /// Si la fila se procesa, las Relaciones Empresariales visibles que la celda no nombre se
    /// cierran, también con la celda vacía; si el archivo cita para esa Empresa algún Cliente que no se
    /// asocia, no se cierra ninguna, y nunca la de un Cliente con el que la Empresa conserve operación viva. Un texto o fecha en blanco no borra lo que había.
    /// </summary>
    private string TextoAvisoReemplazar
    {
        get
        {
            var n = TotalReutilizados;
            if (n == 0)
                return Textos["AvisoReemplazarNinguno"].Value;

            return n == 1 ? Textos["AvisoReemplazarUno"].Value : Textos["AvisoReemplazarVarios", n].Value;
        }
    }

    private string? _nombreArchivo;
    private bool _analizando;
    private string? _mensajeError;
    private PlanImportacionDto? _planSimple;
    private PlanImportacionCombinadaDto? _planCombinada;

    private bool _confirmado;
    private bool _reemplazarExistentes;
    private bool _importando;
    private bool _mostrarDialogoImportar;

    private ResultadoImportacionDto? _resultadoSimple;
    private ResultadoImportacionCombinadaDto? _resultadoCombinada;
    private bool _avisoHistorial;

    private bool _cargandoHistorial = true;
    private IReadOnlyList<HistorialImportacionDto> _historial = [];
    private readonly Dictionary<Guid, string> _usuariosPorId = [];

    private DefinicionPlantilla PlantillaActual => Plantillas.First(p => p.Id == _plantillaId);
    // Se resuelve una vez por página: ProgresoConMensajes recibe siempre la
    // misma lista, como cuando era un static readonly.
    private string[]? _mensajesAnalizando;
    private string[] MensajesAnalizando => _mensajesAnalizando ??=
        [Textos["AnalizandoLeyendo"].Value, Textos["AnalizandoDuplicados"].Value, Textos["AnalizandoValidando"].Value, Textos["AnalizandoCruzando"].Value];

    protected override async Task OnInitializedAsync()
    {
        // Decisión provisional (2026-11-02): solo el Administrador ve el DNI del plan completo EN PANTALLA; ver MascaraDni.
        // Falla cerrado. Los CSV de la importación maestra lo enmascaran siempre, también para él (decisión de Chris del
        // 2026-11-11): ImportacionEstructura no usa este permiso al construirlos.
        var estado = EstadoAutenticacion is null ? null : await EstadoAutenticacion;
        _dniCompleto = MascaraDni.PuedeVerCompleto(estado?.User);
        await CargarHistorialAsync();
    }

    private bool _dniCompleto;

    [CascadingParameter] private Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? EstadoAutenticacion { get; set; }

    private async Task CargarHistorialAsync()
    {
        if (_desechada) return;

        var version = ++_versionHistorial;
        // Se toma aquí, con la página viva: tras Dispose, _ciclo.Token lanza
        // ObjectDisposedException, pero este token ya tomado sigue diciendo
        // que se canceló.
        var token = _ciclo.Token;
        _cargandoHistorial = true;
        StateHasChanged();

        try
        {
            var historial = await Mediator.Send(new ObtenerHistorialImportacionesQuery(), token);
            if (version != _versionHistorial) return;

            var idsFaltantes = historial.Select(h => h.EjecutadaPorUsuarioId).Distinct()
                .Where(id => !_usuariosPorId.ContainsKey(id)).ToList();

            // Mismo patrón que Auditoria.razor.cs: la tanda entera toma la
            // puerta una vez, compitiendo por el mismo DbContext scoped que el
            // resto del layout, y tanto su espera como cada consulta se
            // cancelan con el token de la página.
            await PuertaAccesoDatos.EjecutarAsync(async () =>
            {
                foreach (var id in idsFaltantes)
                {
                    var usuario = await Mediator.Send(new ObtenerNombreCuentaQuery(id), token);
                    _usuariosPorId[id] = usuario?.NombreCompleto ?? usuario?.Email ?? Textos["UsuarioEliminado"].Value;
                    token.ThrowIfCancellationRequested();
                }
            }, token);

            if (version != _versionHistorial) return;
            _historial = historial;

            // Con una Asignación de Cartera acotada solo se ven las importaciones propias.
            // Proponemos la Combinada solo si la lectura inicial termina sin entradas visibles.
            if (version == 1 && historial.Count == 0 && PlantillaInicial is null &&
                !_plantillaElegida && _step == 1 && _nombreArchivo is null)
                _plantillaId = IdPlantillaCombinada;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // Página retirada: nadie va a leer el historial.
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Importación no pudo leer el historial de importaciones. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            if (version == _versionHistorial)
                _historial = [];
        }
        finally
        {
            if (version == _versionHistorial)
                _cargandoHistorial = false;
        }
    }

    private string NombreUsuario(Guid id) => _usuariosPorId.GetValueOrDefault(id, "—");

    private void IrAPaso(int paso)
    {
        // Con la escritura en vuelo el asistente se queda quieto: al volver, el
        // reporte tiene que caer sobre el mismo plan que se confirmó.
        if (_importando || paso > _pasoMaximoAlcanzado) return;
        _step = paso;
    }

    private void SeleccionarPlantilla(string plantillaId)
    {
        _plantillaElegida = true;
        if (plantillaId == _plantillaId) return;

        // Un plan pertenece a la plantilla con la que se analizó: cambiarla lo
        // descarta, igual que el progreso que dependía de él. Antes el plan de
        // la plantilla anterior seguía vivo y se podía confirmar —y registrar
        // en el historial— bajo el nombre de la nueva.
        _plantillaId = plantillaId;
        DescartarAnalisis();
        _pasoMaximoAlcanzado = 1;
    }

    // --- Plantillas como radiogroup de WAI-ARIA (mismo patrón que Reportes) ---

    private readonly ElementReference[] _referenciasPlantillas = new ElementReference[Plantillas.Count];

    // La plantilla que una flecha acaba de marcar y que aún no tiene el foco.
    // El foco se da DESPUÉS del render, cuando ya lleva tabindex="0": darlo
    // antes lo pondría en un botón que el propio render está a punto de cambiar.
    private int? _plantillaPorEnfocar;

    /// <summary>
    /// Flechas circulares en el orden de la rejilla: abajo/derecha a la
    /// siguiente, arriba/izquierda a la anterior. Marcar pasa por
    /// <see cref="SeleccionarPlantilla"/>, así que descarta el plan igual que
    /// el clic. Enter y Espacio no se tratan aquí: la opción es un
    /// <c>&lt;button&gt;</c> y el navegador los convierte en su clic.
    /// </summary>
    private void ManejarTeclaPlantilla(KeyboardEventArgs e, int indiceActual)
    {
        var destino = e.Key switch
        {
            "ArrowDown" or "ArrowRight" => (indiceActual + 1) % Plantillas.Count,
            "ArrowUp" or "ArrowLeft" => (indiceActual - 1 + Plantillas.Count) % Plantillas.Count,
            _ => -1
        };

        if (destino < 0) return;

        SeleccionarPlantilla(Plantillas[destino].Id);
        _plantillaPorEnfocar = destino;
    }

    // Al cambiar de paso, el control que tenía el foco («Continuar…», «Ver
    // plan…», el paso del indicador) desaparece con el paso anterior: sin
    // moverlo, teclado y lector de pantalla se quedan sin contexto. Cada paso
    // pinta un único <h2> con esta referencia (la cadena if/else de _step), y
    // el foco va a él cuando el paso pintado ya no es el último enfocado. El
    // paso inicial cuenta como enfocado: al entrar no se roba el foco.
    private ElementReference _tituloPaso;
    private int _pasoEnfocado = 1;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_step != _pasoEnfocado)
        {
            _pasoEnfocado = _step;
            await _tituloPaso.FocusAsync();
        }

        if (_plantillaPorEnfocar is not { } indice) return;

        _plantillaPorEnfocar = null;
        await _referenciasPlantillas[indice].FocusAsync();
    }

    /// <summary>Invalida el análisis en vuelo (si lo hay) y todo lo que colgaba de un plan.</summary>
    private void DescartarAnalisis()
    {
        // Cancelar, además de invalidar la versión: el análisis descartado devuelve su hueco del limitador (y el cupo
        // de su Tenant) en vez de retenerlo hasta terminar un trabajo que ya nadie va a pintar.
        _cicloAnalisis?.Cancel();
        _cicloAnalisis = null;
        _versionAnalisis++;
        _analizando = false;
        _nombreArchivo = null;
        _mensajeError = null;
        _planSimple = null;
        _planCombinada = null;
        _resultadoSimple = null;
        _resultadoCombinada = null;
        _avisoHistorial = false;
        _confirmado = false;
        _reemplazarExistentes = false;
        _filtroPlan = FiltroPlan.Todas;
    }

    // Los pasos solo avanzan desde el anterior (CWE-602, «validación solo en el cliente»): el botón existe únicamente en su paso, pero
    // el manejador no se fía de dónde venga el clic y vuelve a comprobar la condición en el servidor, como ContinuarARevisarPlan.
    private bool PuedeContinuarAAnalizar => _step == 1;

    // Del paso de revisión al de confirmación solo se llega con un plan analizado y estando en la revisión.
    private bool PuedeContinuarAConfirmar => _step == 3 && TienePlan;

    private void ContinuarAAnalizar()
    {
        if (!PuedeContinuarAAnalizar) return;
        _plantillaElegida = true;
        _step = 2;
        _pasoMaximoAlcanzado = Math.Max(_pasoMaximoAlcanzado, 2);
    }

    private async Task ManejarArchivoSeleccionadoAsync(InputFileChangeEventArgs e)
    {
        if (_desechada) return;

        var archivo = e.File;
        var plantilla = PlantillaActual;
        if (PlantillaActualBloqueada)
        {
            // Defensa en el servidor: el aviso ya lo dice, pero el clic no se fía de lo que pintó la página.
            DescartarAnalisis();
            _mensajeError = Textos["ErrorPlantillaCaeSinConfigurar"];
            return;
        }

        // Un archivo nuevo es un plan nuevo: lo revisado y confirmado sobre el
        // anterior deja de valer, y los pasos 3 y 4 se vuelven a ganar.
        DescartarAnalisis();
        var version = _versionAnalisis;
        _pasoMaximoAlcanzado = Math.Min(_pasoMaximoAlcanzado, 2);

        if (archivo.Size > plantilla.TamanoMaximoBytes)
        {
            ToastService.Mostrar(Textos["ToastTamanoMaximo", plantilla.TamanoMaximoBytes / (1024 * 1024)], TonoToast.Error);
            return;
        }

        _analizando = true;
        _nombreArchivo = archivo.Name;
        StateHasChanged();

        // Un token por análisis, ligado al de la página: lo cancela tanto retirar la página como descartar el análisis.
        using var cicloAnalisis = CancellationTokenSource.CreateLinkedTokenSource(_ciclo.Token);
        _cicloAnalisis = cicloAnalisis;
        var token = cicloAnalisis.Token;
        try
        {
            // T8b H3 (OWASP API4:2023, ASVS 4.0.3 V12.1.1): el archivo no se carga sin reservar antes su sitio en el
            // presupuesto de memoria del proceso, que comparten todos los Tenants. La reserva sigue viva mientras el análisis
            // usa el contenido y se suelta al salir del método; ningún handler del análisis reserva por su cuenta, así que
            // no se espera a sí misma.
            using var lectura = await ArchivoSubidoReservado.LeerAsync(archivo, PresupuestoMemoria, token);
            var contenido = lectura.Contenido;
            if (version != _versionAnalisis) return;

            // El hueco se pide después de recibir el archivo: una subida lenta no debe ocupar uno de los
            // pocos análisis concurrentes (el coste que se acota es el del análisis, no el de la subida).
            // El tope por Tenant se cuenta contra el Tenant que resuelve el servidor desde la sesión, nunca contra un
            // dato del navegador. Sin Tenant resuelto no se analiza: no hay cubo compartido para esas peticiones.
            if (TenantActual.TenantId is not { } tenantPropietarioId || tenantPropietarioId == Guid.Empty)
            {
                _mensajeError = Textos["ErrorAnalisisSinTenant"];
                return;
            }

            using var permiso = await Limitador.IntentarEntrarAsync(tenantPropietarioId, token);
            if (version != _versionAnalisis) return;
            if (permiso is null)
            {
                _mensajeError = Textos["ErrorAnalisisOcupado"];
                return;
            }

            PlanImportacionDto? planSimple = null;
            PlanImportacionCombinadaDto? planCombinada = null;
            switch (plantilla.Id)
            {
                case "cae":
                    planSimple = await Mediator.Send(new AnalizarImportacionExcelQuery(contenido), token);
                    break;
                case IdPlantillaClientes:
                    planSimple = await Mediator.Send(new AnalizarPlantillaClientesQuery(contenido), token);
                    break;
                case "documentos":
                    planSimple = await Mediator.Send(new AnalizarPlantillaDocumentosQuery(contenido), token);
                    break;
                case "combinada":
                    planCombinada = await Mediator.Send(new AnalizarPlantillaCombinadaQuery(contenido), token);
                    break;
            }

            if (version != _versionAnalisis) return;
            _planSimple = planSimple;
            _planCombinada = planCombinada;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Página retirada o análisis descartado con el análisis en vuelo: no hay a quién pintarlo.
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            // Saturación transitoria del proceso, no un fallo del archivo: no se leyó nada y se puede volver a subir.
            if (version != _versionAnalisis) return;
            _mensajeError = PresupuestoMemoriaAgotadoException.MensajeUsuario;
        }
        catch (LimiteHojaImportacionException ex)
        {
            if (version != _versionAnalisis) return;
            Logger.LogWarning("Archivo de importación rechazado: límite de {Limite} por hoja. {Diagnostico}",
                ex.Filas ? "filas" : "celdas", DiagnosticoExcepcion.Describir(ex));
            _mensajeError = Textos[ex.Filas ? "ErrorLimiteFilas" : "ErrorLimiteCeldas"];
        }
        catch (ArchivoRechazadoException)
        {
            if (version != _versionAnalisis) return;
            Logger.LogWarning("Archivo de importación rechazado por el inspector XLSX.");
            _mensajeError = Textos["ErrorLecturaArchivo"];
        }
        catch (Exception ex)
        {
            if (version != _versionAnalisis) return;
            // S-D-7: el nombre del archivo puede contener datos personales; al log van solo extensión y tamaño.
            Logger.LogError("Error al analizar un archivo {ExtensionArchivo} de {TamanoBytes} bytes con la plantilla {PlantillaId}. {Diagnostico}",
                ExtensionParaLog(archivo.Name), archivo.Size, plantilla.Id, DiagnosticoExcepcion.Describir(ex));
            _mensajeError = Textos["ErrorLecturaArchivo"];
        }
        finally
        {
            if (ReferenceEquals(_cicloAnalisis, cicloAnalisis))
                _cicloAnalisis = null;
            if (version == _versionAnalisis)
                _analizando = false;
        }
    }

    private bool TienePlan => _planSimple is not null || _planCombinada is not null;

    /// <summary>
    /// P1-E2b: hay un archivo analizado cuyo plan todavía no se ha importado (con lo que
    /// se haya marcado en el paso 4). Salir lo tira y obliga a volver a subirlo y
    /// revisarlo; lo lee AvisoCambiosSinGuardar. Tras importar hay reporte y ya no
    /// pregunta: los enlaces del paso 5 salen sin aviso.
    /// </summary>
    private bool HayCambiosSinGuardar => TienePlan && _resultadoSimple is null && _resultadoCombinada is null;

    private void ContinuarARevisarPlan()
    {
        if (!TienePlan) return;
        _step = 3;
        _pasoMaximoAlcanzado = Math.Max(_pasoMaximoAlcanzado, 3);
    }

    /// <summary>
    /// Altas que la escritura sí puede hacer. En las plantillas simples NO
    /// incluye las de Cliente empresarial y Centro con nombre nuevo: el análisis
    /// las lista, pero EjecutarImportacionCommandHandler nunca las crea (ver
    /// <see cref="AltasClienteCentroQueNoSeHaran"/>), así que la pantalla las
    /// cuenta aparte como «No se creará» (REC-106).
    /// </summary>
    private int TotalACrear => _planSimple is { } ps
        ? ps.Empresas.Count(e => !e.YaExiste) + ps.Trabajadores.Count(t => !t.YaExiste)
            + ps.Documentos.Count(d => !d.YaExiste) + ps.Asignaciones.Count(a => !a.YaExiste)
        : _planCombinada is { } pc
            ? pc.Clientes.Count(c => !c.YaExiste) + pc.Empresas.Count(e => !e.YaExiste)
                + pc.Centros.Count(c => !c.YaExiste) + pc.Trabajadores.Count(t => !t.YaExiste)
            : 0;

    private int TotalAdvertencias => _planSimple?.Advertencias.Count ?? _planCombinada?.Advertencias.Count ?? 0;
    private int TotalOmitidos => _planSimple?.Omitidos.Count ?? _planCombinada?.Omitidos.Count ?? 0;

    /// <summary>
    /// Altas de Cliente empresarial o Centro con nombre nuevo que el análisis
    /// lista y que la escritura NO hará. EjecutarImportacionCommandHandler solo
    /// reutiliza Cliente/Centro que ya existían: el Cliente empresarial exige
    /// CIF y el Centro una Empresa, y ni la Plantilla de Clientes ni la CAE
    /// completa recogen esos datos, así que cada una se omite con motivo
    /// explícito. El análisis (AnalizarPlantillaClientesQuery,
    /// AnalizarImportacionExcelQuery) no lo sabe; esta pantalla las saca de
    /// «se crearán» (<see cref="TotalACrear"/>) y las cuenta y pinta como «No
    /// se creará» (REC-106). Si el handler llega a crearlas, esto y sus textos
    /// tienen que irse con él.
    /// </summary>
    private int AltasClienteCentroQueNoSeHaran => _planSimple is { } ps
        ? ps.ClientesCentros.Count(c => !c.YaExisteCliente) + ps.ClientesCentros.Count(c => !c.YaExisteCentro)
        : 0;

    /// <summary>
    /// Filas que acabarán en Omitidos por lo anterior: una por nombre, no una
    /// por alta, porque el handler corta la fila (<c>continue</c>) en cuanto
    /// falta el Cliente empresarial — un nombre nuevo del todo es un único
    /// Omitido aunque cuente como dos altas.
    /// </summary>
    private int FilasClienteCentroQueSeOmitiran =>
        _planSimple?.ClientesCentros.Count(c => !c.YaExisteCliente || !c.YaExisteCentro) ?? 0;

    private string TextoFilasClienteCentroQueSeOmitiran
    {
        get
        {
            var filas = FilasClienteCentroQueSeOmitiran;
            return filas == 1 ? Textos["FilasOmitiranUno"].Value : Textos["FilasOmitiranVarios", filas].Value;
        }
    }

    /// <summary>Desglose del badge «No se creará»: cuántas son de Cliente empresarial y cuántas de Centro.</summary>
    private string? TituloBadgeNoSeCrearan => _planSimple is { ClientesCentros.Count: > 0 } ps
        ? Textos["TituloBadgeNoSeCrearan", ps.ClientesCentros.Count(c => !c.YaExisteCliente), ps.ClientesCentros.Count(c => !c.YaExisteCentro)].Value
        : null;

    private string TituloAvisoAltas => AltasClienteCentroQueNoSeHaran == 1
        ? Textos["AvisoAltasUna"].Value
        : Textos["AvisoAltasVarias", AltasClienteCentroQueNoSeHaran].Value;

    private string TituloConfirmacion
    {
        get
        {
            var noSeHaran = AltasClienteCentroQueNoSeHaran;
            if (noSeHaran == 0)
                return TotalACrear == 1
                    ? Textos["ConfirmacionSinOmitirUno"]
                    : Textos["ConfirmacionSinOmitir", TotalACrear];
            if (TotalACrear == 0)
                return Textos["ConfirmacionNinguna"];
            // «Como máximo»: la escritura aún puede omitir filas que dependían
            // de las que no se crean (una Asignación a un Centro nuevo).
            return TotalACrear == 1
                ? Textos["ConfirmacionComoMaximoUno"]
                : Textos["ConfirmacionComoMaximo", TotalACrear];
        }
    }

    private string DetalleConfirmacion => AltasClienteCentroQueNoSeHaran == 0
        ? Textos["DetalleConfirmacionSinOmitir", TotalOmitidos, TotalAdvertencias].Value
        : Textos["DetalleConfirmacionConOmitir", TextoFilasClienteCentroQueSeOmitiran, TotalOmitidos, TotalAdvertencias].Value;

    /// <summary>
    /// Efecto real de confirmar, para el diálogo: lo que se creará según el
    /// plan menos lo que el handler no hará, lo que se omitirá y que no hay
    /// vuelta atrás desde aquí. No promete deshacer: la importación no tiene
    /// operación inversa.
    /// </summary>
    private string MensajeDialogoImportar
    {
        get
        {
            var noSeHaran = AltasClienteCentroQueNoSeHaran;
            var partes = new List<string>
            {
                noSeHaran == 0 ? (TotalACrear == 1 ? Textos["DialogoSeCrearaUno"].Value : Textos["DialogoSeCrearan", TotalACrear].Value)
                    : TotalACrear == 0 ? Textos["DialogoNingunElemento"].Value
                    : TotalACrear == 1 ? Textos["DialogoComoMaximoUno"].Value
                    : Textos["DialogoComoMaximo", TotalACrear].Value
            };

            if (noSeHaran > 0)
                partes.Add(TextoFilasClienteCentroQueSeOmitiran);

            if (_planCombinada is not null)
                partes.Add(_reemplazarExistentes
                    ? Textos["DialogoReemplazara"].Value
                    : Textos["DialogoCompletara"].Value);

            if (TotalOmitidos > 0)
                partes.Add(TotalOmitidos == 1
                    ? Textos["DialogoOmitidosUno"].Value
                    : Textos["DialogoOmitidosVarios", TotalOmitidos].Value);
            partes.Add(Textos["DialogoSinDeshacer"]);

            return string.Join(" ", partes);
        }
    }

    /// <summary>
    /// Une las listas tipadas de cualquiera de los dos DTOs de plan en filas
    /// Crear/Aviso/Omitir homogéneas para la tabla del wizard — el mockup
    /// pide "Fila" (número de fila del Excel), pero eso solo lo llevan
    /// Advertencias/Omitidos hoy (ItemImportacionDto.Fila); las filas "Crear"
    /// no tienen un número de fila real que mostrar en el backend actual, así
    /// que no se inventa uno.
    /// </summary>
    private IReadOnlyList<FilaPlan> ProyectarFilas()
    {
        var filas = new List<FilaPlan>();

        if (_planSimple is { } ps)
        {
            // «No se creará», en ámbar: por construcción (ver
            // AltasClienteCentroQueNoSeHaran) toda fila que cae en estos dos
            // Where es una que EjecutarImportacionCommandHandler nunca creará, y
            // no cuenta en TotalACrear (REC-106). El motivo dice qué dato falta
            // y en qué hoja: la Plantilla de Clientes lee la hoja «Clientes»,
            // la CAE completa trae Centros_Plataformas.
            var origen = EsPlantillaClientes
                ? Textos["OrigenPlantillaClientes"].Value
                : Textos["OrigenHoja", NombreHojaCentrosPlataformas].Value;
            filas.AddRange(ps.ClientesCentros.Where(c => !c.YaExisteCliente).Select(c => new FilaPlan(c.Nombre, Textos["AccionNoSeCreara"], TonoBadge.Advertencia, Textos["MotivoNoSeCreaCliente", origen], TipoFilaPlan.NoSeCrea)));
            filas.AddRange(ps.ClientesCentros.Where(c => !c.YaExisteCentro).Select(c => new FilaPlan(c.Nombre, Textos["AccionNoSeCreara"], TonoBadge.Advertencia, Textos["MotivoNoSeCreaCentro", origen], TipoFilaPlan.NoSeCrea)));
            filas.AddRange(ps.Empresas.Where(e => !e.YaExiste).Select(e => new FilaPlan(e.RazonSocial, Textos["AccionCrearEmpresa"], TonoBadge.Exito, Textos["MotivoRazonSocialNueva"], TipoFilaPlan.Crear)));
            filas.AddRange(ps.Trabajadores.Where(t => !t.YaExiste).Select(t => new FilaPlan($"{t.Nombre} {t.Apellidos} ({t.Dni})", Textos["AccionCrearTrabajador"], TonoBadge.Exito, Textos["MotivoDniNuevo", t.RazonSocialEmpresa], TipoFilaPlan.Crear)));
            filas.AddRange(ps.Documentos.Where(d => !d.YaExiste).Select(d => new FilaPlan($"{d.Dni} — {d.NombreTipoDocumento}", Textos["AccionCrearDocumento"], TonoBadge.Exito, Textos["MotivoEmitido", d.FechaEmision.ToString("dd/MM/yyyy")], TipoFilaPlan.Crear)));
            filas.AddRange(ps.Asignaciones.Where(a => !a.YaExiste).Select(a => new FilaPlan($"{a.Dni} → {a.NombreCentro}", Textos["AccionCrearAsignacion"], TonoBadge.Exito, Textos["MotivoAsignacionNueva"], TipoFilaPlan.Crear)));
        }
        else if (_planCombinada is { } pc)
        {
            filas.AddRange(pc.Clientes.Where(c => !c.YaExiste).Select(c => new FilaPlan(c.RazonSocial, Textos["AccionCrearCliente"], TonoBadge.Exito, Textos["MotivoCifNuevo", c.Cif], TipoFilaPlan.Crear)));
            filas.AddRange(pc.Empresas.Where(e => !e.YaExiste).Select(e => new FilaPlan(e.RazonSocial, Textos["AccionCrearEmpresa"], TonoBadge.Exito, Textos["MotivoRazonSocialNueva"], TipoFilaPlan.Crear)));
            filas.AddRange(pc.Centros.Where(c => !c.YaExiste).Select(c => new FilaPlan(c.Nombre, Textos["AccionCrearCentro"], TonoBadge.Exito, Textos["MotivoClienteDelCentro", c.RazonSocialCliente], TipoFilaPlan.Crear)));
            filas.AddRange(pc.Trabajadores.Where(t => !t.YaExiste).Select(t => new FilaPlan($"{t.Nombre} {t.Apellidos} ({t.Dni})", Textos["AccionCrearTrabajador"], TonoBadge.Exito, Textos["MotivoDniNuevo", t.RazonSocialEmpresa], TipoFilaPlan.Crear)));
        }

        var advertencias = _planSimple?.Advertencias ?? _planCombinada?.Advertencias ?? [];
        var omitidos = _planSimple?.Omitidos ?? _planCombinada?.Omitidos ?? [];

        filas.AddRange(advertencias.Select(a => new FilaPlan(a.Descripcion, Textos["AccionAviso"], TonoBadge.Advertencia, a.Motivo, TipoFilaPlan.Aviso)));
        filas.AddRange(omitidos.Select(o => new FilaPlan(o.Descripcion, Textos["AccionOmitir"], TonoBadge.Peligro, o.Motivo, TipoFilaPlan.Omitir)));

        return filas;
    }

    private void ContinuarAConfirmar()
    {
        if (!PuedeContinuarAConfirmar) return;
        _step = 4;
        _pasoMaximoAlcanzado = Math.Max(_pasoMaximoAlcanzado, 4);
    }

    /// <summary>
    /// «Importar ahora» no escribe: abre el diálogo con el efecto real. La
    /// casilla del paso 4 dice que se revisó el plan; el diálogo dice qué va a
    /// pasar al escribirlo, que con estas plantillas no es lo que el plan cuenta.
    /// </summary>
    private void SolicitarImportacion()
    {
        if (!_confirmado || !HayCambiosSinGuardar || _importando) return;
        _mensajeError = null;
        _mostrarDialogoImportar = true;
    }

    private void CambiarVisibilidadDialogoImportar(bool visible)
    {
        // Con la escritura en vuelo el diálogo no se cierra (Escape incluido):
        // se cierra solo, al terminar.
        if (!visible && _importando) return;
        _mostrarDialogoImportar = visible;
    }

    private async Task ConfirmarImportacionAsync()
    {
        // Guarda de doble clic propia, levantada antes del primer await: la de
        // DialogoConfirmacion protege su botón, esta protege el comando.
        if (_importando || !_confirmado || !HayCambiosSinGuardar) return;

        // Todo lo que la escritura y su registro en el historial necesitan se
        // fija aquí: nada de lo que pase en pantalla mientras tanto lo cambia.
        var planSimple = _planSimple;
        var planCombinada = _planCombinada;
        var reemplazarExistentes = _reemplazarExistentes;
        var plantilla = PlantillaActual;
        // El historial exige un nombre no vacío (RegistrarHistorialImportacionCommandValidator).
        var nombreArchivo = string.IsNullOrWhiteSpace(_nombreArchivo)
            ? "(desconocido)"
            : _nombreArchivo[..Math.Min(_nombreArchivo.Length, 260)];

        _importando = true;
        _mensajeError = null;
        StateHasChanged();

        try
        {
            if (planSimple is not null)
            {
                var resultado = await Mediator.Send(new EjecutarImportacionCommand(planSimple));
                if (resultado.EsFallido)
                {
                    await RegistrarFalloAsync(plantilla, nombreArchivo, resultado.Error.Mensaje);
                    if (!_desechada)
                        _mensajeError = resultado.Error.Mensaje;
                    return;
                }

                var resultadoSimple = resultado.Valor;
                await RegistrarExitoAsync(plantilla, nombreArchivo,
                    resultadoSimple.ClientesCreados + resultadoSimple.CentrosCreados + resultadoSimple.EmpresasCreadas
                        + resultadoSimple.TrabajadoresCreados + resultadoSimple.DocumentosCreados + resultadoSimple.AsignacionesCreadas,
                    resultadoSimple.Advertencias.Count, resultadoSimple.Omitidos.Count);
                if (_desechada) return;
                _resultadoSimple = resultadoSimple;
            }
            else if (planCombinada is not null)
            {
                var resultado = await Mediator.Send(new EjecutarImportacionCombinadaCommand(planCombinada, reemplazarExistentes));
                if (resultado.EsFallido)
                {
                    await RegistrarFalloAsync(plantilla, nombreArchivo, resultado.Error.Mensaje);
                    if (!_desechada)
                        _mensajeError = resultado.Error.Mensaje;
                    return;
                }

                var resultadoCombinada = resultado.Valor;
                await RegistrarExitoAsync(plantilla, nombreArchivo,
                    resultadoCombinada.ClientesCreados + resultadoCombinada.EmpresasCreadas
                        + resultadoCombinada.CentrosCreados + resultadoCombinada.TrabajadoresCreados,
                    resultadoCombinada.Advertencias.Count, resultadoCombinada.Omitidos.Count);
                if (_desechada) return;
                _resultadoCombinada = resultadoCombinada;
            }

            if (_desechada) return;
            ToastService.Mostrar(Textos["ToastImportacionCompletada"], TonoToast.Exito);
            _step = 5;
            _pasoMaximoAlcanzado = Math.Max(_pasoMaximoAlcanzado, 5);
            await CargarHistorialAsync();
        }
        catch (Exception ex)
        {
            // S-D-7: sin el nombre del archivo en el log (puede contener datos personales).
            Logger.LogError("Excepción no controlada al importar un archivo {ExtensionArchivo} con la plantilla {PlantillaId}. {Diagnostico}",
                ExtensionParaLog(nombreArchivo), plantilla.Id, DiagnosticoExcepcion.Describir(ex));
            // Se persiste en HistorialImportacion.MensajeError: es dato, no se localiza.
            await RegistrarFalloAsync(plantilla, nombreArchivo, "Excepción no controlada durante la importación.");
            if (!_desechada)
                _mensajeError = Textos["ErrorImportacion"];
        }
        finally
        {
            if (!_desechada)
            {
                _importando = false;
                _mostrarDialogoImportar = false;
            }
        }
    }

    private Task RegistrarExitoAsync(DefinicionPlantilla plantilla, string nombreArchivo, int totalCreados, int totalAdvertencias, int totalOmitidos) =>
        RegistrarEnHistorialAsync(plantilla, nombreArchivo, exitosa: true,
            totalCreados, totalAdvertencias, totalOmitidos, mensajeError: null);

    private Task RegistrarFalloAsync(DefinicionPlantilla plantilla, string nombreArchivo, string mensaje) =>
        RegistrarEnHistorialAsync(plantilla, nombreArchivo, exitosa: false, 0, 0, 0, mensaje);

    private async Task RegistrarEnHistorialAsync(
        DefinicionPlantilla plantilla, string nombreArchivo, bool exitosa,
        int totalCreados, int totalAdvertencias, int totalOmitidos, string? mensajeError)
    {
        try
        {
            var resultado = await Mediator.Send(new RegistrarHistorialImportacionCommand(
                plantilla.NombreHistorial, nombreArchivo, exitosa,
                totalCreados, totalAdvertencias, totalOmitidos, mensajeError));
            if (resultado.EsExitoso) return;
            Logger.LogWarning("No se registró la importación en el historial. {Codigo}", resultado.Error.Codigo);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("No se pudo confirmar el registro de la importación en el historial. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }

        if (exitosa && !_desechada)
            _avisoHistorial = true;
    }

    private void EmpezarDeNuevo()
    {
        _step = 1;
        _pasoMaximoAlcanzado = 1;
        DescartarAnalisis();
    }

    public void Dispose()
    {
        // Las versiones se mueven para que ninguna respuesta que aún llegue se
        // pinte ni vuelva a tocar _ciclo (Token lanza ya desechado).
        _desechada = true;
        _versionAnalisis++;
        _versionHistorial++;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }
}
