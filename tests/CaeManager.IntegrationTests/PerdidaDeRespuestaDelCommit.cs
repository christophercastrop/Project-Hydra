using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CaeManager.IntegrationTests;

/// <summary>Falla una vez después del COMMIT real, con opción de intercalar otra escritura antes del reintento.</summary>
internal sealed class PerdidaDeRespuestaDelCommit(Func<Task>? despuesDeConfirmar = null) : DbTransactionInterceptor
{
    public bool Provocada { get; private set; }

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
        throw new TimeoutException("Respuesta del COMMIT perdida después de confirmar.");
    }
}
