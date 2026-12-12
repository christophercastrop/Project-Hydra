using CaeManager.Application.Common;

namespace CaeManager.Application.Tests.Inbound;

internal sealed class UsuarioLecturaInboundFalso(PapelActivo papel = PapelActivo.TenantDeOrigen, string? rol = "GestorCae")
    : CurrentUserServiceFalso(rol: rol), ICurrentUserService
{
    public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
}
