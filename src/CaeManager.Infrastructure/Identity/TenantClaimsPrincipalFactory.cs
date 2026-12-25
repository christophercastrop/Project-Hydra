using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Identity;

/// <summary>
/// Añade el claim <c>tenant_id</c> al construir el <see cref="ClaimsPrincipal"/>
/// de la sesión (ver Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8, Tenant Resolution Strategy) —
/// se ejecuta en <c>SignInManager.SignInAsync</c> y en cada refresco
/// periódico del ticket de autenticación (mismo ciclo que ya refresca los
/// claims de rol). El valor sale directamente de <c>user.TenantId</c>, ya
/// cargado en memoria — no hace falta una consulta adicional a base de
/// datos, y no hay ningún riesgo de recursión con el filtro global de
/// <c>CaeManagerDbContext</c> (que no se aplica a <c>AspNetUsers</c>). La
/// cuenta llega ya leída: antes de conocer el Tenant, bajo la RLS de
/// <c>AspNetUsers</c>, la resuelve <c>AlmacenUsuarios</c> dentro de
/// <c>AmbitoIdentificacionSinTenant</c> (P1-M1).
///
/// <para>
/// La seguridad de acceso del Tenant (<see cref="TipoClaimMinutosInactividad"/> y la exigencia de
/// segundo factor) sí se consulta: se lee de <see cref="ParametroSistema"/> del Tenant propietario
/// de la cuenta, nunca del Tenant visitado ni del de una Sesión Privilegiada. Un fallo de esa
/// lectura se propaga: sin ella no se decide nada. Un Tenant sin fila rige por los valores por defecto.
/// </para>
/// </summary>
public class TenantClaimsPrincipalFactory(
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole<Guid>> roleManager,
    IOptions<IdentityOptions> optionsAccessor,
    CaeManagerDbContext dbContext)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole<Guid>>(userManager, roleManager, optionsAccessor)
{
    public const string TipoClaimTenantId = "tenant_id";

    /// <summary>El nombre completo de la cuenta, para mostrar. No es autoridad: nada autoriza ni deniega por su valor.</summary>
    public const string TipoClaimNombreCompleto = "nombre_completo";

    /// <summary>
    /// La cuenta tiene una obligación pendiente que la deja a medio activar:
    /// una contraseña temporal sin cambiar, o sin la autenticación en dos pasos
    /// que le exige su rol Administrador (P1-13) o el ajuste de su Tenant.
    ///
    /// <para>
    /// <b>Por qué viaja en el ticket y no se consulta.</b> Lo comprueba un
    /// middleware en cada petición autenticada, y consultar la base ahí pondría
    /// I/O en el camino caliente de todas ellas — lo mismo que
    /// <c>ITenantActual</c> evita a propósito. El valor se recalcula en cada
    /// <c>SignInAsync</c> y en el refresco periódico del ticket que instala
    /// <c>AddIdentityCookies</c>, así que se auto-sana; y los dos flujos que lo
    /// resuelven —cambiar la contraseña y activar 2FA— llaman a
    /// <c>RefreshSignInAsync</c>, de modo que el desbloqueo es inmediato y no
    /// espera a ese refresco.
    /// </para>
    ///
    /// <para>
    /// Si se quedara rancio, se equivoca hacia <b>seguir exigiendo</b> algo ya
    /// cumplido: un incordio, nunca un acceso de más.
    /// </para>
    /// </summary>
    public const string TipoClaimRequiereActivacion = "requiere_activacion";

    /// <summary>
    /// Cuál de las dos obligaciones de <see cref="TipoClaimRequiereActivacion"/>
    /// toca cumplir primero, para que quien corte una petición sepa a qué
    /// pantalla mandar a la cuenta. Solo se añade junto a aquel claim. Con las
    /// dos pendientes gana la contraseña, igual que en el guard de
    /// <c>MainLayout</c>. Es una pista de destino, no autoridad: nada
    /// autoriza ni deniega por su valor.
    /// </summary>
    public const string TipoClaimActivacionPendiente = "activacion_pendiente";

    public const string ActivacionPendienteContrasena = "contrasena";
    public const string ActivacionPendienteDosFactores = "2fa";

    /// <summary>
    /// Plazo de inactividad del Tenant propietario de la cuenta, en minutos. Lo lee
    /// <c>CaducidadSesion</c>: un valor ausente, ilegible o fuera de rango vale el plazo por
    /// defecto. Es el Tenant de la cuenta porque la sesión es de la cuenta, aunque esté operando
    /// otro Tenant por la vía de Operación.
    /// </summary>
    public const string TipoClaimMinutosInactividad = "talveg:minutos-inactividad";

    /// <summary>
    /// DEC-36 (REC-099): «permiso específico», no el rol Administrador a
    /// secas — ver <see cref="Policies.ConsultarAccesoDocumentosSensibles"/>.
    /// Solo se añade cuando está concedido (mismo motivo que
    /// <see cref="TipoClaimRequiereActivacion"/>: la política comprueba
    /// presencia del claim, no su valor, así que un claim "false" añadido
    /// siempre sería un permiso de más si alguien lo comprobara mal).
    /// </summary>
    public const string TipoClaimPermisoConsultarAccesoDocumentosSensibles = "permiso_consultar_acceso_documentos_sensibles";

    public override async Task<ClaimsPrincipal> CreateAsync(ApplicationUser user)
    {
        // Fuera de sesión (inicio de sesión, revalidación) no hay Tenant actual: el ámbito es el de la
        // cuenta que Identity acaba de cargar. La clase base lee sus roles dentro de él, para no depender
        // de que AspNetUserRoles deje ver filas sin Tenant. También vale para el ajuste de su Tenant, abajo.
        using var enTenantDeLaCuenta = AmbitoTenantExplicito.Establecer(user.TenantId);
        var principal = await base.CreateAsync(user);

        // La marca del TOTP de la sesión (precondición de abrir una Sesión Privilegiada) nunca sale
        // de la fábrica: un claim guardado en AspNetUserClaims la daría en cada sesión sin código. Solo
        // la ponen SignInManagerCuentaDesactivada al acertar el TOTP y su gancho de revalidación.
        // Lo mismo con el identificador de sesión: un talveg:sid guardado en AspNetUserClaims haría que
        // todas las sesiones de la cuenta compartieran uno, y cerrar una las cerraría todas (o ninguna,
        // si el guardado no tiene fila). Solo lo pone SignInManagerCuentaDesactivada al emitir la cookie.
        // Y la marca de inicio de sesión: guardada, haría «reciente» cada sesión y el alta del TOTP no
        // volvería a pedir la contraseña.
        foreach (var identidadGenerada in principal.Identities)
            foreach (var marca in identidadGenerada.Claims
                         .Where(c => c.Type is SignInManagerCuentaDesactivada.ClaimTotpSesion
                             or SignInManagerCuentaDesactivada.ClaimSid
                             or SignInManagerCuentaDesactivada.ClaimAutenticacionSesion
                             or TipoClaimMinutosInactividad)
                         .ToList())
                identidadGenerada.RemoveClaim(marca);

        if (principal.Identity is not ClaimsIdentity identidad)
            return principal;

        identidad.AddClaim(new Claim(TipoClaimTenantId, user.TenantId.ToString()));

        // Solo para mostrar (el saludo de Inicio): nada autoriza por él. Viaja en el ticket para que el saludo no dependa de
        // releer la cuenta en el DbContext del circuito, que compite con el resto del shell durante la carga.
        if (!string.IsNullOrWhiteSpace(user.NombreCompleto))
            identidad.AddClaim(new Claim(TipoClaimNombreCompleto, user.NombreCompleto));

        if (user.PermisoConsultarAccesoDocumentosSensibles)
            identidad.AddClaim(new Claim(TipoClaimPermisoConsultarAccesoDocumentosSensibles, "true"));

        // El rol se lee del principal que acaba de construir la clase base: es
        // el rol ALMACENADO de la cuenta, no el efectivo de un workspace
        // delegado. Es el correcto para esto — la 2FA es una propiedad de la
        // cuenta, y quien es Administrador en su tenant debe tenerla aunque
        // ahora mismo esté operando otro como Consulta.
        var esAdministrador = principal.IsInRole(Roles.Administrador);
        var ajuste = await LeerSeguridadAccesoAsync(user.TenantId);

        identidad.AddClaim(new Claim(TipoClaimMinutosInactividad, ajuste.Minutos.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        if (user.DebeCambiarContrasena || ((esAdministrador || ajuste.ExigeTodos) && !user.TwoFactorEnabled))
        {
            identidad.AddClaim(new Claim(TipoClaimRequiereActivacion, "true"));
            identidad.AddClaim(new Claim(
                TipoClaimActivacionPendiente,
                user.DebeCambiarContrasena ? ActivacionPendienteContrasena : ActivacionPendienteDosFactores));
        }

        return principal;
    }

    // Dentro del ámbito de la cuenta que abre CreateAsync. Sin fila valen los valores por defecto.
    private async Task<(int Minutos, bool ExigeTodos)> LeerSeguridadAccesoAsync(Guid tenantId)
    {
        var ajuste = await dbContext.ParametrosSistema
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .Select(p => new { p.MinutosInactividadSesion, p.ExigeSegundoFactorTodosLosPerfiles })
            .SingleOrDefaultAsync();

        return ajuste is null
            ? (ParametroSistema.MinutosInactividadSesionPorDefecto, false)
            : (ParametroSistema.MinutosInactividadSesionVigentes(ajuste.MinutosInactividadSesion), ajuste.ExigeSegundoFactorTodosLosPerfiles);
    }
}
