using Bunit;
using CaeManager.Infrastructure.Identity;
using CaeManager.Application.Configuracion.Commands.GuardarFiltro;
using CaeManager.Application.Configuracion.Commands.GuardarVistaRecordada;
using CaeManager.Application.Configuracion.Commands.OlvidarVistaRecordada;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Incidencias.Commands.EditarIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencia;
using CaeManager.Application.Incidencias.Commands.MarcarResueltaIncidencia;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidenciaPorId;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidencias;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Incidencias;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Incidencias.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla Incidencias contra su mockup Gen 2 (Incidencias TALVEG.dc.html).
/// Cada prueba mira el EFECTO: el comando que sale con su id y sus datos, o
/// lo que la pantalla termina diciendo tras cargar — no el camino.
/// </summary>
public partial class IncidenciasGen2Tests : BunitContext
{
    /// <summary>La página importa ./js/atajos-lista.js y el Drawer ./js/dialogo-foco.js; quedan fuera de lo que se observa.</summary>
    public IncidenciasGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Incidencias salen de IStringLocalizer<TextosIncidencias>.
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static readonly Guid IdAlfa = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid IdBeta = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid VersionAlfa = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid VersionBeta = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");

    private static IncidenciaListaDto Fila(Guid id, string centro, bool resuelta = false) =>
        new(id, Guid.NewGuid(), centro, null, null, TipoIncidencia.Accidente, GravedadIncidencia.Grave,
            new DateOnly(2026, 9, 2), resuelta);

    private static IncidenciaDetalleDto Detalle(Guid id, string centro, Guid version, string descripcion) =>
        new(id, Guid.NewGuid(), centro, null, TipoIncidencia.Incumplimiento, GravedadIncidencia.MuyGrave,
            new DateOnly(2026, 9, 1), descripcion, false, version);

    /// <summary>
    /// Doble del mediador que REGISTRA cada petición con sus parámetros (un
    /// doble que los ignorase daría verde a una pantalla que no los envía) y
    /// deja controlar CUÁNDO responde cada una: una consulta diferida queda
    /// pendiente de su propio <see cref="TaskCompletionSource{T}"/> y la prueba
    /// decide el orden en que llegan las respuestas.
    /// </summary>
    private sealed class MediadorControlado : IMediator
    {
        public List<object> Peticiones { get; } = [];

        public List<(ObtenerIncidenciasQuery Consulta, TaskCompletionSource<ResultadoPaginado<IncidenciaListaDto>> Respuesta)> CargasPendientes { get; } = [];

        public Dictionary<Guid, TaskCompletionSource<IncidenciaDetalleDto?>> DetallesPendientes { get; } = [];

        public IReadOnlyList<IncidenciaListaDto> Filas { get; set; } = [];

        public int? TotalElementos { get; set; }

        /// <summary>Retiene TODAS las cargas de la lista.</summary>
        public bool CargasDiferidas { get; set; }

        /// <summary>
        /// Retiene solo las cargas que cumplen esto; el resto responde al
        /// momento. Existe porque un cambio de filtro puede lanzar más de una
        /// carga: una versión anterior de esta prueba resolvía «las cargas que
        /// hay ahora», apareció otra después, y el manejador del cambio no
        /// terminó nunca — vstest la abortó por cuelgue.
        ///
        /// <para>
        /// Entonces la segunda carga la ponía la propia página, que avisaba a la
        /// paginación Y refrescaba la rejilla. Eso ya no pasa (ver
        /// <c>Cambiar_de_filtro_sin_cambiar_el_total_hace_una_sola_consulta</c>),
        /// pero el mecanismo sigue haciendo falta: cuando la respuesta trae un
        /// total distinto, QuickGrid vuelve a pedir la misma página por su
        /// cuenta.
        /// </para>
        /// </summary>
        public Func<ObtenerIncidenciasQuery, bool>? DiferirCarga { get; set; }

        public bool DetallesDiferidos { get; set; }

        public bool FallarCargas { get; set; }

        public Dictionary<Guid, IncidenciaDetalleDto> Detalles { get; } = [];

        public IReadOnlyList<TrabajadorSelectorDto> TrabajadoresSelector { get; set; } = [];

        public IReadOnlyList<CentroSelectorDto> CentrosSelector { get; set; } = [];
        public Task<IReadOnlyList<CentroSelectorDto>>? CentrosPendientes { get; set; }

        /// <summary>Cuántas peticiones de Centros fallan antes de ceder el control, es decir, sin devolver tarea.</summary>
        public int FallosSincronosDeCentros { get; set; }

        public List<FiltroGuardadoDto> FiltrosGuardados { get; } = [];

        public string? VistaRecordada { get; set; }

        public Result RespuestaEditar { get; set; } = Result.Exito();

        public TaskCompletionSource<Result>? RespuestaEditarPendiente { get; set; }

        public IEnumerable<ObtenerIncidenciasQuery> Consultas => Peticiones.OfType<ObtenerIncidenciasQuery>();

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticiones.Add(request);

            switch (request)
            {
                case ObtenerIncidenciasQuery q:
                    if (FallarCargas)
                        return Task.FromException<TResponse>(new InvalidOperationException("Fallo de carga simulado."));

                    if (CargasDiferidas || DiferirCarga?.Invoke(q) == true)
                    {
                        // La tarea tal cual y con continuaciones SÍNCRONAS, sin
                        // ContinueWith: completarla dentro de cut.InvokeAsync
                        // ejecuta allí mismo, en el dispatcher, la continuación
                        // de la página, así que cuando ResolverAsync vuelve la
                        // respuesta YA se procesó y la aserción siguiente mira
                        // su efecto. Con el salto al pool que había antes, la
                        // aserción podía correr antes que la respuesta: quitar
                        // la guarda de generación (mutación M1) salía en verde.
                        var tcs = new TaskCompletionSource<ResultadoPaginado<IncidenciaListaDto>>();
                        CargasPendientes.Add((q, tcs));
                        return (Task<TResponse>)(object)tcs.Task;
                    }

                    return Task.FromResult((TResponse)(object)new ResultadoPaginado<IncidenciaListaDto>(Filas, TotalElementos ?? Filas.Count, q.Pagina, q.TamanoPagina));

                case ObtenerIncidenciaPorIdQuery q:
                    if (DetallesDiferidos)
                    {
                        // Mismo motivo que las cargas diferidas de arriba.
                        var tcs = new TaskCompletionSource<IncidenciaDetalleDto?>();
                        DetallesPendientes[q.Id] = tcs;
                        return (Task<TResponse>)(object)tcs.Task;
                    }

                    return Task.FromResult((TResponse)(object)Detalles[q.Id]);

                case ObtenerCentrosParaSelectorQuery when CentrosPendientes is { } esperaCentros:
                    return (Task<TResponse>)(object)esperaCentros;
                case ObtenerCentrosParaSelectorQuery:
                    if (FallosSincronosDeCentros > 0)
                    {
                        FallosSincronosDeCentros--;
                        throw new InvalidOperationException("Fallo de Centros simulado.");
                    }

                    return Task.FromResult((TResponse)(object)CentrosSelector);

                case ObtenerFiltrosGuardadosQuery:
                    return Task.FromResult((TResponse)(object)(IReadOnlyList<FiltroGuardadoDto>)FiltrosGuardados.ToList());

                case GuardarFiltroCommand:
                    return Task.FromResult((TResponse)(object)Result.Exito(Guid.NewGuid()));

                case ObtenerVistaRecordadaQuery:
                    return Task.FromResult((TResponse)(object)VistaRecordada!);

                case GuardarVistaRecordadaCommand:
                case OlvidarVistaRecordadaCommand:
                    return Task.FromResult((TResponse)(object)Result.Exito());

                case ObtenerTrabajadoresParaSelectorQuery:
                    return Task.FromResult((TResponse)(object)TrabajadoresSelector);

                case EditarIncidenciaCommand:
                    if (RespuestaEditarPendiente is not null)
                        return (Task<TResponse>)(object)RespuestaEditarPendiente.Task;
                    return Task.FromResult((TResponse)(object)RespuestaEditar);

                case EliminarIncidenciaCommand:
                case MarcarResueltaIncidenciaCommand:
                    return Task.FromResult((TResponse)(object)Result.Exito());

                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private IRenderedComponent<Incidencias> Renderizar(MediadorControlado mediador, string? estado = null)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();

        Services.GetRequiredService<NavigationManager>()
            .NavigateTo(estado is null ? "incidencias" : "incidencias?estado=" + Uri.EscapeDataString(estado));

        return Render<Incidencias>();
    }

    private static Task ResolverAsync(
        IRenderedComponent<Incidencias> cut,
        TaskCompletionSource<ResultadoPaginado<IncidenciaListaDto>> respuesta,
        params IncidenciaListaDto[] filas) =>
        cut.InvokeAsync(() => respuesta.TrySetResult(new ResultadoPaginado<IncidenciaListaDto>(filas, filas.Length, 1, 20)));


    [Fact]
    public async Task Una_carga_lenta_de_un_filtro_anterior_no_pisa_la_respuesta_del_filtro_vigente()
    {
        // Solo se retienen las cargas de «Todas» (la primera, sin filtro); las
        // de «Sin resolver» responden al momento. La del filtro vigente llega
        // así ANTES que la ya superada, sin que la prueba tenga que adivinar
        // cuántas cargas lanza QuickGrid por cambio (ver DiferirCarga).
        var mediador = new MediadorControlado { DiferirCarga = q => q.Resuelta is null };
        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => mediador.CargasPendientes.Should().NotBeEmpty());

        await cut.BotonDeFranja("Sin resolver").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ninguna incidencia con estos filtros"));
        mediador.Consultas.Should().Contain(q => q.Resuelta == false, "la carga vigente salió con el filtro puesto");

        // Y DESPUÉS llega la de «Todas», ya superada, con una incidencia.
        foreach (var carga in mediador.CargasPendientes.ToList())
            await ResolverAsync(cut, carga.Respuesta, Fila(IdAlfa, "Centro Alfa"));

        cut.Markup.Should().Contain("Ninguna incidencia con estos filtros",
            "la respuesta de un filtro que ya no está puesto no puede decidir qué estado vacío se pinta");
        cut.Markup.Should().NotContain("Centro Alfa",
            "la fila es la de la carga de «Todas» que llegó tarde, no la de «Sin resolver»");
    }

    [Fact]
    public void Mientras_llega_la_primera_carga_se_pinta_el_esqueleto_y_ningun_estado_vacio()
    {
        var mediador = new MediadorControlado { CargasDiferidas = true };
        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => mediador.CargasPendientes.Should().NotBeEmpty());

        cut.FindAll(".esqueleto-lista").Should().ContainSingle("la carga sigue pendiente");
        cut.Markup.Should().NotContain("Todavía no hay incidencias",
            "sin respuesta todavía, la pantalla no sabe si hay incidencias o no");
    }

    [Fact]
    public async Task Abrir_editar_en_dos_filas_seguidas_deja_el_formulario_de_la_ultima_y_guarda_sobre_ella()
    {
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")],
            DetallesDiferidos = true
        };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        // «Editar» en Alfa: su detalle queda pendiente. El clic no se espera,
        // porque su manejador está a mitad de un await que decide la prueba.
        await cut.FindAll("table .menu-acciones-disparador")[0].ClickAsync(new());
        var editarAlfa = cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar");
        var clicAlfa = editarAlfa.ClickAsync(new());
        cut.WaitForAssertion(() => mediador.DetallesPendientes.Should().ContainKey(IdAlfa));

        // «Editar» en Beta, con el de Alfa todavía en vuelo.
        await cut.FindAll("table .menu-acciones-disparador")[1].ClickAsync(new());
        var editarBeta = cut.FindAll(".menu-acciones-item").Where(b => b.TextContent.Trim() == "Editar").Last();
        var clicBeta = editarBeta.ClickAsync(new());
        cut.WaitForAssertion(() => mediador.DetallesPendientes.Should().ContainKey(IdBeta));

        // Llega primero Beta y DESPUÉS Alfa, la respuesta ya superada.
        await cut.InvokeAsync(() => mediador.DetallesPendientes[IdBeta].SetResult(Detalle(IdBeta, "Centro Beta", VersionBeta, "Andamio sin barandilla")));
        await clicBeta;
        await cut.InvokeAsync(() => mediador.DetallesPendientes[IdAlfa].SetResult(Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave")));
        await clicAlfa;

        cut.FindAll(".aviso-requisito").Should().BeEmpty("el Centro del alta no condiciona la edición");
        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Beta",
            "el formulario a la vista es el de la última fila en la que se pulsó «Editar»");

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());

        var comando = mediador.Peticiones.OfType<EditarIncidenciaCommand>().Should().ContainSingle().Subject;
        comando.Id.Should().Be(IdBeta, "guardar tiene que ir contra la incidencia que el formulario enseña");
        comando.Version.Should().Be(VersionBeta);
        comando.Descripcion.Should().Be("Andamio sin barandilla");
        comando.Gravedad.Should().Be(GravedadIncidencia.MuyGrave);
    }

    /// <summary>
    /// P4 (2026-09-23): el selector de Trabajador de la incidencia ofrece la base general del Tenant
    /// sin DNI. El fake siembra un DNI conocido en el origen (<see cref="TrabajadorSelectorFalso"/>).
    /// </summary>
    [Fact]
    public async Task El_selector_de_trabajador_de_la_incidencia_no_muestra_el_DNI()
    {
        var trabajadorId = Guid.NewGuid();
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa")],
            TrabajadoresSelector = [TrabajadorSelectorFalso.Crear(trabajadorId, "Iker Zubiri Olano")],
        };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nueva incidencia").ClickAsync(new());

        var opcion = cut.Find($".drawer-panel option[value='{trabajadorId}']");
        opcion.TextContent.Trim().Should().Be("Iker Zubiri Olano");
        cut.Markup.Should().NotContain(TrabajadorSelectorFalso.DniSembrado);
    }

    [Fact]
    public async Task Reintentar_tras_un_error_de_carga_vuelve_a_pedir_la_lista_y_la_pinta()
    {
        var mediador = new MediadorControlado { FallarCargas = true, Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => cut.Find("[role='alert']").TextContent.Should().Contain("No pudimos cargar las incidencias"));

        mediador.FallarCargas = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));
        cut.Markup.Should().NotContain("No pudimos cargar las incidencias");
    }

    [Fact]
    public async Task La_franja_de_estado_marca_el_filtro_y_Todas_lo_quita_de_la_lista_y_de_la_url()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador, estado: "SinResolver");

        cut.WaitForAssertion(() => cut.BotonDeFranja("Sin resolver").GetAttribute("aria-pressed").Should().Be("true"));
        mediador.Consultas.Last().Resuelta.Should().Be(false, "punto de partida: la consulta sale filtrada por la URL");
        cut.FindAll(".chip-filtro").Should().BeEmpty("el estado lo dice la franja marcada, no un chip");

        await cut.BotonDeFranja("Todas").ClickAsync(new());

        cut.WaitForAssertion(() => mediador.Consultas.Last().Resuelta.Should().BeNull());
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("estado=",
            "si el estado se quedara en la URL, OnParametersSet lo devolvería en la siguiente navegación");
    }

    [Fact]
    public async Task Con_los_dos_estados_marcados_la_lista_sale_sin_filtro_y_la_URL_sin_estado()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador, estado: "SinResolver");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.BotonDeFranja("Resuelta").ClickAsync(new());

        cut.WaitForAssertion(() => mediador.Consultas.Last().Resuelta.Should().BeNull());
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("estado=");
    }

    [Fact]
    public async Task La_busqueda_viaja_en_la_URL_y_se_restaura_de_ella()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.InvokeAsync(() => cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("alfa"));

        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("q=alfa");
    }

    [Fact]
    public void Es_el_listado_nuevo_con_el_tipo_y_su_codigo_INC_en_la_primera_columna()
    {
        var cut = Renderizar(new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));
        cut.Find(".contenedor-pagina").ClassList.Should().Contain("lista-design");
        cut.FindAll(".cabecera-pagina button[aria-label='Selección múltiple']").Should().ContainSingle("el conmutador ☑ vive en la cabecera");
        cut.FindAll(".barra-herramientas-lista button[aria-label='Selección múltiple']").Should().BeEmpty("sin el botón de la barra antigua");
        cut.FindAll("thead th").First().TextContent.Should().Contain("Incidencia");
        var primera = cut.Find("tbody tr td");
        primera.QuerySelector(".incidencia-nombre-tipo").Should().NotBeNull();
        primera.QuerySelector(".incidencia-referencia")!.TextContent.Should().Contain("INC-" + IdAlfa.ToString("N")[^8..].ToUpperInvariant());
        cut.FindAll(".tarjeta-listado").Should().ContainSingle();
    }

    [Fact]
    public void El_contador_de_la_cabecera_dice_el_total()
    {
        var sinFiltro = Renderizar(new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] });

        sinFiltro.WaitForAssertion(() => sinFiltro.Find(".cabecera-listado-contador").TextContent.Trim().Should().Be("1"));
    }

    [Fact]
    public void Con_filtro_el_contador_dice_el_total_filtrado()
    {
        var cut = Renderizar(
            new MediadorControlado
            {
                Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")],
                TotalElementos = 42
            },
            estado: "SinResolver");

        cut.WaitForAssertion(() => cut.Find(".cabecera-listado-contador").TextContent.Trim().Should().Be("42"));
    }

    [Fact]
    public async Task La_busqueda_viaja_en_la_consulta()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.Find("input[placeholder^='Buscar por centro']").InputAsync(new ChangeEventArgs { Value = "andamio" });

        cut.WaitForAssertion(() => mediador.Consultas.Last().Busqueda.Should().Be("andamio"), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Un_guardado_lento_de_Alfa_no_cierra_ni_altera_el_formulario_de_Beta()
    {
        var respuestaEditarAlfa = new TaskCompletionSource<Result>();
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")],
            RespuestaEditarPendiente = respuestaEditarAlfa
        };
        mediador.Detalles[IdAlfa] = Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave");
        mediador.Detalles[IdBeta] = Detalle(IdBeta, "Centro Beta", VersionBeta, "Andamio sin barandilla");
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        await cut.FindAll("table .menu-acciones-disparador")[0].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());

        var guardarAlfa = cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());
        cut.WaitForAssertion(() => mediador.Peticiones.OfType<EditarIncidenciaCommand>().Should().ContainSingle());

        await cut.FindAll("table .menu-acciones-disparador")[1].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());
        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Beta");

        await cut.InvokeAsync(() => respuestaEditarAlfa.TrySetResult(Result.Exito()));
        await guardarAlfa;

        cut.FindAll(".drawer-panel").Should().ContainSingle("el guardado de Alfa no puede cerrar el formulario de Beta");
        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Beta");
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_de_guardado_lento_de_Alfa_no_muestra_su_error_en_el_formulario_de_Beta()
    {
        var respuestaEditarAlfa = new TaskCompletionSource<Result>();
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")],
            RespuestaEditarPendiente = respuestaEditarAlfa
        };
        mediador.Detalles[IdAlfa] = Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave");
        mediador.Detalles[IdBeta] = Detalle(IdBeta, "Centro Beta", VersionBeta, "Andamio sin barandilla");
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        await cut.FindAll("table .menu-acciones-disparador")[0].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());

        var guardarAlfa = cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());
        cut.WaitForAssertion(() => mediador.Peticiones.OfType<EditarIncidenciaCommand>().Should().ContainSingle());

        await cut.FindAll("table .menu-acciones-disparador")[1].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());
        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Beta");

        await cut.InvokeAsync(() => respuestaEditarAlfa.TrySetResult(Result.Fallo(Error.Crear("Guardar.Alfa", "Error de Alfa."))));
        await guardarAlfa;

        cut.FindAll(".drawer-panel").Should().ContainSingle();
        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Beta");
        cut.FindAll(".alerta-formulario").Should().BeEmpty("el fallo de Alfa no pertenece al formulario de Beta");
    }

    [Fact]
    public async Task Un_conflicto_de_version_se_explica_con_el_texto_de_la_incidencia()
    {
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa")],
            RespuestaEditar = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona modificó esta incidencia mientras lo editabas."))
        };
        mediador.Detalles[IdAlfa] = Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave");
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.Find("table .menu-acciones-disparador").ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());

        mediador.Peticiones.OfType<EditarIncidenciaCommand>().Should().ContainSingle()
            .Which.Version.Should().Be(VersionAlfa, "el conflicto se detecta porque viaja la versión leída al abrir");
        cut.Find(".alerta-formulario").TextContent.Should().Be(
            "Otra persona guardó esta incidencia mientras la tenías abierta. Vuelve a abrirla para no pisar sus cambios.");
    }

    [Fact]
    public async Task El_atajo_x_marca_la_fila_a_la_vista_y_no_en_una_seleccion_invisible()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));
        cut.FindAll("input[type='checkbox']").Should().BeEmpty("sin «Selección múltiple» no hay casillas");

        var atajos = cut.FindComponent<AtajosListaTeclado>();
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("x"));

        cut.Find("input[aria-label^='Seleccionar la incidencia de Centro Alfa']").HasAttribute("checked").Should().BeTrue(
            "la fila marcada con x tiene que verse marcada, no quedar en una selección que la tabla no enseña");
        cut.Find(".barra-acciones-lote-cantidad").TextContent.Should().Contain("1 seleccionado");
    }

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    public async Task Eliminar_seleccionados_solo_se_ofrece_a_los_roles_con_escritura(string rol, bool seOfrece)
    {
        // EliminarIncidenciasCommand es ICommand que AutorizacionEscrituraBehavior deniega a
        // Consulta. El caso con escritura es el control de que la selección llegó a hacerse.
        this.ConRolDeEscritura(rol);
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        var atajos = cut.FindComponent<AtajosListaTeclado>();
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("x"));

        cut.Find("input[aria-label^='Seleccionar la incidencia de Centro Alfa']").HasAttribute("checked").Should().BeTrue();
        cut.FindAll(".barra-acciones-lote button").Any(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .Should().Be(seOfrece);
    }

    [Fact]
    public async Task Eliminar_una_incidencia_confirma_y_envia_el_comando_con_su_id()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        await cut.FindAll("table .menu-acciones-disparador")[1].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new());

        mediador.Peticiones.OfType<EliminarIncidenciaCommand>().Should().BeEmpty("abrir el diálogo no borra nada");
        cut.Find(".modal-contenido").TextContent.Should().Contain("¿Eliminar la incidencia de Centro Beta?");

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new());

        mediador.Peticiones.OfType<EliminarIncidenciaCommand>().Should().ContainSingle()
            .Which.Id.Should().Be(IdBeta);
    }

    /// <summary>
    /// Maqueta «Flujos 10 Incidencias y Gestiones»: resolver ofrece Deshacer, que manda la acción contraria
    /// sobre la misma Incidencia y no encadena otro aviso con Deshacer.
    /// </summary>
    [Fact]
    public async Task Resolver_una_incidencia_ofrece_Deshacer_que_la_reabre_sin_encadenar_otro_aviso()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        await cut.FindAll("table .menu-acciones-disparador")[1].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Marcar resuelta").ClickAsync(new());

        mediador.Peticiones.OfType<MarcarResueltaIncidenciaCommand>().Should().Equal([new MarcarResueltaIncidenciaCommand(IdBeta, true)]);
        var toasts = Services.GetRequiredService<ToastService>();
        var aviso = toasts.Mensajes.Single(m => m.TextoAccion == "Deshacer");
        await cut.InvokeAsync(aviso.OnAccion!);

        mediador.Peticiones.OfType<MarcarResueltaIncidenciaCommand>().Should().Equal(
            [new MarcarResueltaIncidenciaCommand(IdBeta, true), new MarcarResueltaIncidenciaCommand(IdBeta, false)]);
        toasts.Mensajes.Where(m => m.TextoAccion == "Deshacer").Should().ContainSingle("el Deshacer no ofrece otro Deshacer");
    }

    // --- Recuento de consultas ----------------------------------------------------------------

    private static int ConsultasDeLista(MediadorControlado mediador) => mediador.Consultas.Count();

    /// <summary>
    /// Cambiar el filtro de estado recarga la lista UNA vez.
    /// <c>SetCurrentPageIndexAsync</c> ya avisa a QuickGrid aunque la página no
    /// cambie, así que refrescar además la rejilla pedía lo mismo dos veces.
    /// El doble devuelve siempre las mismas filas, así que el total no se mueve
    /// y no puede colarse en el recuento una repetición de QuickGrid.
    /// </summary>
    [Fact]
    public async Task Cambiar_de_filtro_sin_cambiar_el_total_hace_una_sola_consulta()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => ConsultasDeLista(mediador).Should().BeGreaterThan(0));
        var consultasAntes = ConsultasDeLista(mediador);

        await cut.BotonDeFranja("Sin resolver").ClickAsync(new());

        cut.WaitForAssertion(() => mediador.Consultas.Last().Resuelta.Should().BeFalse());
        (ConsultasDeLista(mediador) - consultasAntes).Should().Be(1,
            "avisar a la paginación y refrescar la rejilla son dos formas de pedir lo mismo");
    }

    /// <summary>
    /// Cambiar el tamaño de página pide la página 1 del tamaño nuevo UNA vez,
    /// por el mismo motivo.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_tamano_de_pagina_hace_una_sola_consulta()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => ConsultasDeLista(mediador).Should().BeGreaterThan(0));
        var consultasAntes = ConsultasDeLista(mediador);

        await cut.Find(".pie-lista-opciones select").ChangeAsync(new ChangeEventArgs { Value = "50" });

        cut.WaitForAssertion(() => mediador.Consultas.Last().TamanoPagina.Should().Be(50));
        mediador.Consultas.Last().Pagina.Should().Be(1);
        (ConsultasDeLista(mediador) - consultasAntes).Should().Be(1,
            "el total no se mueve: la única consulta que cabe contar es la del tamaño nuevo");
    }

    // --- P1-E2b: aviso de cambios sin guardar -------------------------------------------------

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private async Task<(IRenderedComponent<Incidencias> Cut, MediadorControlado Mediador)> AbrirEdicionDeAlfaAsync()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa")] };
        mediador.Detalles[IdAlfa] = Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave");
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));
        await cut.FindAll("table .menu-acciones-disparador")[0].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());
        cut.Find(".drawer-panel textarea").TextContent.Should().Be("Caída en la nave",
            "el test necesita la edición abierta con los datos cargados");
        return (cut, mediador);
    }

    [Fact]
    public async Task Aviso_la_edicion_recien_cargada_no_pregunta_al_salir()
    {
        var (cut, _) = await AbrirEdicionDeAlfaAsync();

        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "los datos cargados de la incidencia no son un cambio");
    }

    /// <summary>D-05: «Cancelar» cierra como la X.</summary>
    [Fact]
    public async Task Cancelar_la_edicion_con_la_descripcion_cambiada_pregunta_y_sin_tocar_cierra()
    {
        var (cut, _) = await AbrirEdicionDeAlfaAsync();
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".drawer-pie", ".drawer-panel");

        await cut.FindAll("table .menu-acciones-disparador")[0].ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Caída en la nave 2" });
        await cut.PulsarCancelarDelPieAsync(".drawer-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync(".drawer-panel");
    }

    [Fact]
    public async Task Aviso_la_edicion_con_la_descripcion_cambiada_pregunta_al_salir()
    {
        var (cut, _) = await AbrirEdicionDeAlfaAsync();

        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Caída en la nave 2" });

        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
    }

    [Fact]
    public async Task Aviso_guardar_la_edicion_deja_salir_sin_preguntar()
    {
        var (cut, mediador) = await AbrirEdicionDeAlfaAsync();
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Caída en la nave 2" });

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());

        mediador.Peticiones.OfType<EditarIncidenciaCommand>().Should().ContainSingle("el caso solo vale si se guardó");
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "lo escrito ya está guardado");
    }

    [Fact]
    public async Task Aviso_el_alta_con_la_fecha_de_hoy_puesta_no_pregunta_y_con_descripcion_si()
    {
        var cut = Renderizar(new MediadorControlado());
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nueva incidencia").ClickAsync(new());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());

        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Andamio sin barandilla" });
        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
        await cut.PulsarEnElAvisoAsync("Seguir editando");

        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "" });
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "vaciar la descripción deja el alta como se abrió, con la fecha de hoy");
    }
}
