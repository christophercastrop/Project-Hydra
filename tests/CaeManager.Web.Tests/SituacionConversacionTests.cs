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
            null, null, Recibido, [], [], [], [], Guid.NewGuid(), EstadoDesdeUtc: Recibido.AddDays(1));

    private static MensajeDetalleDto Mensaje(DireccionMensaje direccion, DateTime fecha) =>
        new(Guid.NewGuid(), direccion, CanalConversacion.Correo, "persona@example.test", "", fecha, [], null, []);

    private static VisitaDelHiloDto Visita(string centro, int dias) =>
        new(Guid.NewGuid(), centro, DiaDeNegocio.Hoy().AddDays(dias), DiaDeNegocio.Hoy().AddDays(dias), Guid.NewGuid());

    private static DocumentoVisitaItemDto Documento(EstadoDocumento estado) =>
        new(null, null, Guid.NewGuid(), "Documento", estado, null, null, estado switch
        {
            EstadoDocumento.Faltante => CoberturaDeVisita.Falta,
            EstadoDocumento.Vencido => CoberturaDeVisita.VenceAntes,
            EstadoDocumento.SinConfirmar => CoberturaDeVisita.SinConfirmar,
            _ => CoberturaDeVisita.Cubierto
        });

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
    public void Un_mensaje_automatico_no_cambia_en_que_punto_esta_el_hilo()
    {
        var pide = Mensaje(DireccionMensaje.Entrante, Recibido);
        var acuse = Mensaje(DireccionMensaje.Saliente, Recibido.AddMinutes(1)) with { EsAutomatico = true };
        var ausente = Mensaje(DireccionMensaje.Entrante, Recibido.AddDays(2)) with { EsAutomatico = true };

        Pintar(Detalle() with { Mensajes = [pide, acuse] }).Markup.Should()
            .Contain("el último mensaje recibido, del 01/12/2026 10:00, está sin responder", "un acuse no contesta");
        Pintar(Detalle() with { Mensajes = [Mensaje(DireccionMensaje.Saliente, Recibido), ausente] }).Markup.Should()
            .NotContain("sin responder", "nadie ha escrito: es una respuesta automática");
    }

    [Fact]
    public void Un_mensaje_que_no_se_entrego_no_se_da_por_enviado()
    {
        var fallido = Mensaje(DireccionMensaje.Saliente, Recibido) with { EstadoEntrega = EstadoEntregaMensaje.Fallido };

        Pintar(Detalle() with { Mensajes = [fallido] }).Markup.Should().Contain("no entregado; lo envió persona@example.test");
    }

    private static SeccionDocumentacionDto Seccion(params EstadoDocumento[] estados) =>
        new(EstadoDocumento.Vigente, estados.Select(Documento).ToList());

    private static TrabajadorDocumentacionDto Trabajador(params EstadoDocumento[] estados) =>
        new(Guid.NewGuid(), "Trabajador de prueba", "Empresa", Seccion(estados));

    private string PintarConDocumentacion(DocumentacionVisitaDto? documentacion)
    {
        _mediador.Documentacion = documentacion;
        return Pintar(Detalle() with { Visitas = [Visita("Centro Norte", 1)] }).Markup;
    }

    [Fact]
    public void Solo_dice_que_no_falta_nada_cuando_se_sabe()
    {
        var empresa = Guid.NewGuid();

        PintarConDocumentacion(new(empresa, Seccion(EstadoDocumento.Vigente), [Trabajador(EstadoDocumento.Vigente)]))
            .Should().Contain("lo exigido está cubierto");
        PintarConDocumentacion(new(empresa, Seccion(EstadoDocumento.Vencido), [Trabajador()], RequiereGestionCae: false))
            .Should().Contain("el Centro no requiere gestión CAE").And.NotContain("vencido").And.NotContain("falta");
        PintarConDocumentacion(new(empresa, Seccion(EstadoDocumento.Vigente), []))
            .Should().Contain("la visita no tiene Trabajadores").And.NotContain("lo exigido está cubierto");
        PintarConDocumentacion(null).Should().Contain("no se ha podido comprobar qué falta");
    }

    [Fact]
    public void La_vigencia_sin_confirmar_se_dice_aparte()
    {
        PintarConDocumentacion(new(Guid.NewGuid(), Seccion(EstadoDocumento.SinConfirmar), [Trabajador(EstadoDocumento.Vigente)]))
            .Should().Contain("1 con la vigencia sin confirmar").And.NotContain("lo exigido está cubierto");
        PintarConDocumentacion(new(Guid.NewGuid(), Seccion(EstadoDocumento.Faltante, EstadoDocumento.Vencido),
                [Trabajador(EstadoDocumento.SinConfirmar, EstadoDocumento.SinConfirmar)]))
            .Should().Contain("2 faltan, están vencidos o vencen antes de que acabe la visita; 2 con la vigencia sin confirmar");
    }

    /// <summary>El Documento está vigente hoy; lo que cuenta es si llega al final de la Visita en ese Centro.</summary>
    [Fact]
    public void Cuenta_por_la_cobertura_de_la_visita_y_una_vez_por_Tipo()
    {
        var vence = Documento(EstadoDocumento.Vigente) with { Cobertura = CoberturaDeVisita.VenceAntes };

        PintarConDocumentacion(new(Guid.NewGuid(), new(EstadoDocumento.Vigente, [vence, vence with { DocumentoId = Guid.NewGuid() }]), [Trabajador()]))
            .Should().Contain("1 falta, está vencido o vence antes de que acabe la visita").And.NotContain("lo exigido está cubierto");
        PintarConDocumentacion(new(Guid.NewGuid(), Seccion(), [Trabajador()])
        {
            Empresa = new(EstadoDocumento.Vencido,
                [Documento(EstadoDocumento.Vencido) with { Cobertura = CoberturaDeVisita.Cubierto }])
        })
            .Should().Contain("lo exigido está cubierto", "para ese Centro sigue valiendo");
    }

    [Fact]
    public void Con_un_Trabajador_eliminado_no_se_afirma_que_no_falte_nada()
    {
        PintarConDocumentacion(new(Guid.NewGuid(), Seccion(), [Trabajador(EstadoDocumento.Vigente)], TrabajadoresNoEncontrados: 1))
            .Should().Contain("1 Trabajador de la visita está eliminado").And.NotContain("lo exigido está cubierto");
        PintarConDocumentacion(new(Guid.NewGuid(), Seccion(EstadoDocumento.Faltante), [], TrabajadoresNoEncontrados: 2))
            .Should().Contain("1 falta").And.Contain("2 Trabajadores de la visita están eliminados").And.NotContain("no tiene Trabajadores");
    }

    /// <summary>La bandeja se repinta cada minuto: al pasar la medianoche no puede enlazar una Visita y contar lo de otra.</summary>
    [Fact]
    public void Al_cambiar_de_dia_el_enlace_y_los_documentos_pasan_juntos_a_la_visita_siguiente()
    {
        var dia = new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);
        VisitaDelHiloDto El(string centro, int diaDeJunio) => new(Guid.NewGuid(), centro, new(2026, 6, diaDeJunio), new(2026, 6, diaDeJunio), Guid.NewGuid());
        var (acaba, empieza) = (El("Centro Norte", 15), El("Centro Sur", 16));
        _mediador.Documentacion = new(Guid.NewGuid(), Seccion(), [Trabajador()]);
        var detalle = Detalle() with { Visitas = [acaba, empieza] };

        IRenderedComponent<SituacionConversacion> cut;
        using (DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(dia)))
            cut = Pintar(detalle);
        cut.Find("a").GetAttribute("href").Should().Be($"/visitas/{acaba.Id}");

        using (DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(dia.AddDays(1))))
            cut.Render(p => p.Add(c => c.Detalle, detalle));

        cut.Find("a").GetAttribute("href").Should().Be($"/visitas/{empieza.Id}");
        _mediador.VisitasConsultadas.Should().Equal(acaba.Id, empieza.Id);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    [Fact]
    public async Task La_respuesta_de_un_hilo_anterior_no_pisa_la_del_actual()
    {
        var primera = new TaskCompletionSource<DocumentacionVisitaDto>();
        _mediador.Retenida = primera.Task;
        var cut = Pintar(Detalle() with { Visitas = [Visita("Centro Norte", 1)] });

        _mediador.Retenida = null;
        _mediador.Documentacion = new(Guid.NewGuid(), Seccion(EstadoDocumento.Faltante), [Trabajador()]);
        cut.Render(p => p.Add(c => c.Detalle, Detalle() with { Visitas = [Visita("Centro Sur", 1)] }));
        await cut.InvokeAsync(() => primera.SetResult(new(Guid.NewGuid(), Seccion(), [Trabajador()])));

        cut.Markup.Should().Contain("Centro Sur").And.Contain("1 falta").And.NotContain("lo exigido está cubierto");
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
        cut.Markup.Should().Contain("Centro Norte").And.Contain("y otras 2 visitas").And.Contain("2 faltan, están vencidos");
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
        public Task<DocumentacionVisitaDto>? Retenida { get; set; }
        public List<Guid> VisitasConsultadas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            VisitasConsultadas.Add(((ObtenerDocumentacionVisitaQuery)(object)request).VisitaId);
            if (Retenida is not null) return (Task<TResponse>)(object)Retenida;
            return Error is null ? Task.FromResult((TResponse)(object)Documentacion!) : Task.FromException<TResponse>(Error);
        }
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    [Theory]
    [InlineData(TipoEventoConversacion.AdjuntosSinGuardar, "Faltan archivos de este correo")]
    [InlineData(TipoEventoConversacion.CorreoSinCompletar, "Este correo no se ha terminado de procesar")]
    public void El_ultimo_hecho_dice_lo_que_le_falta_a_un_correo_con_el_texto_de_la_pantalla(TipoEventoConversacion tipo, string esperado)
    {
        var aviso = new EventoDetalleDto(Guid.NewGuid(), tipo, Guid.NewGuid(), Recibido, "sin traducir");
        Pintar(Detalle() with { Eventos = [aviso] }).Markup.Should().Contain(esperado).And.NotContain("sin traducir");
    }
}
