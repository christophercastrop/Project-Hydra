using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tenants;

/// <summary>
/// Las altas exigen administración global vigente y una sesión normal en el Tenant de origen
/// de la cuenta. Un Workspace operativo derivado Outbound no sirve para dar de alta organizaciones.
/// </summary>
public static class ContextoAltaTenant
{
    public static readonly Error FueraDeOrigen = Error.Crear(
        "AltaTenant.FueraDeOrigen", "No se ha creado nada. Vuelve a tu organización para completar el alta.");

    internal static bool EsDeOrigen(Guid? origenId, ITenantActual tenantActual) =>
        origenId is { } id && id != Guid.Empty && tenantActual.TenantId == id;
}
