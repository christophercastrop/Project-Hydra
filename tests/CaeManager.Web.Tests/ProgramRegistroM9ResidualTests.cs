using System.Reflection;
using CaeManager.Infrastructure.Persistence.Migraciones;
using CaeManager.Web.Services;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public sealed class ProgramRegistroM9ResidualTests
{
    // Las llamadas que necesitan el host y PostgreSQL se comprueban en el código fuente.
    [Fact]
    public void La_reparacion_de_adjuntos_registra_un_texto_fijo_y_el_diagnostico_depurado()
    {
        LeerPrograma().Should().MatchRegex(
            """app\.Logger\.LogError\("Reparación de adjuntos temporales fallida\. \{Diagnostico\}",\s*DiagnosticoExcepcion\.Describir\(ex\)\)""");
    }

    [Fact]
    public void La_transicion_de_linea_base_registra_los_ids_y_emite_la_alerta_critica()
    {
        var programa = LeerPrograma();
        const string captura = "catch (CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseAbortadaException ex)";
        var inicio = programa.IndexOf(captura, StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0);
        var fin = programa.IndexOf("throw;", inicio, StringComparison.Ordinal);
        fin.Should().BeGreaterThan(inicio);
        var bloque = programa[inicio..fin];

        bloque.Should().Contain("TransicionLineaBaseCompactada.IdsHistoriaPrevia.Count;")
            .And.Contain("loggerMigraciones.LogCritical(RegistroTransicionLineaBase.MensajeAbortada")
            .And.Contain("Se esperaban {Esperadas} migraciones previas, faltan {Faltan} y sobran {Sobran}.")
            .And.Contain("Faltan: [{IdsFaltan}]. Sobran: [{IdsSobran}]. {Diagnostico}")
            .And.MatchRegex("""
                esperadas, ex\.Faltan\.Count, ex\.Sobran\.Count,\s*string\.Join\(", ", ex\.Faltan\), string\.Join\(", ", ex\.Sobran\), DiagnosticoExcepcion\.Describir\(ex\)
                """)
            .And.Contain("alerta.Emitir(RegistroTransicionLineaBase.ComponerAlerta(ex), NivelAlertaOperativa.Critica);");

        // Guarda negativa: ningún otro uso de la excepción en el bloque (ex.Message, $"{ex}", una segunda alerta...).
        System.Text.RegularExpressions.Regex.Matches(bloque, @"alerta\.Emitir\(").Should().HaveCount(1);
        var restoSinUsosPermitidos = bloque[captura.Length..]
            .Replace("ex.Faltan", string.Empty, StringComparison.Ordinal)
            .Replace("ex.Sobran", string.Empty, StringComparison.Ordinal)
            .Replace("DiagnosticoExcepcion.Describir(ex)", string.Empty, StringComparison.Ordinal)
            .Replace("ComponerAlerta(ex)", string.Empty, StringComparison.Ordinal);
        restoSinUsosPermitidos.Should().NotMatchRegex(@"\bex\b");
    }

    [Fact]
    public void La_alerta_de_linea_base_conserva_los_ids_y_excluye_el_mensaje_de_la_excepcion()
    {
        const string correo = "persona@ejemplo.test";
        var faltan = new[] { correo, "20261002000000_Segunda" };
        var ex = new TransicionLineaBaseAbortadaException(faltan, ["20261003000000_Sobrante"]);
        // El constructor captura el mensaje antes de restaurar los IDs de la lista tipada.
        faltan[0] = "20261001000000_Primera";
        ex.Message.Should().Contain(correo);

        var tipo = typeof(CortacircuitoEventosSeqCaido).Assembly
            .GetType("CaeManager.Web.Services.RegistroTransicionLineaBase", throwOnError: true)!;
        var componer = tipo.GetMethod("ComponerAlerta", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<TransicionLineaBaseAbortadaException, string>>();

        var alerta = componer(ex);

        alerta.Should().NotContain(correo).And.NotContain(ex.Message)
            .And.Be("Transición de línea base abortada: el historial de migraciones no coincide con los estados admitidos."
                + $" Se esperaban {TransicionLineaBaseCompactada.IdsHistoriaPrevia.Count} migraciones previas, faltan 2 y sobran 1."
                + " Faltan: [20261001000000_Primera, 20261002000000_Segunda]. Sobran: [20261003000000_Sobrante]."
                + " Diagnostico=TransicionLineaBaseAbortadaException");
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
