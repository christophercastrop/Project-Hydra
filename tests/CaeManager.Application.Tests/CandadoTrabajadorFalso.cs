using CaeManager.Application.Common;

namespace CaeManager.Application.Tests;

internal sealed class CandadoTrabajadorFalso : ICandadoTrabajador
{
    public Task<bool> TomarAsync(IReadOnlyCollection<Guid> trabajadores, CancellationToken cancellationToken) =>
        Task.FromResult(true);
}
