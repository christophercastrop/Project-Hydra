using System.Text.RegularExpressions;
using FluentAssertions;
using static CaeManager.Architecture.Tests.ContrasteCss;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La firma se traza (o se escribe) con una tinta oscura y fija, la que declara
/// <c>firmaEnCampo.js</c>, porque acaba estampada en un PDF de página blanca.
/// Por eso los sitios donde se captura o se revisa una firma o un sello tienen
/// que ser papel en los dos temas: sobre una superficie que cambia con el tema,
/// en oscuro la tinta no se ve.
///
/// <para>
/// <b>Contrato efectivo.</b> Lee la tinta del guion real y el <c>background</c>
/// de cada regla de la lista, lo resuelve contra <c>tokens.css</c> por tema y
/// exige &gt;= 4,5:1 (WCAG AA), fondo blanco en oscuro y en claro y, para la
/// pista que se pinta encima del lienzo de Mi firma, también &gt;= 4,5:1.
/// </para>
///
/// <para>
/// <b>Límite declarado.</b> Mide la primera regla de cada selector de la lista;
/// un sitio nuevo que pinte una firma o un sello no entra solo. No mide la
/// imagen que sube una persona, solo el papel que tiene detrás.
/// </para>
/// </summary>
public class ContrasteDeFirmaYSelloSobrePapelTests
{
    private const double UmbralAa = 4.5;
    private const string Papel = "#ffffff";

    private const string HojaGlobal = "wwwroot/css/workspace.css";
    private const string HojaMiFirma = "Features/Usuarios/Pages/MiFirma.razor.css";

    private sealed record Superficie(string Nombre, string Fichero, string Selector);

    private static readonly Superficie[] Superficies =
    [
        new("Lienzo de firma", HojaGlobal, ".firma-en-campo-lienzo"),
        new("Vista previa de la firma o el sello guardados", HojaGlobal, ".firma-guardada-vista-previa"),
        new("Lienzo de Mi firma", HojaMiFirma, ".mi-firma-lienzo .firma-en-campo-lienzo"),
        new("Marco de la firma guardada en Mi firma", HojaMiFirma, ".mi-firma-guardada-marco"),
    ];

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void La_tinta_de_la_firma_se_lee_sobre_papel_en_el_tema(string tema)
    {
        var tokens = TokensReales();
        var tintas = Tintas(File.ReadAllText(Ruta("wwwroot/js/firmaEnCampo.js")));
        tintas.Should().HaveCount(2, "firmaEnCampo.js declara la tinta del trazo y la del nombre escrito");

        var fallos = new List<string>();
        foreach (var superficie in Superficies)
        {
            var fondo = FondoDe(superficie);
            var resuelto = tokens.Resolver(fondo, tema);

            if (resuelto != Papel)
                fallos.Add($"{superficie.Nombre} ({superficie.Fichero}): fondo {fondo} = {resuelto} en {tema}, no es papel");

            foreach (var tinta in tintas)
            {
                var ratio = Contraste(resuelto, tinta);
                if (ratio < UmbralAa)
                    fallos.Add($"{superficie.Nombre} ({superficie.Fichero}): {ratio:0.00}:1 en {tema} [fondo {fondo} / tinta {tinta}]");
            }
        }

        string.Join("\n", fallos).Should().BeEmpty(
            "la firma y el sello se ven sobre --color-papel-fondo, que no cambia con el tema; la tinta no se toca " +
            "porque acaba en un PDF blanco");
    }

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void La_pista_del_lienzo_de_Mi_firma_se_lee_sobre_el_papel_en_el_tema(string tema)
    {
        var tokens = TokensReales();
        var lienzo = Superficies.Single(s => s.Selector == ".mi-firma-lienzo .firma-en-campo-lienzo");
        var (_, letra) = ColoresDeLaRegla(File.ReadAllText(Ruta(HojaMiFirma)), [".mi-firma-lienzo-pista"]);
        letra.Should().NotBeNull("sin color propio la pista hereda un color que este test no ve");

        var fondo = FondoDe(lienzo);
        Contraste(tokens.Resolver(fondo, tema), tokens.Resolver(letra!, tema)).Should().BeGreaterThanOrEqualTo(UmbralAa,
            $"la pista ({letra}) se pinta encima del lienzo ({fondo}) y tiene que leerse en {tema}");
    }

    /// <summary>Sensibilidad: un lienzo sobre la superficie del tema se marca en oscuro y no en claro.</summary>
    [Fact]
    public void El_instrumento_marca_un_lienzo_sobre_la_superficie_del_tema_en_oscuro_pero_no_en_claro()
    {
        var tokens = Tokens.Desde("""
            :root { --color-bg: #e9eef4; }
            :root[data-theme='oscuro'] { --color-bg: #0a1017; }
            :root[data-theme='claro'] { --color-bg: #e9eef4; }
            """);
        var tinta = Tintas("contexto.strokeStyle = '#1a1a1a';").Single();
        var (fondo, _) = ColoresDeLaRegla(".lienzo { background-color: var(--color-bg); }", [".lienzo"]);

        Contraste(tokens.Resolver(fondo!, "oscuro"), tinta).Should().BeLessThan(1.5);
        Contraste(tokens.Resolver(fondo!, "claro"), tinta).Should().BeGreaterThan(UmbralAa);
    }

    private static string[] Tintas(string guion) =>
        Regex.Matches(guion, @"\.(?:strokeStyle|fillStyle)\s*=\s*'(#[0-9a-fA-F]{6})'")
            .Select(m => m.Groups[1].Value.ToLowerInvariant())
            .ToArray();

    private static Tokens TokensReales()
    {
        var tokens = Tokens.Desde(File.ReadAllText(RutaTokensCss()));
        tokens.Completo.Should().BeTrue("tokens.css debe declarar :root y los bloques de tema oscuro y claro");
        return tokens;
    }

    private static string FondoDe(Superficie superficie)
    {
        var (fondo, _) = ColoresDeLaRegla(File.ReadAllText(Ruta(superficie.Fichero)), [superficie.Selector]);
        fondo.Should().NotBeNull($"{superficie.Nombre}: sin background propio se ve la superficie del tema");
        return fondo!;
    }

    private static string Ruta(string fichero)
    {
        var ruta = Path.Combine(RaizWeb(), fichero.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(ruta).Should().BeTrue($"{fichero} debe existir (lista desfasada)");
        return ruta;
    }
}
