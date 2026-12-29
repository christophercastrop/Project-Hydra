using System.Diagnostics;
using CaeManager.Application.Common;

namespace CaeManager.Infrastructure.Persistence;

public sealed class CandadoTrabajador(CaeManagerDbContext contexto, IInvalidadorAlcance? invalidador = null)
    : ICandadoTrabajador
{
    public async Task<bool> TomarAsync(IReadOnlyCollection<Guid> trabajadores, CancellationToken cancellationToken)
    {
        if (contexto.Database.CurrentTransaction is null || contexto.TenantPropietarioId is not { } tenantId)
            throw new InvalidOperationException("El candado de Trabajador requiere una transacción y un Tenant propietario.");

        // El lote comparte un único tope de espera y toma los candados en orden estable.
        var inicio = Stopwatch.GetTimestamp();
        foreach (var id in trabajadores.Distinct().Order())
        {
            if (!await CandadoDeTenantConTope.TomarAsync(contexto, $"app.trabajador_tecnico:{tenantId}:{id}",
                Stopwatch.GetElapsedTime(inicio), cancellationToken))
                return false;
        }

        invalidador?.Invalidar();
        return true;
    }
}
