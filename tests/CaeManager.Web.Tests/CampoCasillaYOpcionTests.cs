using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Tests;

/// <summary>Casilla y botón de opción del kit: el texto forma parte de la etiqueta y un campo deshabilitado no notifica.</summary>
public class CampoCasillaYOpcionTests : BunitContext
{
    [Fact]
    public async Task La_casilla_notifica_marcar_y_desmarcar()
    {
        var cambios = new List<bool>();
        var cut = Render<CampoCasilla>(p => p.Add(c => c.ValorChanged, v => cambios.Add(v)).AddChildContent("Medir el tiempo"));

        cut.Find("label.campo-checkbox").TextContent.Trim().Should().Be("Medir el tiempo");
        await cut.Find("label > input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = false });

        cambios.Should().Equal(true, false);
    }

    [Fact]
    public async Task La_casilla_deshabilitada_no_notifica_aunque_llegue_el_evento()
    {
        var cambios = new List<bool>();
        var cut = Render<CampoCasilla>(p => p
            .Add(c => c.Deshabilitado, true).Add(c => c.ValorChanged, v => cambios.Add(v)).AddChildContent("Medir"));

        cut.Find("input").HasAttribute("disabled").Should().BeTrue();
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = true });

        cambios.Should().BeEmpty();
    }

    [Fact]
    public async Task La_opcion_lleva_su_grupo_y_avisa_al_elegirla()
    {
        var veces = 0;
        var cut = Render<CampoOpcion>(p => p
            .Add(c => c.Grupo, "empleador").Add(c => c.OnElegir, () => veces++)
            .AddUnmatched("value", "empresa").AddChildContent("Empresa"));

        var opcion = cut.Find("label.campo-checkbox > input[type=radio]");
        opcion.GetAttribute("name").Should().Be("empleador");
        opcion.GetAttribute("value").Should().Be("empresa");
        opcion.HasAttribute("checked").Should().BeFalse();
        await opcion.ChangeAsync(new ChangeEventArgs { Value = "empresa" });

        veces.Should().Be(1);
    }

    [Fact]
    public async Task La_opcion_deshabilitada_no_avisa_aunque_llegue_el_evento()
    {
        var veces = 0;
        var cut = Render<CampoOpcion>(p => p
            .Add(c => c.Grupo, "empleador").Add(c => c.Elegida, true).Add(c => c.Deshabilitado, true)
            .Add(c => c.OnElegir, () => veces++).AddChildContent("Empresa"));

        cut.Find("input").HasAttribute("checked").Should().BeTrue();
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "on" });

        veces.Should().Be(0);
    }
}
