using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using static CaeManager.Architecture.Tests.WorkflowsDeCi;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Ningún job que pueda ir al runner propio (<c>runs-on</c> con
/// <c>vars.RUNNER_LIGERO</c> o <c>vars.RUNNER_PESADO</c>) tiene
/// <c>environment:</c>, un secreto distinto del <c>GITHUB_TOKEN</c>, un permiso
/// <c>write</c> (suyo o heredado del workflow) ni vive en un workflow
/// <c>pull_request_target</c>.
///
/// <para>
/// <b>Por qué.</b> El runner propio de la ROG es persistente (no
/// <c>--ephemeral</c>, sudo sin contraseña) y ejecuta código de PR: un job de PR
/// puede dejar plantado un <c>gh</c> falso en el PATH o un <c>~/.bashrc</c> que
/// lea el job siguiente. Un job con secretos o con un token que escribe tiene que
/// correr en un runner alojado y desechable. Un comentario junto al
/// <c>runs-on</c> no basta para sostenerlo; este test sí.
/// </para>
/// </summary>
public class RunnerPropioSinSecretosNiEscrituraTests
{
    private static readonly Regex Secreto = new(@"secrets\.([A-Za-z0-9_]+)", RegexOptions.Compiled);

    private static readonly Regex PermisoDeEscritura = new(@":\s*write(-all)?\b|permissions:\s*write-all", RegexOptions.Compiled);

    private static readonly Regex PullRequestTarget = new(@"\bpull_request_target\b", RegexOptions.Compiled);

    [Fact]
    public void Ningun_job_del_runner_propio_tiene_secretos_ni_escritura()
    {
        var revisados = 0;
        var fallos = new List<string>();

        foreach (var ruta in Rutas())
        {
            var (deRunnerPropio, encontrados) = FallosDe(Path.GetFileName(ruta), File.ReadAllLines(ruta));
            revisados += deRunnerPropio;
            fallos.AddRange(encontrados);
        }

        revisados.Should().BeGreaterThan(20, "hay decenas de jobs en RUNNER_LIGERO o RUNNER_PESADO; si no ve ninguno, el test no mira nada");
        fallos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("    environment: produccion", "environment")]
    [InlineData("    env:\n      CLAVE: ${{ secrets.VPS_SSH_KEY }}", "secreto VPS_SSH_KEY")]
    [InlineData("    permissions:\n      contents: read\n      pull-requests: write", "permiso de escritura")]
    [InlineData("    permissions: write-all", "permiso de escritura")]
    public void El_detector_ve_cada_motivo(string fragmento, string motivo)
    {
        var workflow = new List<string> { "on: pull_request", "jobs:", "  malo:", "    runs-on: ${{ fromJSON(vars.RUNNER_LIGERO || '\"ubuntu-latest\"') }}" };
        workflow.AddRange(fragmento.Split('\n'));
        workflow.Add("    steps:");
        workflow.Add("      - run: echo ${{ secrets.GITHUB_TOKEN }}");

        var (revisados, fallos) = FallosDe("prueba.yml", workflow);

        revisados.Should().Be(1);
        fallos.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Fact]
    public void El_detector_ve_la_escritura_heredada_del_workflow_y_pull_request_target()
    {
        var heredada = new[]
        {
            "on: schedule", "permissions:", "  issues: write", "jobs:", "  malo:",
            "    runs-on: ${{ fromJSON(vars.RUNNER_PESADO || '\"ubuntu-latest\"') }}", "    steps:", "      - run: true",
        };
        FallosDe("a.yml", heredada).Fallos.Should().ContainSingle().Which.Should().Contain("permiso de escritura");

        var propia = heredada.ToList();
        propia.Insert(6, "    permissions:");
        propia.Insert(7, "      contents: read");
        FallosDe("b.yml", propia).Fallos.Should().BeEmpty("los permisos del job sustituyen a los del workflow");

        var prt = new[] { "on:", "  pull_request_target:", "jobs:", "  malo:", "    runs-on: ${{ fromJSON(vars.RUNNER_LIGERO || '\"ubuntu-latest\"') }}" };
        FallosDe("c.yml", prt).Fallos.Should().ContainSingle().Which.Should().Contain("pull_request_target");

        var alojado = new[] { "on: pull_request_target", "jobs:", "  bueno:", "    runs-on: ubuntu-latest", "    environment: produccion" };
        FallosDe("d.yml", alojado).Revisados.Should().Be(0);
    }

    private static (int Revisados, List<string> Fallos) FallosDe(string nombre, IReadOnlyList<string> lineas)
    {
        var utiles = lineas.Where(l => !EsComentario(l)).ToList();
        var antesDeJobs = utiles.TakeWhile(l => l.TrimEnd() != "jobs:").ToList();
        var escrituraDelWorkflow = Bloque(antesDeJobs, "permissions", 0).Any(l => PermisoDeEscritura.IsMatch(l));
        var esPullRequestTarget = Bloque(antesDeJobs, "on", 0).Any(l => PullRequestTarget.IsMatch(l))
            || antesDeJobs.Any(l => l.StartsWith("\"on\":", StringComparison.Ordinal) && PullRequestTarget.IsMatch(l));

        var revisados = 0;
        var fallos = new List<string>();
        foreach (var job in JobsDe(utiles))
        {
            var runsOn = Bloque(job.Lineas, "runs-on", 4);
            if (!runsOn.Any(l => l.Contains("vars.RUNNER_", StringComparison.Ordinal)))
                continue;

            revisados++;
            var motivos = new List<string>();
            if (Bloque(job.Lineas, "environment", 4).Count > 0)
                motivos.Add("environment");

            foreach (var secreto in job.Lineas.SelectMany(l => Secreto.Matches(l)).Select(m => m.Groups[1].Value)
                         .Where(s => s != "GITHUB_TOKEN").Distinct())
                motivos.Add($"secreto {secreto}");

            var permisos = Bloque(job.Lineas, "permissions", 4);
            if (permisos.Count > 0 ? permisos.Any(l => PermisoDeEscritura.IsMatch(l)) : escrituraDelWorkflow)
                motivos.Add("permiso de escritura");

            if (esPullRequestTarget)
                motivos.Add("pull_request_target");

            if (motivos.Count > 0)
                fallos.Add($"{nombre} · {job.Nombre}: va al runner propio con {string.Join(", ", motivos)}");
        }

        return (revisados, fallos);
    }
}
