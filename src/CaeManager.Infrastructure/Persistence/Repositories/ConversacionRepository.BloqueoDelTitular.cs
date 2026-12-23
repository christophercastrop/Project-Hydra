using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public partial class ConversacionRepository
{
    /// <summary>
    /// Un UPDATE que renueva la versión: la base evalúa la condición sobre la fila ya bloqueada (si otro la tenía, espera a que
    /// confirme y la vuelve a evaluar) y retiene el bloqueo hasta el final de la transacción. Fuera de una se soltaría al terminar
    /// la sentencia y no protegería nada. Con el bloqueo solo no bastaría: una reasignación que lo espera encontraría después la
    /// versión con la que se cargó y prosperaría. Pasa por el filtro de Tenant y la RLS, y no por <c>AuditoriaInterceptor</c>: de
    /// la conversación no cambia ningún dato, y el alta del mensaje se audita al guardarlo.
    /// </summary>
    public async Task<bool> BloquearSiConservaTitularAsync(Conversacion conversacion, CancellationToken cancellationToken = default)
    {
        var version = Guid.NewGuid();
        var bloqueada = await BloquearAsync(
            dbContext.Conversaciones.Where(c => c.Id == conversacion.Id && c.ClienteId == conversacion.ClienteId
                && c.EmpresaId == conversacion.EmpresaId && c.Estado != EstadoConversacion.Cerrada),
            version, cancellationToken);

        // La sentencia no pasa por el ChangeTracker: la copia rastreada seguiría con la versión que ya no está en la base, y
        // cualquier guardado posterior de su fila en esta transacción chocaría consigo mismo.
        if (bloqueada && dbContext.Entry(conversacion) is { State: not EntityState.Detached } entrada)
        {
            var rastreada = entrada.Property(c => c.Version);
            rastreada.CurrentValue = version;
            rastreada.OriginalValue = version;
            rastreada.IsModified = false;
        }

        return bloqueada;
    }

    /// <summary>La misma sentencia que <see cref="BloquearSiConservaTitularAsync"/>, solo por Id.</summary>
    public Task<bool> BloquearYRenovarVersionAsync(Guid conversacionId, CancellationToken cancellationToken = default) =>
        BloquearAsync(dbContext.Conversaciones.Where(c => c.Id == conversacionId), Guid.NewGuid(), cancellationToken);

    private async Task<bool> BloquearAsync(IQueryable<Conversacion> conversacion, Guid version, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo de la conversación necesita una transacción abierta.");

        return await conversacion.ExecuteUpdateAsync(s => s.SetProperty(c => c.Version, version), cancellationToken) == 1;
    }
}
