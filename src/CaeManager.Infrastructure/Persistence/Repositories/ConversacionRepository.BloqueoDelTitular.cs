using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class ConversacionRepository
{
    /// <summary>
    /// Un UPDATE que deja la versión como estaba: la base evalúa la condición sobre la fila ya bloqueada (si otro la tenía, espera
    /// a que confirme y la vuelve a evaluar) y retiene el bloqueo hasta el final de la transacción. Fuera de una se soltaría al
    /// terminar la sentencia y no protegería nada. Pasa por el filtro de Tenant y la RLS.
    /// </summary>
    public async Task<bool> BloquearSiConservaTitularAsync(Conversacion conversacion, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo de la conversación necesita una transacción abierta.");

        var (id, clienteId, empresaId) = (conversacion.Id, conversacion.ClienteId, conversacion.EmpresaId);
        return await dbContext.Conversaciones
            .Where(c => c.Id == id && c.ClienteId == clienteId && c.EmpresaId == empresaId && c.Estado != EstadoConversacion.Cerrada)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Version, c => c.Version), cancellationToken) == 1;
    }
}
