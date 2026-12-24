using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El workflow de despliegue exige la punta vigente de <c>main</c> por la vía manual
/// (<c>workflow_dispatch</c>) y al reejecutar un run o un CI antiguos, enteros o solo un job. La única
/// excepción (2026-12-24) es el primer intento de un run disparado por el primer intento del CI de ese
/// commit: que <c>main</c> haya avanzado no lo descarta, y que no se instale hacia atrás lo garantiza
/// <c>exigir_no_retroceder</c> en el VPS (deploy/ci-deploy-imagen.tests.sh).
///
/// <para>
/// <b>Por qué.</b> Hasta el 2026-12-06 el paso «Comprobar que el SHA sigue siendo la punta de main»
/// llevaba <c>if: github.event_name == 'workflow_run'</c>. Un rerun de un <c>workflow_dispatch</c>
/// antiguo conserva su <c>github.sha</c> (la punta de main cuando se lanzó), firma con identidad
/// <c>deploy.yml@refs/heads/main</c> y el VPS lo aceptaría: volvía a desplegar código viejo sin
/// pasar por ninguna comprobación. Y un rerun que solo reejecute <c>aprobacion-produccion</c> o
/// <c>produccion</c> no pasa por <c>imagen</c> ni por <c>staging</c>. Ver «Rechazo de runs obsoletos»
/// en la cabecera de deploy.yml.
/// </para>
///
/// <para>
/// Lee el texto de deploy.yml; no ejecuta el workflow. No hay analizador de YAML en este proyecto, así
/// que el test exige la forma en que hoy se escriben los pasos (<c>      - name: …</c>) y falla si
/// encuentra otra, en vez de leerla mal y pasar en falso. La parte de control de los guiones se compara
/// línea a línea con la esperada: cualquier cambio de flujo (una salida temprana, un <c>exit 1</c>
/// movido, una rama por disparador) la pone en rojo.
/// </para>
/// </summary>
public class DespliegueSoloDeLaPuntaDeMainTests
{
    private const string PasoDeLaPunta = "- name: Comprobar que el SHA sigue siendo la punta de main";
    private const string PasoDelRerun = "- name: En un rerun, comprobar que el SHA sigue siendo la punta de main";

    private const string LecturaDeLaPunta =
        "PUNTA_ACTUAL=\"$(git ls-remote \"https://github.com/${GITHUB_REPOSITORY}.git\" refs/heads/main | cut -f1)\"";

    private static readonly string[] ControlDeLaPunta =
    [
        "set -euo pipefail",
        LecturaDeLaPunta,
        "if [ \"$PUNTA_ACTUAL\" != \"$SHA_DESPLEGADO\" ]; then",
        "if [ \"$CI_EN_PRIMER_INTENTO\" = \"true\" ] && [ \"$GITHUB_RUN_ATTEMPT\" = \"1\" ]; then",
        "exit 0",
        "fi",
        "{",
        "} >> \"$GITHUB_STEP_SUMMARY\"",
        "exit 1",
        "fi",
    ];

    private static readonly string[] ControlDelRerun =
    [
        "set -euo pipefail",
        "if [ \"$GITHUB_RUN_ATTEMPT\" = \"1\" ]; then",
        "exit 0",
        "fi",
        LecturaDeLaPunta,
        "if [ \"$PUNTA_ACTUAL\" != \"$SHA_DESPLEGADO\" ]; then",
        "{",
        "} >> \"$GITHUB_STEP_SUMMARY\"",
        "exit 1",
        "fi",
    ];

    /// <summary>Pasos que pueden correr antes de la comprobación: no construyen, no firman, no leen claves.</summary>
    private static readonly string[] PasosPreviosPermitidos =
    [
        "- name: Break-glass — validar confirmación manual",
    ];

    private static readonly Regex InicioDeJob = new(@"^  [A-Za-z0-9_-]+:\s*$", RegexOptions.Compiled);
    private static readonly Regex InicioDePasoCanonico = new(@"^      - name: ", RegexOptions.Compiled);
    private static readonly Regex CualquierElementoDeLista = new(@"^\s{0,8}-(\s|$)", RegexOptions.Compiled);
    private static readonly Regex ClaveDeJob = new(@"^    [A-Za-z0-9_-]+:", RegexOptions.Compiled);
    private static readonly Regex FuncionDeEstado = new(@"\b(always|failure|cancelled|success)\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EchoDeUnaCadena = new(@"^echo ""([^""\\]|\\.)*""$", RegexOptions.Compiled);

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    [InlineData("aprobacion-produccion")]
    [InlineData("produccion")]
    public void Los_pasos_del_job_tienen_la_forma_que_el_test_sabe_leer(string nombreDelJob)
    {
        LineasDelJob(nombreDelJob)
            .Where(l => CualquierElementoDeLista.IsMatch(l))
            .Should().OnlyContain(l => InicioDePasoCanonico.IsMatch(l),
                "este test parte los pasos por «      - name: »; otra forma (un «-» solo en su línea, otra " +
                "sangría, un paso sin nombre) tiene que poner el test en rojo, no hacerle leer otro paso");
    }

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    public void La_comprobacion_de_la_punta_corre_con_cualquier_disparador_y_corta_el_job(string nombreDelJob)
    {
        ComprobarPaso(LineasDelJob(nombreDelJob), PasoDeLaPunta, ControlDeLaPunta, nombreDelJob);
    }

    [Theory]
    [InlineData("aprobacion-produccion")]
    [InlineData("produccion")]
    public void Un_rerun_de_un_job_de_produccion_tambien_exige_la_punta_de_main(string nombreDelJob)
    {
        var job = LineasDelJob(nombreDelJob);

        NombresDePasos(job).FirstOrDefault().Should().Be(PasoDelRerun,
            "en un rerun de solo este job no corren «imagen» ni «staging»: la comprobación va antes de " +
            "leer la clave SSH o tocar secretos");
        ComprobarPaso(job, PasoDelRerun, ControlDelRerun, nombreDelJob);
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

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    [InlineData("aprobacion-produccion")]
    [InlineData("produccion")]
    public void Ningun_paso_del_job_sigue_si_la_comprobacion_falla(string nombreDelJob)
    {
        CodigoDelJob(nombreDelJob).Should().NotContain(l => FuncionDeEstado.IsMatch(l)
                || l.Contains("continue-on-error", StringComparison.Ordinal)
                || l.Contains("GITHUB_ENV", StringComparison.Ordinal),
            "un paso con `if: always()` (o `failure()`, `cancelled()`, `success() || …`, `continue-on-error`) " +
            "seguiría hasta la clave SSH aunque la comprobación de la punta haya fallado, y escribir en " +
            "GITHUB_ENV podría cambiar SHA_DESPLEGADO después de comprobarlo");
    }

    [Theory]
    [InlineData("if: always()")]
    [InlineData("if: Always()")]
    [InlineData("if: ALWAYS()")]
    [InlineData("if: ${{ Always \t( ) }}")]
    public void La_guarda_detecta_always_con_distintas_mayusculas_y_espacios(string condicion)
    {
        FuncionDeEstado.IsMatch(condicion).Should().BeTrue();
    }

    /// <summary>
    /// La comprobación de los jobs de producción no hace nada en el primer intento porque <c>imagen</c> y
    /// <c>staging</c> ya decidieron en ese intento qué commit se puede desplegar. Eso solo es cierto si producción sigue colgando de
    /// <c>staging</c> por <c>needs:</c> y ningún <c>if:</c> de job hace de puente.
    /// </summary>
    [Theory]
    [InlineData("aprobacion-produccion", "needs: staging")]
    [InlineData("produccion", "needs: aprobacion-produccion")]
    public void Produccion_sigue_colgando_de_staging_en_el_primer_intento(string nombreDelJob, string needsEsperado)
    {
        var claves = LineasDelJob(nombreDelJob).Where(l => ClaveDeJob.IsMatch(l)).Select(l => l.Trim()).ToList();

        claves.Where(l => l.StartsWith("needs:", StringComparison.Ordinal)).Should().Equal([needsEsperado],
            "la exención del primer intento se apoya en que staging ya comprobó el commit");
        claves.Should().NotContain(l => l.StartsWith("if:", StringComparison.Ordinal),
            "un `if:` de job podría hacer correr este job aunque staging haya fallado");
    }

    [Theory]
    [InlineData("imagen")]
    [InlineData("staging")]
    [InlineData("aprobacion-produccion")]
    [InlineData("produccion")]
    public void El_job_solo_usa_el_sha_que_la_comprobacion_valida(string nombreDelJob)
    {
        CodigoDelJob(nombreDelJob).Should().NotContain(l => l.Contains("github.sha", StringComparison.Ordinal)
                || l.Contains("GITHUB_SHA", StringComparison.Ordinal)
                || l.Contains("head_sha", StringComparison.Ordinal)
                || l.Contains("SHA_DESPLEGADO:", StringComparison.Ordinal),
            "todo el job construye y despliega SHA_DESPLEGADO, el mismo que compara la comprobación de la punta; " +
            "otra fuente del SHA, o redefinirlo en el job, la dejaría sin proteger nada");
    }

    [Fact]
    public void La_via_manual_despliega_el_sha_del_run_que_la_comprobacion_valida()
    {
        File.ReadAllLines(RutaDelWorkflow())
            .Where(l => l.TrimStart().StartsWith("SHA_DESPLEGADO:", StringComparison.Ordinal))
            .Should().ContainSingle()
            .Which.Trim().Should().Be(
                "SHA_DESPLEGADO: ${{ github.event_name == 'workflow_run' && github.event.workflow_run.head_sha || github.sha }}",
                "bajo workflow_dispatch se despliega github.sha, que es lo que la comprobación compara con la punta");
    }

    [Fact]
    public void Solo_el_primer_intento_de_un_CI_de_main_se_libra_de_exigir_la_punta()
    {
        File.ReadAllLines(RutaDelWorkflow())
            .Where(l => l.TrimStart().StartsWith("CI_EN_PRIMER_INTENTO:", StringComparison.Ordinal))
            .Should().ContainSingle("redefinirla en un job o en un paso abriría la excepción a un rerun o a la vía manual")
            .Which.Should().Be(
                "  CI_EN_PRIMER_INTENTO: ${{ github.event_name == 'workflow_run' && github.event.workflow_run.run_attempt == 1 }}",
                "un CI reejecutado lleva run_attempt mayor que 1, y workflow_dispatch no es workflow_run");
    }

    [Fact]
    public void El_titulo_del_run_lleva_el_commit_que_despliega_y_el_vigia_lo_busca_por_el()
    {
        // headSha de un run de workflow_run es la punta de main al dispararse: el vigía daría por desplegada otra fusión.
        File.ReadAllLines(RutaDelWorkflow())
            .Where(l => l.StartsWith("run-name:", StringComparison.Ordinal))
            .Should().ContainSingle()
            .Which.Should().Be(
                "run-name: Desplegar ${{ github.event_name == 'workflow_run' && github.event.workflow_run.head_sha || github.sha }}",
                "la misma expresión que SHA_DESPLEGADO");

        File.ReadAllText(Path.Combine(RaizDelRepositorio(), "scripts", "esperar-ci.sh"))
            .Should().Contain("""select(.displayTitle==\"Desplegar $sha\")""")
            .And.NotContain("select(.headSha==");
    }

    private static void ComprobarPaso(string[] job, string nombreDelPaso, string[] controlEsperado, string nombreDelJob)
    {
        var paso = PasoEn(job, nombreDelPaso, nombreDelJob);
        var inicioDelGuion = paso.IndexOf("run: |");
        inicioDelGuion.Should().BeGreaterThan(-1, $"«{nombreDelPaso}» es un paso `run: |`");

        paso.Take(inicioDelGuion).Should().Equal([nombreDelPaso],
            "sin `if:`, `env:` ni `continue-on-error`: el paso corre con `workflow_run` y con `workflow_dispatch`, " +
            "compara el SHA_DESPLEGADO del workflow y su fallo corta el job");

        var guion = paso.Skip(inicioDelGuion + 1).ToList();
        guion.Where(l => !l.StartsWith("echo ", StringComparison.Ordinal)).Should().Equal(controlEsperado,
            "la parte de control del guion es exactamente la revisada; cualquier salida temprana, rama o " +
            "`exit 1` movido cambia qué SHA se acepta");
        guion.Where(l => l.StartsWith("echo ", StringComparison.Ordinal))
            .Should().OnlyContain(l => EchoDeUnaCadena.IsMatch(l),
                "un echo solo escribe una cadena; nada detrás de la comilla de cierre (`; exit 0`, `|| true`)");
    }

    private static List<string> PasoEn(string[] job, string nombreDelPaso, string nombreDelJob)
    {
        var indices = Enumerable.Range(0, job.Length).Where(i => job[i].Trim() == nombreDelPaso).ToList();
        indices.Should().ContainSingle($"el job «{nombreDelJob}» tiene una sola vez «{nombreDelPaso}»");

        var fin = Array.FindIndex(job, indices[0] + 1, l => CualquierElementoDeLista.IsMatch(l));
        return job[indices[0]..(fin < 0 ? job.Length : fin)]
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();
    }

    private static List<string> NombresDePasos(string[] job) =>
        job.Where(l => InicioDePasoCanonico.IsMatch(l)).Select(l => l.Trim()).ToList();

    private static List<string> CodigoDelJob(string nombreDelJob) =>
        LineasDelJob(nombreDelJob)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();

    private static string[] LineasDelJob(string nombreDelJob)
    {
        var lineas = File.ReadAllLines(RutaDelWorkflow());
        var inicios = Enumerable.Range(0, lineas.Length).Where(i => lineas[i] == $"  {nombreDelJob}:").ToList();
        inicios.Should().ContainSingle($"el test tiene que encontrar una sola vez el job «{nombreDelJob}»");

        var fin = Array.FindIndex(lineas, inicios[0] + 1, l => InicioDeJob.IsMatch(l));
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
