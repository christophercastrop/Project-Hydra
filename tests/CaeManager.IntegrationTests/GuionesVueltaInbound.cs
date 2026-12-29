using Npgsql;

namespace CaeManager.IntegrationTests;

// Cada caso usa su propia base desechable. La conexión de migración se cierra también si
// falla una guarda. Las escrituras de negocio y las consultas siguen bajo cae_app_runtime.
internal static class GuionesVueltaInbound
{
    internal static async Task EjecutarAsync(string cadena, string nombre)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Inbound", nombre));
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        await orden.ExecuteNonQueryAsync();
    }
}
