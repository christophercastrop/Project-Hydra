using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>Program.cs</c> usa la configuración de <c>RegistroDePeticiones</c> y el formato de <c>FormatoDeTextoDelRegistro</c>.
/// Su comportamiento lo prueban sus clases de Web.Tests; estos trinquetes solo vigilan que <c>Program.cs</c> los use, porque
/// el proyecto no tiene un <c>WebApplicationFactory</c> que lo observe.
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

    [Fact]
    public void Program_escribe_la_consola_y_el_fichero_del_registro_con_FormatoDeTextoDelRegistro()
    {
        var program = LimpiadorDeComentarios.Quitar(
            File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs")), razor: false);

        program.Should().Contain("FormatoDeTextoDelRegistro.Escribir(loggerConfiguration.WriteTo, rutaLogsAbsoluta);", Exactly.Once())
            .And.NotContain(".WriteTo.Console(").And.NotContain(".WriteTo.File(");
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
