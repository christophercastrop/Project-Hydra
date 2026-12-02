using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using static CaeManager.Architecture.Tests.WorkflowsDeCi;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo job de los workflows con un servicio de PostgreSQL lo publica en un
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

    /// <summary>Hoy: tests-integracion, e2e-bloques, load-test, regresion-prompts-ia, zap-baseline y zap-autenticado.</summary>
    private const int JobsConPostgresConocidos = 6;

    private static readonly Regex MapeoFijo = new(@"^\s*-\s*[""']?[0-9.:\[\]]*:5432[""']?\s*$", RegexOptions.Compiled);

    private static readonly Regex InicioDePaso = new(@"^      - ", RegexOptions.Compiled);

    private static readonly Regex UsoDePostgres = new(
        @"\bpsql\b|\bpg_isready\b|\bpg_dump\b|\bdotnet\s+(test|run|ef)\b|CaeManager\.Web\.dll|ConnectionStrings__",
        RegexOptions.Compiled);

    [Fact]
    public void Todo_servicio_postgres_publica_un_puerto_dinamico_y_lo_expone_antes_de_usarlo()
    {
        var revisados = 0;
        var fallos = new List<string>();

        foreach (var ruta in Rutas())
        {
            var (conPostgres, encontrados) = FallosDe(Path.GetFileName(ruta), File.ReadAllLines(ruta));
            revisados += conPostgres;
            fallos.AddRange(encontrados);
        }

        revisados.Should().BeGreaterThanOrEqualTo(JobsConPostgresConocidos,
            "si un job con PostgreSQL deja de reconocerse (servicio renombrado, sangría distinta), el test dejaría de mirarlo");
        fallos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("          - 5432:5432", "puerto fijo")]
    [InlineData("          - \"127.0.0.1:5432:5432\"", "puerto fijo")]
    public void El_detector_ve_un_mapeo_fijo(string puertos, string motivo)
    {
        var (revisados, fallos) = FallosDe("prueba.yml", Workflow("db", [puertos, "          - 5432"], PasoBueno("db"), "      - run: psql -c 'select 1'"));
        revisados.Should().Be(1);
        fallos.Should().ContainSingle().Which.Should().Contain(motivo);
    }

    [Fact]
    public void El_detector_ve_un_paso_tardio_ausente_o_inerte()
    {
        var usoDePg = "      - run: dotnet test tests/CaeManager.IntegrationTests";

        FallosDe("a.yml", Workflow("postgres", ["          - 5432"], usoDePg, PasoBueno("postgres")))
            .Fallos.Should().ContainSingle().Which.Should().Contain("antes de exponer el puerto");

        FallosDe("b.yml", Workflow("postgres", ["          - 5432"], usoDePg))
            .Fallos.Should().ContainSingle().Which.Should().Contain("falta el paso");

        var conIf = PasoBueno("postgres").Replace("        env:", "        if: false\n        env:");
        FallosDe("c.yml", Workflow("postgres", ["          - 5432"], conIf, usoDePg))
            .Fallos.Should().ContainSingle().Which.Should().Contain("no es incondicional");

        var sigueSiFalla = PasoBueno("postgres").Replace("        env:", "        continue-on-error: true\n        env:");
        FallosDe("c2.yml", Workflow("postgres", ["          - 5432"], sigueSiFalla, usoDePg))
            .Fallos.Should().ContainSingle().Which.Should().Contain("continue-on-error");

        var otroPuerto = PasoBueno("postgres").Replace("ports['5432']", "ports['5433']");
        FallosDe("d.yml", Workflow("postgres", ["          - 5432"], otroPuerto, usoDePg))
            .Fallos.Should().ContainSingle().Which.Should().Contain("no lee");

        FallosDe("e.yml", Workflow("postgres", ["          - 5432"], PasoBueno("postgres"), usoDePg))
            .Fallos.Should().BeEmpty();
    }

    [Fact]
    public void El_detector_ve_el_servicio_aunque_vaya_despues_de_los_pasos()
    {
        var lineas = new List<string>
        {
            "jobs:", "  malo:", "    runs-on: ubuntu-latest", "    steps:", "      - run: psql -c 'select 1'",
            "    services:", "      base:", "        image: postgres:17", "        ports:", "          - 5432:5432",
        };

        var (revisados, fallos) = FallosDe("f.yml", lineas);
        revisados.Should().Be(1);
        fallos.Should().Contain(f => f.Contains("puerto fijo"));
    }

    private static string PasoBueno(string servicio) =>
        "      " + PasoDelPuerto + "\n" +
        "        env:\n" +
        $"          PUERTO_PG: ${{{{ job.services.{servicio}.ports['5432'] }}}}\n" +
        "        run: bash scripts/ci-puerto-postgres.sh";

    private static List<string> Workflow(string servicio, string[] puertos, params string[] pasos)
    {
        var lineas = new List<string>
        {
            "jobs:", "  job:", "    runs-on: ubuntu-latest", "    services:", $"      {servicio}:",
            "        image: ghcr.io/x/postgres:17", "        ports:",
        };
        lineas.AddRange(puertos);
        lineas.Add("    steps:");
        foreach (var paso in pasos)
            lineas.AddRange(paso.Split('\n'));
        return lineas;
    }

    private static (int Revisados, List<string> Fallos) FallosDe(string nombre, IReadOnlyList<string> lineas)
    {
        var revisados = 0;
        var fallos = new List<string>();

        foreach (var job in JobsDe(lineas))
        {
            var utiles = job.Lineas.Where(l => !EsComentario(l)).ToList();
            var servicios = ServiciosPostgres(Bloque(utiles, "services", 4));
            if (servicios.Count == 0)
                continue;

            revisados++;
            var id = $"{nombre} · {job.Nombre}";
            foreach (var (servicio, bloque) in servicios)
            {
                if (bloque.Any(l => MapeoFijo.IsMatch(l)))
                    fallos.Add($"{id}: el servicio {servicio} publica un puerto fijo del host");
                if (!bloque.Any(l => l.Trim() == "- 5432"))
                    fallos.Add($"{id}: el servicio {servicio} no publica «- 5432»");
            }

            var pasos = Bloque(utiles, "steps", 4);
            var inicioDelPaso = pasos.FindIndex(l => l.Trim() == PasoDelPuerto);
            var primerUso = pasos.FindIndex(l => UsoDePostgres.IsMatch(l));
            if (inicioDelPaso < 0)
            {
                fallos.Add($"{id}: falta el paso «Exponer el puerto de PostgreSQL del job»");
                continue;
            }

            if (primerUso >= 0 && primerUso < inicioDelPaso)
                fallos.Add($"{id}: usa PostgreSQL («{pasos[primerUso].Trim()}») antes de exponer el puerto");

            var paso = pasos.Skip(inicioDelPaso).TakeWhile((l, i) => i == 0 || !InicioDePaso.IsMatch(l)).ToList();
            if (paso.Any(l => l.TrimStart().StartsWith("if:", StringComparison.Ordinal)))
                fallos.Add($"{id}: el paso del puerto no es incondicional (lleva if:)");
            if (paso.Any(l => l.TrimStart().StartsWith("continue-on-error:", StringComparison.Ordinal)))
                fallos.Add($"{id}: el paso del puerto lleva continue-on-error (un fallo dejaría PGPORT sin definir)");
            if (!paso.Any(l => l.Trim() == "run: bash scripts/ci-puerto-postgres.sh"))
                fallos.Add($"{id}: el paso del puerto no ejecuta scripts/ci-puerto-postgres.sh");
            if (!servicios.Any(s => paso.Any(l => l.Contains($"job.services.{s.Servicio}.ports['5432']", StringComparison.Ordinal))))
                fallos.Add($"{id}: el paso del puerto no lee job.services.<servicio>.ports['5432']");
        }

        return (revisados, fallos);
    }

    /// <summary>
    /// Servicios cuyo nombre o imagen es de PostgreSQL, o que publican el 5432 del
    /// contenedor (una imagen derivada con otro nombre), con sus líneas.
    /// </summary>
    private static List<(string Servicio, List<string> Bloque)> ServiciosPostgres(List<string> services)
    {
        var resultado = new List<(string, List<string>)>();
        for (var i = 1; i < services.Count; i++)
        {
            var linea = services[i];
            if (Sangria(linea) != 6 || !linea.TrimEnd().EndsWith(':'))
                continue;

            var nombre = linea.Trim().TrimEnd(':');
            var bloque = Bloque(services, nombre, 6);
            if (nombre.Contains("postgres", StringComparison.OrdinalIgnoreCase)
                || bloque.Any(l => l.TrimStart().StartsWith("image:", StringComparison.Ordinal) && l.Contains("postgres", StringComparison.OrdinalIgnoreCase))
                || bloque.Any(l => l.Trim() == "- 5432" || MapeoFijo.IsMatch(l)))
                resultado.Add((nombre, bloque));
        }

        return resultado;
    }
}
