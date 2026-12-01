using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using static CaeManager.Architecture.Tests.WorkflowsDeCi;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Separa los jobs que pueden ir al runner propio de los que manejan secretos o
/// escriben, en las dos direcciones:
/// <list type="bullet">
/// <item>Un job que puede ir al runner propio (todo <c>runs-on</c> que no sea una
/// etiqueta alojada literal: <c>vars.RUNNER_*</c>, <c>self-hosted</c>, una matriz…)
/// no tiene <c>environment:</c>, ni secretos distintos del <c>GITHUB_TOKEN</c>
/// (suyos o del <c>env:</c> del workflow), ni permisos <c>write</c>, ni permisos
/// implícitos (sin bloque <c>permissions</c> el token toma el valor por defecto del
/// repositorio), ni vive en un workflow <c>pull_request_target</c>.</item>
/// <item>Un job alojado con secretos o escritura no restaura la caché de Actions,
/// porque la del ámbito de main también la escriben jobs del runner propio.</item>
/// </list>
///
/// <para>
/// <b>Por qué.</b> El runner propio de la ROG es persistente (no
/// <c>--ephemeral</c>, sudo sin contraseña) y ejecuta código de PR: un job de PR
/// puede dejar plantado un <c>gh</c> falso en el PATH, un <c>~/.bashrc</c> o un
/// binario envenenado en la caché, y lo usaría el job siguiente. Un comentario
/// junto al <c>runs-on</c> no basta para sostenerlo; este test sí.
/// </para>
/// </summary>
public class RunnerPropioSinSecretosNiEscrituraTests
{
    private static readonly Regex Secreto = new(
        @"secrets\.(?<nombre>[A-Za-z0-9_]+)|(?<nombre>secrets\[)|(?<nombre>toJSON\(\s*secrets\s*\))|(?<nombre>secrets:\s*inherit)",
        RegexOptions.Compiled);

    private static readonly Regex PermisoDeEscritura = new(@":\s*[""']?write(-all)?[""']?\s*(#.*)?$", RegexOptions.Compiled);

    private static readonly Regex PullRequestTarget = new(@"\bpull_request_target\b", RegexOptions.Compiled);

    private static readonly Regex EtiquetaAlojada = new(@"^(ubuntu|windows|macos)-[A-Za-z0-9.-]+$", RegexOptions.Compiled);

    private static readonly Regex UsaCache = new(
        @"uses:\s*actions/cache\b|^\s*cache:\s*(?!false\b)\S|cache-from:|cache-to:", RegexOptions.Compiled);

    [Fact]
    public void Ningun_job_del_runner_propio_tiene_secretos_ni_escritura_y_ningun_job_sensible_alojado_usa_cache()
    {
        var revisados = 0;
        var sensiblesAlojados = 0;
        var fallos = new List<string>();

        foreach (var ruta in Rutas())
        {
            var resultado = FallosDe(Path.GetFileName(ruta), File.ReadAllLines(ruta));
            revisados += resultado.Revisados;
            sensiblesAlojados += resultado.SensiblesAlojados;
            fallos.AddRange(resultado.Fallos);
        }

        revisados.Should().BeGreaterThan(20, "hay decenas de jobs en RUNNER_LIGERO o RUNNER_PESADO; si no ve ninguno, el test no mira nada");
        sensiblesAlojados.Should().BeGreaterThan(10, "deploy, integraciones-con-clave, vigilancias… son jobs alojados con secretos o escritura");
        fallos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("    environment: produccion", "environment")]
    [InlineData("    env:\n      CLAVE: ${{ secrets.VPS_SSH_KEY }}", "secreto VPS_SSH_KEY")]
    [InlineData("    env:\n      TODO: ${{ toJSON(secrets) }}", "secreto toJSON(secrets)")]
    [InlineData("    env:\n      CLAVE: ${{ secrets['X'] }}", "secreto secrets[")]
    [InlineData("    permissions:\n      contents: read\n      pull-requests: write", "permiso de escritura")]
    [InlineData("    permissions:\n      contents: \"write\"", "permiso de escritura")]
    [InlineData("    permissions: write-all", "permiso de escritura")]
    public void El_detector_ve_cada_motivo(string fragmento, string motivo)
    {
        var workflow = new List<string> { "on: pull_request", "jobs:", "  malo:", "    runs-on: ${{ fromJSON(vars.RUNNER_LIGERO || '\"ubuntu-latest\"') }}" };
        workflow.AddRange(fragmento.Split('\n'));
        if (!fragmento.Contains("permissions", StringComparison.Ordinal))
            workflow.Add("    permissions: {}");
        workflow.Add("    steps:");
        workflow.Add("      - run: echo ${{ secrets.GITHUB_TOKEN }}");

        var resultado = FallosDe("prueba.yml", workflow);

        resultado.Revisados.Should().Be(1);
        resultado.Fallos.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Theory]
    [InlineData("    runs-on: [self-hosted, linux, rog-pesado]")]
    [InlineData("    runs-on: self-hosted")]
    [InlineData("    runs-on: ${{ matrix.so }}")]
    [InlineData("    runs-on:\n      - self-hosted\n      - linux")]
    public void El_detector_trata_como_runner_propio_todo_lo_que_no_es_una_etiqueta_alojada(string runsOn)
    {
        var workflow = new List<string> { "on: schedule", "jobs:", "  malo:  # con comentario" };
        workflow.AddRange(runsOn.Split('\n'));
        workflow.Add("    environment: produccion");
        workflow.Add("    permissions: {}");

        FallosDe("e.yml", workflow).Fallos.Should().ContainSingle().Which.Should().Contain("environment");
    }

    [Fact]
    public void El_detector_ve_los_motivos_del_workflow_y_los_permisos_implicitos()
    {
        var runner = "    runs-on: ${{ fromJSON(vars.RUNNER_PESADO || '\"ubuntu-latest\"') }}";

        var heredada = new[] { "on: schedule", "permissions:", "  issues: write", "jobs:", "  malo:", runner, "    steps:", "      - run: true" };
        FallosDe("a.yml", heredada).Fallos.Should().ContainSingle().Which.Should().Contain("permiso de escritura");

        var propia = heredada.ToList();
        propia.Insert(6, "    permissions:");
        propia.Insert(7, "      contents: read");
        FallosDe("b.yml", propia).Fallos.Should().BeEmpty("los permisos del job sustituyen a los del workflow");

        var prt = new[] { "'on':", "  pull_request_target:", "jobs:", "  malo:", runner, "    permissions: {}" };
        FallosDe("c.yml", prt).Fallos.Should().ContainSingle().Which.Should().Contain("pull_request_target");

        var envDelWorkflow = new[] { "on: push", "env:", "  CLAVE: ${{ secrets.VPS_SSH_KEY_STAGING }}", "permissions:", "  contents: read", "jobs: # comentario", "  malo:", runner };
        FallosDe("d.yml", envDelWorkflow).Fallos.Should().ContainSingle().Which.Should().Contain("secreto VPS_SSH_KEY_STAGING");

        var implicitos = new[] { "on: push", "jobs:", "  malo:", runner, "    steps:", "      - run: true" };
        FallosDe("e.yml", implicitos).Fallos.Should().ContainSingle().Which.Should().Contain("sin bloque permissions");
    }

    [Theory]
    [InlineData("      - uses: actions/cache/restore@abc")]
    [InlineData("      - uses: aquasecurity/setup-trivy@abc\n        with:\n          cache: true")]
    [InlineData("      - uses: actions/setup-node@abc\n        with:\n          cache: npm")]
    [InlineData("      - uses: docker/build-push-action@abc\n        with:\n          cache-from: type=gha")]
    public void El_detector_ve_la_cache_en_un_job_alojado_con_secretos(string paso)
    {
        var workflow = new List<string> { "on: push", "jobs:", "  sensible:", "    runs-on: ubuntu-latest", "    environment: produccion", "    steps:" };
        workflow.AddRange(paso.Split('\n'));

        var resultado = FallosDe("f.yml", workflow);
        resultado.SensiblesAlojados.Should().Be(1);
        resultado.Fallos.Should().ContainSingle().Which.Should().Contain("caché");

        var sinCache = workflow.Take(6).Concat(["      - uses: aquasecurity/setup-trivy@abc", "        with:", "          cache: false"]).ToList();
        FallosDe("g.yml", sinCache).Fallos.Should().BeEmpty();
    }

    private sealed record Resultado(int Revisados, int SensiblesAlojados, List<string> Fallos);

    private static Resultado FallosDe(string nombre, IReadOnlyList<string> lineas)
    {
        var utiles = lineas.Where(l => !EsComentario(l)).ToList();
        var antesDeJobs = utiles.TakeWhile(l => !EsInicioDeJobs(l)).ToList();
        var permisosDelWorkflow = Bloque(antesDeJobs, "permissions", 0);
        var esPullRequestTarget = new[] { "on", "'on'", "\"on\"" }
            .Any(clave => Bloque(antesDeJobs, clave, 0).Any(l => PullRequestTarget.IsMatch(l)));
        var secretosDelWorkflow = SecretosDe(Bloque(antesDeJobs, "env", 0));

        var revisados = 0;
        var sensiblesAlojados = 0;
        var fallos = new List<string>();
        foreach (var job in JobsDe(utiles))
        {
            var motivos = new List<string>();
            if (Bloque(job.Lineas, "environment", 4).Count > 0)
                motivos.Add("environment");

            motivos.AddRange(secretosDelWorkflow.Concat(SecretosDe(job.Lineas)).Distinct().Select(s => $"secreto {s}"));

            var permisos = Bloque(job.Lineas, "permissions", 4);
            if (permisos.Count == 0)
                permisos = permisosDelWorkflow;
            var permisosImplicitos = permisos.Count == 0;
            if (permisos.Any(l => PermisoDeEscritura.IsMatch(l)))
                motivos.Add("permiso de escritura");

            if (esPullRequestTarget)
                motivos.Add("pull_request_target");

            if (PuedeIrAlRunnerPropio(Bloque(job.Lineas, "runs-on", 4)))
            {
                revisados++;
                if (permisosImplicitos)
                    motivos.Add("sin bloque permissions (el token toma el valor por defecto del repositorio)");
                if (motivos.Count > 0)
                    fallos.Add($"{nombre} · {job.Nombre}: puede ir al runner propio con {string.Join(", ", motivos)}");
            }
            else if (motivos.Count > 0)
            {
                sensiblesAlojados++;
                var cache = job.Lineas.FirstOrDefault(l => UsaCache.IsMatch(l));
                if (cache is not null)
                    fallos.Add($"{nombre} · {job.Nombre}: job alojado con {string.Join(", ", motivos)} que usa la caché de Actions («{cache.Trim()}»)");
            }
        }

        return new Resultado(revisados, sensiblesAlojados, fallos);
    }

    private static IEnumerable<string> SecretosDe(IEnumerable<string> lineas) =>
        lineas.SelectMany(l => Secreto.Matches(l)).Select(m => m.Groups["nombre"].Value).Where(s => s != "GITHUB_TOKEN");

    /// <summary>
    /// Alojado solo si todas las etiquetas son literales del tipo ubuntu-24.04 o
    /// ubuntu-latest; cualquier expresión, matriz o etiqueta propia cuenta como
    /// runner propio.
    /// </summary>
    private static bool PuedeIrAlRunnerPropio(List<string> runsOn)
    {
        if (runsOn.Count == 0)
            return true;

        var valor = runsOn[0].Split(':', 2)[1];
        var etiquetas = runsOn.Skip(1).Select(l => l.Trim().TrimStart('-')).Prepend(valor)
            .SelectMany(v => v.Split('#')[0].Trim().Trim('[', ']').Split(','))
            .Select(v => v.Trim().Trim('"', '\''))
            .Where(v => v.Length > 0)
            .ToList();

        return etiquetas.Count == 0 || etiquetas.Any(e => !EtiquetaAlojada.IsMatch(e));
    }
}
