using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Inter se sirve desde la aplicación, con su licencia al lado y sin descargarse dos veces.</summary>
public class LetraDeLaAplicacionTests
{
    private const string Fichero = "fonts/InterVariable-latino.woff2";

    private static string Web()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull();
        return Path.Combine(raiz!.FullName, "src", "CaeManager.Web");
    }

    [Fact]
    public void La_precarga_y_la_regla_piden_la_misma_url_con_huella()
    {
        var app = Regex.Replace(File.ReadAllText(Path.Combine(Web(), "Components", "App.razor")), @"@\*.*?\*@", string.Empty, RegexOptions.Singleline);

        app.Should().Contain($"<link rel=\"preload\" href=\"@Assets[\"{Fichero}\"]\" as=\"font\" type=\"font/woff2\" crossorigin />");
        var regla = Regex.Match(app, @"<style>\s*@@font-face\s*\{([^}]*)\}\s*</style>").Groups[1].Value;
        regla.Should().Contain("font-family: 'Inter';").And.Contain("font-weight: 400 700;").And.Contain("font-display: swap;");
        regla.Should().Contain($"src: url('@Assets[\"{Fichero}\"]') format('woff2');");
    }

    [Fact]
    public void La_letra_es_un_woff2_ligero_y_lleva_su_licencia()
    {
        var letra = File.ReadAllBytes(Path.Combine(Web(), "wwwroot", Fichero));

        letra.Take(4).Should().Equal("wOF2"u8.ToArray());
        letra.Length.Should().BeLessThan(100 * 1024, "se descarga en la primera carga de cualquier pantalla");
        File.ReadAllText(Path.Combine(Web(), "wwwroot", "fonts", "OFL-Inter.txt")).Should().Contain("SIL OPEN FONT LICENSE Version 1.1");
    }

    [Fact]
    public void Mientras_llega_Inter_se_usa_el_respaldo_ajustado_a_su_ancho()
    {
        var tokens = File.ReadAllText(Path.Combine(Web(), "wwwroot", "css", "tokens.css"));

        tokens.Should().Contain("--font-family: 'Inter', 'Inter respaldo', 'Inter respaldo Arial',");
        Regex.Matches(tokens, @"@font-face\s*\{[^}]*'Inter respaldo(?: Arial)?'[^}]*size-adjust:[^}]*\}").Should().HaveCount(4);
    }
}
