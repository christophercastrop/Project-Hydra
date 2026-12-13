using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Los saltos a Microsoft requieren navegación de página completa. Un enlace con navegación mejorada usa <c>fetch</c>
/// y la CSP bloquea el salto externo. Un formulario mejorado tampoco carga el documento que continúa a Microsoft.
/// Los enlaces llevan <c>data-enhance-nav="false"</c> y los formularios llevan <c>data-enhance="false"</c>.
/// Se revisan los <c>.razor</c> de Web por ruta o por la propiedad que la representa.
/// </summary>
public class EnlacesQueRedirigenFueraDelSitioSinNavegacionMejoradaTests
{
    private static readonly Regex EnlaceExterno = new(
        @"<(?:a|Boton)\b[^>]*\b(?:href|Href)=""[^""]*(?:conectar-|iniciar-sesion-microsoft|UrlConectar|EnlaceLoginMicrosoft)[^""]*""[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FormularioExterno = new(
        @"<form\b[^>]*\saction\s*=\s*(?<comilla>[""'])[^""']*(?:conectar-|UrlConectar|RutaConectar)[^""']*\k<comilla>[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EnvioNativo = new(@"\sdata-enhance=""false""(?=\s|/?>)", RegexOptions.Compiled);

    [Fact]
    public void Todo_enlace_a_un_endpoint_que_redirige_a_Microsoft_lleva_data_enhance_nav_false()
    {
        var web = Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web");
        var enlaces = Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories)
            .SelectMany(f => EnlaceExterno.Matches(File.ReadAllText(f)).Select(m => (Fichero: Path.GetRelativePath(web, f), Etiqueta: m.Value)))
            .ToList();

        enlaces.Select(e => Path.GetFileName(e.Fichero)).Should().Contain("Login.razor",
            "el control positivo prueba que el patrón sigue encontrando el enlace de inicio de sesión");
        enlaces.Where(e => !e.Etiqueta.Contains("data-enhance-nav=\"false\"", StringComparison.Ordinal))
            .Select(e => $"{e.Fichero}: {e.Etiqueta}")
            .Should().BeEmpty("la navegación mejorada intercepta el enlace y la CSP bloquea la redirección a Microsoft");
    }

    [Fact]
    public void Todo_formulario_que_continua_a_Microsoft_lleva_data_enhance_false()
    {
        var web = Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web");
        var formularios = Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories)
            .SelectMany(f => FormularioExterno.Matches(File.ReadAllText(f)).Select(m => (Fichero: Path.GetRelativePath(web, f), Etiqueta: m.Value)))
            .ToList();

        formularios.Select(f => Path.GetFileName(f.Fichero)).Should().Contain(["Conexiones.razor", "Buzones.razor"],
            "el control positivo prueba que se encuentran los dos formularios de conexión");
        formularios.Where(f => !EnvioNativo.IsMatch(f.Etiqueta))
            .Select(f => $"{f.Fichero}: {f.Etiqueta}")
            .Should().BeEmpty("el envío debe cargar el documento que continúa a Microsoft");
    }

    [Theory]
    [InlineData("""<form method="post" action="/integraciones/conectar-microsoft365">""", true)]
    [InlineData("""<form method="post" action='/integraciones/conectar-microsoft365'>""", true)]
    [InlineData("""<form method="post" action="@UrlConectar" data-enhance="true">""", true)]
    [InlineData("""<form method="post" action="/integraciones/conectar-microsoft365" data-enhance="false">""", false)]
    public void El_patron_distingue_los_formularios_que_omiten_el_envio_nativo(string etiqueta, bool incumple)
    {
        var formulario = FormularioExterno.Match(etiqueta);
        formulario.Success.Should().BeTrue();
        (!EnvioNativo.IsMatch(formulario.Value)).Should().Be(incumple);
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
