using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>page.WaitForFunctionAsync</c> no espera una Promise: da por cumplida la espera en cuanto el predicado devuelve un
/// valor verdadero, y una Promise lo es aunque vaya a resolverse a <c>false</c>. Medido con Playwright 1.63 (2026-12-18):
/// <c>waitForFunction(async () =&gt; false)</c> se resuelve en unos 50 ms con el valor <c>false</c>. Un predicado
/// <c>async</c> o con <c>.then(…)</c> no espera nada, y la aserción que lo sigue lee el portapapeles antes de que la copia
/// termine (issue #724: el E2E de portería falló así en main tres veces de cuatro).
///
/// <para>
/// El detector es textual: busca un literal de cadena que empiece por <c>async</c> o contenga <c>.then(</c> como primer
/// argumento de <c>WaitForFunctionAsync</c>. Para esperar un valor asíncrono del navegador (el portapapeles), usa
/// <c>Ayudas.EsperarPortapapelesAsync</c>, que sondea con un predicado síncrono.
/// </para>
/// </summary>
public class WaitForFunctionSinPromesaE2ETests
{
    // Dos formas: el predicado empieza por «async» (también en una cadena raw, con varias comillas y salto de línea), o es
    // una cadena de una línea con «.then(». El .then( de una cadena raw de varias líneas no cuenta: ahí vive el predicado
    // síncrono de Ayudas.EsperarPortapapelesAsync, que lanza la lectura sin devolver su Promise.
    private static readonly Regex PredicadoConPromesa = new(
        """WaitForFunctionAsync\(\s*(?:@|\$)*(?:"+\s*\(?\s*async\b|"(?!")[^"\n]*\.then\()""",
        RegexOptions.Compiled);

    private static IEnumerable<int> Lineas(string texto) =>
        PredicadoConPromesa.Matches(texto).Select(m => texto.AsSpan(0, m.Index).Count('\n') + 1);

    [Fact]
    public void Ningun_E2E_espera_con_un_predicado_que_devuelve_una_Promise()
    {
        var hallazgos = AnalisisDeSuiteE2E.LeerE2E()
            .SelectMany(f => Lineas(f.Texto).Select(l => $"{f.Ruta}:{l}"))
            .ToList();

        hallazgos.Should().BeEmpty(
            "WaitForFunctionAsync toma la Promise de un predicado async o con .then(…) por verdadera y no espera nada; " +
            "para el portapapeles usa Ayudas.EsperarPortapapelesAsync");
    }

    [Theory]
    [InlineData("await page.WaitForFunctionAsync(\"async e => (await navigator.clipboard.readText()) === e\", x);")]
    [InlineData("await page.WaitForFunctionAsync(\n    \"async enlace => true\", x);")]
    [InlineData("await page.WaitForFunctionAsync(\"navigator.clipboard.readText().then(t => t.startsWith('a'))\");")]
    [InlineData("await page.WaitForFunctionAsync(\"\"\"\n    async e => (await navigator.clipboard.readText()) === e\n    \"\"\", x);")]
    [InlineData("await page.WaitForFunctionAsync($\"(async () => {x})()\");")]
    public void Un_predicado_async_o_con_then_se_detecta(string fuente)
    {
        Lineas(fuente).Should().ContainSingle();
    }

    [Theory]
    [InlineData("await page.WaitForFunctionAsync(\"() => document.readyState === 'complete'\");")]
    [InlineData("await page.WaitForFunctionAsync(\"e => window.__portapapelesE2E === e\", x);")]
    [InlineData("await page.EvaluateAsync<string>(\"navigator.clipboard.readText().then(t => t)\");")]
    [InlineData("await pagina.WaitForFunctionAsync(\"\"\"\n    ([e]) => {\n        navigator.clipboard.readText().then(t => { window.__x = t; });\n        return window.__x === e;\n    }\n    \"\"\", x);")]
    public void Un_predicado_sincrono_o_otra_llamada_no_se_detectan(string fuente)
    {
        Lineas(fuente).Should().BeEmpty();
    }
}
