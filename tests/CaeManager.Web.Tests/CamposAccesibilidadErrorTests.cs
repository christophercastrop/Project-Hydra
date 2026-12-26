using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// M-41 (Ola 2, accesibilidad): un campo con error debe exponerlo a la tecnología de apoyo —
/// aria-invalid y aria-describedby apuntando al id del mensaje de error real (WCAG 3.3.1, 4.1.2).
/// </summary>
public class CamposAccesibilidadErrorTests : BunitContext
{
    private static readonly IReadOnlyList<OpcionSelect> Opciones = [new("a", "Una"), new("b", "Otra")];

    private void PrepararSelector()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    [Fact]
    public void CampoSelectAvanzado_con_error_marca_el_disparador_y_enlaza_el_mensaje()
    {
        PrepararSelector();
        var cut = Render<CampoSelectAvanzado>(p => p
            .Add(c => c.Etiqueta, "Actividad").Add(c => c.Opciones, Opciones).Add(c => c.MensajeError, "Elige una"));

        var disparador = cut.Find("button[role=combobox]");
        var mensaje = cut.Find(".campo-mensaje-error");
        mensaje.TextContent.Should().Be("Elige una");
        disparador.ClassList.Should().Contain("csa-error");
        disparador.GetAttribute("aria-invalid").Should().Be("true");
        mensaje.Id.Should().NotBeNullOrEmpty();
        disparador.GetAttribute("aria-describedby").Should().Be(mensaje.Id);
    }

    [Fact]
    public void CampoSelectAvanzado_sin_error_no_emite_atributos_de_error()
    {
        PrepararSelector();
        var cut = Render<CampoSelectAvanzado>(p => p.Add(c => c.Etiqueta, "Actividad").Add(c => c.Opciones, Opciones));

        var disparador = cut.Find("button[role=combobox]");
        disparador.HasAttribute("aria-invalid").Should().BeFalse();
        disparador.HasAttribute("aria-describedby").Should().BeFalse();
        disparador.ClassList.Should().NotContain("csa-error");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
    }

    [Fact]
    public void CampoSelect_con_error_marca_el_selector_y_enlaza_el_mensaje()
    {
        var cut = Render<CampoSelect>(p => p.Add(c => c.Etiqueta, "Actividad").Add(c => c.MensajeError, "Elige una"));

        var selector = cut.Find("select");
        var mensaje = cut.Find(".campo-mensaje-error");
        mensaje.TextContent.Should().Be("Elige una");
        selector.ClassList.Should().Contain("campo-input-error");
        selector.GetAttribute("aria-invalid").Should().Be("true");
        mensaje.Id.Should().NotBeNullOrEmpty();
        selector.GetAttribute("aria-describedby").Should().Be(mensaje.Id);
    }

    [Fact]
    public void CampoSelect_sin_error_no_emite_atributos_de_error()
    {
        var cut = Render<CampoSelect>(p => p.Add(c => c.Etiqueta, "Actividad"));

        var selector = cut.Find("select");
        selector.HasAttribute("aria-invalid").Should().BeFalse();
        selector.HasAttribute("aria-describedby").Should().BeFalse();
        selector.ClassList.Should().NotContain("campo-input-error");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
    }

    [Fact]
    public void CampoBuscarSelect_pasa_su_error_al_selector()
    {
        PrepararSelector();
        var cut = Render<CampoBuscarSelect>(p => p
            .Add(c => c.Etiqueta, "Centro").Add(c => c.Opciones, Array.Empty<OpcionBuscable>()).Add(c => c.MensajeError, "Elige un Centro"));

        cut.Find("button[role=combobox]").GetAttribute("aria-invalid").Should().Be("true");
        cut.Find(".campo-mensaje-error").TextContent.Should().Be("Elige un Centro");
    }

    /// <summary>El CSS es aislado: cada campo que pinta la clase de error tiene que declararla en su propia hoja.</summary>
    [Theory]
    [InlineData("CampoTexto", "campo-input-error")]
    [InlineData("CampoFecha", "campo-input-error")]
    [InlineData("CampoTextarea", "campo-input-error")]
    [InlineData("CampoSelect", "campo-input-error")]
    [InlineData("CampoSelectAvanzado", "csa-error")]
    public void Cada_campo_con_error_declara_el_borde_en_su_hoja(string campo, string clase)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull();
        var hoja = File.ReadAllText(Path.Combine(raiz!.FullName, "src", "CaeManager.Web", "Components", "DesignSystem", $"{campo}.razor.css"));

        hoja.Should().MatchRegex($@"\.{clase}\b[^{{}}]*\{{[^}}]*border-color:\s*var\(--color-danger-500\)");
    }

    [Fact]
    public void CampoTexto_con_error_marca_aria_invalid_y_enlaza_el_mensaje()
    {
        var cut = Render<CampoTexto>(p => p.Add(c => c.Etiqueta, "Nombre").Add(c => c.MensajeError, "Obligatorio"));

        var input = cut.Find("input");
        var mensaje = cut.Find(".campo-mensaje-error");
        input.GetAttribute("aria-invalid").Should().Be("true");
        mensaje.Id.Should().NotBeNullOrEmpty();
        input.GetAttribute("aria-describedby").Should().Be(mensaje.Id);
    }

    [Fact]
    public void CampoTexto_sin_error_no_emite_atributos_de_error()
    {
        var cut = Render<CampoTexto>(p => p.Add(c => c.Etiqueta, "Nombre"));

        var input = cut.Find("input");
        input.HasAttribute("aria-invalid").Should().BeFalse();
        input.HasAttribute("aria-describedby").Should().BeFalse();
    }

    [Fact]
    public void CampoTexto_conserva_el_aria_describedby_del_llamador()
    {
        var cut = Render<CampoTexto>(p => p
            .Add(c => c.MensajeError, "Obligatorio")
            .AddUnmatched("aria-describedby", "ayuda-externa"));

        var mensaje = cut.Find(".campo-mensaje-error");
        cut.Find("input").GetAttribute("aria-describedby").Should().Be($"ayuda-externa {mensaje.Id}");
    }

    [Fact]
    public void CampoTextarea_con_error_marca_aria_invalid_y_enlaza_el_mensaje()
    {
        var cut = Render<CampoTextarea>(p => p.Add(c => c.Etiqueta, "Notas").Add(c => c.MensajeError, "Demasiado largo"));

        var area = cut.Find("textarea");
        var mensaje = cut.Find(".campo-mensaje-error");
        area.GetAttribute("aria-invalid").Should().Be("true");
        mensaje.Id.Should().NotBeNullOrEmpty();
        area.GetAttribute("aria-describedby").Should().Be(mensaje.Id);
    }

    [Fact]
    public void CampoTextarea_sin_error_no_emite_atributos_de_error()
    {
        var cut = Render<CampoTextarea>(p => p.Add(c => c.Etiqueta, "Notas"));

        var area = cut.Find("textarea");
        area.HasAttribute("aria-invalid").Should().BeFalse();
        area.HasAttribute("aria-describedby").Should().BeFalse();
    }
}
