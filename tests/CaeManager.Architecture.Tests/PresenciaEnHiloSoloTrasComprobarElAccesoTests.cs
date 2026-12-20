using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El registro de presencia no autoriza nada: se fía de la identidad que le dan. Por eso esa identidad solo la construye la
/// consulta que comprueba la visibilidad del hilo, y solo entra el componente que la pide y la repite mientras siga dentro.
/// </summary>
public class PresenciaEnHiloSoloTrasComprobarElAccesoTests
{
    [Fact]
    public void La_identidad_de_presencia_solo_sale_de_la_consulta_que_comprueba_el_hilo() =>
        Donde(@"\bnew\s+IdentidadEnConversacion\s*\(").Should().Equal("ComprobarPresenciaEnConversacionQuery.cs");

    [Fact]
    public void Solo_el_componente_que_renueva_la_comprobacion_usa_el_registro_de_presencia() =>
        Donde(@"\bIPresenciaEnConversaciones\s+\w+").Should().Equal("PresenciaEnHilo.razor");

    private static List<string> Donde(string patron)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;

        return Directory.EnumerateFiles(Path.Combine(raiz!.FullName, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), patron))
            .Select(f => Path.GetFileName(f))
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}