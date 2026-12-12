using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace CaeManager.IntegrationTests;

/// <summary>Falla una vez después del COMMIT real, con opción de intercalar otra escritura antes del reintento.</summary>
internal sealed class PerdidaDeRespuestaDelCommit(
    Func<Task>? despuesDeConfirmar = null, bool fallarPrimerIntento = false, bool romperConexion = false)
    : DbTransactionInterceptor
{
    public bool Provocada { get; private set; }
    public bool ConexionRota { get; private set; }
    public int IntentosDeConfirmacion { get; private set; }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        IntentosDeConfirmacion++;
        if (fallarPrimerIntento && IntentosDeConfirmacion == 1)
            throw new TimeoutException("Fallo transitorio antes de enviar el primer COMMIT.");
        return ValueTask.FromResult(result);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (Provocada) return;
        Provocada = true;
        if (despuesDeConfirmar is not null)
        {
            // La segunda llamada debe abrir su propio ámbito de aprovisionamiento y su propia
            // estrategia de EF, sin heredar los AsyncLocal del comando que acaba de confirmar.
            Task intercalada;
            using (ExecutionContext.SuppressFlow())
                intercalada = Task.Run(despuesDeConfirmar);
            await intercalada;
        }
        if (romperConexion)
        {
            // Solo termina la sesión de esta prueba. Npgsql recibe el error de transporte en la conexión del COMMIT.
            var conexion = (NpgsqlConnection)eventData.Context!.Database.GetDbConnection();
            await using var terminar = new NpgsqlCommand("SELECT pg_terminate_backend(pg_backend_pid())", conexion);
            try
            {
                await terminar.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (NpgsqlException)
            {
                ConexionRota = conexion.FullState == ConnectionState.Broken;
                throw;
            }
        }
        throw new TimeoutException("Respuesta del COMMIT perdida después de confirmar.");
    }
}
