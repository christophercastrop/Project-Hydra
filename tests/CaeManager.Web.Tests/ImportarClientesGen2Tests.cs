using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Importacion.Commands.RegistrarHistorialImportacion;
using CaeManager.Application.Importacion.Queries;
using CaeManager.Application.Importacion.Queries.ObtenerHistorialImportaciones;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Clientes.Pages;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using PaginaImportacion = CaeManager.Web.Features.Importacion.Pages.Importacion;

namespace CaeManager.Web.Tests;

/// <summary>
/// Importar Clientes contra su mockup Gen 2 («Importar Clientes
/// TALVEG.dc.html»). El propio mockup declara que /clientes/importar
/// (ImportarClientes.razor) solo redirige y que lo dibujado es el asistente
/// /importacion (Importacion.razor) con la Plantilla de Clientes empresariales elegida: esto
/// prueba ese asistente con ?plantilla=clientes, y la redirección.
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> qué consultas y comandos llegan al mediador,
/// con qué parámetros y cuántas veces; qué se pinta con lo que vuelve; y qué
/// pasa cuando las respuestas llegan fuera de orden, se pulsa dos veces o se
/// retira la página (<see cref="TaskCompletionSource"/>). El doble responde
/// según sus parámetros, como los handlers reales: el análisis devuelve el plan
/// del CONTENIDO del archivo que recibe (y falla con uno que no sabe leer); la
/// escritura aplica la regla de <c>EjecutarImportacionCommandHandler</c> para
/// Cliente/Centro —solo reutiliza los que ya existen, omite los demás con su
/// motivo, uno por fila— y su idempotencia por <c>OperacionId</c>; el
/// historial devuelve lo registrado, lo último primero y hasta su límite.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> el aspecto (bUnit no evalúa CSS), la autorización
/// real de la ruta (solo que el atributo sigue puesto), ni que los handlers
/// reales hagan lo que el doble imita — eso es de Application, integración y
/// del E2E <c>ImportarClientesTests</c>. Las columnas del paso 2 sí se comparan
/// con la plantilla real que genera <see cref="ClosedXmlPlantillaClientesService"/>.
/// </para>
/// </summary>
public partial class ImportarClientesGen2Tests : BunitContext
{
    /// <summary>ZonaSoltarArchivo y Modal importan módulos JS: quedan fuera de lo que se observa aquí.</summary>
    public ImportarClientesGen2Tests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private const string MotivoClienteNoExiste =
        "Este Cliente no existe todavía. Ahora requiere un CIF, que esta plantilla no recoge — créalo manualmente en Clientes.";

    private const string MotivoCentroNoExiste =
        "Este centro no existe todavía. Ahora requiere una Empresa asociada, que esta plantilla no recoge — créalo manualmente en Centros.";

    // ---------------------------------------------------------------- dobles

    private sealed class MediadorControlado(Func<object, CancellationToken, Task<object?>> responder) : IMediator
    {
        public List<(object Peticion, CancellationToken Token)> Recibidas { get; } = [];

        public IEnumerable<object> Enviados => Recibidas.Select(r => r.Peticion);

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidas.Add((request, cancellationToken));
            return (TResponse)(await responder(request, cancellationToken))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException("La página no envía peticiones sin respuesta.");

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("La página no envía peticiones sin tipo.");

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>El «servidor» del test: lo que un comando cambia, la siguiente consulta lo devuelve.</summary>
    private sealed class Escenario
    {
        private DateTime _reloj = new(2026, 9, 5, 9, 0, 0, DateTimeKind.Utc);

        /// <summary>Plan que devuelve cada análisis, por consulta y contenido del archivo recibido.</summary>
        public Dictionary<(Type Consulta, string Contenido), PlanImportacionDto> Planes { get; } = [];

        /// <summary>Plan que devuelve el análisis de la Combinada, por contenido del archivo recibido.</summary>
        public Dictionary<string, PlanImportacionCombinadaDto> PlanesCombinados { get; } = [];

        /// <summary>Clientes empresariales (Empresas con EsCritico) y Centros que ya existen: los únicos que el handler reutiliza.</summary>
        public HashSet<string> ClientesExistentes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> CentrosExistentes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<HistorialImportacionDto> Historial { get; } = [];

        private HashSet<Guid> OperacionesConfirmadas { get; } = [];

        /// <summary>Si devuelve una tarea, ESA es la respuesta (una foto vieja, un fallo).</summary>
        public Func<object, Task<object?>?> Interceptar { get; set; } = _ => null;

        /// <summary>Si devuelve una tarea, la petición espera a que el test la complete y después se responde como siempre.</summary>
        public Func<object, Task?> Retener { get; set; } = _ => null;

        /// <summary>
        /// Lo retenido ignora el token, como un handler que no observa la cancelación a tiempo: la respuesta llega tarde
        /// aunque el análisis se haya descartado, y es la guarda de versión la que impide pintarla.
        /// </summary>
        public bool RetenerIgnoraCancelacion { get; set; }

        public PlanImportacionDto Plan<TConsulta>(
            string contenido, IEnumerable<ClienteCentroImportadoDto> clientesCentros,
            IEnumerable<ItemImportacionDto>? omitidos = null, IEnumerable<EmpresaImportadaDto>? empresas = null)
        {
            var plan = new PlanImportacionDto(
                Guid.NewGuid(), [.. clientesCentros], [.. empresas ?? []], [], [], [], [], [.. omitidos ?? []]);
            Planes[(typeof(TConsulta), contenido)] = plan;
            return plan;
        }

        public PlanImportacionDto PlanDocumentos(
            string contenido, IEnumerable<DocumentoImportadoDto> documentos,
            IEnumerable<ItemImportacionDto>? omitidos = null, IEnumerable<ItemImportacionDto>? advertencias = null)
        {
            var plan = new PlanImportacionDto(
                Guid.NewGuid(), [], [], [], [.. documentos], [], [.. advertencias ?? []], [.. omitidos ?? []]);
            Planes[(typeof(AnalizarPlantillaDocumentosQuery), contenido)] = plan;
            return plan;
        }

        public PlanImportacionCombinadaDto PlanCombinado(string contenido, IEnumerable<ClienteImportadoDto> clientes)
        {
            var plan = new PlanImportacionCombinadaDto(Guid.NewGuid(), [.. clientes], [], [], [], [], []);
            PlanesCombinados[contenido] = plan;
            return plan;
        }

        public HistorialImportacionDto RegistrarEnHistorial(string plantilla, string archivo)
        {
            var entrada = new HistorialImportacionDto(Guid.NewGuid(), plantilla, archivo, _reloj = _reloj.AddMinutes(1),
                Guid.NewGuid(), true, 1, 0, 0, null);
            Historial.Add(entrada);
            return entrada;
        }

        public IReadOnlyList<HistorialImportacionDto> Foto(int limite) =>
            Historial.OrderByDescending(h => h.EjecutadaEnUtc).Take(limite).ToList();

        /// <summary>
        /// Como un handler real, lo retenido no ignora el token que recibe: si
        /// se cancela mientras la respuesta espera, la petición termina
        /// cancelada con ESE token, sin esperar a que el test abra la puerta.
        /// </summary>
        public async Task<object?> Responder(object peticion, CancellationToken token)
        {
            if (Interceptar(peticion) is { } respuesta)
                return await ConCancelacion(respuesta, token);

            if (Retener(peticion) is { } puerta)
            {
                if (RetenerIgnoraCancelacion) await puerta;
                else await ConCancelacion(Esperar(puerta), token);
            }

            return ResponderAhora(peticion);

            static async Task<object?> Esperar(Task tarea)
            {
                await tarea;
                return null;
            }
        }

        private static async Task<T> ConCancelacion<T>(Task<T> tarea, CancellationToken token)
        {
            var cancelada = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registro = token.Register(() => cancelada.TrySetCanceled(token));
            return await await Task.WhenAny(tarea, cancelada.Task);
        }

        private object? ResponderAhora(object peticion) =>
            peticion switch
            {
                AnalizarPlantillaClientesQuery q => Analizar(typeof(AnalizarPlantillaClientesQuery), q.ContenidoArchivo),
                AnalizarImportacionExcelQuery q => Analizar(typeof(AnalizarImportacionExcelQuery), q.ContenidoArchivo),
                AnalizarPlantillaDocumentosQuery q => Analizar(typeof(AnalizarPlantillaDocumentosQuery), q.ContenidoArchivo),
                AnalizarPlantillaCombinadaQuery q => PlanesCombinados.TryGetValue(Encoding.UTF8.GetString(q.ContenidoArchivo), out var plan)
                    ? plan
                    : throw new InvalidDataException("No es un libro que la Combinada sepa leer."),
                ObtenerHistorialImportacionesQuery q => Foto(q.Limite),
                EjecutarImportacionCommand c => Ejecutar(c.Plan),
                EjecutarImportacionCombinadaCommand c => EjecutarCombinada(c),
                RegistrarHistorialImportacionCommand c => Registrar(c),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
            };

        /// <summary>
        /// Responde según <see cref="EjecutarImportacionCombinadaCommand.ReemplazarExistentes"/>
        /// para que la pantalla no pueda pintar lo mismo con los dos valores:
        /// con él, cada Cliente empresarial que ya existía cuenta como
        /// actualizado; sin él, ninguno. Es una simplificación: el handler real
        /// solo actualiza lo que difiere y, sin reemplazar, completa lo vacío —
        /// eso se prueba en Application, no aquí.
        /// </summary>
        private static Result<ResultadoImportacionCombinadaDto> EjecutarCombinada(EjecutarImportacionCombinadaCommand c) =>
            Result.Exito(new ResultadoImportacionCombinadaDto(
                c.Plan.Clientes.Count(x => !x.YaExiste), c.ReemplazarExistentes ? c.Plan.Clientes.Count(x => x.YaExiste) : 0,
                0, 0, 0, 0, 0, 0, c.Plan.Advertencias, c.Plan.Omitidos));

        /// <summary>Como el handler: el plan sale de los bytes; un archivo que no sabe leer, excepción.</summary>
        private PlanImportacionDto Analizar(Type consulta, byte[] contenido) =>
            Planes.TryGetValue((consulta, Encoding.UTF8.GetString(contenido)), out var plan)
                ? plan
                : throw new InvalidDataException("No es un libro que esta plantilla sepa leer.");

        /// <summary>
        /// La regla de Cliente/Centro de EjecutarImportacionCommandHandler: nada
        /// se crea; lo que no existe se omite con su motivo, uno por fila (corta
        /// en cuanto falta el Cliente empresarial); el resultado lleva los
        /// omitidos del plan más los de la escritura. Confirmar dos veces la
        /// misma operación no escribe dos veces.
        /// </summary>
        private Result<ResultadoImportacionDto> Ejecutar(PlanImportacionDto plan)
        {
            if (!OperacionesConfirmadas.Add(plan.OperacionId))
                return Result.Exito(ResultadoImportacionDto.YaEjecutada());

            var omitidosEnEscritura = new List<ItemImportacionDto>();
            foreach (var fila in plan.ClientesCentros)
            {
                if (!ClientesExistentes.Contains(fila.Nombre))
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto("Centros_Plataformas", 0, fila.Nombre, MotivoClienteNoExiste));
                    continue;
                }

                if (!CentrosExistentes.Contains(fila.Nombre))
                    omitidosEnEscritura.Add(new ItemImportacionDto("Centros_Plataformas", 0, fila.Nombre, MotivoCentroNoExiste));
            }

            return Result.Exito(new ResultadoImportacionDto(
                0, 0, plan.Empresas.Count(e => !e.YaExiste), 0, plan.Documentos.Count(d => !d.YaExiste), 0,
                plan.Advertencias, [.. plan.Omitidos, .. omitidosEnEscritura]));
        }

        private Result Registrar(RegistrarHistorialImportacionCommand c)
        {
            Historial.Add(new HistorialImportacionDto(Guid.NewGuid(), c.Plantilla, c.NombreArchivo, _reloj = _reloj.AddMinutes(1),
                Guid.NewGuid(), c.Exitosa, c.TotalCreados, c.TotalAdvertencias, c.TotalOmitidos, c.MensajeError));
            return Result.Exito();
        }
    }

    /// <summary>
    /// Ningún usuario del historial se encuentra: la página pinta «(usuario
    /// eliminado)». Nada más se consulta. Registra cada búsqueda y puede
    /// retenerla hasta que el test la suelte.
    /// </summary>
    private sealed class BuscadorDeUsuariosVacio
    {
        public List<string> Buscados { get; } = [];

        /// <summary>Si devuelve una tarea, la búsqueda espera a que el test la complete.</summary>
        public Func<string, Task?> Retener { get; set; } = _ => null;

        public async Task<object?> BuscarAsync(string userId)
        {
            Buscados.Add(userId);
            if (Retener(userId) is { } puerta)
                await puerta;
            return null;
        }
    }

    /// <summary>
    /// Como el <c>BrowserFile</c> real: abrir con un límite menor que el
    /// tamaño lanza (así, un límite equivocado en la página —el de 512 KB por
    /// defecto— se ve aquí), y un token ya cancelado no abre nada.
    /// </summary>
    private sealed class ArchivoFalso(string nombre, byte[] contenido) : IBrowserFile
    {
        public string Name => nombre;
        public DateTimeOffset LastModified => new(2026, 9, 5, 0, 0, 0, TimeSpan.Zero);
        public long Size => contenido.LongLength;
        public string ContentType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            if (Size > maxAllowedSize)
                throw new IOException($"Supplied file with size {Size} bytes exceeds the maximum of {maxAllowedSize} bytes.");

            cancellationToken.ThrowIfCancellationRequested();
            return new MemoryStream(contenido);
        }
    }

    // ---------------------------------------------------------------- arnés

    private readonly BuscadorDeUsuariosVacio _usuarios = new();

    private sealed class PlantillaCaeConfiguradaFalsa(bool configurada) : IPlantillaCaeCompletaConfigurada
    {
        public bool EstaConfigurada => configurada;
    }

    /// <summary>Por defecto la plantilla CAE completa está configurada; un test puede apagarla en <c>antesDeRenderizar</c>.</summary>
    private bool _plantillaCaeConfigurada = true;

    /// <param name="antesDeRenderizar">Corre con los servicios ya registrados y la página aún sin inicializar.</param>
    private (IRenderedComponent<PaginaImportacion> Cut, MediadorControlado Mediador) Renderizar(
        Escenario escenario, string url = "importacion?plantilla=clientes", Action? antesDeRenderizar = null)
    {
        var mediador = new MediadorControlado((peticion, token) => peticion is ObtenerNombreCuentaQuery nombre
            ? _usuarios.BuscarAsync(nombre.UsuarioId.ToString())
            : escenario.Responder(peticion, token));
        Services.AddOptions<CaeManager.Infrastructure.Importacion.OpcionesLimitesImportacion>();
        Services.AddSingleton<CaeManager.Infrastructure.Importacion.LimitadorAnalisisImportacion>();
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(TenantImportacion));
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddSingleton<IPlantillaCaeCompletaConfigurada>(_ => new PlantillaCaeConfiguradaFalsa(_plantillaCaeConfigurada));
        Services.AddScoped<ToastService>();
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddSingleton<IPresupuestoMemoriaDocumentos>(_presupuestoMemoria);
        Services.AddLogging();
        Services.AddLocalization();
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        antesDeRenderizar?.Invoke();

        var cut = Render<PaginaImportacion>();
        return (cut, mediador);
    }

    private static readonly Guid TenantImportacion = Guid.NewGuid();

    private static readonly string[] OrdenPlantillas = ["cae", "clientes", "combinada", "documentos"];

    private static IElement OpcionPlantilla(IRenderedComponent<PaginaImportacion> cut, string id) =>
        cut.Find($"[role=radiogroup] [data-plantilla='{id}'] [role=radio]");

    private IEnumerable<JSRuntimeInvocation> PeticionesDeFoco() =>
        JSInterop.Invocations.Where(i => i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase));

    private static string Metrica(IRenderedComponent<PaginaImportacion> cut, string etiqueta) =>
        Texto(cut.FindAll(".tarjeta-metrica")
            .Single(t => Texto(t.QuerySelector(".tarjeta-metrica-etiqueta")!) == etiqueta).QuerySelector(".tarjeta-metrica-valor")!);

    /// <summary>
    /// Entra y sale de la puerta de datos. La puerta atiende por orden de
    /// llegada, así que esto termina DESPUÉS de lo que la página tuviera ya en
    /// cola; con tope, para que un fallo sea un rojo y no un cuelgue.
    /// </summary>
    private Task PasarPorLaPuertaDeDatos() =>
        Services.GetRequiredService<PuertaAccesoDatos>().EjecutarAsync(() => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));

    private static string Normalizar(string texto) => Regex.Replace(texto, @"\s+", " ").Trim();

    private static string Texto(IElement elemento) => Normalizar(elemento.TextContent);

    private static IElement Boton(IRenderedComponent<PaginaImportacion> cut, string texto) =>
        cut.FindAll("button").Single(b => Texto(b) == texto);

    private static Task Pulsar(IRenderedComponent<PaginaImportacion> cut, string texto) =>
        Boton(cut, texto).ClickAsync(new MouseEventArgs());

    private static IElement PasoDelIndicador(IRenderedComponent<PaginaImportacion> cut, string nombre) =>
        cut.FindAll("button.paso-importacion").Single(b => Texto(b).EndsWith(nombre, StringComparison.Ordinal));

    private static IElement BotonDelDialogo(IRenderedComponent<PaginaImportacion> cut, string texto) =>
        cut.FindAll(".modal-pie button").Single(b => Texto(b) == texto);

    private static string TituloDeLaSeccion(IRenderedComponent<PaginaImportacion> cut) =>
        Texto(cut.Find("h2.titulo-seccion-importacion"));

    /// <summary>
    /// Entrega un archivo al OnChange del InputFile tal como lo haría el
    /// navegador (selector, arrastrar o pegar). No se espera aquí: si el
    /// análisis está retenido, la tarea queda pendiente hasta soltarlo.
    /// </summary>
    private static Task Subir(IRenderedComponent<PaginaImportacion> cut, string nombre, string contenido)
    {
        var entrada = cut.FindComponent<InputFile>();
        var archivo = new ArchivoFalso(nombre, Encoding.UTF8.GetBytes(contenido));
        return cut.InvokeAsync(() => entrada.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([archivo])));
    }

    private static Task MarcarRevisado(IRenderedComponent<PaginaImportacion> cut) =>
        cut.Find("label.casilla-confirmacion-importacion input").ChangeAsync(new ChangeEventArgs { Value = true });

    private static async Task LlevarAConfirmarAsync(IRenderedComponent<PaginaImportacion> cut, string archivo, string contenido)
    {
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, archivo, contenido);
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");
    }

    private static T Campo<T>(PaginaImportacion instancia, string nombre) =>
        (T)(typeof(PaginaImportacion).GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Importacion ya no tiene el campo {nombre}: el test ha dejado de observar lo que dice."))
        .GetValue(instancia)!;

    /// <summary>Invoca un método privado sin parámetros de <see cref="PaginaImportacion"/> por reflexión, para simular una llamada tardía que ningún botón dispara ya.</summary>
    private static Task InvocarAsync(PaginaImportacion instancia, string nombre) =>
        (Task)(typeof(PaginaImportacion).GetMethod(nombre, BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
            ?? throw new InvalidOperationException($"Importacion ya no tiene el método {nombre}: el test ha dejado de observar lo que dice."))
        .Invoke(instancia, null)!;

    private static ClienteCentroImportadoDto Fila(string nombre, bool yaExisteCliente = false, bool yaExisteCentro = false) =>
        new(nombre, false, null, null, yaExisteCliente, yaExisteCentro);

    private static TaskCompletionSource Puerta() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---------------------------------------------------------------- ruta y cabecera

    [Fact]
    public void La_ruta_de_Clientes_redirige_al_asistente_con_su_plantilla_y_las_dos_siguen_exigiendo_carga_masiva()
    {
        Render<ImportarClientes>();

        Services.GetRequiredService<NavigationManager>().Uri
            .Should().EndWith("/importacion?plantilla=clientes", "el mockup declara que /clientes/importar solo redirige (H-1)");

        foreach (var pagina in new[] { typeof(ImportarClientes), typeof(PaginaImportacion) })
            pagina.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Should().ContainSingle().Which.Roles.Should().Be(Roles.ConCargaMasivaCsv, $"{pagina.Name} conserva su regla de rol");
    }

    /// <summary>
    /// Decisión del 2026-09-24 (DNI residual, S3, mantener): el plan de importación enseña el DNI
    /// porque es la clave de cruce de la importación (duplicados, Documentos y Asignaciones se
    /// referencian por DNI) y el dato viene del fichero que acaba de subir quien lo ve. Esa
    /// justificación solo vale mientras la pantalla sea exclusiva del Administrador del Tenant
    /// propietario: ningún rol que un Operador CAE externo pueda recibir por delegación
    /// (Coordinador CAE, Gestor CAE, Consulta) ni Dirección CAE puede llegar a ella. Si esta regla
    /// de rol se abre, la decisión sobre el DNI del plan hay que volver a tomarla.
    /// </summary>
    [Fact]
    public void El_plan_de_importacion_con_DNI_completo_sigue_siendo_exclusivo_del_Administrador()
    {
        var roles = typeof(PaginaImportacion).GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Should().ContainSingle().Which.Roles!
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        roles.Should().BeEquivalentTo(Roles.ConCargaMasivaCsv.Split(','),
            "la página la abren los roles de carga masiva (2026-11-01); GestorCae, Consulta y Cliente no");
        roles.Should().NotIntersectWith([Roles.GestorCae, Roles.Consulta, Roles.Cliente]);

        foreach (var rol in Roles.Todos)
        {
            var usuario = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, rol)], "prueba"));
            CaeManager.Web.Features.Importacion.MascaraDni.PuedeVerCompleto(usuario).Should().Be(rol == Roles.Administrador,
                "el DNI completo del plan solo está justificado para el Administrador (decisión S3, 2026-09-24); "
                + "Dirección CAE y Coordinador CAE lo ven enmascarado (decisión PROVISIONAL del 2026-11-02, pendiente de Chris)");
        }
        CaeManager.Web.Features.Importacion.MascaraDni.PuedeVerCompleto(null).Should().BeFalse("sin usuario falla cerrado");
    }

    [Fact]
    public async Task Desde_Clientes_la_cabecera_es_la_del_mockup_y_ofrece_volver_a_Clientes()
    {
        var (cut, _) = Renderizar(new Escenario());

        Texto(cut.Find("h1.titulo-pagina")).Should().Be("Importar Clientes");
        Texto(cut.Find(".cabecera-pagina-kicker")).Should().Be("Configuración");
        var volver = cut.Find("a.enlace-volver-importacion");
        volver.GetAttribute("href").Should().Be("/clientes");
        Texto(volver).Should().Be("Volver a Clientes");
        Texto(cut.Find(".miga-importacion")).Should().Be("Negocio → Clientes → Importar Clientes");
        OpcionPlantilla(cut, "clientes").GetAttribute("aria-checked").Should().Be("true");

        await OpcionPlantilla(cut, "documentos").ClickAsync(new MouseEventArgs());

        Texto(cut.Find("h1.titulo-pagina")).Should().Be("Importar datos",
            "con otra plantilla ya no se están importando Clientes");
        Texto(cut.Find("a.enlace-volver-importacion")).Should().Be("Volver a Clientes", "se sigue habiendo llegado desde Clientes");
    }

    [Fact]
    public void Sin_venir_de_Clientes_es_la_cabecera_de_Importar_datos_sin_vuelta_a_Clientes()
    {
        var escenario = new Escenario();
        escenario.RegistrarEnHistorial("CAE completa", "cartera.xlsx");
        var (cut, _) = Renderizar(escenario, url: "importacion");

        Texto(cut.Find("h1.titulo-pagina")).Should().Be("Importar datos");
        cut.FindAll("a.enlace-volver-importacion").Should().BeEmpty();
        cut.WaitForAssertion(() => cut.FindAll(".plantilla-item-historial").Should().ContainSingle());
        OpcionPlantilla(cut, "cae").GetAttribute("aria-checked").Should().Be("true");
    }

    [Fact]
    public void Sin_importaciones_visibles_se_propone_la_Combinada()
    {
        var (cut, _) = Renderizar(new Escenario(), url: "importacion");

        cut.WaitForAssertion(() => OpcionPlantilla(cut, "combinada").GetAttribute("aria-checked").Should().Be("true"));
        cut.FindAll("[role=radio][aria-checked=true]").Should().ContainSingle();
    }

    [Fact]
    public async Task El_historial_vacio_tardio_propone_la_Combinada_y_permite_continuar_con_ella()
    {
        var historial = Puerta();
        var escenario = new Escenario { Retener = p => p is ObtenerHistorialImportacionesQuery ? historial.Task : null };
        var (cut, _) = Renderizar(escenario, url: "importacion");
        OpcionPlantilla(cut, "cae").GetAttribute("aria-checked").Should().Be("true");

        historial.SetResult();

        cut.WaitForAssertion(() => cut.FindAll(".vacio-historial-importacion").Should().ContainSingle());
        OpcionPlantilla(cut, "combinada").GetAttribute("tabindex").Should().Be("0");
        await Pulsar(cut, "Continuar con Combinada");
        cut.FindAll(".hojas-combinada-importacion").Should().ContainSingle();
    }

    [Theory]
    [InlineData("clientes")]
    [InlineData("cae")]
    public async Task Se_respeta_la_plantilla_elegida_mientras_carga_el_historial(string plantilla)
    {
        var historial = Puerta();
        var escenario = new Escenario { Retener = p => p is ObtenerHistorialImportacionesQuery ? historial.Task : null };
        var (cut, _) = Renderizar(escenario, url: "importacion");

        await OpcionPlantilla(cut, plantilla).ClickAsync(new MouseEventArgs());
        historial.SetResult();

        cut.WaitForAssertion(() => cut.FindAll(".vacio-historial-importacion").Should().ContainSingle());
        OpcionPlantilla(cut, plantilla).GetAttribute("aria-checked").Should().Be("true");
    }

    [Fact]
    public async Task Al_volver_del_paso_dos_se_conserva_la_plantilla_confirmada_aunque_el_historial_llegue_tarde()
    {
        var historial = Puerta();
        var escenario = new Escenario { Retener = p => p is ObtenerHistorialImportacionesQuery ? historial.Task : null };
        var (cut, _) = Renderizar(escenario, url: "importacion");

        await Pulsar(cut, "Continuar con Importación CAE completa");
        await Pulsar(cut, "← Cambiar plantilla");
        historial.SetResult();

        cut.WaitForAssertion(() => cut.FindAll(".vacio-historial-importacion").Should().ContainSingle());
        OpcionPlantilla(cut, "cae").GetAttribute("aria-checked").Should().Be("true");
    }

    [Fact]
    public void Si_falla_la_lectura_del_historial_se_conserva_la_CAE_completa()
    {
        var escenario = new Escenario
        {
            Interceptar = p => p is ObtenerHistorialImportacionesQuery
                ? Task.FromException<object?>(new InvalidOperationException("Historial no disponible"))
                : null
        };
        var (cut, _) = Renderizar(escenario, url: "importacion");

        cut.WaitForAssertion(() => cut.FindAll(".vacio-historial-importacion").Should().ContainSingle());
        OpcionPlantilla(cut, "cae").GetAttribute("aria-checked").Should().Be("true");
    }

    [Fact]
    public void La_plantilla_del_enlace_manda_aunque_no_haya_importaciones()
    {
        var (cut, _) = Renderizar(new Escenario(), url: "importacion?plantilla=clientes");

        cut.WaitForAssertion(() => cut.FindAll(".vacio-historial-importacion").Should().ContainSingle());
        OpcionPlantilla(cut, "clientes").GetAttribute("aria-checked").Should().Be("true");
    }

    // ---------------------------------------------------------------- paso 1 y 2

    [Fact]
    public void La_tarjeta_de_Clientes_dice_lo_que_hace_la_plantilla_y_su_limite_real()
    {
        var (cut, _) = Renderizar(new Escenario());

        var clientes = cut.Find("[data-plantilla='clientes']");
        Texto(clientes.QuerySelector(".descripcion-tarjeta-plantilla")!).Should()
            .Contain("No recoge CIF ni Empresa").And.NotContain("datos fiscales",
                "la plantilla no recoge el CIF: prometer sus datos fiscales sería falso");
        Texto(clientes.QuerySelector(".limite-tarjeta-plantilla")!).Should().Be(".xlsx · máx. 5 MB");
        clientes.QuerySelector("a.enlace-plantilla-blanco")!.GetAttribute("href").Should().Be("/clientes/plantilla.xlsx");

        var cae = cut.Find("[data-plantilla='cae']");
        Texto(cae.QuerySelector(".limite-tarjeta-plantilla")!).Should().Be(".xlsx · máx. 10 MB");
        cae.QuerySelector("a.enlace-plantilla-blanco").Should().BeNull("la CAE completa procesa un archivo que ya existe");

        Texto(cut.Find(".vacio-historial-importacion")).Should().Be("Todavía no se ha ejecutado ninguna importación.");
    }

    /// <summary>
    /// REC-106 (Project-Hydra-Negocio/tecnico/reconciliacion/REGISTRO-REC.md):
    /// Centros_Plataformas no da de alta Cliente ni Centro nuevos desde Fase
    /// 10 (exigen CIF/Empresa que este libro no recoge), así que la tarjeta no
    /// puede seguir prometiendo que sirve para arrancar una cartera desde
    /// cero — eso es "combinada", la única de las cuatro que sí recoge CIF y
    /// Empresa.
    /// </summary>
    [Fact]
    public void La_tarjeta_de_CAE_completa_no_promete_arrancar_una_cartera_nueva()
    {
        var (cut, _) = Renderizar(new Escenario(), url: "importacion");

        var descripcion = Texto(cut.Find("[data-plantilla='cae'] .descripcion-tarjeta-plantilla"));
        descripcion.Should().Contain("ya existe").And.Contain("Combinada")
            .And.NotContain("arrancar").And.NotContain("cartera entera",
                "Centros_Plataformas no puede dar de alta un Cliente o Centro nuevo: no es la vía de bootstrap");
    }

    [Fact]
    public async Task Las_columnas_del_paso_2_son_las_de_la_plantilla_que_se_descarga()
    {
        var (cut, _) = Renderizar(new Escenario());
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        using var libro = new XLWorkbook(new MemoryStream(new ClosedXmlPlantillaClientesService(null!, null!).GenerarPlantilla()));
        var hoja = libro.Worksheets.Should().ContainSingle().Subject;
        hoja.Name.Should().Be("Clientes");
        Texto(cut.Find(".cabecera-columnas-plantilla")).Should().Be("Columnas que espera la hoja «Clientes»");

        var filas = cut.FindAll("tr[data-columna-plantilla]")
            .Select(f => f.QuerySelectorAll("td").Select(Texto).ToArray()).ToList();

        filas.Select(f => f[0]).Should().Equal(
            Enumerable.Range(1, 4).Select(c => hoja.Cell(1, c).GetString()),
            "los rótulos tienen que ser los de la cabecera que escribe GenerarPlantilla");
        hoja.Cell(1, 5).IsEmpty().Should().BeTrue("la plantilla no tiene más columnas que las que se enseñan");
        filas.Skip(1).Select(f => f[1]).Should().Equal(
            Enumerable.Range(2, 3).Select(c => hoja.Cell(2, c).GetString()),
            "los ejemplos de las columnas opcionales son los de la fila de ejemplo de la plantilla");
        filas.Select(f => f[2]).Should().Equal(["Sí", "No", "No", "No"], "el lector solo exige el nombre");
        Texto(cut.Find(".nota-columnas-plantilla")).Should().Contain("una con datos y sin nombre se omite con su motivo");
    }

    [Fact]
    public async Task Con_otra_plantilla_el_paso_2_no_enseña_las_columnas_de_Clientes()
    {
        var (cut, _) = Renderizar(new Escenario(), url: "importacion?plantilla=cae");
        await Pulsar(cut, "Continuar con Importación CAE completa");

        cut.FindAll(".columnas-plantilla-importacion").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- plan

    [Fact]
    public async Task El_plan_no_cuenta_como_creaciones_las_altas_de_Clientes_que_la_escritura_no_hara()
    {
        var escenario = new Escenario();
        escenario.ClientesExistentes.Add("Refrielectric S.L.");
        escenario.Plan<AnalizarPlantillaClientesQuery>("levante",
        [
            Fila("Instalaciones Vidal S.L."),
            Fila("Refrielectric S.L.", yaExisteCliente: true),
            Fila("Frío Turia S.A.", yaExisteCliente: true, yaExisteCentro: true)
        ]);
        var (cut, mediador) = Renderizar(escenario);

        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "clientes-levante.xlsx", "levante");
        mediador.Enviados.OfType<AnalizarPlantillaClientesQuery>().Should().ContainSingle()
            .Which.ContenidoArchivo.Should().Equal(Encoding.UTF8.GetBytes("levante"), "se analiza el archivo que se subió");
        await Pulsar(cut, "Ver plan de importación");

        cut.FindAll(".badges-resumen-plan .badge").Select(Texto).Should().Equal(
            ["0 se crearán", "3 no se crearán", "0 con aviso", "0 se omitirán"],
            "1 Cliente y 2 Centros con nombre nuevo que la escritura omite no son creaciones (REC-106)");
        var badges = cut.FindAll(".badges-resumen-plan .badge");
        badges[0].GetAttribute("class").Should().Contain("badge-exito", "«se crearán» solo cuenta lo que sí se escribe");
        badges[1].GetAttribute("class").Should().Contain("badge-advertencia");
        badges[1].GetAttribute("title").Should().Be("1 Clientes y 2 Centros con nombre nuevo");
        cut.Find(".cabecera-revision-plan h2").GetAttribute("aria-describedby").Should()
            .Be("plan-archivo plan-crear plan-no-crear plan-avisos plan-omitir");
        Texto(cut.Find("#plan-no-crear")).Should().Be("3 no se crearán");
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr").Select(f => f.QuerySelectorAll("td").Select(Texto).ToArray())
            .Should().BeEquivalentTo(new[]
            {
                new[] { "Instalaciones Vidal S.L.", "No se creará", "La plantilla de Clientes no recoge CIF, y el Cliente lo exige. Créalo a mano en Clientes." },
                new[] { "Instalaciones Vidal S.L.", "No se creará", "La plantilla de Clientes no recoge Empresa, y el Centro la exige. Créalo a mano en Centros." },
                new[] { "Refrielectric S.L.", "No se creará", "La plantilla de Clientes no recoge Empresa, y el Centro la exige. Créalo a mano en Centros." }
            }, o => o.WithStrictOrdering());
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr").Select(f => f.GetAttribute("data-tipo-fila-plan"))
            .Should().OnlyContain(t => t == "NoSeCrea");
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr .badge").Select(b => b.GetAttribute("class"))
            .Should().OnlyContain(clase => clase!.Contains("badge-advertencia"),
                "las tres filas son altas de Cliente/Centro que el handler nunca hará: ninguna debe pintarse en verde");

        Texto(cut.Find(".titulo-aviso-altas")).Should().Be("3 altas de Cliente o Centro no se harán al importar.");
        Texto(cut.Find(".detalle-aviso-altas")).Should().Be(
            "Las 2 filas de Cliente o Centro con un nombre que todavía no existe se omitirán: esta importación no recoge " +
            "el CIF que exige el alta de un Cliente ni la Empresa que exige la de un Centro. Dalos de alta a mano en Clientes y Centros.",
            "dos filas —no tres altas— porque el handler omite una vez por fila");
    }

    [Fact]
    public async Task Si_todos_los_nombres_ya_existen_no_hay_aviso_de_altas()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("existentes", [Fila("Refrielectric S.L.", true, true)]);
        var (cut, _) = Renderizar(escenario);

        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "existentes.xlsx", "existentes");
        await Pulsar(cut, "Ver plan de importación");

        cut.FindAll(".badges-resumen-plan .badge").Select(Texto).Should().Equal(["0 se crearán", "0 con aviso", "0 se omitirán"],
            "sin altas que no vayan a hacerse no aparece el badge «no se crearán»");
        cut.Find(".badges-resumen-plan .badge").GetAttribute("class").Should().Contain("badge-exito");
        cut.FindAll(".aviso-altas-importacion").Should().BeEmpty();
    }

    [Fact]
    public async Task En_la_CAE_completa_el_plan_separa_las_altas_que_si_se_haran_de_las_que_no()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarImportacionExcelQuery>("cae", [Fila("Obra Norte")], empresas: [new EmpresaImportadaDto("Montajes Ebro S.A.", false)]);
        var (cut, _) = Renderizar(escenario, url: "importacion?plantilla=cae");

        await Pulsar(cut, "Continuar con Importación CAE completa");
        await Subir(cut, "cae.xlsx", "cae");
        await Pulsar(cut, "Ver plan de importación");

        cut.FindAll(".badges-resumen-plan .badge").Select(Texto).Take(2).Should().Equal(["1 se crearán", "2 no se crearán"],
            "solo el alta de Empresa se escribe; Cliente y Centro de Centros_Plataformas no (REC-106)");
        Texto(cut.Find(".titulo-aviso-altas")).Should().Be("2 altas de Cliente o Centro no se harán al importar.");
        var filasPlan = cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr");

        var filasNoSeCrea = filasPlan.Where(f => f.GetAttribute("data-tipo-fila-plan") == "NoSeCrea").ToList();
        filasNoSeCrea.Select(f => f.QuerySelectorAll("td").Select(Texto).ToArray()).Should().BeEquivalentTo(new[]
        {
            new[] { "Obra Norte", "No se creará", "La hoja «Centros_Plataformas» no recoge CIF, y el Cliente lo exige. Créalo a mano en Clientes." },
            new[] { "Obra Norte", "No se creará", "La hoja «Centros_Plataformas» no recoge Empresa, y el Centro la exige. Créalo a mano en Centros." }
        }, o => o.WithStrictOrdering());
        filasNoSeCrea.Select(f => f.QuerySelector(".badge")!.GetAttribute("class"))
            .Should().OnlyContain(clase => clase!.Contains("badge-advertencia"),
                "Centros_Plataformas nunca da de alta Cliente ni Centro: no deben pintarse en verde");

        var filaCrearEmpresa = filasPlan.Single(f => Texto(f.QuerySelectorAll("td")[1]) == "Crear empresa");
        filaCrearEmpresa.QuerySelector(".badge")!.GetAttribute("class").Should().Contain("badge-exito",
            "esta alta sí la hace el handler: sigue siendo un éxito garantizado");

        await Pulsar(cut, "Continuar a confirmar");
        Texto(cut.Find(".titulo-aviso-confirmacion")).Should().Be(
            "Se creará como máximo 1 elemento. Esta acción escribe datos reales.");
    }

    // ---------------------------------------------------------------- confirmar y escribir

    [Fact]
    public async Task Importar_ahora_pide_confirmacion_con_el_efecto_real_y_cancelar_no_escribe_nada()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("levante", [Fila("Instalaciones Vidal S.L.")],
            omitidos: [new ItemImportacionDto("Clientes", 14, "Montajes Ebro S.A.", "Nombre duplicado dentro del propio archivo.")]);
        var (cut, mediador) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "clientes-levante.xlsx", "levante");

        Texto(cut.Find(".titulo-aviso-confirmacion")).Should().Be("No se creará ningún elemento.");
        Texto(cut.Find(".detalle-aviso-confirmacion")).Should().StartWith(
            "La fila de Cliente o Centro con un nombre que todavía no existe se omitirá:");
        cut.FindAll("label.opcion-reemplazar-importacion").Should().BeEmpty("solo la Combinada actualiza lo existente");
        Boton(cut, "Importar ahora").HasAttribute("disabled").Should().BeTrue("hasta marcar la casilla de revisión");

        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");

        Texto(cut.Find(".modal-contenido h2")).Should().Be("¿Importar este archivo?");
        Texto(cut.Find(".modal-cuerpo p")).Should().Be(
            "No se creará ningún elemento. La fila de Cliente o Centro con un nombre que todavía no existe se omitirá: " +
            "esta importación no recoge el CIF que exige el alta de un Cliente ni la Empresa que exige la de un Centro. " +
            "La fila que el análisis ya descartó no se toca. " +
            "Lo que se escriba no se deshace desde esta pantalla; el resultado queda en el historial de importaciones.");
        mediador.Enviados.OfType<EjecutarImportacionCommand>().Should().BeEmpty("abrir el diálogo no escribe");

        await BotonDelDialogo(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-contenido").Should().BeEmpty();
        TituloDeLaSeccion(cut).Should().Be("Confirmar importación");
        mediador.Enviados.OfType<EjecutarImportacionCommand>().Should().BeEmpty("cancelar no escribe");
    }

    [Fact]
    public async Task Confirmar_escribe_una_sola_vez_el_plan_analizado_y_el_reporte_cuadra_con_lo_anunciado()
    {
        var escenario = new Escenario();
        escenario.ClientesExistentes.Add("Refrielectric S.L.");
        var plan = escenario.Plan<AnalizarPlantillaClientesQuery>("levante",
            [Fila("Instalaciones Vidal S.L."), Fila("Refrielectric S.L.", yaExisteCliente: true)]);
        var escritura = Puerta();
        escenario.Retener = p => p is EjecutarImportacionCommand ? escritura.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "clientes-levante.xlsx", "levante");
        await MarcarRevisado(cut);
        // No se espera a ciegas: con la escritura retenida, un «Importar ahora»
        // que escribiera sin diálogo dejaría este clic colgado para siempre.
        var abrir = Pulsar(cut, "Importar ahora");
        abrir.IsCompleted.Should().BeTrue("«Importar ahora» solo abre el diálogo: no espera a ninguna escritura");
        await abrir;
        Texto(cut.Find(".modal-cuerpo p")).Should().Contain("Las 2 filas de Cliente o Centro con un nombre que todavía no existe se omitirán");

        var dialogo = cut.FindComponent<DialogoConfirmacion>();
        var primero = BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());
        // El segundo llega por detrás del diálogo, sin su guarda: la que se prueba es la de la página.
        var segundo = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());

        cut.WaitForAssertion(() => mediador.Enviados.OfType<EjecutarImportacionCommand>().Should().ContainSingle());
        await segundo;
        mediador.Enviados.OfType<EjecutarImportacionCommand>().Should().ContainSingle("el segundo clic no puede escribir otra vez")
            .Which.Plan.OperacionId.Should().Be(plan.OperacionId, "se escribe el plan que se revisó");

        await PasoDelIndicador(cut, "Elegir plantilla").ClickAsync(new MouseEventArgs());
        TituloDeLaSeccion(cut).Should().Be("Confirmar importación", "con la escritura en vuelo el asistente no se mueve");

        escritura.SetResult();
        await primero;

        cut.WaitForAssertion(() => TituloDeLaSeccion(cut).Should().Be("Reporte"));
        cut.FindAll(".modal-contenido").Should().BeEmpty();
        Metrica(cut, "Creados").Should().Be("0");
        Metrica(cut, "Omitidos").Should().Be("2", "las dos filas que el diálogo anunció como omitidas");
        cut.FindAll(".tabla-datos tbody tr").Select(Texto).Should().SatisfyRespectively(
            f => f.Should().Contain("Instalaciones Vidal S.L.").And.Contain("CIF"),
            f => f.Should().Contain("Refrielectric S.L.").And.Contain("Empresa asociada"));

        var alta = cut.FindAll("a").Single(a => Texto(a) == "Dar de alta un Cliente a mano");
        alta.GetAttribute("href").Should().Be("/clientes?accion=crear");

        var registro = mediador.Enviados.OfType<RegistrarHistorialImportacionCommand>().Should().ContainSingle().Subject;
        registro.Should().BeEquivalentTo(new RegistrarHistorialImportacionCommand("Clientes", "clientes-levante.xlsx", true, 0, 0, 2, null));
        Services.GetRequiredService<ToastService>().Mensajes.Last().Mensaje.Should().Be("Importación completada.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_plan_ya_importado_no_se_puede_confirmar_otra_vez(bool combinada)
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        escenario.PlanCombinado("A", [new ClienteImportadoDto("Empresa A", "B12345674", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);
        var (cut, mediador) = Renderizar(escenario, combinada ? "importacion?plantilla=combinada" : "importacion?plantilla=clientes");
        await Pulsar(cut, combinada ? "Continuar con Combinada" : "Continuar con Plantilla de Clientes");
        await Subir(cut, "a.xlsx", "A");
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        var dialogo = cut.FindComponent<DialogoConfirmacion>().Instance;
        await BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());
        TituloDeLaSeccion(cut).Should().Be("Reporte");

        await PasoDelIndicador(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        Boton(cut, "Importar ahora").HasAttribute("disabled").Should().BeTrue("el plan ya se ha escrito");
        await cut.InvokeAsync(() => dialogo.OnConfirmar.InvokeAsync());
        mediador.Enviados.Count(e => e is EjecutarImportacionCommand or EjecutarImportacionCombinadaCommand).Should().Be(1);
    }

    [Fact]
    public async Task Un_archivo_nuevo_obliga_a_revisar_y_confirmar_otra_vez()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        escenario.Plan<AnalizarPlantillaClientesQuery>("B", [Fila("Beta S.L.")]);
        var (cut, _) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "a.xlsx", "A");
        await MarcarRevisado(cut);
        Boton(cut, "Importar ahora").HasAttribute("disabled").Should().BeFalse();

        await PasoDelIndicador(cut, "Analizar").ClickAsync(new MouseEventArgs());
        await Subir(cut, "b.xlsx", "B");

        PasoDelIndicador(cut, "Revisar plan").HasAttribute("disabled").Should().BeTrue("el plan nuevo no se ha revisado");
        PasoDelIndicador(cut, "Confirmar").HasAttribute("disabled").Should().BeTrue();
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");
        Boton(cut, "Importar ahora").HasAttribute("disabled").Should().BeTrue("la casilla marcada era para el plan del archivo anterior");
    }

    // ---------------------------------------------------------------- carreras

    // Mientras un archivo se analiza, la zona de subida está en «Cargando»: el InputFile sale deshabilitado y
    // ZonaSoltarArchivo aplica lo mismo en el servidor, de modo que una segunda subida se ignora (no reemplaza
    // al análisis en vuelo). Los tres primeros tests fijan esa regla; los tres últimos cubren el único camino de usuario
    // con la página viva por el que un análisis sigue pudiendo quedar descartado en vuelo, el cambio de plantilla
    // (retirar la página lo cubre su propio test).

    [Fact]
    public async Task Una_segunda_subida_durante_el_analisis_se_ignora_y_el_analisis_vigente_pinta_su_plan()
    {
        // Dos huecos por Tenant, para que el límite no sea lo que impida la segunda subida: si no se ignorara, cancelaría
        // el análisis vigente y abriría otro.
        Services.Configure<OpcionesLimitesImportacion>(o => o.AnalisisConcurrentesPorTenant = 2);
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        escenario.Plan<AnalizarPlantillaClientesQuery>("B", [Fila("Beta S.L.")]);
        var puertaA = Puerta();
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery q && Encoding.UTF8.GetString(q.ContenidoArchivo) == "A"
            ? puertaA.Task
            : null;
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subidaA = Subir(cut, "a.xlsx", "A");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().ContainSingle(r => r.Peticion is AnalizarPlantillaClientesQuery));
        cut.FindAll(".progreso-carga").Should().NotBeEmpty("a.xlsx se está analizando");

        await Subir(cut, "b.xlsx", "B").WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Recibidas.Where(r => r.Peticion is AnalizarPlantillaClientesQuery).Should().ContainSingle(
            "la segunda subida se ignora: no abre otro análisis");
        mediador.Recibidas.Single(r => r.Peticion is AnalizarPlantillaClientesQuery).Token.IsCancellationRequested
            .Should().BeFalse("el análisis vigente no se cancela porque llegue otra subida");
        cut.FindAll(".progreso-carga").Should().NotBeEmpty("el análisis de a.xlsx sigue en curso");

        puertaA.SetResult();
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));

        cut.WaitForAssertion(() => Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse());
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        await Pulsar(cut, "Ver plan de importación");
        Texto(cut.Find(".detalle-revision-plan")).Should().Be("a.xlsx · nada escrito todavía");
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr td:first-child").Select(Texto).Distinct()
            .Should().Equal(["Alfa S.L."], "el plan que se pinta es el del análisis vigente, no el del archivo ignorado");
    }

    [Fact]
    public async Task Una_segunda_subida_durante_el_analisis_no_abre_otro_analisis_y_el_hueco_del_vigente_vuelve_al_terminar()
    {
        // Configuración por defecto (un análisis por Tenant). La primera mitad mide que la segunda subida no abre otro
        // análisis; la segunda, que el hueco del análisis vigente vuelve al limitador al terminar: si no volviera, la
        // subida posterior de c.xlsx esperaría hasta agotar la espera y acabaría en «demasiados análisis».
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        escenario.Plan<AnalizarPlantillaClientesQuery>("C", [Fila("Gamma S.L.")]);
        var puertaA = Puerta();
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery q && Encoding.UTF8.GetString(q.ContenidoArchivo) == "A"
            ? puertaA.Task
            : null;
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subidaA = Subir(cut, "a.xlsx", "A");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().ContainSingle(r => r.Peticion is AnalizarPlantillaClientesQuery));
        await Subir(cut, "b.xlsx", "B").WaitAsync(TimeSpan.FromSeconds(10));

        cut.FindAll(".alerta-formulario").Should().BeEmpty("la segunda subida no espera ningún hueco: se ignora");
        mediador.Recibidas.Where(r => r.Peticion is AnalizarPlantillaClientesQuery).Should().ContainSingle();

        puertaA.SetResult();
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse());

        await Subir(cut, "c.xlsx", "C").WaitAsync(TimeSpan.FromSeconds(10));

        cut.FindAll(".alerta-formulario").Should().BeEmpty("el hueco del primer análisis volvió al limitador al terminar");
        await Pulsar(cut, "Ver plan de importación");
        Texto(cut.Find(".detalle-revision-plan")).Should().Be("c.xlsx · nada escrito todavía");
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr td:first-child").Select(Texto).Distinct()
            .Should().Equal(["Gamma S.L."]);
    }

    [Fact]
    public async Task Una_segunda_subida_durante_el_analisis_se_ignora_y_el_fallo_del_vigente_se_pinta_y_para_el_progreso()
    {
        Services.Configure<OpcionesLimitesImportacion>(o => o.AnalisisConcurrentesPorTenant = 2);
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("B", [Fila("Beta S.L.")]);
        var puertaA = Puerta();
        // «ilegible» no tiene plan registrado: el escenario lo rechaza como un libro que la plantilla no sabe leer.
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery q && Encoding.UTF8.GetString(q.ContenidoArchivo) == "ilegible"
            ? puertaA.Task
            : null;
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subidaA = Subir(cut, "roto.xlsx", "ilegible");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().ContainSingle(r => r.Peticion is AnalizarPlantillaClientesQuery));
        await Subir(cut, "b.xlsx", "B").WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Recibidas.Where(r => r.Peticion is AnalizarPlantillaClientesQuery).Should().ContainSingle("la segunda subida se ignora");
        cut.FindAll(".alerta-formulario").Should().BeEmpty("el análisis vigente todavía no ha fallado");
        cut.FindAll(".progreso-carga").Should().NotBeEmpty("roto.xlsx sigue analizándose");

        puertaA.SetResult();
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));

        cut.FindAll(".alerta-formulario").Should().ContainSingle("el fallo es del archivo vigente y sí se muestra");
        cut.FindAll(".progreso-carga").Should().BeEmpty("al fallar el vigente el progreso se para");
    }

    [Fact]
    public async Task Cambiar_de_plantilla_con_el_analisis_en_vuelo_lo_cancela_y_le_devuelve_su_hueco()
    {
        // Configuración por defecto (un análisis por Tenant): el análisis descartado por el cambio de plantilla
        // respeta la cancelación y no se completa solo. Si retuviera su hueco, el archivo de la plantilla nueva
        // esperaría hasta agotar la espera y acabaría en «demasiados análisis».
        var escenario = new Escenario();
        escenario.Plan<AnalizarImportacionExcelQuery>("B", [Fila("Beta S.L.")]);
        var puertaA = Puerta();
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery ? puertaA.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subidaA = Subir(cut, "a.xlsx", "A");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarPlantillaClientesQuery));
        await Pulsar(cut, "← Cambiar plantilla");
        await OpcionPlantilla(cut, "cae").ClickAsync(new MouseEventArgs());
        await Pulsar(cut, "Continuar con Importación CAE completa");
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Recibidas.First(r => r.Peticion is AnalizarPlantillaClientesQuery).Token.IsCancellationRequested
            .Should().BeTrue("el análisis de a.xlsx se cancela al cambiar de plantilla");
        puertaA.Task.IsCompleted.Should().BeFalse("el hueco se devolvió por la cancelación, no porque a.xlsx terminara");

        await Subir(cut, "cae.xlsx", "B").WaitAsync(TimeSpan.FromSeconds(10));

        cut.FindAll(".alerta-formulario").Should().BeEmpty("el hueco estaba libre: no hay «demasiados análisis»");
        cut.WaitForAssertion(() => Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse());
    }

    [Fact]
    public async Task Un_analisis_descartado_por_cambio_de_plantilla_que_termina_tarde_no_pinta_su_plan()
    {
        // El descartado ignora la cancelación y conserva su hueco hasta terminar: hacen falta dos huecos.
        Services.Configure<OpcionesLimitesImportacion>(o => o.AnalisisConcurrentesPorTenant = 2);
        var escenario = new Escenario { RetenerIgnoraCancelacion = true };
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        escenario.Plan<AnalizarImportacionExcelQuery>("B", [Fila("Beta S.L.")]);
        var puertaA = Puerta();
        var puertaB = Puerta();
        escenario.Retener = p => p switch
        {
            AnalizarPlantillaClientesQuery => puertaA.Task,
            AnalizarImportacionExcelQuery => puertaB.Task,
            _ => null,
        };
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subidaA = Subir(cut, "a.xlsx", "A");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarPlantillaClientesQuery));
        await Pulsar(cut, "← Cambiar plantilla");
        await OpcionPlantilla(cut, "cae").ClickAsync(new MouseEventArgs());
        await Pulsar(cut, "Continuar con Importación CAE completa");
        var subidaB = Subir(cut, "cae.xlsx", "B");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarImportacionExcelQuery));

        puertaB.SetResult();
        await subidaB.WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse());

        puertaA.SetResult();
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));

        await Pulsar(cut, "Ver plan de importación");
        Texto(cut.Find(".detalle-revision-plan")).Should().Be("cae.xlsx · nada escrito todavía");
        cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr td:first-child").Select(Texto).Distinct()
            .Should().Equal(["Beta S.L."], "el plan de a.xlsx llegó después, pero era de la Plantilla de Clientes y ya no era el vigente");
    }

    [Fact]
    public async Task Un_analisis_descartado_por_cambio_de_plantilla_que_falla_tarde_no_pinta_su_error_ni_para_el_progreso_del_vigente()
    {
        // El descartado ignora la cancelación y conserva su hueco hasta terminar: hacen falta dos huecos.
        Services.Configure<OpcionesLimitesImportacion>(o => o.AnalisisConcurrentesPorTenant = 2);
        var escenario = new Escenario { RetenerIgnoraCancelacion = true };
        escenario.Plan<AnalizarImportacionExcelQuery>("B", [Fila("Beta S.L.")]);
        var puertaA = Puerta();
        var puertaB = Puerta();
        escenario.Retener = p => p switch
        {
            AnalizarPlantillaClientesQuery => puertaA.Task,
            AnalizarImportacionExcelQuery => puertaB.Task,
            _ => null,
        };
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        // «ilegible» no tiene plan registrado: al soltar la puerta, el análisis descartado falla.
        var subidaA = Subir(cut, "roto.xlsx", "ilegible");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarPlantillaClientesQuery));
        await Pulsar(cut, "← Cambiar plantilla");
        await OpcionPlantilla(cut, "cae").ClickAsync(new MouseEventArgs());
        await Pulsar(cut, "Continuar con Importación CAE completa");
        var subidaB = Subir(cut, "cae.xlsx", "B");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarImportacionExcelQuery));

        puertaA.SetResult();
        await subidaA.WaitAsync(TimeSpan.FromSeconds(10));

        cut.FindAll(".alerta-formulario").Should().BeEmpty("el error es de un archivo de la plantilla anterior, que ya no es el vigente");
        cut.FindAll(".progreso-carga").Should().NotBeEmpty("cae.xlsx sigue analizándose");

        puertaB.SetResult();
        await subidaB.WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse());
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
    }

    [Fact]
    public async Task Cambiar_de_plantilla_descarta_el_plan_y_el_analisis_en_vuelo()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        var puerta = Puerta();
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery ? puerta.Task : null;
        var (cut, _) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        var subida = Subir(cut, "a.xlsx", "A");
        await Pulsar(cut, "← Cambiar plantilla");
        await OpcionPlantilla(cut, "cae").ClickAsync(new MouseEventArgs());
        puerta.SetResult();
        await subida;

        foreach (var paso in new[] { "Analizar", "Revisar plan", "Confirmar", "Reporte" })
            PasoDelIndicador(cut, paso).HasAttribute("disabled").Should().BeTrue($"«{paso}» dependía del plan de la otra plantilla");
        await Pulsar(cut, "Continuar con Importación CAE completa");
        Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeTrue(
            "el análisis de la Plantilla de Clientes terminó después del cambio y no puede confirmarse como CAE completa");
    }

    [Fact]
    public async Task Una_carga_del_historial_que_llega_tarde_no_pisa_la_mas_reciente()
    {
        var escenario = new Escenario();
        escenario.RegistrarEnHistorial("Documentos", "documentos-agosto.xlsx");
        escenario.Plan<AnalizarPlantillaClientesQuery>("levante", [Fila("Instalaciones Vidal S.L.")]);
        var puerta = Puerta();
        var consultas = 0;
        escenario.Interceptar = p =>
        {
            if (p is not ObtenerHistorialImportacionesQuery q || ++consultas != 1) return null;
            var foto = escenario.Foto(q.Limite);
            return Tarde();

            async Task<object?> Tarde()
            {
                await puerta.Task;
                return foto;
            }
        };
        var (cut, mediador) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "clientes-levante.xlsx", "levante");
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        await BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());
        mediador.Enviados.OfType<ObtenerHistorialImportacionesQuery>().Should().HaveCount(2, "la carga inicial, aún retenida, y la de después de importar");

        puerta.SetResult();
        await Pulsar(cut, "Nueva importación");

        cut.WaitForAssertion(() => cut.FindAll(".plantilla-item-historial").Select(Texto)
            .Should().Equal(["Clientes", "Documentos"], "la foto inicial, sin la importación de ahora, llegó la última pero es la vieja"));
    }

    [Fact]
    public async Task Retirar_la_pagina_cancela_el_analisis_en_vuelo_y_no_aplica_su_respuesta()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        var puerta = Puerta();
        escenario.Retener = p => p is AnalizarPlantillaClientesQuery ? puerta.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        var subida = Subir(cut, "a.xlsx", "A");
        cut.WaitForAssertion(() => mediador.Recibidas.Should().Contain(r => r.Peticion is AnalizarPlantillaClientesQuery));
        var token = mediador.Recibidas.Single(r => r.Peticion is AnalizarPlantillaClientesQuery).Token;
        // La instancia se toma ANTES: tras desechar ya no hay componente que pedir.
        var instancia = cut.Instance;

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        Campo<bool>(instancia, "_desechada").Should().BeTrue("el Dispose de la página se ejecutó");
        token.IsCancellationRequested.Should().BeTrue("el análisis en vuelo se cancela al retirar la página");
        await subida.WaitAsync(TimeSpan.FromSeconds(10));
        puerta.Task.IsCompleted.Should().BeFalse(
            "la subida terminó porque el doble convirtió en cancelación ESE token, no porque el test soltara la respuesta");
        Campo<PlanImportacionDto?>(instancia, "_planSimple").Should().BeNull("la respuesta nunca llegó a una página ya retirada");
        Campo<string?>(instancia, "_mensajeError").Should().BeNull("una cancelación por retirada no es un error de lectura");
    }

    [Fact]
    public async Task Retirar_la_pagina_mientras_el_historial_espera_la_puerta_de_datos_la_saca_de_la_cola()
    {
        var escenario = new Escenario();
        escenario.RegistrarEnHistorial("Documentos", "documentos-agosto.xlsx");
        var ocupante = Puerta();
        Task? ocupada = null;
        var (cut, mediador) = Renderizar(escenario, antesDeRenderizar: () =>
            ocupada = Services.GetRequiredService<PuertaAccesoDatos>().EjecutarAsync(() => ocupante.Task));
        var instancia = cut.Instance;
        Campo<bool>(instancia, "_cargandoHistorial").Should().BeTrue("la página espera la puerta para buscar al usuario");
        _usuarios.Buscados.Should().BeEmpty();

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        mediador.Recibidas.Single(r => r.Peticion is ObtenerHistorialImportacionesQuery).Token.IsCancellationRequested
            .Should().BeTrue("la consulta del historial llevaba el token del ciclo de la página");
        ocupante.SetResult();
        await ocupada!;
        await PasarPorLaPuertaDeDatos();
        _usuarios.Buscados.Should().BeEmpty(
            "la espera de la puerta se canceló al retirar la página: si siguiera en la cola, habría entrado antes que el test y buscado al usuario");
    }

    [Fact]
    public async Task Retirar_la_pagina_con_una_busqueda_de_usuario_en_curso_no_empieza_la_siguiente()
    {
        var escenario = new Escenario();
        escenario.RegistrarEnHistorial("Documentos", "documentos-agosto.xlsx");
        escenario.RegistrarEnHistorial("Clientes", "clientes-levante.xlsx");
        var primeraBusqueda = Puerta();
        _usuarios.Retener = _ => _usuarios.Buscados.Count == 1 ? primeraBusqueda.Task : null;
        var (cut, _) = Renderizar(escenario);
        var instancia = cut.Instance;
        _usuarios.Buscados.Should().ContainSingle("la primera búsqueda está retenida");

        await CierreDePagina.CerrarPaginaAsync(cut, this);
        // El doble no atiende al token: la búsqueda en curso termina y lo que se corta es la siguiente.
        primeraBusqueda.SetResult();
        await PasarPorLaPuertaDeDatos();

        _usuarios.Buscados.Should().ContainSingle("tras retirar la página no empieza la búsqueda del segundo usuario");
        Campo<bool>(instancia, "_desechada").Should().BeTrue();
    }

    /// <summary>
    /// PR #653 dejó declarado como hueco que ninguna prueba ejercita la guarda
    /// <c>_desechada</c> de <c>ManejarArchivoSeleccionadoAsync</c> tras
    /// <c>Dispose</c>. El riesgo real no es que una respuesta en vuelo llegue
    /// tarde —eso ya lo protege <c>_versionAnalisis</c> en
    /// <see cref="Retirar_la_pagina_cancela_el_analisis_en_vuelo_y_no_aplica_su_respuesta"/>—
    /// sino que el propio <c>OnChange</c> del <c>InputFile</c> se dispare DE
    /// NUEVO cuando la página ya se retiró: la instancia del componente sigue
    /// viva en memoria (nada del runtime la destruye), así que nada impide esa
    /// llamada salvo la guarda. Sin ella, el método seguiría hasta
    /// <c>_ciclo.Token</c> — ya desechado por <c>Dispose</c> — y lanzaría
    /// <see cref="ObjectDisposedException"/>.
    /// </summary>
    [Fact]
    public async Task Un_OnChange_del_InputFile_que_llega_tras_Dispose_no_toca_nada()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        // La instancia REAL del InputFile se toma ANTES de Dispose: después,
        // el propio wrapper de bUnit (RenderedComponent<T>.Instance) lanza
        // ComponentDisposedException al pedirla de nuevo — pero el objeto en
        // sí sigue vivo y su delegado OnChange sigue apuntando al método de la
        // página ya retirada, que es justo el riesgo que prueba este test.
        var inputFile = cut.FindComponent<InputFile>().Instance;
        var instancia = cut.Instance;
        var enviadasAntes = mediador.Recibidas.Count;

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        // Mismo patrón que las respuestas tardías: se marshalla al Dispatcher
        // del renderer en vez de invocar directamente, para que una excepción
        // no controlada quede visible en Renderer.UnhandledException.
        Func<Task> llegaTarde = () => Renderer.Dispatcher.InvokeAsync(() =>
            inputFile.OnChange.InvokeAsync(new InputFileChangeEventArgs([new ArchivoFalso("tardio.xlsx", Encoding.UTF8.GetBytes("Z"))])));
        await llegaTarde.Should().NotThrowAsync(
            "la guarda _desechada tiene que volver antes de tocar _ciclo.Token, ya desechado por Dispose");

        Renderer.UnhandledException.IsCompleted.Should().BeFalse("un OnChange tardío no debe salir como excepción no controlada");
        mediador.Recibidas.Should().HaveCount(enviadasAntes, "la guarda vuelve antes de pedir ningún análisis al mediador");
        Campo<bool>(instancia, "_analizando").Should().BeFalse("la guarda vuelve antes de marcar un análisis en curso");
        Campo<string?>(instancia, "_nombreArchivo").Should().BeNull("la guarda vuelve antes de fijar el nombre del archivo tardío");
        Campo<PlanImportacionDto?>(instancia, "_planSimple").Should().BeNull("la guarda vuelve antes de que exista ningún plan que pintar");
    }

    /// <summary>
    /// Mismo riesgo que el OnChange tardío, para <c>CargarHistorialAsync</c>:
    /// hoy solo la llaman <c>OnInitializedAsync</c> (antes de que exista
    /// Dispose) y <c>ConfirmarImportacionAsync</c> (que ya comprueba
    /// <c>_desechada</c> antes de llamarla), así que su propia guarda de
    /// entrada no tiene hoy un punto de llamada real que la dispare — pero es
    /// la que sostiene el invariante si apareciera un tercero, y sin ella la
    /// llamada tardía llegaría igual hasta <c>_ciclo.Token</c> ya desechado.
    /// </summary>
    [Fact]
    public async Task Una_recarga_tardia_del_historial_tras_Dispose_no_lo_toca()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        var instancia = cut.Instance;
        var enviadasAntes = mediador.Recibidas.Count;

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        Func<Task> llegaTarde = () => Renderer.Dispatcher.InvokeAsync(() => InvocarAsync(instancia, "CargarHistorialAsync"));
        await llegaTarde.Should().NotThrowAsync(
            "la guarda _desechada tiene que volver antes de tocar _ciclo.Token, ya desechado por Dispose");

        Renderer.UnhandledException.IsCompleted.Should().BeFalse("una recarga tardía no debe salir como excepción no controlada");
        mediador.Recibidas.Should().HaveCount(enviadasAntes, "la guarda vuelve antes de pedir el historial otra vez");
    }

    // ---------------------------------------------------------------- tamaño del archivo

    [Fact]
    public async Task Un_archivo_por_encima_del_limite_de_la_plantilla_se_rechaza_sin_abrirlo_ni_analizarlo()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        await Subir(cut, "grande.xlsx", new string('x', (5 * 1024 * 1024) + 1));

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Be("El archivo no puede superar los 5 MB.");
        aviso.Tono.Should().Be(TonoToast.Error);
        mediador.Enviados.OfType<AnalizarPlantillaClientesQuery>().Should().BeEmpty();
        cut.FindAll(".alerta-formulario").Should().BeEmpty(
            "se rechaza antes de abrir el archivo: si lo abriera, el límite del propio archivo lanzaría y saldría el error de lectura");
        Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task El_archivo_se_lee_con_el_limite_de_la_plantilla_y_no_con_el_de_512_KB_por_defecto()
    {
        var contenido = new string('A', 1024 * 1024);
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>(contenido, [Fila("Alfa S.L.")]);
        var (cut, mediador) = Renderizar(escenario);
        await Pulsar(cut, "Continuar con Plantilla de Clientes");

        await Subir(cut, "un-mega.xlsx", contenido);

        cut.FindAll(".alerta-formulario").Should().BeEmpty("1 MB está por debajo de los 5 MB de la Plantilla de Clientes");
        mediador.Enviados.OfType<AnalizarPlantillaClientesQuery>().Should().ContainSingle()
            .Which.ContenidoArchivo.Length.Should().Be(1024 * 1024);
        Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse();
    }

    // ---------------------------------------------------------------- plantillas por teclado

    [Fact]
    public void Las_plantillas_son_un_radiogroup_con_una_sola_parada_de_tabulador_y_el_enlace_fuera_de_cada_radio()
    {
        var (cut, _) = Renderizar(new Escenario());

        var grupo = cut.Find("[role=radiogroup]");
        grupo.GetAttribute("aria-labelledby").Should().Be("titulo-plantillas-importacion");
        Texto(cut.Find("#titulo-plantillas-importacion")).Should().Be("Elige una plantilla");
        cut.FindAll("[aria-pressed]").Should().BeEmpty("una elección exclusiva no es un juego de conmutadores");

        var radios = grupo.QuerySelectorAll("[role=radio]");
        radios.Select(r => r.ParentElement!.GetAttribute("data-plantilla")).Should().Equal(OrdenPlantillas);
        foreach (var radio in radios)
        {
            var id = radio.ParentElement!.GetAttribute("data-plantilla");
            var marcada = id == "clientes";
            radio.TagName.Should().Be("BUTTON", "Enter y Espacio llegan como su clic porque es un botón nativo");
            radio.GetAttribute("type").Should().Be("button");
            radio.GetAttribute("aria-checked").Should().Be(marcada ? "true" : "false");
            radio.GetAttribute("tabindex").Should().Be(marcada ? "0" : "-1", "solo la marcada es parada de tabulador");
            Texto(cut.Find($"#{radio.GetAttribute("aria-labelledby")}")).Should().Be(Texto(radio.QuerySelector(".titulo-tarjeta-plantilla")!));
            radio.QuerySelector("a").Should().BeNull("dentro de un radio el enlace sería presentacional");
        }

        cut.FindAll("a.enlace-plantilla-blanco").Should().HaveCount(3)
            .And.OnlyContain(a => a.Closest("[role=radio]") == null && a.Closest("[data-plantilla]") != null);
    }

    /// <summary>
    /// Abajo/derecha van a la siguiente plantilla y arriba/izquierda a la
    /// anterior, dando la vuelta en los extremos. Del foco solo se observa que
    /// la página LLAMA a <c>FocusAsync</c> con la referencia del botón destino;
    /// que el navegador lo mueva de verdad sería un E2E.
    /// </summary>
    [Theory]
    [InlineData("cae", "ArrowDown", "clientes")]
    [InlineData("cae", "ArrowRight", "clientes")]
    [InlineData("combinada", "ArrowDown", "documentos")]
    [InlineData("documentos", "ArrowRight", "cae")]
    [InlineData("cae", "ArrowUp", "documentos")]
    [InlineData("cae", "ArrowLeft", "documentos")]
    [InlineData("combinada", "ArrowUp", "clientes")]
    public async Task Cada_flecha_marca_la_plantilla_destino_y_le_pide_el_foco(string inicio, string tecla, string destino)
    {
        var (cut, _) = Renderizar(new Escenario(), url: $"importacion?plantilla={inicio}");
        PeticionesDeFoco().Should().BeEmpty();

        await OpcionPlantilla(cut, inicio).KeyDownAsync(new KeyboardEventArgs { Key = tecla });

        foreach (var id in OrdenPlantillas)
        {
            var opcion = OpcionPlantilla(cut, id);
            var esDestino = id == destino;
            opcion.GetAttribute("aria-checked").Should().Be(esDestino ? "true" : "false", $"{tecla} desde «{inicio}» lleva a «{destino}»");
            opcion.GetAttribute("tabindex").Should().Be(esDestino ? "0" : "-1");
        }

        var foco = PeticionesDeFoco().Should().ContainSingle().Subject;
        var referenciaDestino = Campo<ElementReference[]>(cut.Instance, "_referenciasPlantillas")[Array.IndexOf(OrdenPlantillas, destino)];
        referenciaDestino.Id.Should().NotBeNullOrEmpty("sin @ref capturado la comparación no distinguiría nada");
        foco.Arguments[0].Should().BeOfType<ElementReference>()
            .Which.Id.Should().Be(referenciaDestino.Id, "el foco se pide para la plantilla destino, no para la de origen");
    }

    [Theory]
    [InlineData("Home")]
    [InlineData("Tab")]
    [InlineData("a")]
    public async Task Una_tecla_ajena_al_patron_no_cambia_de_plantilla_ni_pide_el_foco(string tecla)
    {
        var (cut, _) = Renderizar(new Escenario());

        await OpcionPlantilla(cut, "clientes").KeyDownAsync(new KeyboardEventArgs { Key = tecla });

        OpcionPlantilla(cut, "clientes").GetAttribute("aria-checked").Should().Be("true");
        PeticionesDeFoco().Should().BeEmpty("sin plantilla destino no hay foco que pedir");
    }

    [Fact]
    public async Task Cambiar_de_plantilla_con_las_flechas_descarta_el_plan_igual_que_el_clic()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Alfa S.L.")]);
        var (cut, _) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "a.xlsx", "A");
        await MarcarRevisado(cut);
        await PasoDelIndicador(cut, "Elegir plantilla").ClickAsync(new MouseEventArgs());

        await OpcionPlantilla(cut, "clientes").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        OpcionPlantilla(cut, "combinada").GetAttribute("aria-checked").Should().Be("true");
        foreach (var paso in new[] { "Analizar", "Revisar plan", "Confirmar", "Reporte" })
            PasoDelIndicador(cut, paso).HasAttribute("disabled").Should().BeTrue($"«{paso}» dependía del plan de la Plantilla de Clientes");
        Campo<PlanImportacionDto?>(cut.Instance, "_planSimple").Should().BeNull("el plan era de la Plantilla de Clientes");
        Campo<bool>(cut.Instance, "_confirmado").Should().BeFalse("la revisión marcada era de ese plan");
        await Pulsar(cut, "Continuar con Combinada");
        Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeTrue();
    }

    // ---------------------------------------------------------------- Combinada: reemplazar existentes

    /// <summary>
    /// El E2E de la Combinada no marca «Reemplazar existentes» ni comprueba
    /// ninguna actualización: esto observa, al menos, que la casilla llega al
    /// comando tal como se dejó y que el diálogo y el reporte hablan de ella.
    /// </summary>
    [Theory]
    [InlineData(true, "En los registros que ya existen se reemplazarán los campos ya rellenados.", "1")]
    [InlineData(false, "En los registros que ya existen solo se completarán los campos vacíos.", "0")]
    public async Task La_Combinada_envia_Reemplazar_existentes_tal_como_quedo_la_casilla(bool marcar, string fraseDialogo, string actualizados)
    {
        var escenario = new Escenario();
        var plan = escenario.PlanCombinado("combinada",
        [
            new ClienteImportadoDto("Refrielectric S.L.", "B12345674", false, YaExiste: true),
            new ClienteImportadoDto("Frío Turia S.A.", "A46000001", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")
        ]);
        var (cut, mediador) = Renderizar(escenario, url: "importacion?plantilla=combinada");
        await Pulsar(cut, "Continuar con Combinada");
        await Subir(cut, "combinada.xlsx", "combinada");
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");

        var casilla = cut.Find("label.opcion-reemplazar-importacion input");
        casilla.HasAttribute("checked").Should().BeFalse("por defecto solo se completa lo vacío");
        if (marcar)
            await casilla.ChangeAsync(new ChangeEventArgs { Value = true });
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        Texto(cut.Find(".modal-cuerpo p")).Should().Contain(fraseDialogo);

        await BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviados.OfType<EjecutarImportacionCombinadaCommand>().Should().ContainSingle().Subject;
        comando.ReemplazarExistentes.Should().Be(marcar, "el comando lleva la casilla tal como quedó");
        comando.Plan.Should().BeSameAs(plan, "se escribe el plan que se revisó");
        cut.WaitForAssertion(() => TituloDeLaSeccion(cut).Should().Be("Reporte"));
        Metrica(cut, "Creados").Should().Be("1");
        Metrica(cut, "Actualizados").Should().Be(actualizados);
        mediador.Enviados.OfType<RegistrarHistorialImportacionCommand>().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new RegistrarHistorialImportacionCommand("Combinada", "combinada.xlsx", true, 1, 0, 0, null));
    }

    private static async Task ConfirmarEnElDialogoAsync(IRenderedComponent<PaginaImportacion> cut)
    {
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        await BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_informe_conserva_el_exito_y_avisa_si_el_historial_no_se_registra(bool combinada, bool excepcion)
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Empresa A")]);
        escenario.PlanCombinado("A", [new ClienteImportadoDto("Empresa A", "B12345674", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);
        escenario.Interceptar = p => p is RegistrarHistorialImportacionCommand { Exitosa: true }
            ? excepcion
                ? Task.FromException<object?>(new InvalidOperationException())
                : Task.FromResult<object?>(Result.Fallo(Error.Crear("Historial.Prueba", "Historial no disponible.")))
            : null;
        var (cut, mediador) = Renderizar(escenario, combinada ? "importacion?plantilla=combinada" : "importacion?plantilla=clientes");
        await Pulsar(cut, combinada ? "Continuar con Combinada" : "Continuar con Plantilla de Clientes");
        await Subir(cut, "a.xlsx", "A");
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");
        await ConfirmarEnElDialogoAsync(cut);

        mediador.Enviados.OfType<RegistrarHistorialImportacionCommand>().Should().ContainSingle().Which.Exitosa.Should().BeTrue();
        TituloDeLaSeccion(cut).Should().Be("Reporte");
        Metrica(cut, combinada ? "Creados" : "Omitidos").Should().Be("1");
        Texto(cut.Find(".tarjeta-reporte-importacion [role=status]")).Should().Contain("historial");
        cut.FindAll(".nota-reporte-importacion").Should().BeEmpty();
        cut.FindComponent<AvisoCambiosSinGuardar>().Instance.HayCambios().Should().BeFalse();
    }

    [Fact]
    public async Task Al_cambiar_de_plantilla_el_informe_muestra_solo_las_cifras_de_la_ultima_importacion()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Empresa A")]);
        escenario.PlanCombinado("B", [new ClienteImportadoDto("Empresa B", "B12345674", false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);
        var (cut, _) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "a.xlsx", "A");
        await ConfirmarEnElDialogoAsync(cut);
        Metrica(cut, "Omitidos").Should().Be("1");

        await PasoDelIndicador(cut, "Elegir plantilla").ClickAsync(new MouseEventArgs());
        await OpcionPlantilla(cut, "combinada").ClickAsync(new MouseEventArgs());
        await Pulsar(cut, "Continuar con Combinada");
        await Subir(cut, "b.xlsx", "B");
        await Pulsar(cut, "Ver plan de importación");
        await Pulsar(cut, "Continuar a confirmar");
        await ConfirmarEnElDialogoAsync(cut);

        Metrica(cut, "Creados").Should().Be("1");
        Metrica(cut, "Omitidos").Should().Be("0");
        Metrica(cut, "Actualizados").Should().Be("0");
        Texto(cut.Find(".nota-reporte-importacion")).Should().Contain("historial");
    }

    [Fact]
    public async Task Otro_archivo_de_la_misma_plantilla_vuelve_a_contar_como_pendiente_de_importar()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("A", [Fila("Empresa A")]);
        escenario.Plan<AnalizarPlantillaClientesQuery>("B", [Fila("Empresa B")]);
        var (cut, _) = Renderizar(escenario);
        await LlevarAConfirmarAsync(cut, "a.xlsx", "A");
        await ConfirmarEnElDialogoAsync(cut);

        await PasoDelIndicador(cut, "Analizar").ClickAsync(new MouseEventArgs());
        await Subir(cut, "b.xlsx", "B");

        cut.FindComponent<AvisoCambiosSinGuardar>().Instance.HayCambios().Should().BeTrue();
    }

    // ---------------------------------------------------------------- plantilla Documentos

    private const string UrlImportarDocumentos = "importacion?plantilla=documentos&flujo=documentos";

    private static DocumentoImportadoDto Documento(string dni, bool yaExiste = false) =>
        new(dni, "Certificado de aptitud médica", new DateOnly(2026, 1, 1), yaExiste, "Documentos");

    private static async Task LlevarAlPlanDeDocumentosAsync(IRenderedComponent<PaginaImportacion> cut, string contenido)
    {
        await Subir(cut, "documentos.xlsx", contenido);
        await Pulsar(cut, "Ver plan de importación");
    }

    [Fact]
    public void Importar_documentos_enlaza_a_la_subida_multiple_desde_la_cabecera()
    {
        var (cut, _) = Renderizar(new Escenario(), url: UrlImportarDocumentos);

        var enlace = cut.Find("a.enlace-subida-multiple");
        enlace.GetAttribute("href").Should().Be("/documentos/subida-masiva");
        Texto(enlace).Should().Be("Subida múltiple →");
    }

    [Fact]
    public void El_asistente_general_no_enlaza_a_la_subida_multiple()
    {
        var (cut, _) = Renderizar(new Escenario(), url: "importacion");

        cut.FindAll("a.enlace-subida-multiple").Should().BeEmpty("el enlace es del flujo documental, no de las otras plantillas");
    }

    [Fact]
    public void Las_columnas_de_Documentos_son_las_de_la_plantilla_que_se_descarga()
    {
        var (cut, _) = Renderizar(new Escenario(), url: UrlImportarDocumentos);

        using var libro = new XLWorkbook(new MemoryStream(new ClosedXmlPlantillaDocumentosService(null!, null!, null!).GenerarPlantilla()));
        var hoja = libro.Worksheets.Should().ContainSingle().Subject;
        hoja.Name.Should().Be("Documentos");
        Texto(cut.Find(".cabecera-columnas-plantilla")).Should().Be("Columnas que espera la hoja «Documentos»");

        var filas = cut.FindAll("tr[data-columna-plantilla]")
            .Select(f => f.QuerySelectorAll("td").Select(Texto).ToArray()).ToList();
        filas.Select(f => f[0]).Should().Equal(
            Enumerable.Range(1, 3).Select(c => hoja.Cell(1, c).GetString()),
            "los rótulos tienen que ser los de la cabecera que escribe GenerarPlantilla");
        hoja.Cell(1, 4).IsEmpty().Should().BeTrue("la plantilla no tiene más columnas que las que se enseñan");
        filas.Skip(1).Select(f => f[1]).Should().Equal(
            Enumerable.Range(2, 2).Select(c => hoja.Cell(2, c).GetString()),
            "los ejemplos son los de la fila de ejemplo de la plantilla");
        filas.Select(f => f[2]).Should().Equal(["Sí", "Sí", "Sí"], "el lector omite la fila a la que le falta cualquiera de las tres");
        Texto(cut.Find(".nota-columnas-plantilla")).Should().Contain("Una fila en blanco no termina la lectura");
    }

    [Fact]
    public void Documentos_admite_hasta_5_MB_y_la_CAE_completa_el_tope_de_archivo_subido()
    {
        // T8b H3: la CAE completa admitía 20 MB, más de lo que ArchivoSubidoReservado lee; queda en el menor de los dos.
        var (cut, _) = Renderizar(new Escenario(), url: "importacion");

        Texto(cut.Find("[data-plantilla='documentos'] .limite-tarjeta-plantilla")).Should().Be(".xlsx · máx. 5 MB");
        Texto(cut.Find("[data-plantilla='cae'] .limite-tarjeta-plantilla")).Should().Be($".xlsx · máx. {LimitesArchivoSubido.TamanoMaximoMb} MB");
    }

    [Fact]
    public void La_zona_de_soltar_de_Documentos_anuncia_su_limite_y_solo_acepta_xlsx()
    {
        var (cut, _) = Renderizar(new Escenario(), url: UrlImportarDocumentos);

        cut.Markup.Should().Contain(".xlsx · máx. 5 MB · el análisis no escribe nada");
        cut.Find("input[type=file]").GetAttribute("accept").Should().Be(".xlsx");
    }

    [Fact]
    public async Task Sin_hoja_Documentos_el_paso_2_lo_dice_con_su_estado_y_no_como_error_de_lectura()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("sin-hoja", [],
            omitidos: [new ItemImportacionDto("Documentos", 0, "Hoja completa", "No se encontró la hoja \"Documentos\" en el archivo.")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);

        await Subir(cut, "documentos.xlsx", "sin-hoja");

        var estado = cut.Find("[data-estado-hoja='sin-hoja']");
        estado.GetAttribute("role").Should().Be("alert");
        Texto(estado.QuerySelector(".titulo-estado-hoja-documentos")!).Should().Be("No se encontró la hoja «Documentos» en el archivo");
        cut.FindAll("[data-estado-hoja='sin-filas']").Should().BeEmpty();
        cut.FindAll(".alerta-formulario").Should().BeEmpty("el archivo se leyó: .alerta-formulario es solo el error de lectura");
        Boton(cut, "Ver plan de importación").HasAttribute("disabled").Should().BeFalse("el plan enseña la misma omisión con su motivo");
    }

    [Fact]
    public async Task Una_hoja_Documentos_sin_filas_tiene_su_propio_estado()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("vacia", []);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);

        await Subir(cut, "documentos.xlsx", "vacia");

        Texto(cut.Find("[data-estado-hoja='sin-filas'] .titulo-estado-hoja-documentos"))
            .Should().Be("La hoja «Documentos» no tiene ninguna fila que importar");
        cut.FindAll("[data-estado-hoja='sin-hoja']").Should().BeEmpty();
    }

    [Fact]
    public async Task Con_filas_para_importar_no_aparece_ningun_estado_de_hoja()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("normal", [Documento("12345678Z")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);

        await Subir(cut, "documentos.xlsx", "normal");

        cut.FindAll("[data-estado-hoja]").Should().BeEmpty();
    }

    [Fact]
    public async Task El_titulo_del_plan_en_catalan_anuncia_el_archivo_y_los_recuentos_sin_leer_los_filtros()
    {
        using var cultura = new CulturaTemporal("ca-ES");
        var escenario = new Escenario();
        escenario.PlanDocumentos("mixto", [Documento("12345678Z"), Documento("87654321X")],
            omitidos: [new ItemImportacionDto("Documentos", 4, "11111111H", "DNI desconegut")],
            advertencias: [new ItemImportacionDto("Documentos", 5, "22222222J", "Avís")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);
        Texto(cut.Find("a.enlace-subida-multiple")).Should().Be("Pujada múltiple →");
        cut.Find(".zona-soltar-archivo-input").GetAttribute("aria-label").Should().Be("Arrossega el fitxer aquí (Documents)");
        await Subir(cut, "documents.xlsx", "mixto");
        await Pulsar(cut, "Mostra el pla d’importació");

        var titulo = cut.Find(".cabecera-revision-plan h2[tabindex='-1']");
        PeticionesDeFoco().Last().Arguments[0].ShouldBeElementReferenceTo(titulo);
        Texto(titulo).Should().Be("Revisa el pla");
        titulo.GetAttribute("aria-describedby").Should().Be("plan-archivo plan-crear plan-avisos plan-omitir");
        Texto(cut.Find("#plan-archivo")).Should().Be("documents.xlsx · encara no s’ha desat res");
        Texto(cut.Find("#plan-crear")).Should().Be("Altes previstes: 2");
        Texto(cut.Find("#plan-avisos")).Should().Be("1 amb avís");
        Texto(cut.Find("#plan-omitir")).Should().Be("Omissions previstes: 1");
        cut.Find(".filtros-plan-importacion").GetAttribute("aria-label").Should().Be("Filtra les files del pla");
    }

    [Fact]
    public async Task Los_filtros_del_plan_de_Documentos_separan_lo_que_se_crea_de_lo_que_se_omite()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("mixto", [Documento("12345678Z"), Documento("87654321X")],
            omitidos: [new ItemImportacionDto("Documentos", 4, "11111111H", "No existe ningún trabajador con este DNI.")],
            advertencias: [new ItemImportacionDto("Documentos", 5, "22222222J", "Aviso de prueba.")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);
        await LlevarAlPlanDeDocumentosAsync(cut, "mixto");

        string[] TiposVisibles() =>
            [.. cut.FindAll(".tabla-plan-importacion-envoltorio tbody tr").Select(f => f.GetAttribute("data-tipo-fila-plan")!)];
        IElement Filtro(string texto) => cut.FindAll("button.filtro-plan-importacion").Single(b => Texto(b) == texto);

        cut.FindAll("button.filtro-plan-importacion").Select(Texto).Should().Equal(["Todas", "Se crearán", "Se omitirán"]);
        Filtro("Todas").GetAttribute("aria-pressed").Should().Be("true");
        TiposVisibles().Should().BeEquivalentTo(["Crear", "Crear", "Aviso", "Omitir"], "«Todas» incluye los avisos");

        await Filtro("Se crearán").ClickAsync(new MouseEventArgs());
        TiposVisibles().Should().Equal(["Crear", "Crear"]);
        Filtro("Se crearán").GetAttribute("aria-pressed").Should().Be("true");
        Filtro("Todas").GetAttribute("aria-pressed").Should().Be("false");

        await Filtro("Se omitirán").ClickAsync(new MouseEventArgs());
        TiposVisibles().Should().Equal(["Omitir"]);

        await Filtro("Todas").ClickAsync(new MouseEventArgs());
        TiposVisibles().Should().HaveCount(4);
    }

    [Fact]
    public async Task El_plan_de_las_otras_plantillas_no_tiene_filtros()
    {
        var escenario = new Escenario();
        escenario.Plan<AnalizarPlantillaClientesQuery>("existentes", [Fila("Refrielectric S.L.", true, true)]);
        var (cut, _) = Renderizar(escenario);

        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "existentes.xlsx", "existentes");
        await Pulsar(cut, "Ver plan de importación");

        cut.FindAll(".filtros-plan-importacion").Should().BeEmpty();
    }

    private static async Task ImportarDocumentosAsync(IRenderedComponent<PaginaImportacion> cut, MediadorControlado mediador, string contenido)
    {
        await LlevarAlPlanDeDocumentosAsync(cut, contenido);
        await Pulsar(cut, "Continuar a confirmar");
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        await BotonDelDialogo(cut, "Sí, importar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviados.OfType<EjecutarImportacionCommand>().Should().ContainSingle());
    }

    [Fact]
    public async Task El_reporte_de_Documentos_indica_el_siguiente_paso_para_los_PDF()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("dos", [Documento("12345678Z"), Documento("87654321X"), Documento("11111111H", yaExiste: true)]);
        var (cut, mediador) = Renderizar(escenario, url: UrlImportarDocumentos);

        await ImportarDocumentosAsync(cut, mediador, "dos");

        cut.WaitForAssertion(() => cut.FindAll(".siguiente-paso-pdf").Should().ContainSingle());
        Texto(cut.Find(".titulo-siguiente-paso-pdf")).Should().Be("Y ahora, los PDF");
        Texto(cut.Find(".texto-siguiente-paso-pdf")).Should().Be(
            "Los 2 documentos importados existen con su fecha de emisión, pero todavía sin archivo adjunto. Los PDF se aportan con la subida múltiple.",
            "cuenta los documentos creados, no los que ya existían");
        cut.Find("a.enlace-siguiente-paso-pdf").GetAttribute("href").Should().Be("/documentos/subida-masiva");
        cut.FindAll("a").Single(a => Texto(a) == "Ver los documentos importados").GetAttribute("href").Should().Be("/documentos");
    }

    [Fact]
    public async Task Si_no_se_creo_ningun_documento_el_reporte_no_habla_de_PDF()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("ninguno", [Documento("11111111H", yaExiste: true)]);
        var (cut, mediador) = Renderizar(escenario, url: UrlImportarDocumentos);

        await ImportarDocumentosAsync(cut, mediador, "ninguno");

        cut.WaitForAssertion(() => cut.FindAll(".nota-reporte-importacion").Should().NotBeEmpty());
        cut.FindAll(".siguiente-paso-pdf").Should().BeEmpty("con cero documentos creados no hay nada a lo que aportar un PDF");
        cut.FindAll("a").Where(a => Texto(a) == "Ver los documentos importados").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_filtro_sin_filas_lo_dice_en_vez_de_dejar_la_tabla_muda()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("sin-omitidos", [Documento("12345678Z")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);
        await LlevarAlPlanDeDocumentosAsync(cut, "sin-omitidos");

        cut.FindAll(".fila-plan-filtro-vacio").Should().BeEmpty("con «Todas» hay filas que enseñar");
        await cut.FindAll("button.filtro-plan-importacion").Single(b => Texto(b) == "Se omitirán").ClickAsync(new MouseEventArgs());

        cut.FindAll("tr[data-tipo-fila-plan]").Should().BeEmpty();
        Texto(cut.Find(".fila-plan-filtro-vacio")).Should().Be("Ninguna fila del plan corresponde a este filtro.");
    }

    [Fact]
    public async Task Con_un_solo_documento_la_confirmacion_y_el_dialogo_hablan_en_singular()
    {
        var escenario = new Escenario();
        escenario.PlanDocumentos("uno", [Documento("12345678Z")]);
        var (cut, _) = Renderizar(escenario, url: UrlImportarDocumentos);
        await LlevarAlPlanDeDocumentosAsync(cut, "uno");
        await Pulsar(cut, "Continuar a confirmar");

        Texto(cut.Find(".titulo-aviso-confirmacion")).Should().Be("Se creará 1 elemento. Esta acción escribe datos reales.");
        await MarcarRevisado(cut);
        await Pulsar(cut, "Importar ahora");
        Texto(cut.Find(".modal-cuerpo p")).Should().StartWith("Se creará 1 elemento.");
    }
}
