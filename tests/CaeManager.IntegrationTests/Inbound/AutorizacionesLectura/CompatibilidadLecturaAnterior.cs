using CaeManager.Migrations.PostgreSQL.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

// Solo en el clon desechable de las pruebas que reproducen la versión anterior.
// Se ejecuta el Down real para comprobar también sus permisos.
internal static class CompatibilidadLecturaAnterior
{
    internal static async Task RestaurarAsync(string cadena)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        var sql = new RetiraLecturasIniciales().DownOperations.OfType<SqlOperation>().Single().Sql;
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }
}
