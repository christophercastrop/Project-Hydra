using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public class DiagnosticoReferenciaTests : BunitContext
{
    [Fact]
    public void Referencia_tras_repintar()
    {
        var cut = Render<CampoTextarea>(p => p.Add(c => c.Valor, "a"));
        var marcas = new List<string?> { cut.Find("textarea").GetAttribute("blazor:elementreference") };
        cut.Render(p => p.Add(c => c.Valor, "a"));
        marcas.Add(cut.Find("textarea").GetAttribute("blazor:elementreference"));
        cut.Render(p => p.Add(c => c.Valor, "a"));
        marcas.Add(cut.Find("textarea").GetAttribute("blazor:elementreference"));
        cut.Render(p => p.Add(c => c.Valor, "b"));
        marcas.Add(cut.Find("textarea").GetAttribute("blazor:elementreference"));
        marcas.Should().Equal("medida");
    }
}