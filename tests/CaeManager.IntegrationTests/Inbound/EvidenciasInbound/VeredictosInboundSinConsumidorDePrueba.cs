using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.EvidenciasInbound;

/// <summary>
/// <c>VeredictosInbound</c> sin consumidor en la aplicación (<c>AnadeVeredictosInbound</c>, B-22 PR 1): la tabla existe,
/// pero <c>cae_app_runtime</c> solo tiene SELECT. El INSERT y el UPDATE de las columnas de la transición llegan con la PR 2,
/// junto a su Command con comprobación de cartera. Las pruebas del disparador y de los CHECK fijan sus reglas para ese día, y
/// para eso conceden la escritura al runtime con la cadena de pruebas, que es superusuario, solo en su propia base: cada
/// prueba crea y borra la suya (<see cref="BaseDatosPostgresDePruebas.CadenaConexionUnica"/>), así que la concesión no llega a
/// otra prueba. Es el mismo patrón que <c>FuncionesInboundSinConsumidorDePrueba</c> para las funciones.
/// </summary>
internal static class VeredictosInboundSinConsumidorDePrueba
{
    // Lo que la PR 2 concederá: INSERT y UPDATE solo de la transición; nunca DELETE.
    private const string Escritura =
        """
        GRANT INSERT ON TABLE public."VeredictosInbound" TO cae_app_runtime;
        GRANT UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" TO cae_app_runtime;
        """;

    public static async Task ConcederEscrituraAlRuntimeAsync(string cadena)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(Escritura, conexion);
        await comando.ExecuteNonQueryAsync();
    }
}
