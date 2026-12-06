using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El workflow de despliegue solo despliega la punta vigente de <c>main</c>, también por la vía
/// manual (<c>workflow_dispatch</c>) y también al reejecutar un run antiguo.
///
/// <para>
/// <b>Por qué.</b> Hasta el 2026-12-06 el paso «Comprobar que el SHA sigue siendo la punta de main»
/// llevaba <c>if: github.event_name == 'workflow_run'</c>. Un rerun de un <c>workflow_dispatch</c>
/// antiguo conserva su <c>github.sha</c> (la punta de main cuando se lanzó), firma con identidad
/// <c>deploy.yml@refs/heads/main</c> y el VPS lo aceptaría: volvía a desplegar código viejo sin
/// pasar por ninguna comprobación. Ver «Rechazo de runs obsoletos» en la cabecera de deploy.yml.
/// </para>
///
/// <para>
/// Lee el texto de deploy.yml; no ejecuta el workflow.
/// </para>
/// </summary>
public class DespliegueSoloDeLaPuntaDeMainTests
{
    private const string PasoDeLaPunta = "- name: Comprobar que el SHA sigue siendo la punta de main";

    private static readonly Regex InicioDeJob = new(@"^  [A-Za-z0-9_-]+:\s*$", RegexOptions.Compiled);
    private static readonly Regex InicioDePasoDelJob = new(@"^      - ", RegexOptions.Compiled);

    /// <summary>
    /// Pasos que pueden correr antes de la comprobación: no construyen, no firman, no leen claves.
    /// </summary>
    private static readonly string[] PasosPreviosPermitidos =
    [
        "- name: Break-glass — validar confirmación manual",
    ];

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    public void La_comprobacion_de_la_punta_de_main_corre_con_cualquier_disparador(string nombreDelJob)
    {
        var paso = PasoDeLaPuntaEn(nombreDelJob);

        paso.Should().NotContain(l => l.StartsWith("if:", StringComparison.Ordinal),
            "sin `if:`, el paso corre con `workflow_run` y con `workflow_dispatch`; con " +
            "`if: github.event_name == 'workflow_run'` un rerun de un despliegue manual antiguo " +
            "volvería a desplegar su SHA viejo");
        paso.Should().NotContain(l => l.StartsWith("continue-on-error:", StringComparison.Ordinal),
            "un fallo de la comprobación tiene que parar el job");
    }

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    public void La_comprobacion_lee_la_punta_de_main_al_ejecutar_y_falla_si_no_coincide(string nombreDelJob)
    {
        var guion = PasoDeLaPuntaEn(nombreDelJob).SkipWhile(l => l != "run: |").Skip(1).ToList();

        guion.Should().Contain("set -euo pipefail");
        guion.Should().Contain(
            "PUNTA_ACTUAL=\"$(git ls-remote \"https://github.com/${GITHUB_REPOSITORY}.git\" refs/heads/main | cut -f1)\"",
            "la punta se lee del remoto en el momento de ejecutar el paso, no del evento");
        guion.Should().Contain("if [ \"$PUNTA_ACTUAL\" != \"$SHA_DESPLEGADO\" ]; then",
            "se compara con el SHA que de verdad se despliega");
        guion.Should().Contain("exit 1");
    }

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    public void La_comprobacion_va_antes_de_construir_firmar_o_leer_claves(string nombreDelJob)
    {
        var pasos = NombresDePasos(LineasDelJob(nombreDelJob));
        var indice = pasos.IndexOf(PasoDeLaPunta);
        indice.Should().BeGreaterThan(-1, $"el job «{nombreDelJob}» tiene que comprobar la punta de main");

        // NotContain y no OnlyContain: en «staging» la comprobación es el primer paso y la lista previa queda vacía.
        pasos.Take(indice).Should().NotContain(p => !PasosPreviosPermitidos.Contains(p),
            "antes de la comprobación no puede correr nada que construya, firme o use una clave");
    }

    [Fact]
    public void La_via_manual_despliega_el_sha_del_run_que_la_comprobacion_valida()
    {
        var lineas = File.ReadAllLines(RutaDelWorkflow());

        lineas.Where(l => l.TrimStart().StartsWith("SHA_DESPLEGADO:", StringComparison.Ordinal))
            .Should().ContainSingle()
            .Which.Trim().Should().Be(
                "SHA_DESPLEGADO: ${{ github.event_name == 'workflow_run' && github.event.workflow_run.head_sha || github.sha }}",
                "la comprobación de la punta valida SHA_DESPLEGADO; si se desplegara otra cosa, no protegería nada");
    }

    private static List<string> PasoDeLaPuntaEn(string nombreDelJob)
    {
        var job = LineasDelJob(nombreDelJob);
        var indices = Enumerable.Range(0, job.Length).Where(i => job[i].Trim() == PasoDeLaPunta).ToList();
        indices.Should().ContainSingle($"el job «{nombreDelJob}» comprueba la punta de main una sola vez");

        var fin = Array.FindIndex(job, indices[0] + 1, InicioDePasoDelJob.IsMatch);
        return job[indices[0]..(fin < 0 ? job.Length : fin)]
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();
    }

    private static List<string> NombresDePasos(string[] job) =>
        job.Where(l => InicioDePasoDelJob.IsMatch(l)).Select(l => l.Trim()).ToList();

    private static string[] LineasDelJob(string nombreDelJob)
    {
        var lineas = File.ReadAllLines(RutaDelWorkflow());
        var inicios = Enumerable.Range(0, lineas.Length).Where(i => lineas[i] == $"  {nombreDelJob}:").ToList();
        inicios.Should().ContainSingle($"el test tiene que encontrar una sola vez el job «{nombreDelJob}»");

        var fin = Array.FindIndex(lineas, inicios[0] + 1, InicioDeJob.IsMatch);
        return lineas[(inicios[0] + 1)..(fin < 0 ? lineas.Length : fin)];
    }

    private static string RutaDelWorkflow() =>
        Path.Combine(RaizDelRepositorio(), ".github", "workflows", "deploy.yml");

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio, no solo los ensamblados compilados.");

        return actual.FullName;
    }
}
