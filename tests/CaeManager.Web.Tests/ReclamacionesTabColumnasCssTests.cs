using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// El historial de reclamaciones coloca cada celda en la rejilla por orden: si la rejilla no tiene tantas columnas como la
/// cabecera, las celdas saltan de línea y cada dato cae bajo el título de otro. bUnit no aplica CSS: aquí se cuentan las dos cosas
/// en los ficheros.
/// </summary>
public class ReclamacionesTabColumnasCssTests
{
    [Fact]
    public void La_rejilla_del_historial_tiene_una_columna_por_cada_titulo()
    {
        var razor = Leer("ReclamacionesTab.razor");
        var tabla = razor[razor.IndexOf("reclamaciones-enviadas\" role=\"table\"", StringComparison.Ordinal)..];
        var titulos = Regex.Count(tabla[..tabla.IndexOf("</div>", StringComparison.Ordinal)], "role=\"columnheader\"");

        var regla = Regex.Match(Leer("ReclamacionesTab.razor.css"), @"\.reclamaciones-enviadas \{[^}]*grid-template-columns:\s*([^;]+);");
        var columnas = Regex.Replace(regla.Groups[1].Value, @"\([^)]*\)", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

        titulos.Should().Be(5);
        columnas.Should().HaveCount(titulos);
    }

    private static string Leer(string fichero)
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        directorio.Should().NotBeNull("hay que encontrar la raíz del repositorio");
        return File.ReadAllText(Path.Combine(directorio!.FullName, "src", "CaeManager.Web", "Features", "Documentos", "Components", fichero));
    }
}
