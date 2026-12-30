using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound;

internal static class ReversionInboundDePrueba
{
    // Se ejecutan las guardas reales del Down en la base aislada de la prueba.
    // La transacción se revierte incluso si la guarda deja de rechazar los datos.
    internal static async Task ExigirRechazoAsync(string cadena, Migration turno, string motivo)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        async Task EjecutarGuardasAsync()
        {
            foreach (var operacion in turno.DownOperations.TakeWhile(o => o is SqlOperation).Cast<SqlOperation>())
            {
                await using var orden = new NpgsqlCommand(operacion.Sql, conexion, transaccion);
                await orden.ExecuteNonQueryAsync();
            }
        }

        var fallo = await FluentActions.Awaiting(EjecutarGuardasAsync).Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        fallo.Which.MessageText.Should().Be(motivo);
        await transaccion.RollbackAsync();
    }
}
