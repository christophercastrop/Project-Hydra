using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Application.Telemetria.Queries.ObtenerTiempoGestionConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Telemetria;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// R-12 del inventario de rendimiento: el cronómetro de gestión no debe provocar un
/// lote de render por segundo en el servidor por circuito. Los segundos visibles los
/// avanza el navegador (<c>MedidorTiempoGestion.razor.js</c>); el servidor solo renderiza
/// al cambiar de estado o al guardar el tiempo. El tiempo acumulado que se registra no
/// cambia: es una prueba de pintura, no del cómputo.
/// </summary>
public class MedidorTiempoGestionRelojTests : BunitContext
{
    private const string ModuloReloj = "./Features/Comunicaciones/Components/MedidorTiempoGestion.razor.js";
    private const int SegundosPrevios = 100;
    private const int Tope = RegistrarTramoGestionCommandHandler.SegundosMaximosPorTramo;
    private static readonly Guid Conversacion = Guid.Parse("eeeeeeee-0000-0000-0000-000000000012");

    private readonly RelojManual _reloj = new();
    private readonly MediatorFalso _mediador = new(SegundosPrevios);
    private readonly BunitJSModuleInterop _moduloReloj;
    private readonly BunitJSModuleInterop _moduloEntorno;
    private readonly ImportacionRetenible _js;

    public MedidorTiempoGestionRelojTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _moduloEntorno = JSInterop.SetupModule("./js/medidor-tiempo.js");
        _moduloReloj = JSInterop.SetupModule(ModuloReloj);
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<TimeProvider>(_reloj);
        // Antes de SetRendererInfo, que ya cierra el registro de servicios.
        _js = new ImportacionRetenible(JSInterop.JSRuntime);
        Services.AddSingleton<IJSRuntime>(_js);
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    private IRenderedComponent<MedidorTiempoGestion> Montar()
    {
        var cut = Render<MedidorTiempoGestion>(p => p.Add(c => c.ConversacionId, Conversacion));
        // El navegador recibe la base y el estado tras el primer render; sin eso el reloj visible no arranca.
        cut.WaitForAssertion(() => _moduloReloj.Invocations["sincronizar"].Should().NotBeEmpty());
        return cut;
    }

    /// <summary>Avanza el reloj de pared un segundo cada vez, dejando que el hilo del cronómetro (si existe) reaccione.</summary>
    private async Task AvanzarAsync(int segundos, int esperaRealMs = 100)
    {
        for (var i = 0; i < segundos; i++)
        {
            _reloj.Avanzar(TimeSpan.FromSeconds(1));
            await Task.Delay(15);
        }

        // Con la ventana real mayor que el periodo, un temporizador que no obedezca al reloj de prueba también se vería.
        await Task.Delay(esperaRealMs);
    }

    private int Apertura => (int)_moduloEntorno.Invocations["iniciar"].Last().Arguments[3]!;

    private (int Base, bool Corriendo, int Tope) UltimaSincronizacion()
    {
        var argumentos = _moduloReloj.Invocations["sincronizar"].Last().Arguments;
        return ((int)argumentos[1]!, (bool)argumentos[2]!, (int)argumentos[3]!);
    }

    /// <summary>
    /// Al volver a abrir la Conversación, el medidor nuevo puede arrancar antes de que el anterior se retire: con la misma clave, el
    /// «detener» del anterior dejaría al nuevo sin avisos de foco ni de inactividad.
    /// </summary>
    [Fact]
    public async Task Retirar_un_medidor_no_detiene_el_de_otra_apertura_de_la_misma_conversacion()
    {
        var anterior = Montar();
        Montar();

        await anterior.InvokeAsync(async () => await anterior.Instance.DisposeAsync());

        var iniciados = _moduloEntorno.Invocations["iniciar"].Select(i => (string)i.Arguments[0]!).ToList();
        iniciados.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        _moduloEntorno.Invocations["detener"].Select(i => (string)i.Arguments[0]!).Should().Equal(iniciados[0]);
    }

    /// <summary>El módulo llega cuando el medidor ya se ha retirado: arrancarlo dejaría escuchas que nadie pararía.</summary>
    [Fact]
    public async Task Un_medidor_retirado_mientras_carga_su_modulo_no_arranca_nada_en_el_navegador()
    {
        var cargado = new TaskCompletionSource();
        _js.Cargado = cargado.Task;
        var cut = Render<MedidorTiempoGestion>(p => p.Add(c => c.ConversacionId, Conversacion));
        cut.WaitForAssertion(() => JSInterop.Invocations["import"].Should().ContainSingle("control: está cargando el módulo"));
        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());

        await cut.InvokeAsync(() => cargado.SetResult());
        await cut.InvokeAsync(() => { });

        _moduloEntorno.Invocations["iniciar"].Should().BeEmpty();
        JSInterop.Invocations["import"].Should().ContainSingle("tampoco carga el del reloj");
    }

    [Fact]
    public async Task Cambiar_de_conversacion_mientras_llega_el_reloj_no_pierde_el_segundo_arranque()
    {
        var cargado = new TaskCompletionSource();
        _js.RelojCargado = cargado.Task;
        var cut = Render<MedidorTiempoGestion>(p => p.Add(c => c.ConversacionId, Conversacion));
        _moduloEntorno.Invocations["iniciar"].Should().ContainSingle();
        var primera = Apertura;
        cut.Render(p => p.Add(c => c.ConversacionId, Guid.NewGuid()));
        _moduloReloj.Invocations["sincronizar"].Should().BeEmpty();

        await cut.InvokeAsync(() => cargado.SetResult());
        await cut.InvokeAsync(() => { });
        _moduloEntorno.Invocations["iniciar"].Should().HaveCount(2);
        Apertura.Should().NotBe(primera);
        UltimaSincronizacion().Corriendo.Should().BeTrue();
    }

    private sealed class ImportacionRetenible(IJSRuntime real) : IJSRuntime
    {
        public Task Cargado { get; set; } = Task.CompletedTask;
        public Task RelojCargado { get; set; } = Task.CompletedTask;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            var valor = await real.InvokeAsync<TValue>(identifier, cancellationToken, args);
            if (identifier == "import")
            {
                await Cargado;
                if (args is [ModuloReloj]) await RelojCargado;
            }
            return valor;
        }
    }

    [Fact]
    public async Task En_marcha_el_servidor_no_repinta_por_segundo()
    {
        var cut = Montar();
        var antes = cut.RenderCount;

        await AvanzarAsync(60, esperaRealMs: 2200);

        (cut.RenderCount - antes).Should().Be(0,
            "los segundos los pinta el navegador: el servidor no debe renderizar el cronómetro cada segundo");
    }

    [Fact]
    public async Task En_pausa_manual_no_hay_ningun_render_ni_reloj_en_el_navegador()
    {
        var cut = Montar();
        await AvanzarAsync(30);
        cut.Find("button").Click();
        cut.WaitForAssertion(() => UltimaSincronizacion().Corriendo.Should().BeFalse());
        var antes = cut.RenderCount;
        var sincronizaciones = _moduloReloj.Invocations["sincronizar"].Count;

        await AvanzarAsync(60, esperaRealMs: 2200);

        (cut.RenderCount - antes).Should().Be(0, "en pausa el servidor no debe renderizar el cronómetro");
        _moduloReloj.Invocations["sincronizar"].Count.Should().Be(sincronizaciones);
        UltimaSincronizacion().Base.Should().Be(SegundosPrevios + 30, "la pausa congela exactamente lo medido hasta ese momento");
    }

    [Fact]
    public async Task El_navegador_arranca_desde_el_tiempo_acumulado_y_el_servidor_guarda_el_mismo()
    {
        var cut = Montar();
        UltimaSincronizacion().Should().Be((SegundosPrevios, true, SegundosPrevios + Tope));

        await AvanzarAsync(90);
        await cut.InvokeAsync(() => cut.Instance.RegistrarAccionCompletadaAsync());

        // Lo que se guarda (90 s del tramo) y lo que el navegador recibe como nueva base son la misma cuenta.
        var tramo = _mediador.Tramos.Should().ContainSingle().Subject;
        tramo.SegundosActivos.Should().Be(90);
        tramo.Motivo.Should().Be(MotivoCierreSesionGestion.AccionCompletada);
        UltimaSincronizacion().Should().Be(
            (SegundosPrevios + 90, true, SegundosPrevios + 90 + Tope));
        cut.Find(".medidor-tiempo-valor").TextContent.Should().Be("03:10", "100 s previos + 90 s del tramo = 190 s");
    }

    [Fact]
    public async Task Reanudar_a_mano_vuelve_a_poner_en_marcha_el_reloj_del_navegador_desde_lo_ya_medido()
    {
        var cut = Montar();
        await AvanzarAsync(30);
        cut.Find("button").Click();
        cut.WaitForAssertion(() => UltimaSincronizacion().Should().Be((SegundosPrevios + 30, false, SegundosPrevios + 30 + Tope)));
        await AvanzarAsync(20);

        // Los 20 s en pausa no cuentan: el navegador vuelve a avanzar desde lo ya medido.
        cut.Find("button").Click();

        cut.WaitForAssertion(() => UltimaSincronizacion().Should().Be((SegundosPrevios + 30, true, SegundosPrevios + 30 + Tope)));
    }

    [Fact]
    public async Task La_pausa_por_entorno_congela_y_la_reanudacion_vuelve_a_correr_sin_perder_segundos()
    {
        var cut = Montar();
        await AvanzarAsync(25);

        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("oculta", Apertura));
        cut.WaitForAssertion(() => UltimaSincronizacion().Should().Be((SegundosPrevios + 25, false, SegundosPrevios + Tope)));
        await AvanzarAsync(40);
        await cut.InvokeAsync(() => cut.Instance.ReanudadoPorEntorno(null, Apertura));
        cut.WaitForAssertion(() => UltimaSincronizacion().Should().Be((SegundosPrevios + 25, true, SegundosPrevios + Tope)));
        await AvanzarAsync(10);
        await cut.InvokeAsync(() => cut.Instance.RegistrarAccionCompletadaAsync());

        _mediador.Tramos.Should().ContainSingle().Which.SegundosActivos.Should().Be(35, "25 s antes de la pausa + 10 s después; los 40 s en segundo plano no cuentan");
    }

    [Fact]
    public async Task La_inactividad_cierra_el_tramo_y_deja_el_reloj_del_navegador_parado()
    {
        var cut = Montar();
        await AvanzarAsync(25);

        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("inactividad", Apertura));

        cut.WaitForAssertion(() => UltimaSincronizacion().Should().Be((SegundosPrevios + 25, false, SegundosPrevios + 25 + Tope)));
        var tramo = _mediador.Tramos.Should().ContainSingle().Subject;
        tramo.SegundosActivos.Should().Be(25);
        tramo.Motivo.Should().Be(MotivoCierreSesionGestion.Inactividad);
    }

    [Fact]
    public async Task Reanudar_tras_inactividad_pide_confirmar_el_foco_y_no_cuenta_la_pausa()
    {
        var cut = Montar();
        await AvanzarAsync(25);
        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("inactividad", Apertura));
        await AvanzarAsync(40);

        cut.Find("button").TextContent.Trim().Should().Be("Reanudar");
        cut.Find("button").Click();
        _moduloEntorno.Invocations["marcarInteraccion"].Should().ContainSingle();
        UltimaSincronizacion().Corriendo.Should().BeFalse();
        await cut.InvokeAsync(() => cut.Instance.ReanudadoPorEntorno(null, Apertura));
        UltimaSincronizacion().Should().Be((SegundosPrevios + 25, true, SegundosPrevios + 25 + Tope));
    }

    [Fact]
    public async Task Cambiar_de_conversacion_tras_inactividad_vuelve_a_armar_el_temporizador()
    {
        var cut = Montar();
        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("inactividad", Apertura));
        cut.Render(p => p.Add(c => c.ConversacionId, Guid.NewGuid()));

        _moduloEntorno.Invocations["iniciar"].Should().HaveCount(2);
        UltimaSincronizacion().Corriendo.Should().BeTrue();
    }

    [Fact]
    public async Task La_pausa_y_la_reanudacion_tardias_no_se_aplican_a_otra_apertura()
    {
        var cut = Montar();
        var anterior = Apertura;
        cut.Render(p => p.Add(c => c.ConversacionId, Guid.NewGuid()));
        Apertura.Should().NotBe(anterior);

        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("inactividad", anterior));
        UltimaSincronizacion().Corriendo.Should().BeTrue();
        await cut.InvokeAsync(() => cut.Instance.EnPausaPorEntorno("oculta", Apertura));
        await cut.InvokeAsync(() => cut.Instance.ReanudadoPorEntorno(null, anterior));
        UltimaSincronizacion().Corriendo.Should().BeFalse();
    }

    [Fact]
    public async Task Cambiar_de_conversacion_cierra_el_tramo_anterior_y_reinicia_el_reloj_del_navegador()
    {
        var cut = Montar();
        await AvanzarAsync(30);
        var sincronizaciones = _moduloReloj.Invocations["sincronizar"].Count;

        cut.Render(p => p.Add(c => c.ConversacionId, Guid.Parse("eeeeeeee-0000-0000-0000-000000000099")));

        cut.WaitForAssertion(() => _moduloReloj.Invocations["sincronizar"].Count.Should().BeGreaterThan(sincronizaciones));
        var tramo = _mediador.Tramos.Should().ContainSingle().Subject;
        tramo.SegundosActivos.Should().Be(30);
        tramo.Motivo.Should().Be(MotivoCierreSesionGestion.NavegacionFuera);
        UltimaSincronizacion().Should().Be((SegundosPrevios, true, SegundosPrevios + Tope));
    }

    [Fact]
    public void El_modulo_del_navegador_existe_en_la_ruta_que_importa_el_componente_y_exporta_lo_que_se_invoca()
    {
        // bUnit en modo Loose no comprueba que el módulo exista ni que exporte los nombres invocados.
        var raiz = AppContext.BaseDirectory;
        while (raiz is not null && !File.Exists(Path.Combine(raiz, "src", "CaeManager.Web", "CaeManager.Web.csproj")))
            raiz = Path.GetDirectoryName(raiz);
        raiz.Should().NotBeNull("el test localiza la raíz del repositorio");

        var ruta = Path.Combine(raiz!, "src", "CaeManager.Web", ModuloReloj.Replace("./", "").Replace('/', Path.DirectorySeparatorChar));
        File.Exists(ruta).Should().BeTrue($"el componente importa {ModuloReloj}");
        var js = File.ReadAllText(ruta);
        js.Should().Contain("export function sincronizar(").And.Contain("export function detener(");
    }

    [Fact]
    public async Task Al_retirar_el_componente_se_libera_el_reloj_del_navegador_y_se_guarda_el_tramo()
    {
        Montar();
        await AvanzarAsync(45);

        await DisposeComponentsAsync();

        _moduloReloj.Invocations["detener"].Should().NotBeEmpty("el intervalo del navegador no puede sobrevivir al componente");
        _mediador.Tramos.Should().ContainSingle().Which.SegundosActivos.Should().Be(45);
    }

    private sealed class MediatorFalso(int segundosPrevios) : IMediator
    {
        public List<RegistrarTramoGestionCommand> Tramos { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerTiempoGestionConversacionQuery:
                    return Task.FromResult((TResponse)(object)new TiempoGestionConversacionDto(true, segundosPrevios, 120));
                case RegistrarTramoGestionCommand tramo:
                    Tramos.Add(tramo);
                    return Task.FromResult((TResponse)(object)Result.Exito());
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Reloj de pared que solo avanza cuando el test lo dice y dispara los temporizadores que venzan.</summary>
    private sealed class RelojManual : TimeProvider
    {
        private readonly object _cerrojo = new();
        private readonly List<TemporizadorManual> _temporizadores = [];
        private DateTimeOffset _ahora = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_cerrojo) return _ahora;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_cerrojo)
            {
                var temporizador = new TemporizadorManual(callback, state, dueTime, period, _ahora);
                _temporizadores.Add(temporizador);
                return temporizador;
            }
        }

        public void Avanzar(TimeSpan intervalo)
        {
            List<TemporizadorManual> vencidos;
            lock (_cerrojo)
            {
                _ahora += intervalo;
                vencidos = _temporizadores.Where(t => t.Vence(_ahora)).ToList();
            }

            foreach (var temporizador in vencidos) temporizador.Disparar();
        }
    }

    private sealed class TemporizadorManual : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private DateTimeOffset? _proximo;
        private TimeSpan _periodo;

        public TemporizadorManual(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period, DateTimeOffset ahora)
        {
            _callback = callback;
            _state = state;
            Change(dueTime, period, ahora);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Change(dueTime, period, null);

        private bool Change(TimeSpan dueTime, TimeSpan period, DateTimeOffset? ahora)
        {
            _periodo = period;
            _proximo = dueTime == Timeout.InfiniteTimeSpan || ahora is null ? _proximo : ahora + dueTime;
            return true;
        }

        public bool Vence(DateTimeOffset ahora) => _proximo is { } p && p <= ahora;

        public void Disparar()
        {
            _proximo = _periodo > TimeSpan.Zero ? _proximo + _periodo : null;
            _callback(_state);
        }

        public void Dispose() => _proximo = null;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
