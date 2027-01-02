using System.Data.Common;
using System.Diagnostics;

// El runtime busca StartupHook.Initialize en el espacio de nombres global.
// Solo la fixture de rendimiento carga este observador en el proceso web.
// No debe depender de xUnit ni de Playwright, ausentes en ese proceso.
internal static class StartupHook
{
    internal const string VariableLog = "TALVEG_E2E_LOG_COMANDOS";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(VariableLog) is { Length: > 0 } ruta)
            DiagnosticListener.AllListeners.Subscribe(new ObservadorComandosSql(ruta));
    }
}

internal sealed class ObservadorComandosSql(string ruta) :
    IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    internal const string Ejecutado = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private readonly Lock _escritura = new();

    // E2E no referencia Application ni EF. Ambos tipos los aporta el proceso web.
    // El valor de este AsyncLocal se lee en la llamada síncrona de EF, antes de
    // que el servicio de fondo salga de su ámbito, nunca en el hilo del lector.
    private static readonly System.Reflection.PropertyInfo? Actor = Type.GetType(
        "CaeManager.Application.Common.AmbitoActorAuditoria, CaeManager.Application")?.GetProperty("TipoActorActual");

    public void OnNext(DiagnosticListener fuente)
    {
        if (fuente.Name == "Microsoft.EntityFrameworkCore")
            fuente.Subscribe(this, nombre => nombre == Ejecutado);
    }

    public void OnNext(KeyValuePair<string, object?> evento)
    {
        if (evento.Key != Ejecutado)
            return;

        if (evento.Value?.GetType().GetProperty("Command")?.GetValue(evento.Value) is not DbCommand comando)
            throw new InvalidOperationException("CommandExecuted no contiene un DbCommand.");

        var actor = Actor?.GetValue(null)?.ToString() ?? "SinDeclarar";
        // Misma cabecera y saltos visibles que en el log de la aplicación.
        // Solo el texto del comando, nunca los valores de sus parámetros.
        var sql = comando.CommandText.Replace("\r", @"\r").Replace("\n", @"\n");
        var linea = FormattableString.Invariant(
            $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [INF] [Actor={actor}] Executed DbCommand\\n{sql}");
        lock (_escritura)
            File.AppendAllText(ruta, linea + Environment.NewLine);
    }

    public void OnCompleted() { }
    public void OnError(Exception error) => throw new InvalidOperationException("Falló la observación de EF.", error);
}
