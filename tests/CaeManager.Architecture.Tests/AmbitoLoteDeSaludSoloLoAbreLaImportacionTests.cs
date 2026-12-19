using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El ámbito de lote de la ventana de salud (<c>AmbitoLoteDeSalud</c>, IN-34) hace que lo enviado dentro de él no cuente en las
/// alertas por tasa: si cualquier handler lo abriera, dejaría de contar sus propios fallos. Solo lo abre la importación masiva
/// de Empresas contratistas o Trabajadores del Tenant TEC, alrededor de las altas por fila, como
/// <see cref="AmbitoPeticionInboundSoloLoFijaElBehaviorTests"/> hace con el ámbito de Inbound. Mide el texto de <c>src</c> sin
/// comentarios; no ve una llamada por reflexión.
/// </summary>
public class AmbitoLoteDeSaludSoloLoAbreLaImportacionTests
{
    private static readonly Regex Llamada = new(@"\bAmbitoLoteDeSalud\s*\.\s*Abrir\s*\(", RegexOptions.Compiled);
    private static readonly Regex Comentario = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    [Fact]
    public void Solo_la_importacion_masiva_abre_el_ambito_de_lote()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        dir.Should().NotBeNull("control: el escaneo encuentra src");

        var llamadores = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Llamada.IsMatch(Comentario.Replace(File.ReadAllText(f), string.Empty)))
            .Select(f => Path.GetFileName(f))
            .ToList();

        llamadores.Order(StringComparer.Ordinal).Should().Equal(["ImportarEmpresasContratistasCommand.cs", "ImportarTrabajadoresTecCommand.cs"],
            "un lote nuevo que quiera dejar de contar sus envíos anidados se añade aquí a propósito, con su motivo");
    }

    [Fact]
    public void El_instrumento_ve_las_llamadas()
    {
        Llamada.IsMatch("using var lote = AmbitoLoteDeSalud.Abrir();").Should().BeTrue();
        Llamada.IsMatch("AmbitoLoteDeSalud.Activo").Should().BeFalse();
        Llamada.IsMatch("public static IDisposable Abrir()").Should().BeFalse();
    }
}
