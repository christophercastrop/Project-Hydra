using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>Program.cs</c> usa la configuración de <c>RegistroDePeticiones</c>. Su comportamiento lo prueba
/// <c>RegistroDePeticionesTests</c> en Web.Tests; este trinquete solo vigila que <c>Program.cs</c> la use, porque el
/// proyecto no tiene un <c>WebApplicationFactory</c> que lo observe.
/// </summary>
public class RegistroDePeticionesEnProgramTests
{
    [Fact]
    public void Program_registra_las_peticiones_con_RegistroDePeticiones()
    {
        var program = LimpiadorDeComentarios.Quitar(
            File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs")), razor: false);

        program.Should().Contain("app.UseSerilogRequestLogging(RegistroDePeticiones.Configurar);", Exactly.Once())
            .And.Contain("UseSerilogRequestLogging(", Exactly.Once());
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
