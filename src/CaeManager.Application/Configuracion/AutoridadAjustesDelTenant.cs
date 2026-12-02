using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Configuracion;

/// <summary>
/// Quién cambia los ajustes de todo el Tenant que se editan en <c>/configuracion</c> (umbrales documentales,
/// jornada y medición de tiempos, presupuesto de IA y encendido de las automatizaciones): la misma regla que la
/// puerta de la página, <c>[Authorize(Roles = Administrador)]</c> en <c>Configuracion.razor</c>, repetida aquí en
/// Application para que no dependa de por dónde llegue el Command (ASVS 4.0.3 V4.1.1, V4.1.3).
/// <c>AutorizacionEscrituraBehavior</c> deja escribir a cualquier rol con escritura, Gestor CAE y Dirección CAE
/// incluidos; esta guarda estrecha esos Commands al Administrador.
///
/// <para>
/// El rol es el <b>efectivo</b> (<see cref="ICurrentUserService.ObtenerRolEfectivoAsync"/>), el mismo que
/// <c>RolEfectivoDelWorkspaceMiddleware</c> pone en el principal antes de que conteste la puerta de la página: en el
/// Tenant de origen, el de la sesión; en un Workspace operativo derivado por Asignación de Operación, el perfil de
/// origen mientras la operación siga autorizando ese Tenant (decisión del 2026-10-20: el Administrador del Operador
/// CAE externo es Administrador en los Tenants beneficiarios); null bajo una Sesión Privilegiada de un Actor de
/// Plataforma TALVEG o sin asignación viva, y entonces no pasa. No se lee el rol de origen de Identity.
/// </para>
///
/// <para>
/// No es la regla de <see cref="AutoridadSeguridadAcceso"/> ni la de <see cref="AutoridadPlazoRetencionDocumentos"/>,
/// más estrictas a propósito (Administrador del Tenant leído en la base): esas dos deciden la seguridad de acceso y
/// qué datos se proponen destruir, y las responde solo el Tenant propietario.
/// </para>
///
/// <para>
/// Límite conocido: en el Tenant de origen el rol efectivo sale del principal del circuito, así que un Administrador
/// degradado lo conserva hasta que la revalidación periódica del circuito invalida la sesión, igual que ante la
/// puerta de la página.
/// </para>
/// </summary>
public static class AutoridadAjustesDelTenant
{
    private const string RolAdministrador = "Administrador";

    public static readonly Error SoloAdministrador = Error.Crear(
        "Configuracion.SoloAdministrador",
        "Solo el Administrador de esta organización puede cambiar su configuración.");

    public static async Task<bool> PuedeEditarAsync(ICurrentUserService currentUserService) =>
        await currentUserService.ObtenerRolEfectivoAsync() == RolAdministrador;
}
