using System.Reflection;
using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

public class CampoTextareaTests : BunitContext
{
    // TextContent puede seguir mostrando el texto inicial aunque el usuario haya
    // escrito otro. La clave permite comprobar si Blazor sustituye el elemento.
#pragma warning disable BL0006
    private object? ClaveDelTextarea(IRenderedComponent<CampoTextarea> cut)
    {
        var marcos = ClavesDeRender.MarcosActuales(this, cut.ComponentId);
        return marcos.Array.Take(marcos.Count).Single(marco =>
            marco.FrameType == RenderTreeFrameType.Element && marco.ElementName == "textarea").ElementKey;
    }
#pragma warning restore BL0006

    [Fact]
    public async Task Enfocar_lleva_el_foco_al_area_de_texto_y_no_a_su_contenedor()
    {
        var cut = Render<CampoTextarea>(p => p.Add(x => x.Etiqueta, "Respuesta").Add(x => x.Valor, "Borrador"));
        var enfocar = typeof(CampoTextarea).GetMethod("EnfocarAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        enfocar.Should().NotBeNull();

        await cut.InvokeAsync(() => (Task)enfocar!.Invoke(cut.Instance, null)!);

        JSInterop.VerifyFocusAsyncInvoke().Arguments[0].ShouldBeElementReferenceTo(cut.Find("textarea"));
    }

    [Fact]
    public async Task Al_habilitar_tras_descartar_una_pulsacion_se_repone_el_mismo_Valor_una_sola_vez_sin_notificarla()
    {
        var cambios = new List<string>();
        var cut = Render<CampoTextarea>(p => p
            .Add(x => x.Valor, "Borrador")
            .Add(x => x.ValorChanged, v => cambios.Add(v)));
        var clave = ClaveDelTextarea(cut);
        cut.Render(p => p.Add(x => x.Deshabilitado, true));
        var textarea = cut.Find("textarea");
        textarea.RemoveAttribute("disabled"); // El navegador aún no había recibido disabled al teclear.
        await textarea.InputAsync("Borrador2");
        cut.Render(p => p.Add(x => x.Deshabilitado, true));
        ClaveDelTextarea(cut).Should().Be(clave);

        cut.Render(p => p.Add(x => x.Deshabilitado, false).Add(x => x.Valor, "Borrador"));

        var claveRestaurada = ClaveDelTextarea(cut);
        claveRestaurada.Should().NotBe(clave);
        cut.Find("textarea").TextContent.Should().Be("Borrador");
        await cut.Find("textarea").BlurAsync(new FocusEventArgs());
        cambios.Should().BeEmpty();
        cut.Render(p => p.Add(x => x.Valor, "Borrador"));
        ClaveDelTextarea(cut).Should().Be(claveRestaurada);
    }

    [Fact]
    public async Task Sin_descarte_se_conserva_el_textarea_al_confirmar_el_valor_y_al_volver_a_habilitar()
    {
        var cambios = new List<string>();
        var cut = Render<CampoTextarea>(p => p.Add(x => x.ValorChanged, v => cambios.Add(v)));
        var clave = ClaveDelTextarea(cut);

        await cut.Find("textarea").InputAsync("Borrador");
        cambios.Should().Equal("Borrador");
        ClaveDelTextarea(cut).Should().Be(clave);
        cut.Render(p => p.Add(x => x.Valor, "Borrador"));
        ClaveDelTextarea(cut).Should().Be(clave);
        cut.Render(p => p.Add(x => x.Deshabilitado, true));
        ClaveDelTextarea(cut).Should().Be(clave);
        cut.Render(p => p.Add(x => x.Deshabilitado, false));
        ClaveDelTextarea(cut).Should().Be(clave);
    }

    [Theory]
    [InlineData("")] // Blazor ya tenía este valor en su árbol antes de teclear.
    [InlineData("Corregido")]
    public async Task Si_el_padre_sustituye_el_texto_notificado_se_recrea_el_textarea_con_su_valor(string nuevoValor)
    {
        var cambios = new List<string>();
        var cut = Render<CampoTextarea>(p => p.Add(x => x.ValorChanged, v => cambios.Add(v)));
        await cut.Find("textarea").InputAsync("Borrador");
        cut.Render(p => p.Add(x => x.Valor, "Borrador"));
        var clave = ClaveDelTextarea(cut);

        cut.Render(p => p.Add(x => x.Valor, nuevoValor));

        ClaveDelTextarea(cut).Should().NotBe(clave);
        cut.Find("textarea").TextContent.Should().Be(nuevoValor);
        await cut.Find("textarea").BlurAsync(new FocusEventArgs());
        cambios.Should().Equal("Borrador");
    }
}
