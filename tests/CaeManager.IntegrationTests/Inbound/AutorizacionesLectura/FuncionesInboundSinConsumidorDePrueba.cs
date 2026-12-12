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

    // Solo para reproducir trazas históricas y probar el cuerpo de la v1. La identidad propietaria ya tiene
    // EXECUTE y firma el contexto de la lectura sin devolverle el permiso a cae_app_runtime.
    public static async Task<int> LeerAsignacionesV1ComoPropietarioAsync(
        string cadena, Guid tenant, Guid usuario, Guid contrato,
        System.Data.IsolationLevel aislamiento = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(aislamiento);
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);
        await using var comando = new NpgsqlCommand(
            "SELECT count(*)::int FROM public.app_inbound_tce_asignaciones_del_contrato(@contrato)", conexion, transaccion);
        comando.Parameters.AddWithValue("contrato", contrato);
        var filas = (int)(await comando.ExecuteScalarAsync())!;
        await transaccion.CommitAsync();
        return filas;
    }

    public static async Task ConcederAlRuntimeAsync(string cadena, string firma)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION {firma} TO cae_app_runtime;", conexion);
        await comando.ExecuteNonQueryAsync();
    }
}
