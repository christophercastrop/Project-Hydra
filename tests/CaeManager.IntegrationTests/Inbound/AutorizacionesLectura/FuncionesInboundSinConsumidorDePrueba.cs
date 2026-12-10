using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Las funciones <c>app_inbound_*</c> sin consumidor en la aplicación (<c>EndureceFuncionesDefinerInbound</c>): existen, pero
/// ningún rol de aplicación tiene <c>EXECUTE</c>, así que <c>cae_app_runtime</c> recibe 42501 al llamarlas. Lo fija cada
/// prueba que se llama «…sin consumidor…», sobre la base recién migrada. Las demás pruebas de esas funciones fijan sus reglas
/// para el día que vuelvan a tener consumidor, y para eso conceden <c>EXECUTE</c> al runtime con la cadena de pruebas, que
/// es superusuario, solo en su propia base: cada prueba crea y borra la suya
/// (<see cref="BaseDatosPostgresDePruebas.CadenaConexionUnica"/>), así que la concesión no llega a otra prueba. Los
/// veredictos (<c>app_inbound_tec_veredictos()</c>) ya no están aquí: <c>LecturaVeredictosTecPorAsignacion</c> les dio
/// consumidor y les devolvió <c>EXECUTE</c>.
/// </summary>
internal static class FuncionesInboundSinConsumidorDePrueba
{
    public const string TenantsTecConLectura = "public.app_inbound_tce_tenants_tec_con_lectura()";
    public const string CupoContrato = "public.app_inbound_tec_cupo_contrato(uuid)";

    // B-29, PR 1: sin consumidor todavía; el GRANT al runtime llega con la PR de Application.
    public const string InformacionCentroTec = "public.app_inbound_tec_informacion_centro()";
    public const string ArchivoInformacionCentroTec = "public.app_inbound_tec_archivo_informacion_centro(uuid)";
    public const string AcusarInformacionCentroTec = "public.app_inbound_tec_acusar_informacion_centro(uuid,text,text)";

    public static async Task ConcederAlRuntimeAsync(string cadena, string firma)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION {firma} TO cae_app_runtime;", conexion);
        await comando.ExecuteNonQueryAsync();
    }
}
