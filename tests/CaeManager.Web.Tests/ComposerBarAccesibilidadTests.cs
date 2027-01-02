using Bunit;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El composer de WhatsApp tenía un cuadro de texto sin etiqueta (solo
/// placeholder, que desaparece al escribir) y un botón de enviar que solo
/// pinta un icono: un lector de pantalla los anunciaba sin nombre. Los dos
/// llevan ahora <c>aria-label</c> desde <c>TextosComposer</c>.
///
/// <para>
/// Las claves no coinciden con su texto: si el localizador no encontrara el
/// recurso devolvería la clave («EtiquetaMensajeWhatsApp»), y el test lo vería.
/// No observa cómo lo anuncia cada lector de pantalla.
/// </para>
/// </summary>
public class ComposerBarAccesibilidadTests : BunitContext
{
    public ComposerBarAccesibilidadTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    [Fact]
    public void La_respuesta_en_catalan_nombra_el_archivo_y_anuncia_el_error_de_adjuntos()
    {
        using var cultura = new CulturaTemporal("ca-ES");
        var cut = Render<ComposerBar>(p => p
            .Add(c => c.Canal, CanalConversacion.Correo)
            .Add(c => c.AdjuntosPendientes, new[] { new AdjuntoParaEnviarDto("acta.pdf", "application/pdf", [1]) }));

        var respuesta = cut.Find("textarea.campo-textarea");
        respuesta.GetAttribute("aria-label").Should().Be("Resposta per correu");
        respuesta.GetAttribute("placeholder").Should().Be("Escriu la teva resposta…");
        cut.Find(".composer-adjunto-quitar").GetAttribute("aria-label").Should().Be("Treu acta.pdf");
        cut.Find(".composer-boton-adjuntar input[type=file]");
        cut.FindAll("[role=alert]").Should().BeEmpty();
        cut.Render(p => p.Add(c => c.ErrorAdjuntos, "Fitxer massa gran"));
        cut.FindAll("[role=alert]").Should().ContainSingle();
        cut.Find(".composer-adjuntos-error[role=alert]").TextContent.Should().Be("Fitxer massa gran");
        cut.Render(p => p.Add(c => c.ErrorAdjuntos, (string?)null));
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void El_cuadro_de_texto_y_el_boton_de_enviar_de_WhatsApp_tienen_nombre_accesible()
    {
        var cut = Render<ComposerBar>(p => p
            .Add(c => c.Canal, CanalConversacion.WhatsApp)
            .Add(c => c.VentanaAbierta, true)
            .Add(c => c.Texto, "Hola"));

        cut.Find("textarea.composer-whatsapp-input").GetAttribute("aria-label").Should().Be("Mensaje de WhatsApp");
        cut.Find("button.composer-boton-enviar-circular").GetAttribute("aria-label").Should().Be("Enviar mensaje");
    }

    [Theory]
    [InlineData(CanalConversacion.Correo, true, "Respuesta por correo")]
    [InlineData(CanalConversacion.WhatsApp, false, "Mensaje para continuar por correo")]
    public void El_cuadro_de_texto_de_correo_tiene_nombre_accesible(CanalConversacion canal, bool ventanaAbierta, string nombre)
    {
        var cut = Render<ComposerBar>(p => p
            .Add(c => c.Canal, canal)
            .Add(c => c.VentanaAbierta, ventanaAbierta));

        cut.Find("textarea.campo-textarea").GetAttribute("aria-label").Should().Be(nombre);
    }
}
