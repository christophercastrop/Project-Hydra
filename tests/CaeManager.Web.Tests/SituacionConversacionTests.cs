using Bunit;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class SituacionConversacionTests : BunitContext
{
    private static readonly DateTime Recibido = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly MediadorFalso _mediador = new();

    public SituacionConversacionTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
    }

    private static ConversacionDetalleDto Detalle(EstadoConversacion estado = EstadoConversacion.Abierta) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Empresa de prueba", "Acceso", estado,
            null, null, Recibido, [], [], [], [], EstadoDesdeUtc: Recibido.AddDays(1));

    private static MensajeDetalleDto Mensaje(DireccionMensaje direccion, DateTime fecha) =>
        new(Guid.NewGuid(), direccion, CanalConversacion.Correo, "persona@example.test", "", fecha, [], null, []);

    private static VisitaDelHiloDto Visita(string centro, int dias) =>
        new(Guid.NewGuid(), centro, DiaDeNegocio.Hoy().AddDays(dias), DiaDeNegocio.Hoy().AddDays(dias));

    private static DocumentoVisitaItemDto Documento(EstadoDocumento estado) =>
        new(null, null, Guid.NewGuid(), "Documento", estado, null, null);

    private IRenderedComponent<SituacionConversacion> Pintar(ConversacionDetalleDto detalle) =>
        Render<SituacionConversacion>(p => p.Add(c => c.Detalle, detalle));

    [Theory]
    [InlineData(EstadoConversacion.EsperandoRespuestaExterna, "respuesta externa, desde el 02/12/2026 10:00")]
    [InlineData(EstadoConversacion.EnEsperaDeTercero, "respuesta de un tercero, desde el 02/12/2026 10:00")]
    [InlineData(EstadoConversacion.Resuelta, "nada, conversación resuelta el 02/12/2026 10:00")]
    [InlineData(EstadoConversacion.Cerrada, "nada, conversación cerrada el 02/12/2026 10:00")]
    public void Dice_a_quien_se_espera_y_desde_cuando(EstadoConversacion estado, string esperado) =>
        Pintar(Detalle(estado)).Markup.Should().Contain(esperado);

    [Fact]
    public void El_ultimo_mensaje_se_toma_por_fecha_y_si_es_recibido_se_dice_que_esta_sin_responder()
    {
        var detalle = Detalle() with
        {
            Mensajes = [Mensaje(DireccionMensaje.Entrante, Recibido), Mensaje(DireccionMensaje.Saliente, Recibido.AddHours(-5))]
        };

        Pintar(detalle).Markup.Should().Contain("recibido de persona@example.test, 01/12/2026 10:00")
            .And.Contain("el último mensaje recibido, del 01/12/2026 10:00, está sin responder");
    }

    [Fact]
    public void Si_el_ultimo_mensaje_es_nuestro_no_se_inventa_una_espera()
    {
        var detalle = Detalle() with { Mensajes = [Mensaje(DireccionMensaje.Saliente, Recibido)] };

        Pintar(detalle).Markup.Should().Contain("enviado por persona@example.test").And.Contain("sin anotar").And.NotContain("sin responder");
    }

    [Fact]
    public void Elige_la_proxima_visita_y_cuenta_solo_lo_que_falta_o_esta_vencido()
    {
        var proxima = Visita("Centro Norte", 3);
        _mediador.Documentacion = new DocumentacionVisitaDto(Guid.NewGuid(),
            new(EstadoDocumento.Faltante, [Documento(EstadoDocumento.Faltante), Documento(EstadoDocumento.Vigente)]),
            [new(Guid.NewGuid(), "Trabajador de prueba", "Empresa", new(EstadoDocumento.Vencido, [Documento(EstadoDocumento.Vencido), Documento(EstadoDocumento.Urgente)]))]);

        var cut = Pintar(Detalle() with { Visitas = [Visita("Centro Pasado", -9), proxima, Visita("Centro Lejano", 30)] });

        cut.Find("a").GetAttribute("href").Should().Be($"/visitas/{proxima.Id}");
        cut.Markup.Should().Contain("Centro Norte").And.Contain("y otras 2 visitas").And.Contain("2 faltan o están vencidos");
        _mediador.VisitasConsultadas.Should().Equal(proxima.Id);
    }

    [Fact]
    public void Una_visita_pasada_se_enlaza_sin_calcular_documentos()
    {
        var cut = Pintar(Detalle() with { Visitas = [Visita("Centro Pasado", -9)] });

        cut.Markup.Should().Contain("Centro Pasado").And.NotContain("Documentos de la visita");
        _mediador.VisitasConsultadas.Should().BeEmpty();
    }

    [Fact]
    public void Si_no_se_puede_calcular_lo_dice_en_vez_de_callarlo()
    {
        _mediador.Error = new InvalidOperationException("fallo");

        Pintar(Detalle() with { Visitas = [Visita("Centro Norte", 1)] }).Markup.Should().Contain("no se ha podido comprobar qué falta");
    }

    [Fact]
    public void Volver_a_pintar_el_mismo_detalle_no_repite_la_consulta_y_recargarlo_si()
    {
        var detalle = Detalle() with { Visitas = [Visita("Centro Norte", 1)] };
        var cut = Pintar(detalle);

        cut.Render(p => p.Add(c => c.Detalle, detalle));
        _mediador.VisitasConsultadas.Should().HaveCount(1);

        cut.Render(p => p.Add(c => c.Detalle, detalle with { }));
        _mediador.VisitasConsultadas.Should().HaveCount(2, "tras una acción el hilo se recarga y lo que falta puede haber cambiado");
    }

    [Fact]
    public void El_ultimo_registro_no_cuenta_una_plantilla_aplicada_al_borrador()
    {
        var detalle = Detalle() with
        {
            Eventos =
            [
                new(Guid.NewGuid(), TipoEventoConversacion.ReclamacionEnviada, null, Recibido, "Se reclamó 1 documento."),
                new(Guid.NewGuid(), TipoEventoConversacion.PlantillaAplicada, null, Recibido.AddDays(1), "Se aplicó la plantilla.")
            ]
        };

        Pintar(detalle).Markup.Should().Contain("Se reclamó 1 documento.").And.NotContain("Se aplicó la plantilla.");
    }

    private sealed class MediadorFalso : IMediator
    {
        public DocumentacionVisitaDto? Documentacion { get; set; }
        public Exception? Error { get; set; }
        public List<Guid> VisitasConsultadas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            VisitasConsultadas.Add(((ObtenerDocumentacionVisitaQuery)(object)request).VisitaId);
            return Error is null ? Task.FromResult((TResponse)(object)Documentacion!) : Task.FromException<TResponse>(Error);
        }
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}