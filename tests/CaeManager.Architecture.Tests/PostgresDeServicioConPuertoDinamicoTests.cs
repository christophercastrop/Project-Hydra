using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo job de los workflows con un servicio <c>postgres</c> lo publica en un
/// puerto dinámico del host (<c>- 5432</c>, sin <c>5432:5432</c>) y expone ese
/// puerto con el paso «Exponer el puerto de PostgreSQL del job» antes del primer
/// uso de PostgreSQL.
///
/// <para>
/// <b>Por qué.</b> En el runner propio de la ROG todas las distros de WSL2
/// comparten la red con el clúster de desarrollo compartido entre worktrees. Un
/// servicio en el 5432 fijo chocaría con él, o los tests se conectarían a él y no
/// al servicio desechable del job; y dos jobs a la vez en el mismo runner
/// chocarían entre sí. Si el paso falta o va tarde, psql, pg_isready y los tests
/// caerían al 5432 por defecto: <c>psql -p "${PGPORT:?}"</c> y el fallo cerrado
/// de <c>BaseDatosPostgresDePruebas</c> lo cortan en ejecución, y este test lo
/// corta antes, al leer el workflow.
/// </para>
/// </summary>
public class PostgresDeServicioConPuertoDinamicoTests
{
    private const string PasoDelPuerto = "- name: Exponer el puerto de PostgreSQL del job";

    private static readonly Regex InicioDeJob = new(@"^  [A-Za-z0-9_-]+:\s*$", RegexOptions.Compiled);

    private static readonly Regex MapeoFijo = new(@"^\s*-\s*""?\d+:5432""?\s*$", RegexOptions.Compiled);

    private static readonly Regex UsoDePostgres = new(
        @"\bpsql\b|\bpg_isready\b|\bdotnet\s+test\b|CaeManager\.Web\.dll|ConnectionStrings__",
        RegexOptions.Compiled);

    [Fact]
    public void Todo_servicio_postgres_publica_un_puerto_dinamico_y_lo_expone_antes_de_usarlo()
    {
        var workflows = Directory.EnumerateFiles(
            Path.Combine(RaizDelRepositorio(), ".github", "workflows"), "*.y*ml").ToList();
        workflows.Should().NotBeEmpty("el test tiene que estar mirando los workflows de verdad");

        var revisados = 0;
        var fallos = new List<string>();

        foreach (var ruta in workflows)
        {
            var nombre = Path.GetFileName(ruta);
            foreach (var (job, lineas) in JobsDe(File.ReadAllLines(ruta)))
            {
                var servicio = lineas.FindIndex(l => l.TrimEnd() == "      postgres:");
                var pasos = lineas.FindIndex(l => l.TrimEnd() == "    steps:");
                if (servicio < 0 || pasos < 0 || servicio > pasos)
                    continue;

                revisados++;
                var cabecera = lineas.Take(pasos).Where(l => !EsComentario(l)).ToList();
                if (cabecera.Any(l => MapeoFijo.IsMatch(l)))
                    fallos.Add($"{nombre} · {job}: el servicio postgres publica un puerto fijo del host");
                if (!cabecera.Any(l => l.Trim() == "- 5432"))
                    fallos.Add($"{nombre} · {job}: el servicio postgres no publica «- 5432»");

                var cuerpo = lineas.Skip(pasos).Select((l, i) => (l, i)).Where(x => !EsComentario(x.l)).ToList();
                var paso = cuerpo.FindIndex(x => x.l.Trim() == PasoDelPuerto);
                var primerUso = cuerpo.FindIndex(x => UsoDePostgres.IsMatch(x.l));
                if (paso < 0)
                    fallos.Add($"{nombre} · {job}: falta el paso «Exponer el puerto de PostgreSQL del job»");
                else if (primerUso >= 0 && primerUso < paso)
                    fallos.Add($"{nombre} · {job}: usa PostgreSQL («{cuerpo[primerUso].l.Trim()}») antes de exponer el puerto");
            }
        }

        revisados.Should().BeGreaterThan(0, "hay jobs con servicio postgres; si no encuentra ninguno, el test no mira nada");
        fallos.Should().BeEmpty();
    }

    [Fact]
    public void El_detector_ve_un_mapeo_fijo_y_un_paso_tardio()
    {
        var workflow = new[]
        {
            "jobs:",
            "  malo:",
            "    services:",
            "      postgres:",
            "        ports:",
            "          - 5432:5432",
            "    steps:",
            "      - run: psql -h localhost -U postgres",
            "      " + PasoDelPuerto,
        };

        var (job, lineas) = JobsDe(workflow).Single();
        job.Should().Be("malo");
        lineas.Any(l => MapeoFijo.IsMatch(l)).Should().BeTrue();
        lineas.FindIndex(l => UsoDePostgres.IsMatch(l))
            .Should().BeLessThan(lineas.FindIndex(l => l.Trim() == PasoDelPuerto));
    }

    private static bool EsComentario(string linea) => linea.TrimStart().StartsWith('#');

    private static IEnumerable<(string Job, List<string> Lineas)> JobsDe(string[] lineas)
    {
        var enJobs = false;
        string? actual = null;
        var bloque = new List<string>();

        foreach (var linea in lineas)
        {
            if (!enJobs)
            {
                enJobs = linea.TrimEnd() == "jobs:";
                continue;
            }

            if (linea.Length > 0 && !char.IsWhiteSpace(linea[0]) && !linea.StartsWith('#'))
                break;

            if (InicioDeJob.IsMatch(linea))
            {
                if (actual is not null)
                    yield return (actual, bloque);
                actual = linea.Trim().TrimEnd(':');
                bloque = [];
                continue;
            }

            if (actual is not null)
                bloque.Add(linea);
        }

        if (actual is not null)
            yield return (actual, bloque);
    }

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
