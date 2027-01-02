using FluentAssertions;
using Xunit;
using static CaeManager.Architecture.Tests.WorkflowsDeCi;

namespace CaeManager.Architecture.Tests;

public class ComprobacionPreviaEnCiTests
{
    [Fact]
    public void La_integracion_ejecuta_el_banco_de_PostgreSql_solo_en_el_primer_bloque()
    {
        var ruta = Path.Combine(RaizDelRepositorio(), ".github", "workflows", "ci.yml");
        var integracion = JobsDe(File.ReadAllLines(ruta)).Single(job => job.Nombre == "tests-integracion");
        var pasos = Bloque(integracion.Lineas, "steps", 4)
            .Where(linea => !EsComentario(linea) && !string.IsNullOrWhiteSpace(linea))
            .ToList();

        // La condición debe pertenecer al mismo paso que el comando.
        const string comando = "        run: bash deploy/comprobacion-previa-postgres.tests.sh";
        pasos.Should().ContainSingle(linea => linea == comando);
        var indice = pasos.IndexOf(comando);
        var inicio = pasos.FindLastIndex(indice, EsInicioDePaso);
        inicio.Should().BeGreaterThanOrEqualTo(0);
        var paso = pasos.Skip(inicio + 1).TakeWhile(linea => !EsInicioDePaso(linea)).ToList();
        paso.Should().Contain("        if: matrix.bloque == 1");
        paso.Should().NotContain("        continue-on-error: true");
    }

    private static bool EsInicioDePaso(string linea) => linea.StartsWith("      - ", StringComparison.Ordinal);
}
