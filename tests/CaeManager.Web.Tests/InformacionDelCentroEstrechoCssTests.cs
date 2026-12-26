using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Información del Centro en una caja estrecha: con el panel de 390 px fijo al lado, la lista se quedaba sin ancho en un móvil.
/// bUnit no aplica CSS: esto fija las reglas; cómo las pinta un navegador no lo comprueba.
/// </summary>
public class InformacionDelCentroEstrechoCssTests
{
    private static string Regla(string selector)
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        var css = File.ReadAllText(Path.Combine(directorio!.FullName,
            "src", "CaeManager.Web", "Features", "Inbound", "InformacionDelCentro", "Pages", "InformacionDelCentroPagina.razor.css"));
        var m = Regex.Match(css, Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        m.Success.Should().BeTrue($"debe existir la regla «{selector}»");
        return m.Groups[1].Value;
    }

    [Fact]
    public void El_panel_baja_bajo_la_lista_en_vez_de_dejarla_sin_ancho()
    {
        Regla(".icn-cuerpo").Should().Contain("flex-wrap: wrap");
        Regla(".icn-tabla").Should().Contain("flex: 999 1 520px");
        Regla(".icn-panel").Should().Contain("flex: 1 1 390px").And.Contain("min-width: 0").And.NotContain("width: 390px;");
    }
}
