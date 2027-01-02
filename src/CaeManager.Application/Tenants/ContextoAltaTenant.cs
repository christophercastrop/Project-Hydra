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

    public static readonly Error SinDobleFactor = Error.Crear(
        "AltaTenant.SinDobleFactor", "Activa la verificación en dos pasos para generar el enlace de activación.");

    public static readonly Error TotpNoVerificado = Error.Crear(
        "AltaTenant.TotpNoVerificado", "Vuelve a iniciar sesión con el código de tu aplicación de autenticación.");

    // El Actor de Plataforma TALVEG recibe el enlace del primer Administrador tanto
    // en el alta como al renovarlo. Comprobar su cuenta antes de cambiar de Tenant.
    internal static async Task<Error?> ComprobarSegundoFactorAsync(ICurrentUserService usuario)
    {
        if (!await usuario.TieneDobleFactorActivoAsync())
            return SinDobleFactor;

        return await usuario.SuperoTotpEnSesionAsync() ? null : TotpNoVerificado;
    }

    public static bool EsDeOrigen(Guid? origenId, ITenantActual tenantActual) =>
        origenId is { } id && id != Guid.Empty && tenantActual.TenantId == id;
}
