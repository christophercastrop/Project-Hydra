namespace CaeManager.E2ETests.Rendimiento;

/// <summary>
/// Conserva el log de Serilog para medir el silencio y comprobar la cobertura.
/// Su plantilla no incluye el actor ambiental. Un observador de EF en el
/// proceso web registra cada comando con su contexto en un fichero propio.
/// </summary>
public sealed class WebAppFixtureConConsultasSql : WebAppFixture
{
    public string LogConContexto { get; } = $"comandos-{Guid.NewGuid():N}.txt";

    protected override IReadOnlyDictionary<string, string> VariablesDeEntornoAdicionales()
    {
        Directory.CreateDirectory(DirectorioLogs);
        var anteriores = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        var observador = typeof(StartupHook).Assembly.Location;
        return new Dictionary<string, string>
        {
            ["Serilog__MinimumLevel__Override__Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
            ["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(anteriores)
                ? observador : anteriores + Path.PathSeparator + observador,
            [StartupHook.VariableLog] = Path.Combine(DirectorioLogs, LogConContexto),
        };
    }
}

[CollectionDefinition("AppCollectionConsultasSql")]
public class AppCollectionConsultasSql : ICollectionFixture<WebAppFixtureConConsultasSql>;

