using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// P1-E2b: salir de la pantalla que abrió «Redactar mensaje» con el mensaje a medias pregunta
/// antes. El asunto y el cuerpo que trae el llamador y el único buzón preseleccionado no son
/// cambios, y la navegación que el llamador lance al recibir OnEnviado no pregunta.
/// </summary>
public class RedactarMensajeDrawerAvisoCambiosSinGuardarTests : BunitContext
{
    public RedactarMensajeDrawerAvisoCambiosSinGuardarTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediatorFalso(_cargaDeBuzones.Task, _enviados));
        Services.AddScoped<ToastService>();
    }

    private readonly List<EnviarMensajeNuevoCommand> _enviados = [];

    /// <summary>La carga de buzones: completa salvo en la prueba que la retiene.</summary>
    private TaskCompletionSource _cargaDeBuzones = CargaCompletada();

    private static TaskCompletionSource CargaCompletada()
    {
        var carga = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        carga.SetResult();
        return carga;
    }

    private sealed class MediatorFalso(Task cargaDeBuzones, List<EnviarMensajeNuevoCommand> enviados) : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is EnviarMensajeNuevoCommand enviado)
                enviados.Add(enviado);
            if (request is ObtenerConexionesIntegracionQuery)
                await cargaDeBuzones;
            return Responder(request);
        }

        private static TResponse Responder<TResponse>(IRequest<TResponse> request) =>
            (TResponse)(object)(request switch
            {
                ObtenerConexionesIntegracionQuery => (IReadOnlyList<ConexionIntegracionListaDto>)
                    [new(Guid.NewGuid(), "cae@example.invalid", "CAE Norte", null, null, EstadoConexionIntegracion.Habilitada, DateTime.UtcNow, null, null)],
                EnviarMensajeNuevoCommand => Result.Exito(Guid.NewGuid()),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            });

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

    private (IRenderedComponent<RedactarMensajeDrawer> Cut, NavigationManager Navegacion) Renderizar(
        Action? alEnviar = null, Action<bool>? visibleChanged = null, Func<EnviarMensajeNuevoCommand, Task<Result<Guid>>>? enviarCon = null)
    {
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var cut = Render<RedactarMensajeDrawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.EnviarCon, enviarCon)
            .Add(x => x.VisibleChanged, v => visibleChanged?.Invoke(v))
            .Add(x => x.AsuntoInicial, "Informe de cumplimiento")
            .Add(x => x.CuerpoInicial, "Adjunto el informe del mes.")
            .Add(x => x.OnEnviado, () => alEnviar?.Invoke()));
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        return (cut, navegacion);
    }

    private static async Task EscribirDestinatarioAsync(IRenderedComponent<RedactarMensajeDrawer> cut)
    {
        var destinatario = cut.FindAll(".drawer-panel input.campo-input")[0];
        await destinatario.InputAsync("contacto@example.invalid");
        await destinatario.BlurAsync();
    }

    [Fact]
    public async Task Salir_con_el_mensaje_a_medias_pregunta()
    {
        var (cut, navegacion) = Renderizar();
        await EscribirDestinatarioAsync(cut);

        await cut.SalirYComprobarQuePreguntaAsync(navegacion);
    }

    [Fact]
    public async Task Lo_que_trae_el_llamador_no_es_un_cambio()
    {
        var (cut, navegacion) = Renderizar();
        cut.FindComponents<CampoTexto>().Should().Contain(c => c.Instance.Valor == "Informe de cumplimiento",
            "el test necesita que el asunto llegue prellenado por el llamador");

        await cut.SalirYComprobarQueNoPreguntaAsync(navegacion, "abrir el drawer con lo prellenado no deja nada que perder");
    }

    [Fact]
    public async Task El_origen_del_llamador_llega_al_comando_para_etiquetar_el_rastro()
    {
        var cut = Render<RedactarMensajeDrawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.Origen, OrigenSalidaComunicacion.Informe)
            .Add(x => x.AsuntoInicial, "Informe de cumplimiento")
            .Add(x => x.CuerpoInicial, "Adjunto el informe del mes."));
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await EscribirDestinatarioAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        _enviados.Should().ContainSingle().Which.Origen.Should().Be(OrigenSalidaComunicacion.Informe);
    }

    [Fact]
    public async Task La_navegacion_del_llamador_tras_enviar_no_pregunta()
    {
        NavigationManager? navegacion = null;
        var (cut, nav) = Renderizar(() => navegacion!.NavigateTo("/reportes"));
        navegacion = nav;
        await EscribirDestinatarioAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        nav.Uri.Should().EndWith("/reportes", "lo escrito ya se envió: la navegación del llamador no pregunta");
        cut.FindAll(".modal-pie button").Should().NotContain(b => b.TextContent.Trim() == "Salir y descartar");
    }

    /// <summary>El correo ya ha salido: que el llamador no pueda releer no es un fallo de envío, y no deja nada que reenviar.</summary>
    [Fact]
    public async Task Enviado_el_mensaje_una_recarga_que_falla_cierra_y_no_se_anuncia_como_fallo_de_envio()
    {
        var cierres = new List<bool>();
        var (cut, _) = Renderizar(() => throw new InvalidOperationException("La recarga falla."), v => cierres.Add(v));
        await EscribirDestinatarioAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ToastService>().Mensajes.Select(t => t.Mensaje)
            .Should().Equal("Mensaje enviado.", "No se han podido cargar los últimos cambios.");
        cierres.Should().Equal(false);
        cut.Markup.Should().NotContain("No pudimos enviar el mensaje");
        _enviados.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_envio_que_lanza_deja_el_formulario_abierto_con_su_error_y_no_avisa_al_llamador()
    {
        var cierres = new List<bool>();
        var avisado = false;
        var (cut, _) = Renderizar(() => avisado = true, v => cierres.Add(v), _ => throw new InvalidOperationException("Sin conexión."));
        await EscribirDestinatarioAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-aviso [role=alert]").TextContent.Should().Be("No pudimos enviar el mensaje. Intenta nuevamente.");
        cierres.Should().BeEmpty();
        avisado.Should().BeFalse();
    }

    /// <summary>«Cancelar» cierra como la X (D-05): con el mensaje a medias pregunta «¿Descartar cambios?» y no lo tira en silencio.</summary>
    [Fact]
    public async Task Cancelar_con_el_mensaje_a_medias_pregunta_antes_de_cerrar()
    {
        var cierres = new List<bool>();
        var (cut, _) = Renderizar(visibleChanged: v => cierres.Add(v));
        await EscribirDestinatarioAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());

        cierres.Should().BeEmpty("con algo escrito, Cancelar pregunta antes de cerrar");
        cut.FindAll("h2").Should().Contain(h => h.TextContent.Trim() == "¿Descartar cambios?");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cierres.Should().Equal(false);
    }

    [Fact]
    public async Task Cancelar_sin_cambios_cierra_directamente()
    {
        var cierres = new List<bool>();
        var (cut, _) = Renderizar(visibleChanged: v => cierres.Add(v));

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());

        cierres.Should().Equal(false);
        cut.FindAll("h2").Should().NotContain(h => h.TextContent.Trim() == "¿Descartar cambios?");
    }

    /// <summary>
    /// S12 (lote 2a): el error de «Enviar» sale en el aviso del Drawer, fuera del cuerpo desplazable (D-20), y mientras está
    /// visible un clic fuera no cierra el formulario; el kit lo da por construcción, la prueba fija que la pantalla se lo pasa.
    /// </summary>
    [Fact]
    public async Task Enviar_sin_destinatario_avisa_fuera_del_cuerpo_y_el_clic_fuera_no_cierra()
    {
        var cierres = new List<bool>();
        var (cut, _) = Renderizar(visibleChanged: v => cierres.Add(v));

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-aviso [role=alert]").TextContent.Should().Be("Indica al menos un destinatario.");
        cut.FindAll(".drawer-cuerpo [role=alert]").Should().BeEmpty("el aviso no va dentro del cuerpo desplazable");

        await cut.Find(".drawer-superposicion").MouseDownAsync(new MouseEventArgs());
        await cut.Find(".drawer-superposicion").ClickAsync(new MouseEventArgs());
        cierres.Should().BeEmpty("con un error visible, un clic fuera no cierra el formulario");
    }

    /// <summary>
    /// Revisión Codex (lote C): lo tecleado mientras cargan los buzones es un cambio. Al
    /// preseleccionar el único buzón solo cambia ese valor de partida, no los demás.
    /// </summary>
    [Fact]
    public async Task Lo_tecleado_mientras_cargan_los_buzones_es_un_cambio()
    {
        _cargaDeBuzones = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var cut = Render<RedactarMensajeDrawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.AsuntoInicial, "Informe de cumplimiento"));
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel input.campo-input").Should().NotBeEmpty());

        await EscribirDestinatarioAsync(cut);
        _cargaDeBuzones.SetResult();
        cut.WaitForAssertion(() => cut.Instance.Should().NotBeNull());

        await cut.SalirYComprobarQuePreguntaAsync(navegacion);
    }
}
