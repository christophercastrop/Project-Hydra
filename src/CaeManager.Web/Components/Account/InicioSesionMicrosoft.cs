using System.Security.Claims;
using System.Text.Json;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CaeManager.Web.Components.Account;

/// <summary>
/// Piezas del inicio de sesión corporativo con Microsoft Entra ID que no necesitan
/// base de datos: la configuración del esquema OpenID Connect y la regla que decide
/// con qué cuenta de TALVEG entra una identidad de Microsoft. Separadas del
/// callback (<see cref="IdentityEndpointsExtensions"/>) para poder probarlas sin
/// servidor ni PostgreSQL.
/// </summary>
public static class InicioSesionMicrosoft
{
    /// <summary>Ruta a la que Microsoft devuelve la respuesta de autorización. Es el redirect URI que se registra en Entra.</summary>
    public const string RutaRespuesta = "/signin-microsoft";

    /// <summary>
    /// Configura el esquema de Program.cs. Flujo de código con PKCE, estado y nonce
    /// (valores por defecto del manejador, fijados aquí para que no dependan de
    /// ellos), autoridad del directorio configurado —nunca <c>common</c> ni
    /// <c>organizations</c>— y sin guardar tokens de Microsoft en la cookie.
    /// </summary>
    public static void Configurar(OpenIdConnectOptions options, AzureAdOptions azureAd)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(azureAd);

        options.Authority = $"{azureAd.Instance}{azureAd.TenantId}/v2.0";
        options.ClientId = azureAd.ClientId;
        options.ClientSecret = azureAd.ClientSecret;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.CallbackPath = RutaRespuesta;
        options.SignInScheme = IdentityConstants.ExternalScheme;
        options.SaveTokens = false;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");

        // Contexto de autenticación (D-2): se pide en cada inicio para que el Acceso
        // condicional que IT asocie a él se aplique y vuelva en «acrs».
        if (SolicitudContextoAutenticacion(azureAd.ContextoAutenticacionMfa) is { } solicitud)
        {
            options.Events.OnRedirectToIdentityProvider = contexto =>
            {
                contexto.ProtocolMessage.SetParameter("claims", solicitud);
                return Task.CompletedTask;
            };
        }
    }

    /// <summary>
    /// El parámetro <c>claims</c> que pide a Entra el contexto de autenticación en el
    /// token de ID, o <c>null</c> si no hay contexto configurado.
    /// </summary>
    public static string? SolicitudContextoAutenticacion(string? contexto) =>
        string.IsNullOrWhiteSpace(contexto)
            ? null
            : JsonSerializer.Serialize(new { id_token = new { acrs = new { essential = true, value = contexto.Trim() } } });

    // «acct» llega con su nombre; el segundo cubre un mapeo de entrada que lo renombre.
    private static readonly string[] TiposClaimAcct = ["acct", "http://schemas.microsoft.com/ws/2010/07/identity/claims/accounttype"];

    /// <summary>
    /// Si la identidad de Microsoft puede seguir hacia la cuenta de TALVEG: una cuenta
    /// invitada B2B del directorio (<c>acct</c> = 1) solo con
    /// <see cref="AzureAdOptions.PermitirInvitados"/>. <c>acct</c> es una notificación
    /// opcional que el App Registration tiene que emitir en el token de ID: sin ella
    /// (o con 0, miembro) el inicio sigue como antes.
    /// </summary>
    public static bool PermiteCuenta(ClaimsPrincipal principalExterno, AzureAdOptions opciones)
    {
        ArgumentNullException.ThrowIfNull(principalExterno);
        ArgumentNullException.ThrowIfNull(opciones);
        return opciones.PermitirInvitados || !principalExterno.Claims.Any(c =>
            TiposClaimAcct.Contains(c.Type, StringComparer.Ordinal) && c.Value.Trim() == "1");
    }

    // «amr» llega con su nombre o, con el mapeo de entrada del manejador, con este.
    private static readonly string[] TiposClaimAmr = ["amr", "http://schemas.microsoft.com/claims/authnmethodsreferences"];

    /// <summary>
    /// Métodos de <c>amr</c> que acreditan por sí solos la MFA: lista cerrada (regla del
    /// login corporativo, D-L6 de 2026-11-08). <c>mfa</c>; <c>ngcmfa</c>, que Entra emite
    /// como equivalente de <c>mfa</c> para credenciales avanzadas (Windows Hello, clave de
    /// acceso); y <c>fido</c>, llave FIDO2, a la que Entra exige verificación del usuario.
    /// Cualquier otro valor (<c>pwd</c>, <c>otp</c>, <c>wiaormfa</c>…) no cuenta, ni
    /// combinado con otros. ASVS 4.0.3 V4.3.1 y V2.9.
    /// </summary>
    public static readonly IReadOnlyList<string> MetodosAmrMultifactor = ["mfa", "ngcmfa", "fido"];

    /// <summary>
    /// Si el token de Microsoft acredita la MFA (decisión D-2, exactamente en este
    /// orden): el contexto de autenticación configurado en <c>acrs</c>; si no, un método
    /// de <see cref="MetodosAmrMultifactor"/> en <c>amr</c>. Sin contexto configurado,
    /// <c>acrs</c> no se mira. <c>acr</c> nunca cuenta: dice el nivel que pidió la
    /// aplicación, no qué métodos se usaron.
    /// </summary>
    public static bool MfaAcreditadaPorMicrosoft(ClaimsPrincipal principalExterno, string? contextoAutenticacionMfa)
    {
        ArgumentNullException.ThrowIfNull(principalExterno);

        if (!string.IsNullOrWhiteSpace(contextoAutenticacionMfa)
            && principalExterno.FindAll("acrs").SelectMany(Valores).Contains(contextoAutenticacionMfa.Trim(), StringComparer.Ordinal))
            return true;

        return principalExterno.Claims.Where(c => TiposClaimAmr.Contains(c.Type, StringComparer.Ordinal))
            .SelectMany(Valores).Any(metodo => MetodosAmrMultifactor.Contains(metodo, StringComparer.Ordinal));
    }

    // «oid» y «tid» llegan con su nombre o, con el mapeo de entrada del manejador, con estos.
    private static readonly string[] TiposClaimOid = ["oid", "http://schemas.microsoft.com/identity/claims/objectidentifier"];
    private static readonly string[] TiposClaimTid = ["tid", "http://schemas.microsoft.com/identity/claims/tenantid"];

    /// <summary>
    /// La clave con la que se vincula una identidad de Microsoft a una cuenta de TALVEG:
    /// <c>oid</c> + <c>tid</c> del token de ID, como <c>{oid}.{tid}</c> en forma canónica
    /// (GUID en minúsculas). Es el identificador que Microsoft da por inmutable para una
    /// persona de un directorio; el correo y <c>preferred_username</c> los edita quien
    /// administra el directorio (hueco 2 del análisis del login corporativo, D-L6;
    /// ASVS 4.0.3 V3.5.3, OWASP Top 10 A07:2021).
    /// <para>
    /// <c>null</c>, y el callback rechaza, si falta <c>oid</c> o <c>tid</c>, si no son GUID (o son el GUID vacío),
    /// si vienen repetidos con valores distintos o si <c>tid</c> no es el directorio
    /// configurado en <see cref="AzureAdOptions.TenantId"/> cuando este es un GUID (con un
    /// nombre de dominio, el emisor ya lo valida el manejador).
    /// </para>
    /// </summary>
    public static string? ClaveIdentidadEstable(ClaimsPrincipal principalExterno, string? tenantIdConfigurado)
    {
        ArgumentNullException.ThrowIfNull(principalExterno);

        if (GuidUnico(principalExterno, TiposClaimOid) is not { } oid
            || GuidUnico(principalExterno, TiposClaimTid) is not { } tid)
            return null;

        if (Guid.TryParse(tenantIdConfigurado, out var directorio) && directorio != tid)
            return null;

        return $"{oid:D}.{tid:D}";
    }

    private static Guid? GuidUnico(ClaimsPrincipal principal, string[] tipos)
    {
        var valores = principal.Claims
            .Where(c => tipos.Contains(c.Type, StringComparer.Ordinal))
            .Select(c => Guid.TryParse(c.Value.Trim(), out var g) && g != Guid.Empty ? g : (Guid?)null)
            .ToList();
        return valores.Count > 0 && valores.All(v => v is not null) && valores.Distinct().Count() == 1
            ? valores[0]
            : null;
    }

    /// <summary>
    /// Qué hace el callback con el segundo factor.
    /// <para>
    /// Primera vinculación (<paramref name="vinculoNuevo"/>, decisión de 2026-10-28): exige
    /// siempre el TOTP de TALVEG, aunque Microsoft acreditara la MFA (ASVS 4.0.3 V2.1). Con
    /// TOTP configurado, se pide; sin él, la cuenta lo da de alta antes de vincular, tras
    /// volver a introducir sus credenciales en Microsoft (V3.7.1), y solo si Microsoft acreditó
    /// la MFA: sin TOTP ni MFA se rechaza, porque una contraseña de Entra sola registraría un
    /// factor nuevo en la cuenta. Cuando hay vínculo, se guarda solo al superar el TOTP
    /// (<see cref="CompletarVinculoPendienteAsync"/>). La MFA de Microsoft prueba quién controla
    /// la identidad del directorio, no que sea la persona de la cuenta: el vínculo se decide por
    /// el correo, que en Entra edita quien administra el directorio, y por eso solo se llega
    /// aquí con una cuenta pendiente de activación (<see cref="DecidirCuenta"/>).
    /// </para>
    /// <para>
    /// Inicios posteriores, con la identidad ya vinculada (D-2): sesión directa si Microsoft
    /// acreditó la MFA; si no, el TOTP de TALVEG por el mismo paso que el inicio con
    /// contraseña; y sin TOTP configurado, rechazo (no se emite sesión).
    /// </para>
    /// </summary>
    public static SegundoFactorMicrosoft DecidirSegundoFactor(bool mfaAcreditadaPorMicrosoft, bool totpConfigurado, bool vinculoNuevo) =>
        vinculoNuevo && mfaAcreditadaPorMicrosoft && !totpConfigurado ? SegundoFactorMicrosoft.DarDeAltaTotp
        : mfaAcreditadaPorMicrosoft && !vinculoNuevo ? SegundoFactorMicrosoft.SesionDirecta
        : totpConfigurado ? SegundoFactorMicrosoft.PedirTotp
        : SegundoFactorMicrosoft.RechazarSinSegundoFactor;

    /// <summary>
    /// Marca que <see cref="Desafiar"/> deja en las propiedades del desafío con
    /// <c>prompt=login</c>. Viaja protegida en el <c>state</c> de OpenID Connect y vuelve en
    /// la cookie externa: no la puede poner quien llama al callback.
    /// </summary>
    public const string ItemReautenticacion = "talveg:microsoft_reautenticacion";

    /// <summary>
    /// Si la vuelta de Microsoft viene de un desafío con <c>prompt=login</c>: la persona
    /// acaba de introducir sus credenciales (ASVS 4.0.3 V3.7.1).
    /// </summary>
    public static bool VieneDeReautenticacion(AuthenticationProperties? propiedadesExternas) =>
        propiedadesExternas?.Items.TryGetValue(ItemReautenticacion, out var valor) == true && valor == "1";

    /// <summary>
    /// Instante, en segundos Unix, en que TALVEG emitió el desafío con <c>prompt=login</c> (<see cref="PropiedadesDesafio"/>).
    /// Viaja protegido en el <c>state</c> junto a <see cref="ItemReautenticacion"/>: ata el <c>auth_time</c> de la
    /// vuelta a ese desafío concreto.
    /// </summary>
    public const string ItemInstanteDesafio = "talveg:microsoft_reautenticacion_desafiada_en";

    /// <summary>
    /// Desfase de reloj tolerado entre este servidor y Microsoft al comparar el <c>auth_time</c> con el instante
    /// del desafío y con el de la vuelta. Ambos relojes van sincronizados por NTP, y el desfase real es de
    /// segundos; un minuto lo absorbe con holgura. Lo que deja pasar es acotado: una autenticación en Microsoft
    /// hecha como mucho un minuto antes del desafío, que es en sí misma una autenticación interactiva reciente
    /// de la persona en ese navegador. Ampliarlo ampliaría esa ventana.
    /// </summary>
    public static readonly TimeSpan MargenRelojReautenticacion = TimeSpan.FromSeconds(60);

    private static readonly string[] TiposClaimAuthTime = ["auth_time", ClaimTypes.AuthenticationInstant];

    /// <summary>
    /// Si la sesión directa de este callback cuenta como reautenticación explícita y lleva la marca de
    /// autenticación reciente (#1831): vuelve de un desafío con <c>prompt=login</c>
    /// (<see cref="VieneDeReautenticacion"/>) y el <c>auth_time</c> del token es posterior al instante en que
    /// TALVEG emitió ese desafío (<see cref="ItemInstanteDesafio"/>), no posterior a la vuelta y dentro de
    /// <see cref="SignInManagerCuentaDesactivada.VentanaAutenticacionReciente"/>, con
    /// <see cref="MargenRelojReautenticacion"/> en los dos primeros bordes; y el propio desafío se emitió dentro
    /// de esa misma ventana. Falla en cerrado: la marca del
    /// <c>state</c> solo prueba que TALVEG pidió la reautenticación, no que Microsoft la hiciera (quien tiene el
    /// navegador puede quitar <c>prompt=login</c> de la URL y Microsoft reutilizaría su sesión en silencio, con
    /// el <c>auth_time</c> de aquella autenticación anterior). Sin <c>auth_time</c>, sin el instante del desafío
    /// o con cualquiera de los dos ilegible, no hay marca. Entra solo emite <c>auth_time</c> como claim opcional
    /// del registro de la aplicación.
    /// </summary>
    public static bool ReautenticacionReciente(AuthenticationProperties? propiedadesExternas, ClaimsPrincipal? externo, DateTimeOffset ahora)
    {
        if (!VieneDeReautenticacion(propiedadesExternas))
            return false;
        if (!propiedadesExternas!.Items.TryGetValue(ItemInstanteDesafio, out var valorDesafio)
            || InstanteUnix(valorDesafio) is not { } desafiado)
            return false;
        // Con MapInboundClaims (el valor por defecto) el manejador lo renombra a AuthenticationInstant. Dos
        // valores distintos no dicen cuál es el bueno: tampoco cuentan.
        if (externo?.Claims.Where(c => TiposClaimAuthTime.Contains(c.Type, StringComparer.Ordinal))
                .Select(c => c.Value).Distinct(StringComparer.Ordinal).ToList() is not [var valor])
            return false;
        // El desafío tampoco vale indefinidamente: quien guardó la URL sin prompt=login y espera a que la persona se
        // autentique en Microsoft por otro motivo solo dispone de la ventana de autenticación reciente.
        return ahora - desafiado <= SignInManagerCuentaDesactivada.VentanaAutenticacionReciente
            && InstanteUnix(valor) is { } autenticado
            && autenticado >= desafiado - MargenRelojReautenticacion
            && autenticado <= ahora + MargenRelojReautenticacion
            && ahora - autenticado <= SignInManagerCuentaDesactivada.VentanaAutenticacionReciente;
    }

    // Segundos Unix como los de auth_time; cualquier otra cosa no es un instante.
    private static DateTimeOffset? InstanteUnix(string? valor) =>
        long.TryParse(valor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var segundos)
        && segundos <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(segundos)
            : null;

    /// <summary>Clave de la identidad de Microsoft que se vinculará a la cuenta al superar el TOTP.</summary>
    public const string TipoClaimVinculoPendiente = "talveg:microsoft_vinculo_pendiente";

    /// <summary>Nombre visible del proveedor de ese vínculo pendiente.</summary>
    public const string TipoClaimVinculoPendienteNombre = "talveg:microsoft_vinculo_pendiente_nombre";

    /// <summary>La cuenta tiene que dar de alta el TOTP antes de vincular (<see cref="SegundoFactorMicrosoft.DarDeAltaTotp"/>).</summary>
    public const string TipoClaimAltaTotpPendiente = "talveg:microsoft_alta_totp_pendiente";

    /// <summary>
    /// El principal de la cookie de dos pasos de Identity
    /// (<see cref="IdentityConstants.TwoFactorUserIdScheme"/>), con la misma forma que
    /// escribe <c>PasswordSignInAsync</c>: el Id de la cuenta y el proveedor externo. Con
    /// él, <c>LoginCon2fa</c> verifica el TOTP como en el inicio con contraseña, e
    /// Identity deja el proveedor en la sesión que emite.
    /// <para>
    /// Con <paramref name="vinculoPendiente"/>, la identidad de Microsoft que se vinculará
    /// al superar el TOTP viaja en la misma cookie, cifrada y firmada por el servidor,
    /// junto al Id de la cuenta: no puede acabar vinculada a otra cuenta que la decidida
    /// aquí. El inicio con contraseña escribe su propia cookie de dos pasos, sin ella.
    /// </para>
    /// <para>
    /// Con <paramref name="altaTotp"/>, la cuenta aún no tiene TOTP: la cookie lleva además
    /// la marca con la que <c>LoginCon2fa</c> enseña el alta antes de pedir el código, y solo
    /// con un vínculo pendiente.
    /// </para>
    /// </summary>
    public static ClaimsPrincipal PrincipalSegundoFactorPendiente(Guid usuarioId, UserLoginInfo? vinculoPendiente, bool altaTotp = false)
    {
        if (altaTotp && vinculoPendiente is null)
            throw new ArgumentException("El alta del TOTP previa solo existe para una primera vinculación.", nameof(altaTotp));

        var identidad = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
        identidad.AddClaim(new Claim(ClaimTypes.Name, usuarioId.ToString()));
        identidad.AddClaim(new Claim(ClaimTypes.AuthenticationMethod, AzureAdOptions.Esquema));
        if (vinculoPendiente is not null)
        {
            if (vinculoPendiente.LoginProvider != AzureAdOptions.Esquema)
                throw new ArgumentException("Solo se vinculan identidades de Microsoft.", nameof(vinculoPendiente));
            identidad.AddClaim(new Claim(TipoClaimVinculoPendiente, vinculoPendiente.ProviderKey));
            identidad.AddClaim(new Claim(TipoClaimVinculoPendienteNombre, vinculoPendiente.ProviderDisplayName ?? AzureAdOptions.Esquema));
            if (altaTotp)
                identidad.AddClaim(new Claim(TipoClaimAltaTotpPendiente, "1"));
        }
        return new ClaimsPrincipal(identidad);
    }

    /// <summary>
    /// Si la cookie de dos pasos es la de una primera vinculación cuya cuenta tiene que dar
    /// de alta el TOTP: la escribió el callback de Microsoft, con vínculo pendiente y marca.
    /// </summary>
    public static bool AltaTotpPendiente(ClaimsPrincipal? principalSegundoFactor) =>
        VinculoPendiente(principalSegundoFactor) is not null
        && principalSegundoFactor!.FindFirstValue(TipoClaimAltaTotpPendiente) == "1";

    /// <summary>
    /// El vínculo pendiente de la cookie de dos pasos que escribió el callback, o
    /// <c>null</c> si no hay (inicio con contraseña, o identidad ya vinculada).
    /// </summary>
    public static UserLoginInfo? VinculoPendiente(ClaimsPrincipal? principalSegundoFactor)
    {
        if (principalSegundoFactor?.FindFirstValue(ClaimTypes.AuthenticationMethod) != AzureAdOptions.Esquema)
            return null;
        var clave = principalSegundoFactor.FindFirstValue(TipoClaimVinculoPendiente);
        return string.IsNullOrWhiteSpace(clave)
            ? null
            : new UserLoginInfo(AzureAdOptions.Esquema, clave,
                principalSegundoFactor.FindFirstValue(TipoClaimVinculoPendienteNombre) ?? AzureAdOptions.Esquema);
    }

    /// <summary>
    /// Qué hacer con el vínculo pendiente al superar el TOTP, según los vínculos que
    /// la cuenta tenga ahora (pudieron cambiar desde el callback).
    /// </summary>
    public static DecisionVinculoTrasTotp DecidirVinculoTrasTotp(IEnumerable<UserLoginInfo> vinculosDeLaCuenta, string clave)
    {
        ArgumentNullException.ThrowIfNull(vinculosDeLaCuenta);
        var deMicrosoft = vinculosDeLaCuenta.Where(v => v.LoginProvider == AzureAdOptions.Esquema).ToList();
        if (deMicrosoft.Any(v => string.Equals(v.ProviderKey, clave, StringComparison.Ordinal)))
            return DecisionVinculoTrasTotp.YaVinculada;
        return deMicrosoft.Count > 0 ? DecisionVinculoTrasTotp.RechazarOtraIdentidad : DecisionVinculoTrasTotp.Vincular;
    }

    /// <summary>
    /// Vincula a la cuenta, tras superar su TOTP, la identidad de Microsoft que el
    /// callback dejó pendiente. <c>false</c> si no queda vinculada: la cuenta ya tiene
    /// otra identidad de Microsoft, la identidad ya es de otra cuenta, o el guardado falla. Quien llama cierra entonces la
    /// sesión recién emitida, como hace el callback cuando el vínculo no se guarda.
    /// </summary>
    public static async Task<bool> CompletarVinculoPendienteAsync(
        UserManager<ApplicationUser> userManager, ApplicationUser usuario, UserLoginInfo vinculo)
    {
        ArgumentNullException.ThrowIfNull(userManager);
        ArgumentNullException.ThrowIfNull(usuario);
        ArgumentNullException.ThrowIfNull(vinculo);

        var vinculos = await userManager.GetLoginsAsync(usuario);
        switch (DecidirVinculoTrasTotp(vinculos, vinculo.ProviderKey))
        {
            case DecisionVinculoTrasTotp.YaVinculada:
                return true;
            case DecisionVinculoTrasTotp.RechazarOtraIdentidad:
                return false;
        }

        // El vínculo pendiente es de una primera vinculación por correo, que solo vale para una
        // invitación sin activar: si la cuenta se activó (contraseña) o entró con otro login
        // entre el callback y el TOTP, ya está en uso y no se vincula (D-L6, ASVS 4.0.3 V3.7.1).
        if (!CuentaSinActivar(usuario, vinculos))
            return false;

        // La identidad pudo quedar vinculada a otra cuenta entre el callback y el TOTP
        // (la cookie de dos pasos vive minutos): no se vincula. Se mira antes de
        // guardar porque la clave del vínculo es única y el choque lanzaría.
        if (await userManager.FindByLoginAsync(vinculo.LoginProvider, vinculo.ProviderKey) is { } duena)
            return duena.Id == usuario.Id;

        if ((await userManager.AddLoginAsync(usuario, vinculo)).Succeeded)
            return true;

        // Dos verificaciones a la vez del mismo inicio: la otra pudo guardarlo antes.
        return DecidirVinculoTrasTotp(await userManager.GetLoginsAsync(usuario), vinculo.ProviderKey)
            == DecisionVinculoTrasTotp.YaVinculada;
    }

    // Un valor por notificación o, según la versión del lector de tokens, una lista JSON.
    private static IEnumerable<string> Valores(Claim claim)
    {
        var valor = claim.Value.Trim();
        if (!valor.StartsWith('['))
            return [valor];
        try
        {
            return JsonSerializer.Deserialize<string[]>(valor) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Desafío del botón «Iniciar sesión con Microsoft»: tras la respuesta, el navegador vuelve al callback de la cuenta.
    /// Con <paramref name="reautenticar"/> (alta del TOTP, ASVS 4.0.3 V3.7.1) pide a Microsoft
    /// <c>prompt=login</c>: la persona vuelve a introducir sus credenciales en vez de reutilizar en
    /// silencio la sesión que ya tenga abierta en Microsoft, y el desafío lleva la marca
    /// <see cref="ItemReautenticacion"/> que mira la primera vinculación sin TOTP y el instante de su emisión
    /// (<see cref="ItemInstanteDesafio"/>, de <paramref name="reloj"/>) con el que se juzga el <c>auth_time</c>.
    /// </summary>
    public static IResult Desafiar(string? returnUrl, bool reautenticar, TimeProvider reloj) =>
        Results.Challenge(PropiedadesDesafio(returnUrl, reautenticar, reloj), [IdentityEndpointsExtensions.EsquemaMicrosoft]);

    /// <summary>Las propiedades del desafío de <see cref="Desafiar"/>.</summary>
    public static AuthenticationProperties PropiedadesDesafio(string? returnUrl, bool reautenticar, TimeProvider reloj)
    {
        ArgumentNullException.ThrowIfNull(reloj);
        var destino = "/cuenta/microsoft-callback";
        if (!string.IsNullOrWhiteSpace(returnUrl))
            destino += $"?returnUrl={Uri.EscapeDataString(returnUrl)}";

        if (!reautenticar)
            return new AuthenticationProperties { RedirectUri = destino };

        var propiedades = new OpenIdConnectChallengeProperties { RedirectUri = destino, Prompt = OpenIdConnectPrompt.Login };
        propiedades.Items[ItemReautenticacion] = "1";
        propiedades.Items[ItemInstanteDesafio] =
            reloj.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        return propiedades;
    }

    /// <summary>
    /// Busca las cuentas candidatas y aplica <see cref="DecidirCuenta"/>. Debe
    /// llamarse dentro de <see cref="AmbitoIdentificacionSinTenant"/>: el vínculo
    /// (<c>AspNetUserLogins</c>) y el correo se resuelven antes de que haya Tenant.
    /// Devuelve la cuenta con la que se entra, la que hay que vincular o, en un
    /// rechazo, la que se intentó abrir (para la vigilancia de su Tenant).
    /// <para>
    /// <paramref name="identidad"/> lleva la clave <c>oid</c> + <c>tid</c>
    /// (<see cref="ClaveIdentidadEstable"/>). Camino de compatibilidad: los vínculos
    /// guardados antes de esa clave llevan la del manejador OpenID Connect
    /// (<paramref name="claveHeredada"/>, el <c>sub</c> del token, que Entra emite por
    /// persona y aplicación y tampoco cambia). Si no hay vínculo con la clave nueva, se
    /// busca con la heredada: es la misma persona del mismo directorio, firmada en el
    /// mismo token, así que ninguna cuenta ya vinculada se queda fuera ni puede abrirla
    /// otra identidad. El correo solo se mira sin vínculo con ninguna de las dos.
    /// </para>
    /// <para>
    /// <paramref name="email"/> solo hace falta para ese último paso, el alta inicial por
    /// invitación: una identidad ya vinculada entra aunque el token no traiga correo
    /// (<see cref="DecisionCuentaMicrosoft.RechazarSinCorreo"/> solo sin vínculo). Y la
    /// cuenta hallada por correo solo se vincula si sigue pendiente de activación: sin
    /// contraseña y sin ningún login externo, la misma regla que
    /// <c>CuentaUsuario.PendienteActivacion</c> («la persona nunca entró»). Una cuenta en
    /// uso no se vincula por un correo que edita el directorio (D-L6; ASVS 4.0.3 V1.2.4 y
    /// V3.7.1, OWASP Top 10 A07:2021); hoy no hay otra vía para vincularla.
    /// </para>
    /// </summary>
    public static async Task<(DecisionCuentaMicrosoft Decision, ApplicationUser? Cuenta)> ResolverCuentaAsync(
        UserManager<ApplicationUser> userManager, UserLoginInfo identidad, string? email, Guid tenantDestino, string? claveHeredada = null)
    {
        ArgumentNullException.ThrowIfNull(userManager);
        ArgumentNullException.ThrowIfNull(identidad);

        // Primero la clave estable; solo si no hay vínculo con ella, la heredada.
        string[] claves = !string.IsNullOrWhiteSpace(claveHeredada)
            && !string.Equals(claveHeredada, identidad.ProviderKey, StringComparison.Ordinal)
            ? [identidad.ProviderKey, claveHeredada]
            : [identidad.ProviderKey];
        ApplicationUser? vinculada = null;
        foreach (var clave in claves)
        {
            vinculada = await userManager.FindByLoginAsync(identidad.LoginProvider, clave);
            if (vinculada is not null)
                break;
        }
        // Sin vínculo, el correo es lo único con qué seguir: sin él no hay alta por invitación
        // que buscar. Con vínculo no se pide (antes el callback rechazaba sin correo antes de
        // buscar el vínculo y dejaba fuera a una cuenta ya vinculada).
        if (vinculada is null && string.IsNullOrWhiteSpace(email) && tenantDestino != Guid.Empty)
            return (DecisionCuentaMicrosoft.RechazarSinCorreo, null);

        ApplicationUser? porCorreo = null;
        var porCorreoTieneOtraIdentidad = false;
        var porCorreoPendienteDeActivacion = false;
        if (vinculada is null && !string.IsNullOrWhiteSpace(email))
        {
            porCorreo = await userManager.FindByEmailAsync(email);
            if (porCorreo is not null)
            {
                var vinculos = await userManager.GetLoginsAsync(porCorreo);
                porCorreoTieneOtraIdentidad = vinculos.Any(l => l.LoginProvider == identidad.LoginProvider);
                porCorreoPendienteDeActivacion = CuentaSinActivar(porCorreo, vinculos);
            }
        }

        var decision = DecidirCuenta(vinculada?.TenantId, porCorreo?.TenantId, porCorreoTieneOtraIdentidad,
            porCorreoPendienteDeActivacion, tenantDestino);
        var cuenta = decision switch
        {
            DecisionCuentaMicrosoft.EntrarConCuentaVinculada => vinculada,
            DecisionCuentaMicrosoft.VincularCuentaExistente => porCorreo,
            DecisionCuentaMicrosoft.RechazarCuentaDeOtroTenant or DecisionCuentaMicrosoft.RechazarCuentaVinculadaAOtraIdentidad
                or DecisionCuentaMicrosoft.RechazarCuentaEnUsoSinVinculo => vinculada ?? porCorreo,
            _ => null,
        };
        return (ComprobarCuentaActiva(decision, cuenta, DateTimeOffset.UtcNow), cuenta);
    }

    /// <summary>
    /// El correo con el que se busca un alta por invitación: <c>email</c> o, si falta o viene
    /// vacío, <c>preferred_username</c>. <c>null</c> si ninguno trae un valor utilizable.
    /// </summary>
    public static string? CorreoDelToken(ClaimsPrincipal principalExterno)
    {
        ArgumentNullException.ThrowIfNull(principalExterno);
        return new[] { principalExterno.FindFirstValue(ClaimTypes.Email), principalExterno.FindFirstValue("preferred_username") }
            .FirstOrDefault(valor => !string.IsNullOrWhiteSpace(valor));
    }

    /// <summary>
    /// Si la cuenta sigue en alta por invitación sin activar: sin contraseña y sin ningún login
    /// externo, la misma regla que <c>CuentaUsuario.PendienteActivacion</c> («la persona nunca
    /// entró»). Es la única cuenta que el correo puede vincular (D-L6). Se comprueba en el
    /// callback y otra vez en <c>LoginCon2fa</c>, antes de dar de alta el TOTP y antes de guardar
    /// el vínculo: la cookie de dos pasos vive minutos, y si la invitación se activa entretanto
    /// la cuenta ya está en uso.
    /// </summary>
    public static bool CuentaSinActivar(ApplicationUser cuenta, IEnumerable<UserLoginInfo> vinculosDeLaCuenta)
    {
        ArgumentNullException.ThrowIfNull(cuenta);
        ArgumentNullException.ThrowIfNull(vinculosDeLaCuenta);
        return string.IsNullOrEmpty(cuenta.PasswordHash) && !vinculosDeLaCuenta.Any();
    }

    /// <summary>
    /// Una cuenta desactivada no entra ni se vincula por Microsoft.
    /// <c>SignInWithClaimsAsync</c> no comprueba el bloqueo (a diferencia de
    /// <c>PasswordSignInAsync</c>): sin esto, una cuenta desactivada volvía a entrar
    /// por Microsoft sin su contraseña (auditoría de seguridad 2026-09-20). Va antes
    /// de guardar el vínculo, para no dejar una identidad nueva colgada de una cuenta
    /// dada de baja.
    /// </summary>
    public static DecisionCuentaMicrosoft ComprobarCuentaActiva(DecisionCuentaMicrosoft decision, ApplicationUser? cuenta, DateTimeOffset ahora) =>
        decision is DecisionCuentaMicrosoft.EntrarConCuentaVinculada or DecisionCuentaMicrosoft.VincularCuentaExistente
        && cuenta is not null && cuenta.EstaDesactivada(ahora)
            ? DecisionCuentaMicrosoft.RechazarCuentaDesactivada
            : decision;

    /// <summary>
    /// Con qué cuenta de TALVEG entra una identidad de Microsoft.
    ///
    /// <para>
    /// Primero manda el vínculo ya guardado (proveedor + <c>oid</c> y <c>tid</c> de la
    /// identidad, o el <c>sub</c> de un vínculo anterior a esa clave; ninguno cambia
    /// aunque cambie el correo). Solo sin vínculo se mira el correo, y solo para la
    /// primera vinculación de una cuenta creada antes por invitación. El
    /// correo de Entra es un atributo editable por quien administra el directorio:
    /// no prueba que la persona sea la dueña de una cuenta de TALVEG. Por eso una
    /// coincidencia de correo solo se acepta en el Tenant propietario declarado para
    /// este inicio de sesión (<see cref="AzureAdOptions.TenantHydraId"/>), solo si
    /// esa cuenta no está ya vinculada a otra identidad de Microsoft y solo si sigue
    /// pendiente de activación (sin contraseña ni login externo: la persona nunca
    /// entró). Una cuenta en uso sin vínculo no se vincula por correo: la MFA de
    /// Microsoft prueba quién controla la identidad del directorio, no la cuenta de
    /// TALVEG, y su TOTP se daría de alta en el mismo paso (D-L6). Fuera de ese
    /// Tenant —otra organización, Soporte TALVEG o cualquier Actor de Plataforma— no
    /// se entra nunca por Microsoft, ni con vínculo previo.
    /// </para>
    ///
    /// <para>
    /// El inicio con Microsoft no crea cuentas (invitación previa, decisión D-3 de
    /// 2026-10-25). Solo entra quien ya tiene una cuenta de TALVEG en el Tenant
    /// destino con ese correo, creada antes por un Administrador o por el Actor de
    /// Plataforma TALVEG. Antes había alta automática sin rol: como el correo de
    /// Entra no está verificado, abría una cuenta a cualquier persona del directorio.
    /// </para>
    /// </summary>
    /// <param name="tenantCuentaVinculada">Tenant propietario de la cuenta ya vinculada a esta identidad, si la hay.</param>
    /// <param name="tenantCuentaPorCorreo">Tenant propietario de la cuenta con el mismo correo, si la hay (solo se consulta sin vínculo).</param>
    /// <param name="cuentaPorCorreoTieneOtraIdentidadMicrosoft">La cuenta con el mismo correo ya está vinculada a otra identidad de Microsoft.</param>
    /// <param name="cuentaPorCorreoPendienteDeActivacion">La cuenta con el mismo correo sigue en alta por invitación: sin contraseña y sin ningún login externo.</param>
    /// <param name="tenantDestino">El Tenant propietario declarado en <see cref="AzureAdOptions.TenantHydraId"/>.</param>
    public static DecisionCuentaMicrosoft DecidirCuenta(
        Guid? tenantCuentaVinculada, Guid? tenantCuentaPorCorreo, bool cuentaPorCorreoTieneOtraIdentidadMicrosoft,
        bool cuentaPorCorreoPendienteDeActivacion, Guid tenantDestino)
    {
        if (tenantDestino == Guid.Empty)
            return DecisionCuentaMicrosoft.RechazarSinTenantDestino;

        if (tenantCuentaVinculada is { } vinculada)
            return vinculada == tenantDestino
                ? DecisionCuentaMicrosoft.EntrarConCuentaVinculada
                : DecisionCuentaMicrosoft.RechazarCuentaDeOtroTenant;

        if (tenantCuentaPorCorreo is { } porCorreo)
        {
            if (porCorreo != tenantDestino)
                return DecisionCuentaMicrosoft.RechazarCuentaDeOtroTenant;

            if (cuentaPorCorreoTieneOtraIdentidadMicrosoft)
                return DecisionCuentaMicrosoft.RechazarCuentaVinculadaAOtraIdentidad;

            return cuentaPorCorreoPendienteDeActivacion
                ? DecisionCuentaMicrosoft.VincularCuentaExistente
                : DecisionCuentaMicrosoft.RechazarCuentaEnUsoSinVinculo;
        }

        return DecisionCuentaMicrosoft.RechazarSinCuentaPrevia;
    }
}

/// <summary>Resultado de <see cref="InicioSesionMicrosoft.DecidirCuenta"/>.</summary>
public enum DecisionCuentaMicrosoft
{
    /// <summary>La identidad ya estaba vinculada a una cuenta del Tenant destino.</summary>
    EntrarConCuentaVinculada,

    /// <summary>Cuenta del Tenant destino con el mismo correo, sin otra identidad de Microsoft y pendiente de activación (alta por invitación): se vincula.</summary>
    VincularCuentaExistente,

    /// <summary>
    /// Cuenta del Tenant destino con el mismo correo, sin vínculo de Microsoft, pero en uso (tiene
    /// contraseña o ya entró con un login externo): el correo no prueba que la identidad sea su
    /// dueña. Lo resuelve el Administrador del Tenant (D-L6).
    /// </summary>
    RechazarCuentaEnUsoSinVinculo,

    /// <summary>Sin vínculo y sin correo ni <c>preferred_username</c> en el token: no hay alta por invitación que buscar.</summary>
    RechazarSinCorreo,

    /// <summary>Ninguna cuenta con ese correo en el Tenant destino: no se crea nada; la tiene que dar de alta antes un Administrador.</summary>
    RechazarSinCuentaPrevia,

    /// <summary>La cuenta existe, pero está desactivada: ni se entra ni se vincula.</summary>
    RechazarCuentaDesactivada,

    /// <summary>La cuenta encontrada pertenece a otro Tenant propietario: nunca se entra en ella por Microsoft.</summary>
    RechazarCuentaDeOtroTenant,

    /// <summary>La cuenta del correo ya tiene otra identidad de Microsoft: un segundo vínculo sería una toma de cuenta.</summary>
    RechazarCuentaVinculadaAOtraIdentidad,

    /// <summary>Falta <see cref="AzureAdOptions.TenantHydraId"/>: no se sabe a qué Tenant pertenecería nadie.</summary>
    RechazarSinTenantDestino,
}

/// <summary>Resultado de <see cref="InicioSesionMicrosoft.DecidirSegundoFactor"/>.</summary>
public enum SegundoFactorMicrosoft
{
    /// <summary>Microsoft acreditó la MFA (<c>acrs</c> con el contexto configurado, o <c>amr</c> con un método de <see cref="InicioSesionMicrosoft.MetodosAmrMultifactor"/>).</summary>
    SesionDirecta,

    /// <summary>Se pide el TOTP de TALVEG antes de emitir la sesión: sin MFA de Microsoft, o en la primera vinculación.</summary>
    PedirTotp,

    /// <summary>Primera vinculación de una cuenta sin TOTP: lo da de alta, tras reautenticarse en Microsoft, antes de vincular.</summary>
    DarDeAltaTotp,

    /// <summary>Sin MFA de Microsoft ni TOTP configurado: no se emite sesión.</summary>
    RechazarSinSegundoFactor,
}

/// <summary>Resultado de <see cref="InicioSesionMicrosoft.DecidirVinculoTrasTotp"/>.</summary>
public enum DecisionVinculoTrasTotp
{
    /// <summary>La cuenta no tiene identidad de Microsoft: se vincula la pendiente.</summary>
    Vincular,

    /// <summary>La cuenta ya tiene vinculada justo esta identidad: nada que hacer.</summary>
    YaVinculada,

    /// <summary>La cuenta ya tiene otra identidad de Microsoft: no se añade una segunda.</summary>
    RechazarOtraIdentidad,
}
