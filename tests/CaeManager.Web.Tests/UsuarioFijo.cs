using CaeManager.Application.Common;

namespace CaeManager.Web.Tests;

/// <summary>Doble de <see cref="ICurrentUserService"/> para pantallas que solo necesitan saber quién mira.</summary>
internal sealed class UsuarioFijo(Guid id) : ICurrentUserService
{
    public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(id);
    public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
    public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
    public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
    public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
}