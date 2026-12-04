using FluentAssertions;
using Xunit;
using static CaeManager.Architecture.Tests.WorkflowsDeCi;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Fija las dos líneas de <c>.github/workflows/gobernanza-pr.yml</c> que, desde
/// que el workflow usa <c>pull_request</c> (2026-12-03), ya no garantiza el evento:
/// <list type="bullet">
/// <item>El checkout de la BASE (<c>ref: base.sha</c>). Bajo <c>pull_request</c> el
/// checkout por defecto trae el commit de merge, es decir, el guion
/// <c>scripts/verificar-gobernanza-pr.sh</c> que propone la PR: quitar el
/// <c>ref</c> dejaría que una PR sabotease el guion para darse el verde.</item>
/// <item>El runner alojado literal. El job lee la PR con el token y ya no cuenta
/// como sensible para <see cref="RunnerPropioSinSecretosNiEscrituraTests"/>
/// (antes lo era por <c>pull_request_target</c>); en el runner propio persistente,
/// un <c>gh</c> falso dejado por otra PR falsearía el veredicto de terceras.</item>
/// </list>
/// Una PR que edite el propio YAML sigue pudiendo saltarse ambas (riesgo residual
/// de REC-213, declarado en la cabecera del workflow); este test protege main.
/// </summary>
public class GobernanzaPrEjecutaElGuionDeLaBaseTests
{
    private static string[] LineasUtiles() =>
        File.ReadAllLines(Path.Combine(RaizDelRepositorio(), ".github", "workflows", "gobernanza-pr.yml"))
            .Where(l => !EsComentario(l))
            .Select(l => l.Trim())
            .ToArray();

    [Fact]
    public void El_checkout_es_el_de_la_base_de_la_PR()
    {
        var lineas = LineasUtiles();

        lineas.Count(l => l.Contains("actions/checkout@", StringComparison.Ordinal)).Should().Be(1,
            "un segundo checkout podría traer el código de la PR");
        lineas.Should().Contain("ref: ${{ github.event.pull_request.base.sha }}",
            "sin este ref, bajo pull_request corre el guion que propone la PR");
    }

    [Fact]
    public void El_job_corre_en_un_runner_alojado_literal()
    {
        var runsOn = LineasUtiles().Where(l => l.StartsWith("runs-on:", StringComparison.Ordinal)).ToList();

        runsOn.Should().Equal("runs-on: ubuntu-latest");
    }
}
