using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lo que enseña «Dentro ahora» de portería mientras no hay conexión (wwwroot/js/lista-sin-conexion.js) y cómo le cede el aviso el
/// diálogo de reconexión (ReconnectModal.razor.js) no corren en bUnit. js/listaSinConexion.test.mjs los evalúa con un document y
/// un Blazor falsos: la zona con acciones solo vuelve con una lista leída después del corte, y sin la marca de la página el
/// diálogo de reconexión del resto de la aplicación se comporta como siempre.
/// </summary>
public class ListaSinConexionJsTests
{
    [Fact]
    public async Task Sin_conexion_solo_queda_la_copia_y_las_acciones_vuelven_con_la_lista_actualizada()
    {
        // Mismo patrón que CampoFechaTests: necesita Node; sin él esta prueba falla en vez de saltarse.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx"))) dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio");
        var prueba = Path.Combine(dir!, "tests", "CaeManager.Web.Tests", "js", "listaSinConexion.test.mjs");
        File.Exists(prueba).Should().BeTrue();
        var info = new System.Diagnostics.ProcessStartInfo("node", $"--test \"{prueba}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        System.Diagnostics.Process proceso;
        try { proceso = System.Diagnostics.Process.Start(info)!; }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Hace falta Node en el PATH para ejecutar js/listaSinConexion.test.mjs: " + ex.Message, ex);
        }

        using (proceso)
        {
            var salida = proceso.StandardOutput.ReadToEndAsync();
            var error = proceso.StandardError.ReadToEndAsync();
            var termino = proceso.WaitForExit(TimeSpan.FromSeconds(60));
            if (!termino) proceso.Kill(entireProcessTree: true);
            termino.Should().BeTrue("node --test no debe colgarse");
            var textoSalida = await salida;
            var textoError = await error;
            proceso.ExitCode.Should().Be(0, "las pruebas de Node fallaron:\n" + textoSalida + textoError);
            textoSalida.Should().MatchRegex(@"(?m)\bpass [1-9]\d*\s*$", "node --test debe haber ejecutado casos");
        }
    }
}
