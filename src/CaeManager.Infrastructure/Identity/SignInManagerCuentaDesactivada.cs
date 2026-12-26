using System.Globalization;
using System.Security.Claims;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Seguridad;
using CaeManager.Infrastructure.Seguridad;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Identity;

/// <summary>
/// <c>SignInManager</c> que hace que <b>desactivar una cuenta corte sus
/// sesiones</b>, no solo el inicio de sesión nuevo con contraseña.
///
/// <para>
/// Antes, «Desactivar» solo escribía <c>LockoutEnd = MaxValue</c>: impedía
/// entrar de nuevo, pero la cookie ya emitida (14 días deslizante) y el
/// circuito de Blazor ya conectado seguían leyendo, exportando y escribiendo,
/// porque el validador del security stamp compara únicamente el stamp
/// (auditoría de seguridad 2026-09-20). Este tipo reúne los dos puntos únicos
/// por los que pasa toda sesión de cookie:
/// </para>
///
/// <list type="bullet">
/// <item><b>Validación</b> — <see cref="ValidateSecurityStampAsync(ApplicationUser?, string?)"/>
/// la usa el <c>SecurityStampValidator</c> de la cookie, y el proveedor de
/// autenticación del circuito (<c>ProveedorAutenticacionRevalidada</c>) llega
/// aquí por <see cref="IVigenciaSesionCuenta"/> salvo en una Sesión Privilegiada,
/// donde esa misma pregunta la responde <c>app_cuenta_firmada_vigente</c>: una
/// cuenta desactivada deja de validar aunque su stamp coincida (cubre también
/// cuentas desactivadas antes de rotar el stamp al desactivar).</item>
/// <item><b>Emisión</b> — <see cref="SignInWithClaimsAsync(ApplicationUser, AuthenticationProperties?, IEnumerable{Claim})"/>
/// es a donde llegan <c>SignInAsync</c>, <c>RefreshSignInAsync</c> y el
/// callback de Microsoft (que no comprueba bloqueo). Sin este freno, una
/// cuenta desactivada con cookie aún sin revalidar cambiaba su contraseña,
/// <c>RefreshSignInAsync</c> le emitía una cookie nueva con el stamp nuevo, y
/// repetirlo cada menos de un intervalo la mantenía dentro para siempre.</item>
/// </list>
///
/// <para>
/// <b>Sello de la cookie.</b> Entre dos revalidaciones la cookie no se compara con la base, y una que
/// escapó a la revocación de un cambio de credencial sigue autenticando. Reemitirla con el sello nuevo
/// la dejaría viva, así que ninguna cookie nueva sale con un sello distinto del de la base: una sesión
/// nueva lo comprueba antes y después de registrar su fila, y un refresco exige además que la cookie
/// llevara el sello vigente o el que esta misma petición acaba de sustituir
/// (<see cref="SelloSeguridadCuenta"/>). Quien rota el sello fuera de un refresco (generar la clave del
/// autenticador) debe refrescar en esa misma petición: en otra posterior su cookie ya estaría obsoleta y
/// dejaría de poder refrescarse. Un inicio rechazado así no es un inicio correcto: sale como
/// <see cref="SignInResult.NotAllowed"/> y consta como rechazado (<see cref="InicioRechazadoPorSello"/>).
/// </para>
///
/// <para>
/// <b>Identificador de sesión (<see cref="ClaimSid"/>).</b> Cada emisión nueva de la cookie
/// lleva un identificador aleatorio de sesión, registrado en <c>SesionesUsuario</c>
/// (<see cref="IRegistroSesionesUsuario"/>); <c>RefreshSignInAsync</c> y la revalidación
/// periódica conservan el de la cookie. La validación exige que la cookie lo lleve y que su
/// sesión siga sin revocar: cerrar sesión revoca solo esa sesión, y una copia de la cookie deja
/// de valer en la siguiente revalidación. Una cookie emitida antes de este cambio no lo lleva y
/// se rechaza: al desplegarlo, todos vuelven a iniciar sesión una vez.
/// </para>
///
/// No toca autorización de datos, RLS ni roles: solo decide si hay o no un
/// principal autenticado. Sin principal, <c>TenantActual.TenantId</c> es nulo
/// y el filtro global de EF deniega, como con cualquier petición anónima.
/// </summary>
public class SignInManagerCuentaDesactivada(
    UserManager<ApplicationUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<ApplicationUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<ApplicationUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<ApplicationUser> confirmation,
    IVigilanciaInicioSesion vigilancia,
    IRegistroSesionesUsuario sesiones,
    VerificacionContrasenaFicticia contrasenaFicticia,
    ISelloSeguridadCuenta sellos,
    IEstadoOperativoTenant estadoOperativo)
    : SignInManager<ApplicationUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    /// <summary>
    /// Tipo del claim con el identificador de sesión (Guid en formato <c>N</c>). Con prefijo propio y
    /// no <c>sid</c> a secas: ese nombre lo usan los tokens de Entra ID para su propia sesión. Solo lo
    /// escribe este tipo; cualquier otro que llegue se descarta.
    /// </summary>
    public const string ClaimSid = "talveg:sid";

    /// <summary>El identificador de sesión del principal, o nulo si no lleva uno legible.</summary>
    public static Guid? LeerSid(ClaimsPrincipal? principal) =>
        principal?.FindFirst(ClaimSid)?.Value is { } valor
        && Guid.TryParseExact(valor, "N", out var sid)
        && sid != Guid.Empty
            ? sid
            : null;

    /// <summary>
    /// Punto de entrada de la validación periódica de la cookie y del circuito fuera de
    /// una Sesión Privilegiada (<see cref="IVigenciaSesionCuenta"/>): busca
    /// la cuenta por el <c>Id</c> del principal. En el <c>SecurityStampValidator</c>
    /// de la cookie todavía no hay <c>HttpContext.User</c> y por tanto tampoco Tenant,
    /// y <c>AspNetUsers</c> tiene RLS (P1-M1): sin
    /// <see cref="AmbitoIdentificacionSinTenant"/> la cuenta no se encontraría y la
    /// sesión moriría en el primer refresco. Con Tenant en el contexto (el circuito
    /// ya autenticado) el ámbito no cambia nada: la cuenta se lee por la rama de la
    /// propia cuenta de la política.
    ///
    /// <para>
    /// Además del sello y de la desactivación, exige el identificador de sesión y que su sesión
    /// siga sin revocar (<c>app_sesion_vigente</c>, sin Tenant). Los dos revalidadores, el de la
    /// cookie y el del circuito, comparten intervalo
    /// (<see cref="SecurityStampValidatorOptions.ValidationInterval"/>).
    /// </para>
    /// </summary>
    public override async Task<ApplicationUser?> ValidateSecurityStampAsync(ClaimsPrincipal? principal)
    {
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();
        var usuario = await base.ValidateSecurityStampAsync(principal);
        if (usuario is null)
            return null;

        if (LeerSid(principal) is not { } sid)
        {
            Logger.LogWarning("Sesión rechazada: la cookie de la cuenta {UsuarioId} no lleva identificador de sesión.", usuario.Id);
            return null;
        }

        if (!await sesiones.EstaVigenteAsync(usuario.Id, sid))
        {
            Logger.LogWarning("Sesión rechazada: la sesión de la cuenta {UsuarioId} está revocada o no existe.", usuario.Id);
            return null;
        }

        return usuario;
    }

    public override async Task<bool> ValidateSecurityStampAsync(ApplicationUser? user, string? securityStamp)
    {
        if (user is not null && user.EstaDesactivada(DateTimeOffset.UtcNow))
        {
            Logger.LogWarning("Sesión rechazada: la cuenta {UsuarioId} está desactivada.", user.Id);
            return false;
        }

        if (user is not null && await estadoOperativo.EstaSuspendidoAsync(user.TenantId))
        {
            Logger.LogWarning("Sesión rechazada: el Tenant {TenantId} de la cuenta {UsuarioId} está suspendido.", user.TenantId, user.Id);
            return false;
        }

        return await base.ValidateSecurityStampAsync(user, securityStamp);
    }

    /// <summary>
    /// La cookie de dos pasos puede sobrevivir a la suspensión: sin este corte, el segundo paso (y, tras Microsoft,
    /// la vinculación que guarda) seguiría adelante con una cuenta que ya no puede entrar.
    /// </summary>
    public override async Task<ApplicationUser?> GetTwoFactorAuthenticationUserAsync()
    {
        var usuario = await base.GetTwoFactorAuthenticationUserAsync();
        return usuario is not null && await estadoOperativo.EstaSuspendidoAsync(usuario.TenantId) ? null : usuario;
    }

    /// <summary>
    /// Una cuenta con la verificación en dos pasos activada pasa siempre por el segundo paso: lo decide solo la
    /// cuenta, no los proveedores disponibles. Sin ninguno, el segundo paso no acepta ningún código.
    /// </summary>
    public override async Task<bool> IsTwoFactorEnabledAsync(ApplicationUser user) =>
        UserManager.SupportsUserTwoFactor && await UserManager.GetTwoFactorEnabledAsync(user);

    /// <summary>Lo pone <see cref="RefreshSignInAsync"/> mientras refresca una sesión que entró por Microsoft.</summary>
    private bool _conservarMarcaSso;

    /// <summary>
    /// Instante (segundos Unix, UTC) en que esta sesión superó el TOTP de TALVEG. Lo pone
    /// <see cref="TwoFactorAuthenticatorSignInAsync"/> al acertar el código y lo conserva
    /// <see cref="RefreshSignInAsync"/> con su valor original: refrescar la cookie no rejuvenece
    /// la verificación. Un segundo factor recordado en el navegador o un código de recuperación
    /// no la ponen, así que la apertura de una Sesión Privilegiada falla en cerrado.
    /// </summary>
    public const string ClaimTotpSesion = "talveg:totp_sesion";

    /// <summary>Antigüedad máxima del TOTP de la sesión para abrir una Sesión Privilegiada.</summary>
    public static readonly TimeSpan VentanaTotpReciente = TimeSpan.FromHours(12);

    /// <summary>Margen de reloj admitido para una marca con instante futuro.</summary>
    private static readonly TimeSpan MargenRelojTotp = TimeSpan.FromMinutes(5);

    private string? _marcaTotpConservada;
    private bool _verificandoTotp;

    /// <summary>
    /// Si <paramref name="principal"/> superó el TOTP hace como mucho <see cref="VentanaTotpReciente"/>.
    /// Falla en cerrado: sin marca, con un valor que no es un instante, o con un instante futuro
    /// más allá del margen de reloj.
    /// </summary>
    public static bool TotpEsReciente(ClaimsPrincipal? principal, DateTimeOffset ahora) =>
        MarcaEsReciente(principal, ClaimTotpSesion, VentanaTotpReciente, ahora);

    /// <summary>
    /// Instante (segundos Unix, UTC) en que se completó un inicio de sesión interactivo de esta cookie. Lo
    /// pone <see cref="SignInWithClaimsAsync"/> solo al emitir una sesión nueva y solo si la persona acaba
    /// de autenticarse ante TALVEG (<see cref="InicioConcedeMarcaReciente"/>): la contraseña del login o el
    /// TOTP de TALVEG. Un inicio con Microsoft no la lleva nunca, tampoco el que vuelve de un desafío con
    /// <c>prompt=login</c>: puede ser un SSO silencioso de un navegador desatendido (#1831, decisión de
    /// 2026-11-11), y Entra no acredita que una autenticación responda a un desafío concreto, porque su
    /// <c>auth_time</c> es el de la última autenticación y no el de ese desafío (decisión A de 2026-12-01: fallo
    /// cerrado hasta que el Acceso Condicional acredite la reautenticación). La conservan con
    /// su valor original <see cref="RefreshSignInAsync"/> y la revalidación periódica
    /// (<see cref="ConservarMarcaAutenticacionAlRevalidar"/>), que nunca la crean: refrescar la cookie no
    /// rejuvenece la autenticación. Ninguno de los dos la conserva en una sesión de Microsoft
    /// (<see cref="EsSesionDeMicrosoft"/>): no se distingue la que concedió el TOTP de TALVEG de la que llevan
    /// las cookies de Microsoft emitidas antes de la decisión A, y nada la acepta en una sesión así. Lo usa el
    /// alta del TOTP para no volver a pedir la contraseña a quien acaba de introducirla en el login (ASVS 4.0.3
    /// V2.5, V3.7.1); esa alta deniega antes cualquier sesión de Microsoft.
    /// </summary>
    public const string ClaimAutenticacionSesion = "talveg:autenticado_en";

    /// <summary>
    /// Si la sesión nueva que se emite con <paramref name="claims"/> viene de un inicio interactivo y lleva por
    /// tanto la marca de autenticación reciente. Un inicio sin Microsoft es el de la contraseña (con o sin
    /// segundo factor) y lo es siempre. Uno con Microsoft (el proveedor externo, o la marca de inicio con SSO)
    /// solo lo es si la persona acaba de superar el TOTP de TALVEG en esta misma petición: entonces la marca la
    /// concede ese TOTP, no Microsoft. Sin él no hay marca, venga o no de un desafío con <c>prompt=login</c>
    /// (decisión A de 2026-12-01). Solo decide sobre una sesión nueva: un refresco no la crea nunca
    /// (<see cref="RefreshSignInAsync"/>).
    /// </summary>
    public static bool InicioConcedeMarcaReciente(IEnumerable<Claim> claims, bool totpEnEstaPeticion)
    {
        ArgumentNullException.ThrowIfNull(claims);
        return !EsInicioConMicrosoft(claims) || totpEnEstaPeticion;
    }

    /// <summary>
    /// Si la sesión de <paramref name="principal"/> entró por Microsoft: lleva el proveedor externo de Microsoft
    /// como método de autenticación o la marca de inicio con SSO. Una sesión así no conserva nunca la marca de
    /// autenticación reciente al refrescarse ni al revalidarse, y el alta del TOTP la deniega antes de mirar esa
    /// marca: una cookie de Microsoft emitida cuando el inicio con Microsoft aún la concedía no se distingue de
    /// la que concedió el TOTP de TALVEG (decisión A de 2026-12-01).
    /// </summary>
    public static bool EsSesionDeMicrosoft(ClaimsPrincipal? principal) =>
        principal is not null && EsInicioConMicrosoft(principal.Claims);

    private static bool EsInicioConMicrosoft(IEnumerable<Claim> claims) =>
        claims.Any(c =>
            (c.Type == ClaimTypes.AuthenticationMethod && c.Value == AzureAdOptions.Esquema)
            || (c.Type == RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin
                && c.Value == RestriccionLoginLocalClaimsTransformation.MetodoLoginSso));

    /// <summary>Antigüedad máxima del inicio de sesión para tratarlo como una autenticación reciente.</summary>
    public static readonly TimeSpan VentanaAutenticacionReciente = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Si el inicio de sesión de <paramref name="principal"/> se completó hace como mucho
    /// <see cref="VentanaAutenticacionReciente"/>. Falla en cerrado igual que <see cref="TotpEsReciente"/>:
    /// una cookie emitida antes de existir la marca no la lleva y no cuenta como reciente.
    /// </summary>
    public static bool AutenticacionEsReciente(ClaimsPrincipal? principal, DateTimeOffset ahora) =>
        MarcaEsReciente(principal, ClaimAutenticacionSesion, VentanaAutenticacionReciente, ahora);

    private static bool MarcaEsReciente(ClaimsPrincipal? principal, string tipo, TimeSpan ventana, DateTimeOffset ahora)
    {
        if (principal?.FindFirst(tipo)?.Value is not { } valor
            || !long.TryParse(valor, NumberStyles.None, CultureInfo.InvariantCulture, out var segundos)
            || segundos > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return false;

        var verificado = DateTimeOffset.FromUnixTimeSeconds(segundos);
        return verificado <= ahora + MargenRelojTotp && ahora - verificado <= ventana;
    }

    private string? _marcaAutenticacionConservada;

    /// <summary>
    /// Mientras <see cref="RefreshSignInAsync"/> reemite: un refresco no crea nunca la marca de autenticación
    /// reciente, tampoco si su cookie no llevaba un <c>talveg:sid</c> legible y se registra como sesión nueva.
    /// </summary>
    private bool _refrescando;

    /// <summary>
    /// <c>RefreshSignInAsync</c> (cambiar la contraseña, activar el segundo factor, generar la clave del
    /// autenticador) reemite la cookie conservando solo <c>amr</c> y el método de autenticación: perdía la marca
    /// <see cref="RestriccionLoginLocalClaimsTransformation.MetodoLoginSso"/> y un Gestor CAE del Tenant
    /// declarado que había entrado por Microsoft quedaba en Consulta. Se conserva solo si la cookie
    /// autenticada de esta petición ya la traía y es de la misma cuenta; nunca se crea donde no estaba.
    /// </summary>
    public override async Task RefreshSignInAsync(ApplicationUser user)
    {
        var autenticada = await Context.AuthenticateAsync(AuthenticationScheme);
        _conservarMarcaSso = autenticada.Principal is { } actual
            && actual.HasClaim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin,
                RestriccionLoginLocalClaimsTransformation.MetodoLoginSso)
            && UserManager.GetUserId(actual) == user.Id.ToString();
        var mismaCuenta = autenticada.Principal is { } principal
            && UserManager.GetUserId(principal) == user.Id.ToString();
        _marcaTotpConservada = mismaCuenta ? autenticada.Principal!.FindFirst(ClaimTotpSesion)?.Value : null;
        // Una sesión de Microsoft no conserva la marca de autenticación reciente: puede ser la de una cookie
        // emitida cuando el inicio con Microsoft aún la concedía (decisión A de 2026-12-01).
        _marcaAutenticacionConservada = mismaCuenta && !EsSesionDeMicrosoft(autenticada.Principal)
            ? autenticada.Principal!.FindFirst(ClaimAutenticacionSesion)?.Value
            : null;
        // Refrescar la cookie no abre una sesión nueva: conserva su identificador (y con él su
        // revocación). Sin cookie de la misma cuenta, la emisión registra una sesión nueva.
        _sidConservado = mismaCuenta ? LeerSid(autenticada.Principal) : null;
        _selloDeLaCookie = mismaCuenta ? LeerSello(autenticada.Principal) : null;
        _refrescando = true;
        try
        {
            await base.RefreshSignInAsync(user);
        }
        finally
        {
            _refrescando = false;
            _conservarMarcaSso = false;
            _marcaTotpConservada = null;
            _marcaAutenticacionConservada = null;
            _sidConservado = null;
            _selloDeLaCookie = null;
        }
    }

    private Guid? _sidConservado;
    private string? _selloDeLaCookie;

    /// <summary>El sello de seguridad que lleva el principal, o nulo si no lleva ninguno.</summary>
    private string? LeerSello(ClaimsPrincipal? principal) =>
        principal?.FindFirst(Options.ClaimsIdentity.SecurityStampClaimType)?.Value;

    /// <summary>
    /// ¿Es el sello que va a llevar la cookie nueva el que hay en la base? La entidad de la petición pudo
    /// cargarse antes de un cambio de credencial, y no vale compararla consigo misma.
    /// </summary>
    private Task<bool> SelloDeLaCuentaEsElVigenteAsync(ApplicationUser user) =>
        sellos.EsVigenteAsync(user.Id, user.TenantId, user.SecurityStamp);

    /// <summary>
    /// ¿Puede esta cookie heredar el sello de la cuenta? Solo si llevaba el vigente o el que esta misma
    /// petición acaba de rotar. Una cookie con otro sello es una sesión que se quedó atrás en un cambio de
    /// credencial ajeno a ella, aunque su fila no se haya revocado.
    /// </summary>
    private async Task<bool> CookiePuedeRefrescarseAsync(ApplicationUser user)
    {
        var esperado = sellos.RotadoEnEstaPeticion(user.Id, out var anterior) ? anterior : user.SecurityStamp;
        return _selloDeLaCookie is not null
            && string.Equals(_selloDeLaCookie, esperado, StringComparison.Ordinal)
            && await SelloDeLaCuentaEsElVigenteAsync(user);
    }

    /// <summary>
    /// Engancha a <see cref="SecurityStampValidatorOptions.OnRefreshingPrincipal"/> la conservación de la
    /// marca de TOTP, igual que <see cref="RestriccionLoginLocalClaimsTransformation.ConservarMetodoLoginAlRevalidar"/>
    /// con la de Microsoft: el validador de la cookie rehace el principal cada intervalo de revalidación
    /// (60 s por defecto) y sin esto la marca moría en el primer minuto. Copia el valor original de la
    /// cookie validada, de la misma cuenta, sin rejuvenecerlo; nunca la crea donde no estaba.
    /// Respeta un gancho anterior.
    /// </summary>
    public static void ConservarMarcaTotpAlRevalidar(SecurityStampValidatorOptions opciones)
    {
        var anterior = opciones.OnRefreshingPrincipal;
        opciones.OnRefreshingPrincipal = async contexto =>
        {
            if (anterior is not null) await anterior(contexto);
            CopiarMarcaTotp(contexto);
        };
    }

    private static void CopiarMarcaTotp(SecurityStampRefreshingPrincipalContext contexto) =>
        CopiarMarca(contexto, ClaimTotpSesion);

    /// <summary>
    /// Engancha a <see cref="SecurityStampValidatorOptions.OnRefreshingPrincipal"/> la conservación de la
    /// marca de inicio de sesión (<see cref="ClaimAutenticacionSesion"/>), con el mismo criterio que
    /// <see cref="ConservarMarcaTotpAlRevalidar"/>: copia el valor original de la cookie validada, de la
    /// misma cuenta, sin rejuvenecerlo; nunca la crea donde no estaba. Respeta un gancho anterior.
    /// No la copia a una sesión de Microsoft (<see cref="EsSesionDeMicrosoft"/>), venga la marca de donde venga.
    /// </summary>
    public static void ConservarMarcaAutenticacionAlRevalidar(SecurityStampValidatorOptions opciones)
    {
        var anterior = opciones.OnRefreshingPrincipal;
        opciones.OnRefreshingPrincipal = async contexto =>
        {
            if (anterior is not null) await anterior(contexto);
            CopiarMarca(contexto, ClaimAutenticacionSesion, descartarEnSesionDeMicrosoft: true);
        };
    }

    private static void CopiarMarca(
        SecurityStampRefreshingPrincipalContext contexto, string tipo, bool descartarEnSesionDeMicrosoft = false)
    {
        if (contexto.NewPrincipal?.Identity is not ClaimsIdentity nueva) return;
        foreach (var ajena in nueva.FindAll(tipo).ToList())
            nueva.RemoveClaim(ajena);

        var actual = contexto.CurrentPrincipal;
        // La cookie validada o el principal rehecho (con la marca de SSO que copia su propio gancho): basta uno.
        if (descartarEnSesionDeMicrosoft && (EsSesionDeMicrosoft(actual) || EsSesionDeMicrosoft(contexto.NewPrincipal)))
            return;

        if (actual?.FindFirst(tipo)?.Value is { } marca
            && actual.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } cuentaActual
            && cuentaActual == contexto.NewPrincipal.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            nueva.AddClaim(new Claim(tipo, marca));
    }

    /// <summary>
    /// Engancha a <see cref="SecurityStampValidatorOptions.OnRefreshingPrincipal"/> la conservación del
    /// identificador de sesión (<see cref="ClaimSid"/>), con el mismo criterio que
    /// <see cref="ConservarMarcaTotpAlRevalidar"/>: el validador de la cookie rehace el principal cada
    /// intervalo de revalidación, y sin esto la cookie renovada saldría sin identificador y la sesión
    /// moriría en el minuto siguiente. Copia el de la cookie validada, de la misma cuenta; descarta
    /// cualquiera que traiga el principal rehecho y nunca lo crea donde no estaba. Respeta un gancho anterior.
    /// </summary>
    public static void ConservarSidAlRevalidar(SecurityStampValidatorOptions opciones)
    {
        var anterior = opciones.OnRefreshingPrincipal;
        opciones.OnRefreshingPrincipal = async contexto =>
        {
            if (anterior is not null) await anterior(contexto);
            CopiarSid(contexto);
        };
    }

    private static void CopiarSid(SecurityStampRefreshingPrincipalContext contexto)
    {
        if (contexto.NewPrincipal?.Identity is not ClaimsIdentity nueva) return;
        foreach (var ajeno in nueva.FindAll(ClaimSid).ToList())
            nueva.RemoveClaim(ajeno);

        var actual = contexto.CurrentPrincipal;
        if (LeerSid(actual) is { } sid
            && actual!.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } cuentaActual
            && cuentaActual == contexto.NewPrincipal.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            nueva.AddClaim(new Claim(ClaimSid, sid.ToString("N")));
    }

    /// <summary>
    /// Una sesión nueva emitida sobre una cookie de aplicación que todavía vale (iniciar sesión otra vez,
    /// o con otra cuenta, sin cerrar antes) sustituye a la de esa cookie en este navegador: se revoca su
    /// identificador, para que una copia de la cookie anterior no siga valiendo hasta su caducidad. La
    /// revoca la cuenta de la cookie anterior, que es quien firma el contexto de esta petición
    /// (<c>solo_la_propia_cuenta_revoca</c>). Sin cookie anterior, o sin identificador en ella, no hace
    /// nada. Un fallo se registra y no impide el inicio de sesión: la cookie anterior se sobrescribe igual.
    /// </summary>
    private async Task RevocarSesionQueSustituyeAsync()
    {
        try
        {
            var anterior = await Context.AuthenticateAsync(AuthenticationScheme);
            if (anterior.Principal is not { } principal
                || LeerSid(principal) is not { } sidAnterior
                || !Guid.TryParse(UserManager.GetUserId(principal), out var cuentaAnterior))
                return;
            await sesiones.RevocarAsync(cuentaAnterior, sidAnterior);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("No se pudo revocar la sesión que sustituye el nuevo inicio de sesión ({TipoError}).",
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Una fila registrada para una sesión que no llegó a emitirse. Su identificador no ha salido de aquí, así
    /// que no hay cookie que la use, y se revoca para que no conste como viva. Sin una cookie anterior de
    /// esta cuenta nadie firma el contexto y <c>solo_la_propia_cuenta_revoca</c> no deja revocarla: queda
    /// registrado, y un fallo no cambia nada, porque el inicio ya está rechazado.
    /// </summary>
    private async Task RevocarFilaSinCookieAsync(Guid usuarioId, Guid sid)
    {
        try
        {
            if (!await sesiones.RevocarAsync(usuarioId, sid))
                Logger.LogWarning("La sesión sin cookie de la cuenta {UsuarioId} no se pudo revocar sin su firma en el contexto.", usuarioId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("No se pudo revocar la sesión sin cookie de la cuenta {UsuarioId} ({TipoError}).",
                usuarioId, ex.GetType().Name);
        }
    }

    /// <summary>
    /// La última emisión fue un inicio de sesión rechazado por el sello: no hay cookie. Los pasos con
    /// credencial de Identity ya lo traducen a <see cref="SignInResult.NotAllowed"/>; quien llama a
    /// <see cref="SignInWithClaimsAsync"/> directamente, como el callback de Microsoft, tiene que mirarlo,
    /// porque ese método no devuelve nada.
    /// </summary>
    public bool InicioRechazadoPorSello { get; private set; }

    private void RechazarInicioPorSello(ApplicationUser user)
    {
        InicioRechazadoPorSello = true;
        Logger.LogWarning("No se emite sesión: la credencial de la cuenta {UsuarioId} cambió durante el inicio de sesión.", user.Id);
    }

    // Identity responde Succeeded en cuanto vuelve la emisión, sin saber que no hubo cookie. Un resultado
    // correcto implica que esta petición pasó por SignInWithClaimsAsync, que pone la marca a cero al entrar.
    private SignInResult ConRechazoPorSello(SignInResult resultado) =>
        resultado.Succeeded && InicioRechazadoPorSello ? SignInResult.NotAllowed : resultado;

    public override async Task SignInWithClaimsAsync(
        ApplicationUser user, AuthenticationProperties? authenticationProperties, IEnumerable<Claim> additionalClaims)
    {
        InicioRechazadoPorSello = false;

        // Las marcas y el identificador de sesión solo los escribe este tipo: se descarta cualquier otro que llegue.
        additionalClaims = additionalClaims.Where(c =>
            c.Type != ClaimTotpSesion && c.Type != ClaimSid && c.Type != ClaimAutenticacionSesion);
        var marcaTotp = _verificandoTotp
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
            : _marcaTotpConservada;
        if (marcaTotp is not null)
            additionalClaims = additionalClaims.Append(new Claim(ClaimTotpSesion, marcaTotp));
        if (_conservarMarcaSso && !additionalClaims.Any(c => c.Type == RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin))
            additionalClaims = additionalClaims.Append(new Claim(
                RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin, RestriccionLoginLocalClaimsTransformation.MetodoLoginSso));

        if (user.EstaDesactivada(DateTimeOffset.UtcNow))
        {
            // No se lanza: quien llega aquí desde CambiarContrasena o desde el
            // 2FA solo quería refrescar una cookie, y la cuenta desactivada ya
            // no debe tenerla; la cookie vieja muere en la siguiente validación.
            Logger.LogWarning("No se emite sesión: la cuenta {UsuarioId} está desactivada.", user.Id);
            return;
        }

        if (await estadoOperativo.EstaSuspendidoAsync(user.TenantId))
        {
            Logger.LogWarning("No se emite sesión: el Tenant {TenantId} de la cuenta {UsuarioId} está suspendido.", user.TenantId, user.Id);
            return;
        }

        // Una sesión nueva (contraseña, segundo factor, callback de Microsoft) se registra antes de
        // emitir la cookie; si el registro falla, no se emite. Un refresco conserva la suya.
        var sid = _sidConservado;
        // La marca de inicio de sesión acompaña al identificador: una sesión nueva de un inicio interactivo
        // la pone con el instante de ahora, y un refresco conserva la de su cookie (o su ausencia), sin
        // rejuvenecerla. Un inicio con Microsoft sin el TOTP de TALVEG no la pone, y un refresco sin sid legible
        // tampoco (#1831, decisión A de 2026-12-01).
        var marcaAutenticacion = sid is null
            ? !_refrescando && InicioConcedeMarcaReciente(additionalClaims, _verificandoTotp)
                ? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                : null
            : _marcaAutenticacionConservada;
        if (sid is { } conservado && !await sesiones.EstaVigenteAsync(user.Id, conservado))
        {
            // Un refresco (cambiar la contraseña, activar el segundo factor) no reemite la cookie de una
            // sesión revocada: con un IssuedUtc nuevo aplazaría su rechazo otro intervalo de
            // revalidación, y repetirlo la mantendría viva. Mismo criterio que la cuenta desactivada:
            // no se lanza, y la cookie vieja muere en la siguiente validación.
            Logger.LogWarning("No se refresca la sesión: la sesión de la cuenta {UsuarioId} está revocada.", user.Id);
            return;
        }
        if (sid is not null && !await CookiePuedeRefrescarseAsync(user))
        {
            // Mismo criterio: una cookie que escapó a la revocación de un cambio de credencial saldría de
            // aquí con el sello nuevo y un IssuedUtc nuevo, viva para siempre. Se deja caer en la
            // siguiente validación.
            Logger.LogWarning("No se refresca la sesión: la cookie de la cuenta {UsuarioId} lleva un sello obsoleto.", user.Id);
            return;
        }
        if (sid is null)
        {
            // Antes de registrar, para que un inicio que verificó la contraseña antigua no deje fila.
            if (!await SelloDeLaCuentaEsElVigenteAsync(user))
            {
                RechazarInicioPorSello(user);
                return;
            }

            sid = Guid.NewGuid();
            await sesiones.RegistrarAsync(user.Id, user.TenantId, sid.Value);

            // Y otra vez tras registrar: si el cambio de credencial termina ahora, la lectura anterior
            // vio el sello antiguo. Si esta también lo ve, la fila ya estaba cuando se escribió el nuevo y
            // la revocación posterior la alcanza; si ve el nuevo, no se emite.
            if (!await SelloDeLaCuentaEsElVigenteAsync(user))
            {
                RechazarInicioPorSello(user);
                await RevocarFilaSinCookieAsync(user.Id, sid.Value);
                return;
            }
            await RevocarSesionQueSustituyeAsync();
        }
        additionalClaims = additionalClaims.Append(new Claim(ClaimSid, sid.Value.ToString("N")));
        if (marcaAutenticacion is not null)
            additionalClaims = additionalClaims.Append(new Claim(ClaimAutenticacionSesion, marcaAutenticacion));

        await base.SignInWithClaimsAsync(user, authenticationProperties, ConMarcaDeInicioConMicrosoft(additionalClaims));
    }

    /// <summary>
    /// Una sesión que Identity emite con el proveedor externo de Microsoft (tras el TOTP
    /// de TALVEG del inicio con Microsoft, D-2, o al refrescarla) lleva la marca de
    /// inicio con SSO, como la que emite directamente el callback. Sin ella,
    /// <see cref="RestriccionLoginLocalClaimsTransformation"/> la trataría como un
    /// inicio con contraseña. El proveedor solo lo escribe la cookie de dos pasos que
    /// firma el callback, o la propia sesión al refrescarse.
    /// </summary>
    public static IEnumerable<Claim> ConMarcaDeInicioConMicrosoft(IEnumerable<Claim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var lista = claims.ToList();
        var porMicrosoft = lista.Any(c => c.Type == ClaimTypes.AuthenticationMethod && c.Value == AzureAdOptions.Esquema);
        var yaMarcada = lista.Any(c => c.Type == RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin);
        if (porMicrosoft && !yaMarcada)
            lista.Add(new Claim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin, RestriccionLoginLocalClaimsTransformation.MetodoLoginSso));
        return lista;
    }

    // ── Registro de inicios de sesión y bloqueo por país ─────────────────────
    //
    // Los pasos con credencial de Identity (contraseña y segundo factor) pasan
    // por aquí, aciertan o fallen: registrarlos en este tipo, y no en cada
    // página, hace que una página de login nueva no se quede fuera por olvido.
    // El callback de Microsoft no usa estos métodos y registra por su cuenta
    // (IdentityEndpointsExtensions). Bloqueo por país: CanSignInAsync, que
    // Identity consulta antes de comprobar la contraseña y otra vez en el
    // segundo factor; un rechazo sale como IsNotAllowed, con el mismo mensaje
    // genérico que cualquier otro fallo en la contraseña. En el segundo factor
    // cierra el paso, con un mensaje que tampoco dice el motivo (LoginCon2fa).

    private bool _cuentaEncontrada;
    private bool _paisNoPermitido;

    public override async Task<bool> CanSignInAsync(ApplicationUser user)
    {
        if (!await base.CanSignInAsync(user))
            return false;
        if (await estadoOperativo.EstaSuspendidoAsync(user.TenantId))
            return false;
        if (await vigilancia.PermiteOrigenAsync(user.Id, user.TenantId))
            return true;
        _paisNoPermitido = true;
        return false;
    }

    public override async Task<SignInResult> PasswordSignInAsync(string userName, string password, bool isPersistent, bool lockoutOnFailure)
    {
        _cuentaEncontrada = false;
        var resultado = await base.PasswordSignInAsync(userName, password, isPersistent, lockoutOnFailure);
        // Cuenta inexistente: la base devolvió Failed sin llegar a la
        // sobrecarga con usuario. Solo cuenta para la ráfaga por IP.
        if (!_cuentaEncontrada)
        {
            contrasenaFicticia.Verificar(UserManager.PasswordHasher, password);
            await vigilancia.RegistrarAsync(null, null, MetodoInicioSesion.Contrasena, ResultadoInicioSesion.Fallido);
        }
        return resultado;
    }

    public override async Task<SignInResult> PasswordSignInAsync(ApplicationUser user, string password, bool isPersistent, bool lockoutOnFailure)
    {
        _cuentaEncontrada = true;
        _paisNoPermitido = false;
        _contrasenaSinVerificar = password;
        try
        {
            var resultado = ConRechazoPorSello(await base.PasswordSignInAsync(user, password, isPersistent, lockoutOnFailure));
            await RegistrarAsync(user, MetodoInicioSesion.Contrasena, resultado);
            return resultado;
        }
        finally
        {
            _contrasenaSinVerificar = null;
        }
    }

    /// <summary>
    /// Contraseña del inicio con contraseña en curso, solo hasta la primera
    /// <see cref="PreSignInCheck"/>. Si esa comprobación previa rechaza la cuenta
    /// (bloqueada, desactivada o país no permitido), o la cuenta no tiene contraseña local,
    /// Identity no llega a verificar ningún hash; se verifica el ficticio para que el coste
    /// dominante, el del hash, no distinga esas cuentas de una que no existe ni de una
    /// contraseña errónea (S-A-10).
    /// </summary>
    private string? _contrasenaSinVerificar;

    protected override async Task<SignInResult?> PreSignInCheck(ApplicationUser user)
    {
        var contrasena = _contrasenaSinVerificar;
        _contrasenaSinVerificar = null;
        var rechazo = await base.PreSignInCheck(user);
        // Sin hash local (cuenta solo Microsoft, o pendiente de activación) Identity tampoco
        // calcula ninguno: devuelve Failed al instante.
        if (contrasena is not null && (rechazo is not null || user.PasswordHash is null))
            contrasenaFicticia.Verificar(UserManager.PasswordHasher, contrasena);
        return rechazo;
    }

    public override async Task<SignInResult> TwoFactorAuthenticatorSignInAsync(string code, bool isPersistent, bool rememberClient)
    {
        var usuario = await GetTwoFactorAuthenticationUserAsync();
        _paisNoPermitido = false;
        SignInResult resultado;
        _verificandoTotp = true;
        try
        {
            resultado = ConRechazoPorSello(await base.TwoFactorAuthenticatorSignInAsync(code, isPersistent, rememberClient));
        }
        finally
        {
            _verificandoTotp = false;
        }
        if (usuario is not null)
            await RegistrarAsync(usuario, MetodoInicioSesion.SegundoFactor, resultado);
        return resultado;
    }

    public override async Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
    {
        var usuario = await GetTwoFactorAuthenticationUserAsync();
        _paisNoPermitido = false;
        var resultado = ConRechazoPorSello(await base.TwoFactorRecoveryCodeSignInAsync(recoveryCode));
        if (usuario is not null)
            await RegistrarAsync(usuario, MetodoInicioSesion.CodigoRecuperacion, resultado);
        return resultado;
    }

    private Task RegistrarAsync(ApplicationUser user, MetodoInicioSesion metodo, SignInResult resultado)
    {
        var registrado =
            resultado.Succeeded ? ResultadoInicioSesion.Correcto
            : resultado.RequiresTwoFactor ? ResultadoInicioSesion.SegundoFactorRequerido
            : resultado.IsLockedOut ? ResultadoInicioSesion.Bloqueado
            : resultado.IsNotAllowed ? ResultadoInicioSesion.Rechazado
            : ResultadoInicioSesion.Fallido;
        var senales = _paisNoPermitido && resultado.IsNotAllowed ? SenalesInicioSesion.PaisNoPermitido : SenalesInicioSesion.Ninguna;
        return vigilancia.RegistrarAsync(user.Id, user.TenantId, metodo, registrado, senales);
    }
}
