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
/// <item>Un job sensible (de deploy.yml, o con environment, secretos, escritura o
/// <c>pull_request_target</c>) no consume la caché de Actions, ni explícita ni la
/// de una acción: solo usa acciones de una lista cerrada, con su caché apagada de
/// forma explícita, porque la del
/// ámbito de main la puede escribir cualquier job del runner propio. Se cierra
/// por el consumidor, sin enumerar productores (Chris, 2026-12-01).</item>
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
    /// <summary>El contexto <c>secrets</c> de Actions no distingue mayúsculas.</summary>
    private static readonly Regex Secreto = new(
        @"secrets\.(?<nombre>[A-Za-z0-9_]+)|(?<nombre>secrets\[)|(?<nombre>toJSON\(\s*secrets\s*\))|(?<nombre>secrets:\s*inherit)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Bloque (<c>contents: write</c>) o flujo (<c>{ contents: write }</c>).</summary>
    private static readonly Regex PermisoDeEscritura = new(@":\s*[""']?write(-all)?[""']?\s*([,}]|#|$)", RegexOptions.Compiled);

    private static readonly Regex PullRequestTarget = new(@"\bpull_request_target\b", RegexOptions.Compiled);

    /// <summary>Solo las etiquetas de los runners alojados de GitHub; <c>ubuntu-rog</c> sería un runner propio.</summary>
    private static readonly Regex EtiquetaAlojada = new(
        @"^(ubuntu-(latest|\d{2}\.\d{2})(-arm)?|windows-(latest|\d{4})(-arm)?|macos-(latest|\d{2})(-large|-xlarge)?)$",
        RegexOptions.Compiled);

    /// <summary>
    /// Caché declarada a mano: actions/cache*, una clave <c>cache</c> (en bloque, en
    /// flujo o entre comillas) distinta de false, o cache-from/cache-to.
    /// </summary>
    private static readonly Regex UsaCacheExplicita = new(
        @"uses:\s*[""']?actions/cache\b|^\s*-?\s*[""']?cache[""']?\s*:\s*(?!false\s*(#.*)?$)\S|[{,]\s*[""']?cache[""']?\s*:\s*(?!false\b)|cache-from|cache-to",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AccionDelPaso = new(@"uses:\s*[""']?(?<accion>[^@\s""']+)", RegexOptions.Compiled);

    /// <summary>
    /// Lista CERRADA de acciones que un job sensible puede usar, cada una con las
    /// líneas que apagan su caché de Actions cuando la tiene (aunque hoy venga
    /// apagada por defecto: setup-node y setup-go la encendieron en una versión
    /// mayor, y Dependabot sube versiones solo). Una acción que no esté aquí deja
    /// el test en rojo: antes de añadirla hay que mirar si restaura caché.
    /// </summary>
    private static readonly Dictionary<string, string[]> AccionesPermitidasEnJobsSensibles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["actions/checkout"] = [],
        ["actions/upload-artifact"] = [],
        ["actions/download-artifact"] = [],
        ["actions/github-script"] = [],
        ["grafana/setup-k6-action"] = [],
        ["github/codeql-action/analyze"] = [],
        ["github/codeql-action/init"] = ["dependency-caching: false", "trap-caching: false"],
        ["actions/setup-dotnet"] = ["cache: false"],
        ["actions/setup-node"] = ["package-manager-cache: false"],
        ["actions/setup-go"] = ["cache: false"],
        ["aquasecurity/setup-trivy"] = ["cache: false"],
        ["aquasecurity/trivy-action"] = ["cache: false"],
    };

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
    [InlineData("    permissions: { contents: write }", "permiso de escritura")]
    [InlineData("    permissions: {issues: write, contents: read}", "permiso de escritura")]
    [InlineData("    env:\n      CLAVE: ${{ SECRETS.VPS_SSH_KEY }}", "secreto VPS_SSH_KEY")]
    [InlineData("    env:\n      CLAVE: ${{ Secrets['X'] }}", "secreto Secrets[")]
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
    [InlineData("    runs-on: ubuntu-rog")]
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

    [Theory]
    [InlineData("aquasecurity/trivy-action", "cache: false")]
    [InlineData("actions/setup-node", "package-manager-cache: false")]
    [InlineData("actions/setup-go", "cache: false")]
    public void El_detector_ve_la_cache_implicita_en_un_job_de_deploy_sin_secretos(string accion, string apagado)
    {
        List<string> Workflow(params string[] with)
        {
            var lineas = new List<string> { "on: workflow_run", "jobs:", "  escanear-imagen:", "    runs-on: ubuntu-latest", "    permissions:", "      contents: read", "    steps:", "      - run: true", $"      - uses: {accion}@abc" };
            if (with.Length > 0)
                lineas.Add("        with:");
            lineas.AddRange(with.Select(w => "          " + w));
            lineas.Add("      - run: echo fin");
            return lineas;
        }

        var resultado = FallosDe("deploy.yml", Workflow("image-ref: x"));
        resultado.SensiblesAlojados.Should().Be(1, "todo job de deploy.yml es sensible");
        resultado.Fallos.Should().ContainSingle().Which.Should().Contain($"{accion} sin «{apagado}»");

        FallosDe("deploy.yml", Workflow()).Fallos.Should().ContainSingle();
        FallosDe("otro.yml", Workflow("image-ref: x")).Fallos.Should().BeEmpty("fuera de deploy.yml, sin secretos ni escritura, el job no es sensible");
        FallosDe("deploy.yml", Workflow("image-ref: x", apagado + "  # comentario")).Fallos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("      - uses: docker/login-action@abc", "no está en la lista de acciones permitidas")]
    [InlineData("      - uses: ./.github/actions/apt-acotado", "no está en la lista de acciones permitidas")]
    [InlineData("      - uses: \"actions/cache/restore@abc\"", "actions/cache")]
    [InlineData("      - uses: Actions/Cache@abc", "Actions/Cache")]
    [InlineData("      - uses: aquasecurity/setup-trivy@abc\n        with: { cache: true }", "cache: true")]
    [InlineData("      - uses: aquasecurity/setup-trivy@abc\n        with:\n          \"cache\": true", "\"cache\": true")]
    [InlineData("      - uses: 'aquasecurity/trivy-action@abc'", "aquasecurity/trivy-action sin «cache: false»")]
    [InlineData("      - uses: actions/setup-dotnet@abc\n        with:\n          global-json-file: global.json", "actions/setup-dotnet sin «cache: false»")]
    [InlineData("      - uses: github/codeql-action/init@abc\n        with:\n          dependency-caching: false", "github/codeql-action/init sin «trap-caching: false»")]
    [InlineData("    - uses: actions/checkout@abc", "pasos que el detector no reconoce")]
    [InlineData("      - uses: actions/checkout@abc\n        uses: actions/setup-dotnet@abc", "varios uses:")]
    [InlineData("        - uses: actions/checkout@abc\n        - uses: actions/setup-dotnet@abc", "actions/setup-dotnet sin «cache: false»")]
    public void El_detector_cierra_la_cache_en_jobs_sensibles_con_una_lista_cerrada(string paso, string motivo)
    {
        var workflow = new List<string> { "on: push", "jobs:", "  sensible:", "    runs-on: ubuntu-latest", "    environment: produccion", "    steps:" };
        workflow.AddRange(paso.Split('\n'));

        var resultado = FallosDe("i.yml", workflow);
        resultado.Fallos.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Fact]
    public void El_detector_avisa_de_un_workflow_cuyos_jobs_no_reconoce()
    {
        var conCuatro = new[] { "on: push", "jobs:", "    malo:", "      runs-on: self-hosted", "      environment: produccion" };
        FallosDe("h.yml", conCuatro).Fallos.Should().ContainSingle().Which.Should().Contain("no se reconoce ningún job");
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
        var jobs = JobsDe(utiles).ToList();
        if (jobs.Count == 0 && utiles.Any(EsInicioDeJobs))
            fallos.Add($"{nombre}: tiene «jobs:» pero no se reconoce ningún job (¿sangría distinta de dos espacios o id entre comillas?)");

        foreach (var job in jobs)
        {
            var motivos = new List<string>();
            if (nombre.Equals("deploy.yml", StringComparison.OrdinalIgnoreCase))
                motivos.Add("job de deploy.yml");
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
                foreach (var uso in UsosDeCache(job.Lineas))
                    fallos.Add($"{nombre} · {job.Nombre}: job sensible ({string.Join(", ", motivos)}) que consume la caché de Actions ({uso})");
            }
        }

        return new Resultado(revisados, sensiblesAlojados, fallos);
    }

    /// <summary>
    /// Usos de la caché de Actions en un job: explícitos en cualquier línea, o
    /// implícitos de una acción de <see cref="CacheImplicita"/> cuyo paso no la apaga.
    /// </summary>
    private static IEnumerable<string> UsosDeCache(List<string> lineasDelJob)
    {
        var steps = Bloque(lineasDelJob, "steps", 4);
        var inicio = steps.Count == 0 ? lineasDelJob.Count : lineasDelJob.FindIndex(l => l.StartsWith("    steps:", StringComparison.Ordinal));
        var fueraDeSteps = lineasDelJob.Take(inicio).Concat(lineasDelJob.Skip(inicio + steps.Count));
        foreach (var linea in fueraDeSteps.Where(l => UsaCacheExplicita.IsMatch(l)))
            yield return $"«{linea.Trim()}»";

        var pasos = PasosDe(steps).ToList();
        if (pasos.Count == 0 && lineasDelJob.Any(l => l.TrimStart().StartsWith("steps:", StringComparison.Ordinal)))
            yield return "pasos que el detector no reconoce (¿sangría distinta?)";

        foreach (var paso in pasos)
        {
            var explicita = paso.FirstOrDefault(l => UsaCacheExplicita.IsMatch(l));
            if (explicita is not null)
            {
                yield return $"«{explicita.Trim()}»";
                continue;
            }

            var usos = paso.Select(l => AccionDelPaso.Match(l)).Where(m => m.Success).Select(m => m.Groups["accion"].Value).ToList();
            if (usos.Count > 1)
            {
                yield return "un paso con varios uses: (¿pasos a otra sangría?)";
                continue;
            }

            if (usos.Count == 0)
                continue;

            var accion = usos[0];
            if (!AccionesPermitidasEnJobsSensibles.TryGetValue(accion, out var apagados))
            {
                yield return $"{accion}, que no está en la lista de acciones permitidas en jobs sensibles";
                continue;
            }

            foreach (var apagado in apagados.Where(a => !paso.Any(l => l.Split('#')[0].Trim() == a)))
                yield return $"{accion} sin «{apagado}»";
        }
    }

    /// <summary>
    /// Pasos de un bloque <c>steps:</c>, cada uno con sus líneas. La sangría de los
    /// pasos es la del primer «- » del bloque.
    /// </summary>
    private static IEnumerable<List<string>> PasosDe(List<string> steps)
    {
        var sangriaDePaso = steps.Skip(1).Where(l => l.TrimStart().StartsWith('-')).Select(Sangria).DefaultIfEmpty(-1).First();
        var paso = new List<string>();
        foreach (var linea in steps.Skip(1))
        {
            if (Sangria(linea) == sangriaDePaso && linea.TrimStart().StartsWith('-') && paso.Count > 0)
            {
                yield return paso;
                paso = [];
            }

            if (sangriaDePaso >= 0)
                paso.Add(linea);
        }

        if (paso.Count > 0)
            yield return paso;
    }

    private static IEnumerable<string> SecretosDe(IEnumerable<string> lineas) =>
        lineas.SelectMany(l => Secreto.Matches(l)).Select(m => m.Groups["nombre"].Value)
            .Where(s => !s.Equals("GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase));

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
