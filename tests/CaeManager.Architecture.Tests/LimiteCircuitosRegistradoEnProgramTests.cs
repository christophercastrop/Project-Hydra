using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El tope de circuitos por usuario y el limitador de <c>/_blazor</c> (ASVS 4.0.3 V11.1.4, API4:2023) solo actúan si
/// <c>Program.cs</c> los registra: sin ellos todo compila y los tests de Web.Tests, que montan su propio contenedor,
/// siguen en verde. Ningún test monta el host real, así que se vigila el texto del registro sin comentarios, mismo
/// mecanismo que <see cref="RegistroDeLaLiberacionDeAccesoADatosAlCerrarCircuitoTests"/>.
/// </summary>
public class LimiteCircuitosRegistradoEnProgramTests
{
    [Fact]
    public void Program_registra_el_tope_de_circuitos_scoped_junto_al_proveedor_que_lo_consulta_con_opciones_validadas()
    {
        var codigo = ProgramSinComentarios();

        codigo.Should().Contain("AddScoped<CaeManager.Web.Services.AdmisionDelCircuito>",
            "scoped, una por circuito: sin registro, el proveedor recibe null y no cuenta ningún circuito");
        codigo.Should().Contain("AddScoped<CircuitHandler, CaeManager.Web.Services.LiberacionDelCupoAlCerrarCircuito>",
            "devuelve el hueco al cerrar aunque el desechado del scope se corte antes");
        Regex.IsMatch(codigo, @"AddScoped<Microsoft\.AspNetCore\.Components\.Authorization\.AuthenticationStateProvider,\s*CaeManager\.Web\.Services\.ProveedorAutenticacionRevalidada>")
            .Should().BeTrue("la admisión solo se consulta desde este proveedor, el único servicio propio que nace con todo circuito");
        codigo.Should().Contain("AddSingleton<CaeManager.Web.Services.RegistroCircuitosPorUsuario>",
            "la cuenta la comparten todos los circuitos del proceso");
        Regex.IsMatch(codigo, @"AddOptions<CaeManager\.Web\.Services\.OpcionesLimiteCircuitos>\(\)[^;]*\.Validate\(o\s*=>\s*o\.SonValidas\(\)\)\s*\.ValidateOnStart\(\)")
            .Should().BeTrue("un tope a cero o menos conexiones que circuitos no debe arrancar");
    }

    [Fact]
    public void Program_registra_el_filtro_del_hub_de_Blazor_singleton_en_las_HubOptions()
    {
        var codigo = ProgramSinComentarios();

        codigo.Should().Contain("AddSingleton<CaeManager.Web.Services.FiltroCircuitosBlazor>",
            "lleva los secretos emitidos y su Actor real: una instancia por conexión no vería los circuitos de las demás");
        Regex.IsMatch(codigo, @"Configure<Microsoft\.AspNetCore\.SignalR\.HubOptions>\(\s*(\w+)\s*=>\s*Microsoft\.AspNetCore\.SignalR\.HubOptionsExtensions\.AddFilter<CaeManager\.Web\.Services\.FiltroCircuitosBlazor>\(\1\)\)")
            .Should().BeTrue("sin el filtro, ConnectCircuit traspasa el transporte a otro Actor real y los circuitos " +
                             "que el framework retira sin desecharse no devuelven su hueco");
    }

    [Fact]
    public void El_limitador_global_encadena_el_limitador_de_blazor()
    {
        Regex.IsMatch(ProgramSinComentarios(),
                @"opciones\.GlobalLimiter\s*=\s*System\.Threading\.RateLimiting\.PartitionedRateLimiter\.CreateChained\(\s*limitadorGeneral\s*,\s*LimitadorConexionesBlazor\.Crear\(\)\s*\)")
            .Should().BeTrue("sin encadenarlo, /_blazor cae en el sin-limite del limitador general");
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
