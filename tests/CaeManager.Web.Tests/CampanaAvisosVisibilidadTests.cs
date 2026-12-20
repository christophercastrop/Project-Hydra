using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Notificaciones.Queries.ObtenerAvisosCampana;
using CaeManager.Application.Notificaciones.Queries.ObtenerNotificacionesPendientes;
using CaeManager.Application.Operaciones.ApoyoCartera;
using CaeManager.Application.Operaciones.ApoyoCartera.Queries;
using CaeManager.Application.Operaciones.IncorporacionCartera;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using CaeManager.Application.Usuarios.Queries.ObtenerOperacionesSinPrincipal;
using CaeManager.Application.VigilanciaNormativa.Queries.ObtenerAvisosRevisionNormativa;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Notificaciones;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// R-06 del inventario de rendimiento: el refresco de 60 s de <c>CampanaAvisos</c> lanza cinco consultas
/// (seis con avisos normativos pendientes) que compiten por la puerta de acceso a la base de datos del
/// circuito, y las lanzaba también con la pestaña oculta, donde nadie ve el contador. Con la pestaña
/// oculta el tick no lee; con ella visible, o si no se puede saber, lee como siempre.
///
/// <para>
/// <b>Instrumento:</b> un <see cref="IMediator"/> que cuenta los envíos (cada Query es el despacho a la base
/// de datos de su fuente), un reloj manual que dispara el tick de 60 s a voluntad y un <see cref="IJSRuntime"/>
/// que contesta a <c>estaOculta</c> con el valor que fije el test. <b>Lo que NO observa:</b> Page Visibility
/// real del navegador (el módulo JS no se ejecuta aquí) ni comandos SQL: cuenta Queries, no sentencias.
/// </para>
/// </summary>
public class CampanaAvisosVisibilidadTests : BunitContext
{
    // R-06b: el Núcleo de la campana va en una sola Query (ObtenerAvisosCampanaQuery); la normativa, de Outbound, aparte.
    private const int FuentesPorCarga = 2;

    private readonly MediadorQueCuenta _mediador = new();
    private readonly RelojConTemporizadorManual _reloj = new();
    private readonly JsConVisibilidad _js = new();
    private readonly ContadorMenuDePrueba _contador = new();
    private readonly AlcanceMemorizadoDePrueba _alcance;

    public CampanaAvisosVisibilidadTests()
    {
        Services.AddLocalization();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddSingleton<IAlertaOperativa>(new AlertaNula());
        Services.AddSingleton<ToastService>();
        Services.AddSingleton<AntiforgeryStateProvider>(new AntiforgerySinToken());
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<TimeProvider>(_reloj);
        Services.AddSingleton<IContadorAsignacionesPendientesMenu>(_contador);
        Services.AddScoped<RefrescoContadoresMenu>();
        Services.AddSingleton<IJSRuntime>(_js);
        _alcance = AlcanceMemorizadoDePrueba.Registrar(Services);
    }

    private IRenderedComponent<CampanaAvisos> MontarYEsperarAlReloj()
    {
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", isInteractive: true));
        var campana = Render<CampanaAvisos>();
        Esperar(() => _reloj.Temporizador is not null, "el temporizador del refresco no se creó");
        return campana;
    }

    private static void Esperar(Func<bool> condicion, string motivo) =>
        SpinWait.SpinUntil(condicion, TimeSpan.FromSeconds(10)).Should().BeTrue(motivo);

    [Fact]
    public void Con_la_pestana_oculta_el_tick_no_consulta_y_con_ella_visible_si()
    {
        MontarYEsperarAlReloj();
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga, "el arranque del circuito lee las fuentes una vez");

        // Tick 1, oculta: el tick pregunta por la visibilidad y no lee.
        _js.Oculta = true;
        _reloj.Temporizador!.Disparar();
        Esperar(() => _js.Preguntas == 1, "el tick 1 no preguntó por la visibilidad");

        // Tick 2, visible: lee. Que el tick 2 haya empezado implica que el 1 terminó del todo.
        _js.Oculta = false;
        _reloj.Temporizador.Disparar();
        Esperar(() => _js.Preguntas == 2, "el tick 2 no preguntó por la visibilidad");

        // Tick 3, oculta de nuevo: que haya empezado implica que el 2 terminó de leer.
        _js.Oculta = true;
        _reloj.Temporizador.Disparar();
        Esperar(() => _js.Preguntas == 3, "el tick 3 no preguntó por la visibilidad");

        // Tick 4, oculta: que haya empezado implica que el 3 terminó del todo, así que el recuento ya es estable.
        _reloj.Temporizador.Disparar();
        Esperar(() => _js.Preguntas == 4, "el tick 4 no preguntó por la visibilidad");

        _contador.Lecturas.Should().Be(0, "sin el enlace de Contratos de acceso no hay suscriptores ni consultas");
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 2,
            "arranque (5) + ticks ocultos (0) + tick visible (5) + ticks ocultos (0): un tick con la pestaña oculta no debe leer");
    }

    [Fact]
    public void El_reloj_pide_el_contador_aunque_fallen_el_arranque_y_un_ciclo_y_vuelve_a_leer()
    {
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += _ => { };
        _mediador.Fallar = true;
        var campana = MontarYEsperarAlReloj();
        campana.Find("[data-limite-errores-compacto]");
        _contador.Lecturas.Should().Be(1, "el fallo inicial también debe pedir el contador");

        _reloj.Temporizador!.Disparar();
        Esperar(() => _contador.Lecturas == 2, "el ciclo fallido también debe pedir el contador");
        _mediador.Consultas.Should().HaveCount(2);

        _mediador.Fallar = false;
        _reloj.Temporizador.Disparar();
        Esperar(() => _contador.Lecturas == 3, "el reloj debe seguir tras el fallo");
        _mediador.Consultas.Should().HaveCount(2 + FuentesPorCarga);
        campana.WaitForAssertion(() => campana.FindAll("[data-limite-errores-compacto]").Should().BeEmpty());
    }

    [Fact]
    public void Cada_ciclo_vuelve_a_comprobar_el_acceso_y_si_no_puede_no_lee_avisos_ni_contador()
    {
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += _ => { };
        MontarYEsperarAlReloj();
        _alcance.Invalidaciones.Should().Be(0, "la carga inicial la pide la propia persona al entrar");
        _alcance.Falla = true;

        _reloj.Temporizador!.Disparar();
        Esperar(() => _alcance.Invalidaciones == 1, "el ciclo debe comprobar el acceso");

        // Que el segundo ciclo lea implica que el primero terminó: lo que hay contado es solo del segundo.
        _alcance.Falla = false;
        _reloj.Temporizador.Disparar();
        Esperar(() => _contador.Lecturas == 1, "el reloj debe seguir tras no poder comprobar el acceso");
        _alcance.Invalidaciones.Should().Be(2);
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 2, "el ciclo que no pudo comprobar el acceso no leyó nada");
    }

    [Fact]
    public async Task Al_desconectarse_JS_el_reloj_termina_sin_error_y_no_vuelve_a_consultar()
    {
        var registro = new RegistroQueCapturaTodo<ExcepcionDeCircuitoDesconectado>();
        Services.AddSingleton<ILogger<ExcepcionDeCircuitoDesconectado>>(registro);
        // El montaje estático evita el arranque automático, que descarta la tarea que queremos observar.
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Static", isInteractive: false));
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += _ => { };
        var campana = Render<CampanaAvisos>();
        var metodo = typeof(CampanaAvisos).GetMethod(
            "RefrescarPeriodicamenteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var bucle = (Task)metodo.Invoke(campana.Instance, [CancellationToken.None])!;
        var reloj = _reloj.Temporizador!;

        reloj.Disparar();
        await campana.WaitForAssertionAsync(() => _contador.Lecturas.Should().Be(1), TimeSpan.FromSeconds(10));
        _js.Desconectado = true;
        reloj.Disparar();
        await bucle.WaitAsync(TimeSpan.FromSeconds(10));

        _js.Desconectado = false;
        reloj.Disparar();
        _js.Preguntas.Should().Be(2);
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga);
        _contador.Lecturas.Should().Be(1);
        registro.Entradas.Should().BeEmpty("la captura general registraría la desconexión como un fallo del reloj");
    }

    [Fact]
    public void Si_vence_el_plazo_de_visibilidad_lee_y_pide_el_contador_en_ese_ciclo_y_el_siguiente()
    {
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += _ => { };
        MontarYEsperarAlReloj();
        _js.AgotaPlazo = true;

        _reloj.Temporizador!.Disparar();
        Esperar(() => _contador.Lecturas == 1, "sin respuesta de visibilidad se debe refrescar el contador");
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 2);

        _js.AgotaPlazo = false;
        _reloj.Temporizador.Disparar();
        Esperar(() => _contador.Lecturas == 2, "el reloj debe seguir tras vencer el plazo de JS");
        _js.Preguntas.Should().Be(2);
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 3);
    }

    [Fact]
    public void Si_se_cancela_solo_la_carga_el_siguiente_ciclo_lee_y_pide_el_contador()
    {
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += _ => { };
        MontarYEsperarAlReloj();
        _mediador.CancelarSiguiente = true;

        _reloj.Temporizador!.Disparar();
        Esperar(() => _mediador.Consultas.Count == FuentesPorCarga + 1, "se debe intentar la carga que se cancela");

        _reloj.Temporizador.Disparar();
        Esperar(() => _contador.Lecturas == 1, "el reloj debe seguir tras la cancelación ajena al componente");
        _js.Preguntas.Should().Be(2);
        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 2 + 1);
    }

    [Fact]
    public void Si_no_se_puede_saber_la_visibilidad_el_tick_lee_como_antes()
    {
        MontarYEsperarAlReloj();
        _js.Falla = true;

        _reloj.Temporizador!.Disparar();
        Esperar(() => _mediador.Consultas.Count >= FuentesPorCarga * 2, "con el módulo de visibilidad roto el tick debía leer");

        _mediador.Consultas.Should().HaveCount(FuentesPorCarga * 2);
    }

    private sealed class AntiforgerySinToken : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class AlertaNula : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) { }
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();
        private sealed class Nada : IDisposable { public void Dispose() { } }
    }

    /// <summary>Reloj que entrega el temporizador del refresco (periodo de 60 s) para dispararlo a mano.</summary>
    private sealed class RelojConTemporizadorManual : TimeProvider
    {
        public TemporizadorManual? Temporizador { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromSeconds(60))
                return base.CreateTimer(callback, state, dueTime, period);

            return Temporizador = new TemporizadorManual(callback, state);
        }
    }

    private sealed class TemporizadorManual(TimerCallback callback, object? state) : ITimer
    {
        public void Disparar() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class JsConVisibilidad : IJSRuntime
    {
        private int _preguntas;
        public volatile bool Oculta;
        public volatile bool Falla;
        public volatile bool AgotaPlazo;
        public volatile bool Desconectado;
        public int Preguntas => Volatile.Read(ref _preguntas);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            identifier == "import" ? ValueTask.FromResult((TValue)(object)new Modulo(this)) : default;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        private sealed class Modulo(JsConVisibilidad js) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            {
                if (identifier != "estaOculta")
                    return default;

                Interlocked.Increment(ref js._preguntas);
                if (js.Desconectado)
                    throw new JSDisconnectedException("Circuito desconectado");
                if (js.AgotaPlazo)
                    throw new TaskCanceledException("Venció el plazo de JS");
                if (js.Falla)
                    throw new JSException("módulo roto");
                return ValueTask.FromResult((TValue)(object)js.Oculta);
            }

            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
                InvokeAsync<TValue>(identifier, args);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class MediadorQueCuenta : IMediator
    {
        private readonly List<Type> _consultas = [];
        private readonly object _cerrojo = new();
        public volatile bool Fallar;
        public volatile bool CancelarSiguiente;

        public IReadOnlyList<Type> Consultas
        {
            get { lock (_cerrojo) return [.. _consultas]; }
        }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            lock (_cerrojo) _consultas.Add(request.GetType());
            if (CancelarSiguiente)
            {
                CancelarSiguiente = false;
                throw new OperationCanceledException();
            }
            if (Fallar) throw new InvalidOperationException("Fallo de la campana");
            object respuesta = request switch
            {
                ObtenerAvisosCampanaQuery => new AvisosCampanaDto([], [], new PropuestasApoyoPendientesDto([], []), AlertaDePrincipal.Ninguna),
                ObtenerNotificacionesPendientesQuery => (IReadOnlyList<NotificacionDto>)[],
                ObtenerAvisosRevisionNormativaQuery => (IReadOnlyList<AvisoRevisionNormativaDto>)[],
                ObtenerSolicitudesIncorporacionCarteraQuery => Result.Exito(new BandejaIncorporacionCarteraDto(false, [], [], [])),
                ObtenerPropuestasApoyoPendientesQuery => new PropuestasApoyoPendientesDto([], []),
                ObtenerOperacionesSinPrincipalQuery => AlertaDePrincipal.Ninguna,
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta);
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
}
