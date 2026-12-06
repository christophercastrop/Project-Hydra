using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// La confirmación del Tenant TCE de las asignaciones de un Tenant TEC, para las pruebas que necesitan la lectura abierta.
/// Las asignaciones nacen pendientes y <c>cae_app_runtime</c> no puede confirmarlas (asignaciones confirmables, PR 1); la
/// función del Tenant TCE llega en la PR 2. Hasta entonces se confirma con la cadena de pruebas, que es superusuario.
/// </summary>
internal static class ConfirmacionAsignacionesDePrueba
{
    public static async Task<int> ConfirmarPendientesAsync(string cadena, Guid tenantTec)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Confirmada', "DecididaEnUtc" = now()
             WHERE "TenantId" = @tenant AND "Estado" = 'PendienteDeConfirmar' AND "RetiradaEnUtc" IS NULL
            """, conexion);
        comando.Parameters.AddWithValue("tenant", tenantTec);
        return await comando.ExecuteNonQueryAsync();
    }
}
