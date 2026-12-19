using CaeManager.Application.Common;

namespace CaeManager.Application.Tests.Inbound;

internal sealed class UsuarioLecturaInboundFalso(PapelActivo papel = PapelActivo.TenantDeOrigen, string? rol = "GestorCae",
    Guid? usuarioId = null) : CurrentUserServiceFalso(usuarioId, rol), ICurrentUserService
{
    public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
}
