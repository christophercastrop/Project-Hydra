using FluentAssertions;

namespace CaeManager.Web.Tests;

public sealed class ProgramRegistroM9ResidualTests
{
    // Estos puntos de entrada operativos necesitan el host y PostgreSQL. Aquí se fija el registro en su fuente.
    [Fact]
    public void La_reparacion_de_adjuntos_registra_un_texto_fijo_y_el_diagnostico_depurado()
    {
        LeerPrograma().Should().MatchRegex(
            """app\.Logger\.LogError\("Reparación de adjuntos temporales fallida\. \{Diagnostico\}",\s*DiagnosticoExcepcion\.Describir\(ex\)\)""");
    }

    [Fact]
    public void La_transicion_de_linea_base_envia_el_diagnostico_depurado_al_registro_y_a_la_alerta()
    {
        var programa = LeerPrograma();
        const string captura = "catch (CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseAbortadaException ex)";
        var inicio = programa.IndexOf(captura, StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0);
        var fin = programa.IndexOf("throw;", inicio, StringComparison.Ordinal);
        fin.Should().BeGreaterThan(inicio);
        var bloque = programa[inicio..fin];

        bloque.Should().Contain("Transición de línea base abortada: el historial de migraciones no coincide con los estados admitidos.")
            .And.Contain("var diagnostico = DiagnosticoExcepcion.Describir(ex);")
            .And.Contain("loggerMigraciones.LogCritical(mensaje + \" Se esperaban {Esperadas} migraciones previas, faltan {Faltan} y sobran {Sobran}. {Diagnostico}\"")
            .And.Contain("esperadas, ex.Faltan.Count, ex.Sobran.Count, diagnostico")
            .And.MatchRegex("\\{diagnostico\\}\",\\s*NivelAlertaOperativa\\.Critica\\)")
            .And.NotMatchRegex(@"\bex\.(Message|ToString|StackTrace|InnerException)\b");
    }

    private static string LeerPrograma()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull("el test necesita el código fuente del repositorio");
        return File.ReadAllText(Path.Combine(raiz!.FullName, "src", "CaeManager.Web", "Program.cs"));
    }
}
