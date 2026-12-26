using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>IdentidadParaUnaDecision</c> da a un ámbito sin sesión el usuario que tomó una decisión. Quien la abra actúa como esa
/// persona, así que cada llamador se añade aquí a propósito. Mide el texto de <c>src</c> sin comentarios; no ve una llamada
/// por reflexión.
/// </summary>
public class IdentidadParaUnaDecisionTests
{
    private static readonly Regex Nombre = new(@"\b(?:Apertura)?IdentidadParaUnaDecision\b", RegexOptions.Compiled);
    private static readonly Regex Comentario = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    [Fact]
    public void Solo_la_nombran_quien_la_define_quien_la_registra_y_quien_resuelve_el_usuario()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        dir.Should().NotBeNull("control: el escaneo encuentra src");

        var ficheros = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".razor"
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Nombre.IsMatch(Comentario.Replace(File.ReadAllText(f), string.Empty)))
            .Select(f => Path.GetFileName(f))
            .ToList();

        ficheros.Order(StringComparer.Ordinal).Should().Equal(
            "CurrentUserService.cs", "IdentidadParaUnaDecision.cs", "InfrastructureServiceCollectionExtensions.cs");
    }

    [Fact]
    public void El_instrumento_ve_los_dos_tipos_y_no_los_comentarios()
    {
        Nombre.IsMatch("ambito.GetRequiredService<AperturaIdentidadParaUnaDecision>()").Should().BeTrue();
        Nombre.IsMatch("IdentidadParaUnaDecision identidad").Should().BeTrue();
        Nombre.IsMatch(Comentario.Replace("// ver IdentidadParaUnaDecision", string.Empty)).Should().BeFalse();
    }
}
