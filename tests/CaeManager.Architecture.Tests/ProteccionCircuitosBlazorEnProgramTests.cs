using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El limitador de <c>/_blazor</c> y las opciones nativas de los circuitos (ASVS 4.0.3 V11.1.4, API4:2023) solo actúan
/// si <c>Program.cs</c> los registra y en su sitio: sin ellos todo compila y los tests de Web.Tests, que montan su propio
/// contenedor, siguen en verde. Ningún test monta el host real, así que se vigila el texto del registro sin comentarios,
/// mismo mecanismo que <see cref="RegistroDeLaLiberacionDeAccesoADatosAlCerrarCircuitoTests"/>.
/// </summary>
public class ProteccionCircuitosBlazorEnProgramTests
{
    [Fact]
    public void El_limitador_global_encadena_el_limitador_de_blazor()
    {
        Regex.IsMatch(ProgramSinComentarios(),
                @"opciones\.GlobalLimiter\s*=\s*System\.Threading\.RateLimiting\.PartitionedRateLimiter\.CreateChained\(\s*limitadorGeneral\s*,\s*LimitadorConexionesBlazor\.Crear\(\)\s*\)")
            .Should().BeTrue("sin encadenarlo, /_blazor cae en el sin-limite del limitador general");
    }

    [Fact]
    public void El_limitador_va_despues_de_UseAuthentication()
    {
        var codigo = ProgramSinComentarios();
        var autenticacion = Regex.Matches(codigo, @"app\.UseAuthentication\(\);");
        var limitador = Regex.Matches(codigo, @"app\.UseRateLimiter\(\);");

        autenticacion.Should().ContainSingle();
        limitador.Should().ContainSingle();
        limitador[0].Index.Should().BeGreaterThan(autenticacion[0].Index,
            "antes de autenticar no hay Actor real y todo /_blazor repartiría por IP");
    }

    [Fact]
    public void Program_registra_los_cupos_de_blazor_con_opciones_validadas()
    {
        Regex.IsMatch(ProgramSinComentarios(),
                @"AddOptions<CaeManager\.Web\.Services\.OpcionesLimitadorBlazor>\(\)\s*\.Bind\([^;]*OpcionesLimitadorBlazor\.Seccion\)\)\s*\.Validate\(o\s*=>\s*o\.SonValidas\(\)\)\s*\.ValidateOnStart\(\)")
            .Should().BeTrue("un cupo a cero o negativo no debe arrancar");
    }

    [Fact]
    public void Program_aplica_las_opciones_fijadas_del_circuito_y_del_hub_de_blazor()
    {
        Regex.IsMatch(ProgramSinComentarios(),
                @"\.AddInteractiveServerComponents\(opcionesCircuito\s*=>\s*CaeManager\.Web\.Services\.OpcionesCircuitosBlazor\.ConfigurarCircuito\(opcionesCircuito,\s*builder\.Configuration\)\)\s*\.AddHubOptions\(CaeManager\.Web\.Services\.OpcionesCircuitosBlazor\.ConfigurarHub\);")
            .Should().BeTrue("los valores que fija OpcionesCircuitosBlazorTests solo valen si Program.cs los aplica");
    }

    [Fact]
    public void Program_deja_blazor_solo_con_WebSocket()
    {
        Regex.IsMatch(ProgramSinComentarios(),
                @"app\.MapRazorComponents<App>\(\)\s*\.AddInteractiveServerRenderMode\(\)\s*\.Finally\(CaeManager\.Web\.Services\.TransporteBlazor\.SoloWebSocket\);")
            .Should().BeTrue("con sondeo largo o SSE el limitador de /_blazor cuenta peticiones sueltas y no conexiones vivas");
    }

    private static string ProgramSinComentarios()
    {
        var program = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs"));
        return string.Join('\n', program.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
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
