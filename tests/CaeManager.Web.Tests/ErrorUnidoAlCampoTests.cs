using AngleSharp.Dom;
using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>El error de un desplegable del kit va unido a su control, como en CampoTexto: un lector de pantalla lo dice al enfocarlo.</summary>
public class ErrorUnidoAlCampoTests : BunitContext
{
    private const string Mensaje = "Elige una opción.";

    [Fact]
    public void CampoSelect_une_el_error_al_desplegable()
    {
        var cut = Render<CampoSelect>(p => p.Add(x => x.Etiqueta, "Nivel").Add(x => x.MensajeError, Mensaje));

        ComprobarUnido(cut.Find("select"), cut.Find(".campo-mensaje-error"));

        cut.Render(p => p.Add(x => x.MensajeError, null));
        ComprobarSinError(cut.Find("select"), cut.FindAll(".campo-mensaje-error").Count);
    }

    [Fact]
    public void SelectorEntidad_une_el_error_al_campo()
    {
        var cut = Render<SelectorEntidad>(p => p
            .Add(x => x.Etiqueta, "Empresa").Add(x => x.Opciones, []).Add(x => x.MensajeError, Mensaje));

        ComprobarUnido(cut.Find("input"), cut.Find(".campo-mensaje-error"));

        cut.Render(p => p.Add(x => x.MensajeError, null));
        ComprobarSinError(cut.Find("input"), cut.FindAll(".campo-mensaje-error").Count);
    }

    private static void ComprobarUnido(IElement control, IElement mensaje)
    {
        control.GetAttribute("aria-invalid").Should().Be("true");
        mensaje.TextContent.Should().Be(Mensaje);
        mensaje.Id.Should().NotBeNullOrEmpty();
        control.GetAttribute("aria-describedby").Should().Be(mensaje.Id);
    }

    private static void ComprobarSinError(IElement control, int mensajes)
    {
        control.HasAttribute("aria-invalid").Should().BeFalse();
        control.HasAttribute("aria-describedby").Should().BeFalse();
        mensajes.Should().Be(0);
    }
}
