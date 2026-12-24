using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// Provoca un conflicto de versión real, una sola vez: justo antes del guardado que modifica la fila <paramref name="id"/>,
/// otra conexión, con el contexto que da <paramref name="crearOtroContexto"/>, le renueva la versión.
/// </summary>
internal sealed class ConflictoDeVersionAlGuardar<T>(Func<CaeManagerDbContext> crearOtroContexto, Guid id)
    : SaveChangesInterceptor
    where T : EntidadBase
{
    public bool Provocado { get; private set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Provocado && eventData.Context!.ChangeTracker.Entries<T>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Id == id))
        {
            Provocado = true;
            await using var otra = crearOtroContexto();
            await otra.Set<T>().IgnoreQueryFilters().Where(fila => fila.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(fila => fila.Version, Guid.NewGuid()), cancellationToken);
        }

        return result;
    }
}
