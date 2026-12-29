using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Un «No apto» Rechazado sigue bloqueando mientras la última de su cadena de correcciones no esté Aceptada, y eso solo se sabe con
/// la cadena entera. Por eso las evidencias que se valoran salen siempre de <c>EvidenciaValorable.LeerAsync</c>, y filtrar en
/// consulta por Aceptada queda para lo que no decide una aptitud.
/// </summary>
public class ConclusionesDeAptitudConSuCadenaTests
{
    private static readonly string Raiz = Path.Combine("src", "CaeManager.Application");

    [Fact]
    public void Las_evidencias_que_se_valoran_se_leen_con_su_cadena_de_correcciones()
    {
        Ficheros(@"\bDeEvidencia\b").Should().Equal(["EvidenciaValorable.cs"], "la proyección no resuelve las correcciones: la usa LeerAsync");
        Ficheros("List<EvidenciaInbound>").Should().BeEquivalentTo(["HechosAvisosInbound.cs", "ObtenerEvidenciasInboundQueries.cs"],
            "una lista de entidades no lleva resueltas las correcciones: los avisos son de la Empresa, sin conclusiones, y la ficha del contrato muestra el estado guardado");
    }

    [Fact]
    public void Ninguna_lectura_para_valorar_filtra_antes_por_estado()
    {
        var lecturas = Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), Raiz), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"EvidenciaValorable\.LeerAsync\([^;]*;").Select(m => m.Value)).ToList();

        lecturas.Should().HaveCountGreaterThan(3, "si no encuentra ninguna, la comprobación no mira nada");
        lecturas.Should().NotContain(l => l.Contains("Estado", StringComparison.Ordinal) || l.Contains("Aceptada", StringComparison.Ordinal),
            "sin las rechazadas la cadena llega rota");
    }

    [Fact]
    public void Filtrar_en_consulta_por_Aceptada_no_decide_ninguna_aptitud()
    {
        Ficheros(@"\bAceptadaEnConsulta\b|\.Estado\s*==\s*EstadoEvidenciaInbound\.Aceptada").Should().BeEquivalentTo(
            [
                // Define las reglas y MuestraALaPersonaEnConsulta, que admite además todo «No apto».
                "ObtenerEvidenciasInboundQueries.cs",
                // Emitir un carné exige una evidencia Aceptada; entrar con él lo decide el evaluador.
                "CredencialesAccesoCommands.cs", "ObtenerCredencialesContratoAccesoQuery.cs",
                // No tratan conclusiones: revalidar un nivel las excluye, y la vista previa de una revisión no ofrece ninguna.
                "RevalidacionesEnCola.cs", "ObtenerPreviaEdicionGeneralQuery.cs",
            ],
            "si el sitio nuevo mira conclusiones de aptitud, tiene que leerlas con EvidenciaValorable.LeerAsync");
    }

    private static List<string> Ficheros(string patron) =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), Raiz), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), patron))
            .Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToList();

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory);
    }
}
