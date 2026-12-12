using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// El lado de navegador del aviso de cambios sin guardar (wwwroot/js/aviso-salida-navegador.js) no corre en bUnit.
/// js/avisoSalidaNavegador.test.mjs lo evalúa con un historial, una Navigation API y un circuito falsos: con la pregunta de
/// un «atrás»/«adelante» abierta, otro recorrido se deshace sin sustituir al que espera, de modo que «Salir y descartar»
/// repite el primero; tras «Seguir editando», el recorrido siguiente sí pasa a ser el que se repite. Además explora todos los
/// intercalados de hasta 4 eventos (atrás, adelante, respuesta retenida, descarte en dos tiempos, «Seguir editando») y comprueba
/// invariantes: la barra coincide con la ruta de Blazor y solo llega a Blazor lo confirmado, una vez. Tarda unos segundos: el tope es holgado para CI.
/// </summary>
public class AvisoSalidaNavegadorJsTests
{
    [Fact]
    public async Task Con_la_pregunta_abierta_un_segundo_recorrido_del_historial_no_sustituye_al_que_espera()
    {
        // Mismo patrón que DialogoFocoJsTests: necesita Node; sin él esta prueba falla en vez de saltarse.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx"))) dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio");
        var prueba = Path.Combine(dir!, "tests", "CaeManager.Web.Tests", "js", "avisoSalidaNavegador.test.mjs");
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
            throw new InvalidOperationException("Hace falta Node en el PATH para ejecutar js/avisoSalidaNavegador.test.mjs: " + ex.Message, ex);
        }

        using (proceso)
        {
            var salida = proceso.StandardOutput.ReadToEndAsync();
            var error = proceso.StandardError.ReadToEndAsync();
            var termino = proceso.WaitForExit(TimeSpan.FromSeconds(240));
            if (!termino) proceso.Kill(entireProcessTree: true);
            termino.Should().BeTrue("node --test no debe colgarse");
            var textoSalida = await salida;
            var textoError = await error;
            proceso.ExitCode.Should().Be(0, "las pruebas de Node fallaron:\n" + textoSalida + textoError);
            textoSalida.Should().MatchRegex(@"(?m)\bpass [1-9]\d*\s*$", "node --test debe haber ejecutado casos");
        }
    }
}
