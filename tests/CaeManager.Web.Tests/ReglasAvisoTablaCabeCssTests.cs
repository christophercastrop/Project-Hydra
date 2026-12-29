using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// La tabla de Reglas de aviso cabe en una pantalla de 1.366 px con el menú lateral abierto: Editar y Eliminar son la última
/// columna, y si la tabla es más ancha que su caja quedan fuera de la vista. bUnit no aplica CSS: aquí se leen las medidas.
/// </summary>
public class ReglasAvisoTablaCabeCssTests
{
    private const int AnchoUtil = 1060;

    [Fact]
    public void La_tabla_no_pide_mas_ancho_del_que_hay_y_deja_sitio_al_nombre()
    {
        var css = Css();
        var minimo = int.Parse(Regex.Match(css, @"\.ra-tabla \{[^}]*min-width: (\d+)px").Groups[1].Value, CultureInfo.InvariantCulture);
        var fijas = Regex.Matches(css, @"\.ra-tabla th:nth-child\((\d)\) \{ width: (\d+)px; \}");

        minimo.Should().BeLessThanOrEqualTo(AnchoUtil);
        fijas.Select(m => m.Groups[1].Value).Should().Equal("2", "3", "4", "5", "6");
        (minimo - fijas.Sum(m => int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).Should().BeGreaterThanOrEqualTo(180);
    }

    private static string Css()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        directorio.Should().NotBeNull("hay que encontrar la raíz del repositorio");
        return File.ReadAllText(Path.Combine(directorio!.FullName, "src", "CaeManager.Web", "Features", "Inbound", "Configuracion",
            "ReglasAviso", "ReglasAvisoInbound.razor.css"));
    }
}
