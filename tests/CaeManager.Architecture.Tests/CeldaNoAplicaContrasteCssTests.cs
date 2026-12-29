using FluentAssertions;
using static CaeManager.Architecture.Tests.ContrasteCss;

namespace CaeManager.Architecture.Tests;

/// <summary>Contraste del «No aplica» de /tipos-documento con la tabla ya cargada.</summary>
public class CeldaNoAplicaContrasteCssTests
{
    [Theory]
    [InlineData("claro")]
    [InlineData("oscuro")]
    public void La_celda_que_no_aplica_conserva_el_contraste_en_reposo_con_puntero_y_con_foco(string tema)
    {
        var css = File.ReadAllText(Path.Combine(
            RaizWeb(), "Features", "TiposDocumento", "Pages", "TiposDocumento.razor.css"));
        var celda = Reglas(css).Single(r => r.Selector == ".celda-no-aplica");
        var (fondo, texto) = ColoresDelCuerpo(celda.Cuerpo);
        texto.Should().Be("var(--color-text-muted)");
        fondo.Should().BeNull("el texto se pinta sobre el fondo de la fila");
        celda.Cuerpo.Should().NotMatchRegex(@"(?i)\bopacity\s*:",
            "el cálculo usa el color del texto sin atenuación adicional");

        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        tokens.Completo.Should().BeTrue("tokens.css debe declarar la raíz y los dos temas");
        var tabla = File.ReadAllText(Path.Combine(RaizWeb(), "wwwroot", "css", "list-page.css"));
        var color = tokens.Resolver(texto!, tema);
        foreach (var selector in new[] { ".tabla-datos", ".tabla-datos tr:hover td", ".fila-enfocada td" })
        {
            var (fondoFila, _) = ColoresDeLaRegla(tabla, [selector]);
            var contraste = Contraste(color, tokens.Resolver(fondoFila!, tema));
            contraste.Should().BeGreaterThanOrEqualTo(4.5, $"el texto debe leerse sobre {selector} en el tema {tema}");
        }
    }
}
