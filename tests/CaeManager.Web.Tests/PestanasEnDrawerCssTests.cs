using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pestañas dentro de un Drawer no se encogen: encogidas, su contenido se salía y lo que venía detrás (el aviso de
/// documentos que faltan al asignar) se pintaba encima de la lista. bUnit no aplica CSS: aquí solo se fija la regla.
/// </summary>
public class PestanasEnDrawerCssTests
{
    [Fact]
    public void El_cuerpo_del_Drawer_no_encoge_las_pestanas()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        var css = File.ReadAllText(Path.Combine(directorio!.FullName, "src", "CaeManager.Web", "Components", "DesignSystem", "Drawer.razor.css"));
        var regla = Regex.Match(css, @"\.drawer-cuerpo ::deep \.pestanas,\s*\.drawer-cuerpo ::deep \.pestanas-panel\s*\{([^}]*)\}");

        regla.Success.Should().BeTrue();
        regla.Groups[1].Value.Should().Contain("flex: none").And.Contain("min-height: auto");
    }
}
