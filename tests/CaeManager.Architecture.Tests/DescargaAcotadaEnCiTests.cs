using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Los jobs que descargan la compilación compartida lo hacen con límite de tiempo y un solo reintento, y el segundo
/// fallo pone el job en rojo. El 2026-12-20 una descarga atascada 44 minutos agotó el techo de un bloque de E2E y
/// dejó en rojo la CI de main. Lee el texto de <c>ci.yml</c>; no ejecuta el workflow.
/// </summary>
public class DescargaAcotadaEnCiTests
{
    private const string Artefacto = "name: ${{ needs.compilacion-compartida.outputs.artefacto }}";
    private const string Accion = "uses: actions/download-artifact@";

    private static readonly Regex InicioDePaso = new(@"^\s*- [a-z-]+:", RegexOptions.Compiled);

    private static readonly Regex EsperaALaCompilacion =
        new(@"^(needs:.*\bcompilacion-compartida\b|- compilacion-compartida$)", RegexOptions.Compiled);

    [Fact]
    public void Cada_descarga_de_la_compilacion_compartida_tiene_limite_y_un_reintento_que_puede_fallar()
    {
        var pasos = Pasos();
        var extracciones = Enumerable.Range(0, pasos.Count)
            .Where(i => pasos[i].Contains("run: tar -xf compilacion-compartida.tar")).ToList();

        extracciones.Should().HaveCount(3, "la usan integración, E2E y k6; un consumidor nuevo se añade aquí");
        pasos.SelectMany(p => p).Count(l => l == Artefacto).Should().Be(extracciones.Count * 2,
            "nadie pide ese artefacto fuera de los dos intentos que preceden a su extracción");
        // Detecta también al que declare ese needs y la descargue de otra forma (pattern, sin name). No ve al que dependa
        // de ella a través de otro job.
        File.ReadAllLines(RutaDelWorkflow()).Select(l => l.Trim())
            .Count(l => EsperaALaCompilacion.IsMatch(l)).Should().Be(extracciones.Count,
                "solo esos jobs dependen de la compilación compartida; otro tiene que acotar también su descarga");

        foreach (var i in extracciones)
        {
            pasos[i].Should().Equal(
                ["- name: Extraer compilación compartida", "run: tar -xf compilacion-compartida.tar"],
                "un «if» con always() extraería tras dos descargas fallidas, y «continue-on-error» toleraría una extracción rota");
            SinVersion(pasos[i - 2]).Should().Equal(
            [
                "- name: Descargar compilación compartida",
                "id: descargar-compilacion",
                "timeout-minutes: 5",
                "continue-on-error: true",
                Accion,
                "with:",
                Artefacto,
            ]);
            // Sin continue-on-error: es lo que pone el job en rojo si falla también el segundo intento.
            SinVersion(pasos[i - 1]).Should().Equal(
            [
                "- name: Descargar compilación compartida (segundo intento)",
                "if: steps.descargar-compilacion.outcome != 'success'",
                "timeout-minutes: 5",
                Accion,
                "with:",
                Artefacto,
            ]);
        }
    }

    /// <summary>La versión de la acción la mueve Dependabot: aquí solo importa cuál es.</summary>
    private static IEnumerable<string> SinVersion(IEnumerable<string> paso) =>
        paso.Select(l => l.StartsWith(Accion, StringComparison.Ordinal) ? Accion : l);

    private static List<List<string>> Pasos()
    {
        var pasos = new List<List<string>>();
        foreach (var linea in File.ReadAllLines(RutaDelWorkflow()))
        {
            var texto = linea.Trim();
            if (texto.Length == 0 || texto.StartsWith('#'))
                continue;
            if (InicioDePaso.IsMatch(linea))
                pasos.Add([]);
            if (pasos.Count > 0)
                pasos[^1].Add(texto);
        }

        return pasos;
    }

    private static string RutaDelWorkflow() =>
        Path.Combine(RaizDelRepositorio(), ".github", "workflows", "ci.yml");

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory + ".");
    }
}