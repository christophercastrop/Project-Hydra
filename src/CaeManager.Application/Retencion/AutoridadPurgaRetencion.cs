using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Retencion;

/// <summary>
/// Quién consulta el historial y gestiona las purgas por retención (buscar, diagnosticar, avisar, programar, descartar y ejecutar): la misma
/// regla que la puerta de la página, <c>[Authorize(Roles = Administrador)]</c> en <c>Retencion.razor</c>, con el rol
/// efectivo que explica <see cref="AutoridadAjustesDelTenant"/>. La detección diaria de <c>RetencionHostedService</c>
/// llama a <see cref="DeteccionPurgaService"/> sin pasar por los Commands y no tiene usuario que comprobar.
/// </summary>
public static class AutoridadPurgaRetencion
{
    public static readonly Error SoloAdministrador = Error.Crear(
        "Retencion.SoloAdministrador",
        "Solo un Administrador puede gestionar las purgas por retención.");

    public static Task<bool> PuedeGestionarAsync(ICurrentUserService currentUserService) =>
        AutoridadAjustesDelTenant.PuedeEditarAsync(currentUserService);
}
