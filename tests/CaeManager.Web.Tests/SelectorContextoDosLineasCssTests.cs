using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// En el desplegable del selector de contexto el nombre ocupa hasta dos líneas: cortado a una, dos organizaciones de nombre
/// parecido no se distinguen. bUnit no aplica CSS: aquí solo se fija la regla.
/// </summary>
public class SelectorContextoDosLineasCssTests
{
    [Fact]
    public void El_nombre_de_una_fila_del_desplegable_puede_ocupar_dos_lineas()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        var css = File.ReadAllText(Path.Combine(
            directorio!.FullName, "src", "CaeManager.Web", "Components", "Layout", "SelectorClienteActivo.razor.css"));
        var regla = Regex.Match(css, @"\.selector-tenant-fila \.selector-tenant-nombre\s*\{([^}]*)\}");

        regla.Success.Should().BeTrue();
        regla.Groups[1].Value.Should().Contain("-webkit-line-clamp: 2").And.Contain("white-space: normal");
    }
}
