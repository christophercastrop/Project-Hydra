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
/// <b>Contrato efectivo.</b> Lee la tinta del guion real y el CSS real, lo
/// resuelve contra <c>tokens.css</c> por tema y exige:
/// </para>
/// <list type="bullet">
/// <item>cada superficie de la lista declara fondo blanco, la tinta se lee sobre
/// él (&gt;= 4,5:1, WCAG AA) y no lo cambia el contraste forzado
/// (<c>forced-color-adjust: none</c>);</item>
/// <item>la letra que va sobre ese papel (la pista del lienzo de Mi firma y el
/// texto alternativo de la imagen guardada) se lee (&gt;= 4,5:1);</item>
/// <item>en las dos hojas, ninguna otra regla cuyo elemento final lleve una de esas
/// clases (con tema delante, con estado, con otra clase o repetida) declara un fondo que no sea papel
/// ni una letra que no se lea sobre él.</item>
/// </list>
///
/// <para>
/// <b>Límite declarado.</b> Solo recorre <c>workspace.css</c> y
/// <c>MiFirma.razor.css</c>, y solo las clases de la lista: un sitio nuevo que
/// pinte una firma o un sello, u otra hoja que las redeclare, no entra solo. No
/// mide la imagen que sube una persona, solo el papel que tiene detrás.
/// </para>
/// </summary>
public class ContrasteDeFirmaYSelloSobrePapelTests
{
    private const double UmbralAa = 4.5;
    private const string Papel = "#ffffff";

    private const string HojaGlobal = "wwwroot/css/workspace.css";
    private const string HojaMiFirma = "Features/Usuarios/Pages/MiFirma.razor.css";

    private sealed record Superficie(string Nombre, string Fichero, string Selector);

    private static readonly Superficie LienzoDeMiFirma =
        new("Lienzo de Mi firma", HojaMiFirma, ".mi-firma-lienzo .firma-en-campo-lienzo");

    private static readonly Superficie VistaPrevia =
        new("Vista previa de la firma o el sello guardados", HojaGlobal, ".firma-guardada-vista-previa");

    private static readonly Superficie MarcoDeMiFirma =
        new("Marco de la firma guardada en Mi firma", HojaMiFirma, ".mi-firma-guardada-marco");

    private static readonly Superficie[] Superficies =
    [
        new("Lienzo de firma", HojaGlobal, ".firma-en-campo-lienzo"),
        VistaPrevia,
        LienzoDeMiFirma,
        MarcoDeMiFirma,
    ];

    /// <summary>Letra que se pinta sobre el papel: la regla que la declara y la superficie que tiene detrás.</summary>
    private static readonly (Superficie Letra, Superficie Fondo)[] Letras =
    [
        (new("Pista del lienzo de Mi firma", HojaMiFirma, ".mi-firma-lienzo-pista"), LienzoDeMiFirma),
        (VistaPrevia, VistaPrevia),
        (MarcoDeMiFirma, MarcoDeMiFirma),
    ];

    /// <summary>Clases del elemento final de una regla que no puede quitar el papel.</summary>
    private static readonly string[] ClasesSobrePapel =
    [
        ".firma-en-campo-lienzo",
        ".firma-guardada-vista-previa",
        ".mi-firma-guardada-marco",
        ".mi-firma-guardada-imagen",
        ".mi-firma-lienzo-pista",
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
    public void La_letra_que_va_sobre_el_papel_se_lee_en_el_tema(string tema)
    {
        var tokens = TokensReales();

        foreach (var (letra, superficie) in Letras)
        {
            var (_, color) = ColoresDeLaRegla(File.ReadAllText(Ruta(letra.Fichero)), [letra.Selector]);
            color.Should().NotBeNull($"{letra.Nombre}: sin color propio hereda la letra clara del tema oscuro");

            var fondo = FondoDe(superficie);
            Contraste(tokens.Resolver(fondo, tema), tokens.Resolver(color!, tema)).Should().BeGreaterThanOrEqualTo(UmbralAa,
                $"{letra.Nombre}: la letra ({color}) se pinta sobre el fondo {fondo} y tiene que leerse en {tema}");
        }
    }

    [Theory]
    [InlineData("oscuro")]
    [InlineData("claro")]
    public void Ninguna_otra_regla_de_las_dos_hojas_quita_el_papel_en_el_tema(string tema)
    {
        var tokens = TokensReales();

        var fallos = new[] { HojaGlobal, HojaMiFirma }
            .SelectMany(hoja => Incumplimientos(tokens, File.ReadAllText(Ruta(hoja)), tema)
                .Select(fallo => $"{hoja}: {fallo}"));

        string.Join("\n", fallos).Should().BeEmpty(
            "una regla con tema delante, con estado o repetida también tiene que dejar papel debajo y letra legible");
    }

    [Fact]
    public void El_contraste_forzado_no_cambia_el_papel_ni_la_pista()
    {
        foreach (var superficie in Superficies.Append(Letras[0].Letra))
        {
            var css = SinComentarios(File.ReadAllText(Ruta(superficie.Fichero)));
            var cuerpo = Reglas(css).First(r => r.Selector == superficie.Selector).Cuerpo;

            Regex.IsMatch(cuerpo, @"(?<![-\w])forced-color-adjust\s*:\s*none").Should().BeTrue(
                $"{superficie.Nombre}: con contraste forzado el navegador cambiaría el fondo, pero no la tinta");
        }
    }

    /// <summary>Sensibilidad: un lienzo sobre la superficie del tema se marca en oscuro y no en claro.</summary>
    [Fact]
    public void El_instrumento_marca_un_lienzo_sobre_la_superficie_del_tema_en_oscuro_pero_no_en_claro()
    {
        var tokens = TokensDeEjemplo();
        var tinta = Tintas("contexto.strokeStyle = '#1a1a1a';").Single();
        var (fondo, _) = ColoresDeLaRegla(".lienzo { background-color: var(--color-bg); }", [".lienzo"]);

        Contraste(tokens.Resolver(fondo!, "oscuro"), tinta).Should().BeLessThan(1.5);
        Contraste(tokens.Resolver(fondo!, "claro"), tinta).Should().BeGreaterThan(UmbralAa);
    }

    [Theory]
    [InlineData(":root[data-theme='oscuro'] .firma-en-campo-lienzo { background-color: var(--color-bg); }")]
    [InlineData(".mi-firma-guardada-marco:hover { background: var(--color-bg); }")]
    [InlineData(".firma-guardada-vista-previa { max-width: 300px; } .firma-guardada-vista-previa { background: transparent; }")]
    [InlineData("@media (max-width: 768px) { .panel .mi-firma-guardada-imagen { background-color: var(--color-bg); } }")]
    [InlineData(".firma-guardada-vista-previa { color: var(--color-text); }")]
    [InlineData(".panel .firma-en-campo-lienzo.activo { background-color: var(--color-bg); }")]
    [InlineData(".firma-en-campo-lienzo[data-vacio]::before { background-color: var(--color-bg); }")]
    public void El_recorrido_marca_una_regla_que_quita_el_papel_o_la_letra(string css)
    {
        Incumplimientos(TokensDeEjemplo(), css, "oscuro").Should().ContainSingle();
    }

    [Fact]
    public void El_recorrido_no_marca_el_papel_ni_las_reglas_de_otras_clases()
    {
        const string css = """
            .firma-en-campo-lienzo { background-color: var(--color-papel-fondo); }
            .firma-en-campo-lienzo:hover { border-color: var(--color-bg); }
            .firma-en-campo-lienzo-marco, .mi-firma-lienzo { background-color: var(--color-bg); }
            """;

        Incumplimientos(TokensDeEjemplo(), css, "oscuro").Should().BeEmpty();
    }

    /// <summary>Reglas cuyo elemento final lleva una clase sobre papel y le ponen otro fondo o una letra ilegible sobre él.</summary>
    private static IEnumerable<string> Incumplimientos(Tokens tokens, string css, string tema)
    {
        foreach (var regla in Reglas(css))
        {
            var elemento = Regex.Split(regla.Selector.Trim(), @"\s*[\s>+~]\s*")[^1];
            if (!ClasesSobrePapel.Any(clase => Regex.IsMatch(elemento, Regex.Escape(clase) + @"(?![\w-])")))
                continue;

            var (fondo, letra) = ColoresDelCuerpo(regla.Cuerpo);

            if (fondo is not null && tokens.IntentarResolver(fondo, tema) != Papel)
                yield return $"'{regla.Selector}' declara el fondo {fondo}, que no es papel en {tema}";

            if (letra is null) continue;
            var color = tokens.IntentarResolver(letra, tema);
            if (color is null || Contraste(Papel, color) < UmbralAa)
                yield return $"'{regla.Selector}' declara la letra {letra}, que no se lee sobre papel en {tema}";
        }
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

    private static Tokens TokensDeEjemplo() => Tokens.Desde("""
        :root { --color-bg: #e9eef4; --color-text: #161e27; --color-papel-fondo: #ffffff; }
        :root[data-theme='oscuro'] { --color-bg: #0a1017; --color-text: #e7eaee; }
        :root[data-theme='claro'] { --color-bg: #e9eef4; }
        """);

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
