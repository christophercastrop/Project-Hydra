using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Decisión pura de DebeReevaluar (ronda de reducción de ruido en Comunicaciones, patrón
/// "conversación pre-CAE") — sin clasificación previa siempre hay que evaluar; con clasificación
/// previa, la conversación deja de re-evaluarse en cuanto queda marcada accionable, no hay vuelta
/// atrás a "informativa".
/// </summary>
public class RelevanciaCaeServiceTests
{
    [Fact]
    public void Sin_clasificacion_previa_siempre_debe_reevaluar()
    {
        RelevanciaCaeService.DebeReevaluar(null).Should().BeTrue();
    }

    [Fact]
    public void Con_clasificacion_previa_no_accionable_debe_reevaluar()
    {
        var clasificacion = new ClasificacionRelevanciaCae(Guid.NewGuid(), esAccionableCae: false, "Solo negociación comercial.", 80);

        RelevanciaCaeService.DebeReevaluar(clasificacion).Should().BeTrue();
    }

    [Fact]
    public void Con_clasificacion_previa_accionable_nunca_vuelve_a_reevaluar()
    {
        var clasificacion = new ClasificacionRelevanciaCae(Guid.NewGuid(), esAccionableCae: true, "Pide alta de centro.", 90);

        RelevanciaCaeService.DebeReevaluar(clasificacion).Should().BeFalse();
    }

    [Fact]
    public void La_transcripcion_no_lleva_los_mensajes_automaticos_que_no_salen_de_TALVEG()
    {
        var conversacion = new Conversacion("Visita a la obra");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, conversacion.Canal, "contacto@example.com", "<p>Iremos el lunes</p>");
        conversacion.AgregarMensaje(DireccionMensaje.Saliente, conversacion.Canal, RemitentesSinEnvioReal.PaqueteAutomatico,
            "<p>No se han podido incluir: Formación - Ana Garcia</p>");

        RelevanciaCaeService.ConstruirTranscripcion(conversacion).Select(m => m.CuerpoHtml).Should().Equal("<p>Iremos el lunes</p>");
    }

    [Fact]
    public void La_transcripcion_lleva_un_correo_entrante_aunque_diga_venir_del_dominio_reservado()
    {
        var conversacion = new Conversacion("Visita a la obra");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, conversacion.Canal, "erp" + RemitentesSinEnvioReal.DominioReservado, "<p>Iremos el lunes</p>");

        RelevanciaCaeService.ConstruirTranscripcion(conversacion).Select(m => m.CuerpoHtml).Should().Equal("<p>Iremos el lunes</p>");
    }
}
