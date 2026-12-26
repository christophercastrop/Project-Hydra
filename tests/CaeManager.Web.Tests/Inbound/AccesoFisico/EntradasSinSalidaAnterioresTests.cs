using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Web.Features.Inbound.AccesoFisico.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests.Inbound.AccesoFisico;

/// <summary>El aviso suelto: qué hace con las respuestas tardías, el plazo y los fallos. En la pantalla lo prueba <c>BitacoraIngresosPantallaTests</c>.</summary>
public class EntradasSinSalidaAnterioresTests : BunitContext
{
    private static readonly ObtenerBitacoraIngresosQuery Listado = new(Desde: new DateOnly(2026, 11, 24), Hasta: new DateOnly(2026, 12, 23));

    private readonly List<(ObtenerEntradasSinSalidaAnterioresQuery Peticion, CancellationToken Token)> _pedidas = [];
    private Func<ObtenerEntradasSinSalidaAnterioresQuery, Task<EntradasSinSalidaAnterioresDto>> _responder = _ => Task.FromResult(EntradasSinSalidaAnterioresDto.Vacio);
    private bool _respetaLaCancelacion = true;
    private readonly RegistroEnMemoria _registro = new();

    public EntradasSinSalidaAnterioresTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<ILogger<EntradasSinSalidaAnteriores>>(_registro);
        Services.AddSingleton<IMediator>(new Mediador((peticion, token) =>
        {
            _pedidas.Add((peticion, token));
            var respuesta = _responder(peticion);
            return _respetaLaCancelacion ? respuesta.WaitAsync(token) : respuesta;
        }));
    }

    private static string Aviso(IRenderedComponent<EntradasSinSalidaAnteriores> cut) => cut.Find("[role=status]").TextContent.Trim();

    [Fact]
    public async Task Una_respuesta_que_llega_tarde_no_pisa_la_del_listado_actual()
    {
        var tardia = new TaskCompletionSource<EntradasSinSalidaAnterioresDto>();
        // Ignora la cancelación: la base puede haber terminado ya cuando se cancela.
        _respetaLaCancelacion = false;
        _responder = q => q.Listado.Trabajador is null ? tardia.Task : Task.FromResult(new EntradasSinSalidaAnterioresDto(2, []));
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado));

        cut.Render(p => p.Add(c => c.Listado, Listado with { Trabajador = "ana" }));
        Aviso(cut).Should().StartWith("Hay 2 entradas");
        await cut.InvokeAsync(() => tardia.SetResult(new EntradasSinSalidaAnterioresDto(9, [])));
        await cut.InvokeAsync(() => { });
        cut.Render(p => p.Add(c => c.Listado, Listado with { Trabajador = "ana" }));

        Aviso(cut).Should().StartWith("Hay 2 entradas");
    }

    [Fact]
    public void Pasado_el_plazo_dice_que_no_se_pudo_comprobar_y_deja_repetir()
    {
        _responder = _ => new TaskCompletionSource<EntradasSinSalidaAnterioresDto>().Task;
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado).Add(c => c.Plazo, TimeSpan.FromMilliseconds(50)));

        cut.WaitForAssertion(() => Aviso(cut).Should().Be("No se pudo comprobar si hay entradas sin salida anteriores al 24/11/2026."), TimeSpan.FromSeconds(5));
        _pedidas[0].Token.IsCancellationRequested.Should().BeTrue("la consulta se corta, no se deja corriendo");
        _registro.Avisos.Should().ContainSingle("MediatR trata el plazo como una cancelación y no lo registra");

        _responder = _ => Task.FromResult(new EntradasSinSalidaAnterioresDto(1, []));
        cut.Render(p => p.Add(c => c.Pausado, true));
        cut.Find("button").HasAttribute("disabled").Should().BeTrue("mientras se lee el listado no se vuelve a contar");
        cut.Render(p => p.Add(c => c.Pausado, false));
        cut.Find("button").Click();

        cut.WaitForAssertion(() => Aviso(cut).Should().StartWith("Hay 1 entrada"), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Si_falla_la_lista_el_recuento_ya_hecho_se_conserva_y_el_mismo_boton_la_vuelve_a_pedir()
    {
        _responder = q => q.ConEntradas
            ? Task.FromException<EntradasSinSalidaAnterioresDto>(new InvalidOperationException("sin lista"))
            : Task.FromResult(new EntradasSinSalidaAnterioresDto(3, []));
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado));

        cut.Find("button").Click();

        cut.WaitForAssertion(() => cut.Find("[data-estado=error-entradas]"), TimeSpan.FromSeconds(5));
        cut.Find("[data-estado=hay]").TextContent.Should().StartWith("Hay 3 entradas");
        _registro.Avisos.Should().BeEmpty("no venció el plazo, y ese fallo ya lo registra MediatR");

        _responder = _ => Task.FromResult(new EntradasSinSalidaAnterioresDto(3, [new IngresoBitacoraDto { EntradaId = Guid.NewGuid(), Trabajador = "Luis Gil" }]));
        cut.Find("button").Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-anterior]").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-estado=error-entradas]").Should().BeEmpty();
    }

    [Fact]
    public void En_pausa_no_lee_y_conserva_el_recuento_terminado()
    {
        _responder = _ => Task.FromResult(new EntradasSinSalidaAnterioresDto(2, []));
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado).Add(c => c.Pausado, true));
        _pedidas.Should().BeEmpty();
        Aviso(cut).Should().StartWith("Buscando");

        cut.Render(p => p.Add(c => c.Pausado, false));
        cut.Render(p => p.Add(c => c.Pausado, true));
        cut.Render(p => p.Add(c => c.Pausado, false));

        Aviso(cut).Should().StartWith("Hay 2 entradas");
        _pedidas.Should().ContainSingle();
    }

    [Fact]
    public void Una_pausa_mientras_se_abre_la_lista_la_cancela_y_el_boton_queda_libre()
    {
        _responder = q => q.ConEntradas
            ? new TaskCompletionSource<EntradasSinSalidaAnterioresDto>().Task
            : Task.FromResult(new EntradasSinSalidaAnterioresDto(2, []));
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado));
        cut.Find("button").Click();

        cut.Render(p => p.Add(c => c.Pausado, true));

        _pedidas[^1].Token.IsCancellationRequested.Should().BeTrue();
        _registro.Avisos.Should().BeEmpty("se abandonó, no venció el plazo");
        Aviso(cut).Should().StartWith("Hay 2 entradas").And.NotContain("No se pudieron cargar");
        cut.Find("button").HasAttribute("disabled").Should().BeTrue("mientras se lee el listado, pedir la lista solo la pondría a la cola");
        cut.Render(p => p.Add(c => c.Pausado, false));
        cut.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Si_cambia_el_listado_mientras_se_abre_la_lista_el_boton_no_se_queda_cargando()
    {
        _responder = q => q.ConEntradas
            ? new TaskCompletionSource<EntradasSinSalidaAnterioresDto>().Task
            : Task.FromResult(new EntradasSinSalidaAnterioresDto(2, []));
        var cut = Render<EntradasSinSalidaAnteriores>(p => p.Add(c => c.Listado, Listado));
        cut.Find("button").Click();
        cut.Find("button").HasAttribute("disabled").Should().BeTrue("control: se está pidiendo");

        cut.Render(p => p.Add(c => c.Listado, Listado with { Desde = new DateOnly(2026, 11, 25) }));

        Aviso(cut).Should().Be("Hay 2 entradas sin salida anteriores al 25/11/2026, en los 366 días previos.");
        cut.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    private sealed class RegistroEnMemoria : ILogger<EntradasSinSalidaAnteriores>
    {
        public List<string> Avisos { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Avisos.Add(formatter(state, exception));
        }
    }

    private sealed class Mediador(
        Func<ObtenerEntradasSinSalidaAnterioresQuery, CancellationToken, Task<EntradasSinSalidaAnterioresDto>> responder) : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            (TResponse)(object)await responder((ObtenerEntradasSinSalidaAnterioresQuery)(object)request, cancellationToken);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }
}
