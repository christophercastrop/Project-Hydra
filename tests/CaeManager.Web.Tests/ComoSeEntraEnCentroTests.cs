using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Visitas.Queries.ObtenerComoSeEntraEnCentro;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Visitas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class ComoSeEntraEnCentroTests : BunitContext
{
    private readonly MediadorFalso _mediador = new();
    private readonly Guid _centro = Guid.NewGuid();

    public ComoSeEntraEnCentroTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
    }

    private static CanalGestionResumenDto Canal(
        TipoCanalGestion tipo = TipoCanalGestion.Plataforma, bool principal = true, string? url = "https://portal.example.test",
        bool oculta = false, string etiqueta = "Acceso general", string? correos = null) =>
        new(Guid.NewGuid(), tipo, etiqueta, principal, null, tipo == TipoCanalGestion.Plataforma ? "CTAIMA" : null,
            url, correos, null, null, true, Guid.NewGuid(), oculta);

    private static UltimaVisitaDeCentroDto Visita(ConversacionDeVisitaDto? conversacion, params string[] trabajadores) =>
        new(Guid.NewGuid(), new(2026, 9, 1), new(2026, 9, 2), trabajadores, true, conversacion);

    private static ConversacionDeVisitaDto Conversacion(
        IReadOnlyList<AdjuntoEnviadoDto>? enviados, CanalConversacion? canal = CanalConversacion.Correo, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), canal, enviados is null ? null : new DateTime(2026, 8, 20, 10, 0, 0, DateTimeKind.Utc), enviados);

    private void Responder(
        IReadOnlyList<CanalGestionResumenDto>? canales = null, UltimaVisitaDeCentroDto? visita = null,
        IReadOnlyList<HiloDeVisitaDto>? hilos = null) =>
        _mediador.Respuesta = new ComoSeEntraEnCentroDto(canales ?? [], visita, hilos ?? []);

    private IRenderedComponent<ComoSeEntraEnCentro> Renderizar(bool sinGestionCae = false) =>
        Render<ComoSeEntraEnCentro>(p => p.Add(x => x.CentroId, _centro).Add(x => x.SinGestionCae, sinGestionCae));

    [Fact]
    public void Con_datos_resume_canal_ultima_visita_ficheros_e_hilos_con_sus_limites()
    {
        var hilo = Guid.NewGuid();
        var otro = Guid.NewGuid();
        var visita = Visita(
            Conversacion([new("TC2 agosto.pdf", new DateTime(2026, 8, 25, 9, 0, 0, DateTimeKind.Utc))], id: hilo),
            "Ana Pérez", "Luis Gómez");
        Responder(
            [Canal(), Canal(TipoCanalGestion.Email, principal: false, etiqueta: "Avisos")], visita,
            [new(hilo, visita.VisitaId, visita.FechaInicio, false), new(otro, Guid.NewGuid(), new(2026, 5, 3), true)]);

        var cut = Renderizar();

        _mediador.Enviadas.Should().Equal(new ObtenerComoSeEntraEnCentroQuery(_centro));
        var texto = cut.Markup;
        texto.Should().Contain("CTAIMA").And.Contain("Acceso general").And.Contain("Hay credenciales guardadas")
            .And.Contain("Ana Pérez · Luis Gómez").And.Contain("La previsión no acredita que entraran.")
            .And.Contain("La petición llegó por correo.").And.Contain("Primer mensaje recibido que el hilo tiene hoy: 20/08/2026")
            .And.Contain("TC2 agosto.pdf").And.Contain("Lo subido a una plataforma o enviado en otro hilo no aparece aquí.")
            .And.Contain("no son todas las conversaciones del Centro");
        texto.Should().NotContain("Fecha de la petición").And.NotContain("autorizar").And.NotContain("Documentos pedidos")
            .And.NotContain("portal.example.test").And.NotContain("Abrir portal");
        cut.Find($"a[href='/centros/{_centro}?pestana=ficha']").TextContent.Should().Be("Ver los 2 canales en la pestaña Ficha");
        cut.Find($"a[href='/visitas/{visita.VisitaId}']").Should().NotBeNull();
        // El hilo de la última Visita ya está enlazado arriba: en la lista solo sale el otro, marcado como cancelado.
        cut.FindAll($"a[href='/comunicaciones?conversacion={hilo}']").Should().ContainSingle();
        cut.Find("[data-pieza='hilos']").TextContent.Should().Contain("Otros hilos");
        cut.Find($"[data-pieza='hilos'] a[href='/comunicaciones?conversacion={otro}']").TextContent
            .Should().Be("Conversación de la Visita del 03/05/2026 (cancelada)");
    }

    [Fact]
    public void Sin_visita_anterior_lo_dice_y_no_habla_de_ficheros()
    {
        Responder([Canal()]);

        var cut = Renderizar();

        cut.Markup.Should().Contain("No consta ninguna Visita terminada.")
            .And.Contain("No consta ningún hilo de una Visita anterior que puedas abrir.")
            .And.NotContain("Ficheros enviados");
    }

    [Fact]
    public void Sin_canales_lo_dice_y_remite_a_la_ficha()
    {
        Responder();

        var cut = Renderizar();

        cut.Markup.Should().Contain("No consta ningún canal de gestión.");
        cut.Find($"a[href='/centros/{_centro}?pestana=ficha']").TextContent.Should().Be("Ver canales en la pestaña Ficha");
    }

    [Fact]
    public void Sin_gestion_cae_no_ofrece_canales()
    {
        Responder();

        var cut = Renderizar(sinGestionCae: true);

        cut.Markup.Should().Contain("Este Centro no requiere gestión CAE.").And.NotContain("No consta ningún canal");
        cut.FindAll("a[href*='pestana=ficha']").Should().BeEmpty();
    }

    [Fact]
    public void Sin_hilo_abrible_no_hay_enlace_ni_apartado_de_ficheros()
    {
        Responder(visita: Visita(null));

        var cut = Renderizar();

        cut.Markup.Should().Contain("No consta un hilo de esta Visita que puedas abrir.")
            .And.Contain("Trabajadores previstos: No consta").And.NotContain("Ficheros enviados");
        cut.FindAll("a[href^='/comunicaciones']").Should().BeEmpty();
    }

    [Fact]
    public void Adjuntos_sin_atribuir_y_lista_vacia_no_se_dicen_igual()
    {
        Responder(visita: Visita(Conversacion(null, canal: null)));
        var sinAtribuir = Renderizar();
        sinAtribuir.Find("[data-enviados='sin-atribuir']").TextContent.Should().Be("No se puede saber qué se envió para esta Visita.");
        sinAtribuir.Markup.Should().Contain("No consta por dónde llegó la petición.")
            .And.NotContain("No consta ningún envío").And.NotContain("Primer mensaje recibido");

        Responder(visita: Visita(Conversacion([], canal: CanalConversacion.WhatsApp)));
        var vacia = Renderizar();
        vacia.Find("[data-enviados='ninguno']").TextContent.Should().Be(
            "No consta ningún envío en este hilo; lo subido a una plataforma o enviado en otro hilo no aparece aquí.");
        vacia.Markup.Should().Contain("La petición llegó por WhatsApp.").And.NotContain("No se puede saber");
    }

    [Fact]
    public void Con_la_direccion_oculta_lo_dice_y_no_ofrece_abrir_el_portal()
    {
        Responder([Canal(url: null, oculta: true)]);

        var cut = Renderizar();

        cut.Find("[data-direccion-oculta]").TextContent.Should().Be("Hay una dirección guardada que no se muestra.");
        cut.Markup.Should().NotContain("Abrir portal");
    }

    [Fact]
    public void Un_canal_de_correo_ensena_sus_destinatarios()
    {
        Responder([Canal(TipoCanalGestion.Email, url: null, correos: "accesos@centro.example")]);

        Renderizar().Markup.Should().Contain("Gestión por correo").And.Contain("Para: accesos@centro.example")
            .And.NotContain("credenciales");
    }

    [Fact]
    public async Task Muchos_ficheros_se_recortan_hasta_pedir_el_resto()
    {
        var enviados = Enumerable.Range(1, 14)
            .Select(i => new AdjuntoEnviadoDto($"documento-{i:00}.pdf", new DateTime(2026, 8, 25, 9, 0, 0, DateTimeKind.Utc))).ToList();
        Responder(visita: Visita(Conversacion(enviados)));

        var cut = Renderizar();
        cut.FindAll("[data-enviados='lista'] li").Should().HaveCount(10);
        await cut.Find("[data-accion='ver-restantes']").ClickAsync();

        cut.FindAll("[data-enviados='lista'] li").Should().HaveCount(14);
    }

    [Fact]
    public void Sin_lectura_no_pinta_nada()
    {
        _mediador.Respuesta = null;

        Renderizar().Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public void Mientras_carga_ensena_el_esqueleto()
    {
        _mediador.Retenida = new TaskCompletionSource();
        Responder();

        var cut = Renderizar();
        cut.Markup.Should().Contain("Cómo se entra aquí").And.NotContain("Canal de gestión");

        _mediador.Retenida.SetResult();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Canal de gestión"));
    }

    [Fact]
    public async Task Un_fallo_de_carga_se_dice_y_se_puede_reintentar()
    {
        _mediador.Fallar = true;
        Responder([Canal()]);

        var cut = Renderizar();
        cut.Markup.Should().Contain("No se ha podido cargar cómo se entra aquí");

        _mediador.Fallar = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("CTAIMA"));
        _mediador.Enviadas.Should().HaveCount(2);
    }

    private sealed class MediadorFalso : IMediator
    {
        public ComoSeEntraEnCentroDto? Respuesta { get; set; }
        public bool Fallar { get; set; }
        public TaskCompletionSource? Retenida { get; set; }
        public List<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (Retenida is not null) await Retenida.Task;
            if (Fallar) throw new InvalidOperationException("Fallo simulado.");
            return (TResponse)(object)Respuesta!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
