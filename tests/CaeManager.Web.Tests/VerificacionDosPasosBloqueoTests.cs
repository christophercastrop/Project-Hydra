using Bunit;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Components.Account.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
// Dentro de la subclase de SignInManager, «Options» es la propiedad heredada.
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// En el paso de verificación en dos pasos, una cuenta bloqueada no puede
/// recibir «Código no válido. Revisa tu aplicación autenticadora e intenta
/// nuevamente.»: la manda a reintentar algo que no funcionará mientras dure el
/// bloqueo. Al revés que en Login.razor, aquí el bloqueo sí se dice, porque
/// para llegar a este paso la contraseña ya está demostrada y no hay cuentas
/// que enumerar.
/// </summary>
public class VerificacionDosPasosBloqueoTests : BunitContext
{
    private const string TextoCodigoNoValido = "Código no válido";
    private const string TextoBloqueo = "Tu cuenta está bloqueada temporalmente";

    private readonly SignInManagerFalso _signIn = new();
    private readonly RegistroCapturado _registro = new();
    private readonly RevocacionesCapturadas _revocaciones = new();

    public VerificacionDosPasosBloqueoTests()
    {
        Services.AddSingleton<SignInManager<ApplicationUser>>(_signIn);
        Services.AddSingleton<IRegistroSesionesUsuario>(_revocaciones);
        Services.AddSingleton<ILoggerFactory>(new LoggerFactory([_registro]));
        Services.AddSingleton<IEleccionLiderService>(new CerrojoSiempreConcedidoFalso());
        Services.AddLocalization();
    }

    [Fact]
    public async Task Con_la_cuenta_bloqueada_dice_que_esta_bloqueada_y_no_ofrece_reintentar_el_codigo()
    {
        _signIn.Resultado = SignInResult.LockedOut;
        var cut = Render<LoginCon2fa>();

        await EnviarCodigoAsync(cut);

        var alerta = cut.Find("[role=alert]");
        alerta.TextContent.Should().Contain(TextoBloqueo);
        alerta.TextContent.Should().NotContain(TextoCodigoNoValido,
            "el mensaje de código incorrecto manda a reintentar, y bloqueado no sirve de nada");
        cut.FindAll("#codigo").Should().BeEmpty("con la cuenta bloqueada no hay código que reintentar");
        cut.FindAll("form").Should().BeEmpty("no puede quedar ningún formulario de envío, tenga el campo que tenga");
        cut.Find("a.acceso-entrar").GetAttribute("href").Should().Be("/cuenta/iniciar-sesion");
        _registro.Mensajes.Should().Contain(m => m.Contains("cuenta bloqueada"),
            "el log distingue el bloqueo del código incorrecto");
        _signIn.SesionCerrada.Should().BeTrue(
            "el paso de 2FA pendiente se cierra: desbloqueada la cuenta, volver aquí no debe ahorrar la contraseña");
    }

    /// <summary>Control: sin bloqueo, el código incorrecto sigue diciéndose igual.</summary>
    [Fact]
    public async Task Con_un_codigo_incorrecto_sin_bloqueo_sigue_diciendo_codigo_no_valido()
    {
        _signIn.Resultado = SignInResult.Failed;
        var cut = Render<LoginCon2fa>();

        await EnviarCodigoAsync(cut);

        var alerta = cut.Find("[role=alert]");
        alerta.TextContent.Should().Contain(TextoCodigoNoValido);
        alerta.TextContent.Should().NotContain(TextoBloqueo);
        cut.FindAll("#codigo").Should().ContainSingle("sin bloqueo se puede volver a intentar");
        _registro.Mensajes.Should().NotContain(m => m.Contains("cuenta bloqueada"),
            "un código incorrecto no se registra como bloqueo");
        _signIn.SesionCerrada.Should().BeFalse("sin bloqueo el paso de 2FA sigue abierto para reintentar");
    }

    /// <summary>
    /// La propiedad que demuestra que el cerrojo protege de verdad el
    /// contador de bloqueo: cuando ya hay una verificación en curso para el
    /// mismo usuario, <c>SignInManager</c> no debe tocarse en absoluto — ni
    /// una sola llamada — porque cada llamada a
    /// <c>TwoFactorAuthenticatorSignInAsync</c> con un código, válido o no,
    /// cuenta como un intento real para Identity.
    ///
    /// Que el cerrojo mismo excluya a un competidor concurrente ya está
    /// probado contra PostgreSQL real en
    /// <c>EleccionLiderPostgresServiceTests.Solo_una_replica_gana_el_liderazgo_para_la_misma_clave</c>
    /// (con <c>TaskCompletionSource</c> forzando el solape de verdad — un E2E
    /// con dos POST HTTP "concurrentes" no lo logra de forma fiable: medido,
    /// con el cerrojo retirado del todo, <c>AccessFailedCount</c> seguía
    /// subiendo solo 1 en las tres repeticiones que se probaron, no 2 —
    /// probablemente por el token de concurrencia de Identity absorbiendo la
    /// segunda escritura antes de que el segundo POST llegue a solaparse de
    /// verdad con el primero. Ese test se descartó por no ser sensible: daba
    /// verde con o sin cerrojo). Lo que falta demostrar, y es lo único que
    /// puede fallar por un error de cableado en <c>LoginCon2fa</c>, es que la
    /// página respeta el "false" del cerrojo y no llama a Identity de todos
    /// modos — eso es exactamente lo que prueba este test, sin depender de
    /// ganar ninguna carrera.
    /// </summary>
    [Fact]
    public async Task Con_el_cerrojo_ocupado_no_se_llama_a_SignInManager_y_se_avisa_al_usuario()
    {
        var cerrojo = new CerrojoQueRechazaFalso();
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        var cut = Render<LoginCon2fa>();

        await EnviarCodigoAsync(cut);

        _signIn.LlamadasVerificacion.Should().Be(0,
            "el segundo envío se rechaza ANTES de tocar SignInManager — no cuenta como intento fallido");
        var alerta = cut.Find("[role=alert]");
        alerta.TextContent.Should().Contain("Ya se está verificando");
        alerta.TextContent.Should().NotContain(TextoCodigoNoValido,
            "no hubo ningún código evaluado: el rechazo es del cerrojo, no de Identity");
        cut.FindAll("#codigo").Should().ContainSingle("el rechazo del cerrojo no cierra el paso de 2FA");
        _registro.Mensajes.Should().Contain(m => m.Contains("ya había una en curso"),
            "el rechazo se audita distinto de un código incorrecto");
    }

    // ---------- Otra sesión abierta en el mismo navegador ----------

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public void Con_la_sesion_de_otro_Tenant_viva_se_cierra_y_se_recarga_el_paso(string metodo)
    {
        var (http, autenticacion) = ConSesion(metodo, tenantDeLaSesion: Guid.NewGuid(), pasoPendiente: true);

        var cut = Render<LoginCon2fa>(p => p.AddCascadingValue(http));

        cut.FindAll("form").Should().BeEmpty("el código no se verifica con la otra sesión viva");
        autenticacion.Cerrados.Should().Equal(IdentityConstants.ApplicationScheme);
        _revocaciones.Revocadas.Should().Equal([(CuentaDeLaOtraSesion, OtraSesion)], "la sesión anterior tampoco vale ya en el servidor");
        http.Response.Headers.SetCookie.ToString().Should().Contain("cae_cliente_activo=;");
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void No_se_cierra_la_sesion_del_mismo_Tenant_ni_sin_paso_pendiente(bool mismoTenant, bool pasoPendiente)
    {
        var (http, autenticacion) = ConSesion("GET", mismoTenant ? Guid.Empty : Guid.NewGuid(), pasoPendiente);

        Render<LoginCon2fa>(p => p.AddCascadingValue(http));

        autenticacion.Cerrados.Should().BeEmpty();
        _revocaciones.Revocadas.Should().BeEmpty();
    }

    private static readonly Guid CuentaDeLaOtraSesion = Guid.NewGuid();
    private static readonly Guid OtraSesion = Guid.NewGuid();

    /// <summary>La cuenta pendiente de este arnés tiene <c>TenantId</c> vacío.</summary>
    private (HttpContext Http, AutenticacionConSesion Autenticacion) ConSesion(string metodo, Guid tenantDeLaSesion, bool pasoPendiente)
    {
        var autenticacion = new AutenticacionConSesion(pasoPendiente);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(autenticacion)
                .AddSingleton<CaeManager.Application.Common.ITenantActual>(
                    new CaeManager.Infrastructure.MultiTenancy.TenantActualAmbiental { TenantId = tenantDeLaSesion })
                .AddSingleton<IRegistroSesionesUsuario>(_revocaciones)
                .BuildServiceProvider(),
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, CuentaDeLaOtraSesion.ToString()),
                    new System.Security.Claims.Claim(SignInManagerCuentaDesactivada.ClaimSid, OtraSesion.ToString("N")),
                ], "prueba")),
        };
        http.Request.Method = metodo;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
        return (http, autenticacion);
    }

    private sealed class AutenticacionConSesion(bool pasoPendiente) : IAuthenticationService
    {
        public List<string?> Cerrados { get; } = [];

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(pasoPendiente && scheme == IdentityConstants.TwoFactorUserIdScheme
                ? AuthenticateResult.Success(new AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(), scheme))
                : AuthenticateResult.NoResult());

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            Cerrados.Add(scheme);
            return Task.CompletedTask;
        }

        public Task SignInAsync(HttpContext context, string? scheme, System.Security.Claims.ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    // ---------- Código de recuperación (P0-8, FS-01) ----------
    //
    // SignInManager.TwoFactorRecoveryCodeSignInAsync ni mira el bloqueo ni cuenta
    // los fallos; la página hace las dos cosas. Sin ellas, un código de
    // recuperación sería la puerta trasera de una cuenta bloqueada por intentos
    // y un canal de prueba sin límite.

    [Fact]
    public async Task Un_codigo_de_recuperacion_valido_entra_sin_contar_un_fallo()
    {
        _signIn.ResultadoRecuperacion = SignInResult.Success;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "abcde-12345");

        _signIn.CodigosRecuperacionProbados.Should().Equal("abcde-12345");
        _signIn.Usuarios.Fallos.Should().Be(0);
        _registro.Mensajes.Should().Contain(m => m.Contains("correcta con código de recuperación"));
    }

    /// <summary>
    /// El código era bueno y el inicio lo rechazó el sello: ni fue un intento fallido ni hay nada que reintentar.
    /// Tampoco se cierra la sesión, porque se llevaría la cookie de una sesión legítima previa.
    /// </summary>
    [Fact]
    public async Task Un_codigo_de_recuperacion_rechazado_por_el_sello_cierra_el_paso_sin_gastar_un_intento()
    {
        _signIn.ResultadoRecuperacion = SignInResult.NotAllowed;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "abcde-12345");

        _signIn.Usuarios.Fallos.Should().Be(0);
        ComprobarPasoCerradoSinNadaQueReintentar(cut);
        cut.Find("[role=alert]").TextContent.Should().NotContain("Código de recuperación no válido");
        _registro.Mensajes.Should().Contain(m => m.Contains("la credencial cambió durante el inicio de sesión"));
    }

    [Fact]
    public async Task Un_codigo_de_la_aplicacion_rechazado_sin_emitir_la_sesion_cierra_el_paso()
    {
        _signIn.Resultado = SignInResult.NotAllowed;
        var cut = Render<LoginCon2fa>();

        await EnviarCodigoAsync(cut);

        ComprobarPasoCerradoSinNadaQueReintentar(cut);
        cut.Find("[role=alert]").TextContent.Should().NotContain(TextoCodigoNoValido);
        _registro.Mensajes.Should().Contain(m => m.Contains("rechazada sin emitir la sesión"));
    }

    private void ComprobarPasoCerradoSinNadaQueReintentar(IRenderedComponent<LoginCon2fa> cut)
    {
        cut.Find("[role=alert]").TextContent.Should().Contain("No se ha podido completar el inicio de sesión");
        cut.FindAll("form").Should().BeEmpty("reintentar no serviría de nada");
        cut.Find("a.acceso-entrar").GetAttribute("href").Should().Be("/cuenta/iniciar-sesion");
        _signIn.SesionCerrada.Should().BeFalse("no se emitió una sesión que sustituya a la que ya hubiera");
    }

    [Fact]
    public async Task Un_codigo_de_recuperacion_incorrecto_cuenta_un_intento_fallido()
    {
        _signIn.ResultadoRecuperacion = SignInResult.Failed;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "zzzzz-zzzzz");

        _signIn.Usuarios.Fallos.Should().Be(1, "cada código probado gasta un intento, como el de la aplicación");
        cut.Find("[role=alert]").TextContent.Should().Contain("Código de recuperación no válido");
        cut.FindAll("#recuperacion").Should().ContainSingle("sin bloqueo se puede volver a intentar");
        _signIn.SesionCerrada.Should().BeFalse();
    }

    [Fact]
    public async Task Con_la_cuenta_ya_bloqueada_el_codigo_de_recuperacion_ni_se_prueba()
    {
        _signIn.Usuarios.Bloqueado = true;
        _signIn.ResultadoRecuperacion = SignInResult.Success;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "abcde-12345");

        _signIn.CodigosRecuperacionProbados.Should().BeEmpty(
            "un código válido no puede abrir una cuenta bloqueada por intentos");
        cut.Find("[role=alert]").TextContent.Should().Contain(TextoBloqueo);
        cut.FindAll("form").Should().BeEmpty();
        _signIn.SesionCerrada.Should().BeTrue();
    }

    [Fact]
    public async Task El_fallo_que_agota_los_intentos_dice_bloqueada_y_cierra_el_paso()
    {
        _signIn.ResultadoRecuperacion = SignInResult.Failed;
        _signIn.Usuarios.BloquearTrasFallos = 1;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "zzzzz-zzzzz");

        cut.Find("[role=alert]").TextContent.Should().Contain(TextoBloqueo);
        _signIn.SesionCerrada.Should().BeTrue();
    }

    /// <summary>
    /// Revisión Codex: si el intento fallido no se pudo registrar (concurrencia
    /// optimista), seguir en el paso permitiría probar códigos sin gastar intentos.
    /// </summary>
    [Fact]
    public async Task Un_fallo_que_no_se_pudo_registrar_cierra_el_paso()
    {
        _signIn.ResultadoRecuperacion = SignInResult.Failed;
        _signIn.Usuarios.RegistroFalla = true;
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "zzzzz-zzzzz");

        cut.Find("[role=alert]").TextContent.Should().Contain("No pudimos registrar el intento");
        cut.FindAll("form").Should().BeEmpty();
        _signIn.SesionCerrada.Should().BeTrue();
    }

    [Fact]
    public async Task Un_codigo_de_recuperacion_vacio_no_gasta_un_intento()
    {
        var cut = RenderizarModoRecuperacion();

        await EnviarRecuperacionAsync(cut, "   ");

        _signIn.CodigosRecuperacionProbados.Should().BeEmpty();
        _signIn.Usuarios.Fallos.Should().Be(0);
        cut.Find("[role=alert]").TextContent.Should().Contain("Introduce un código de recuperación.");
    }

    // ── Primera vinculación de Microsoft sin TOTP (decisiones de 2026-10-28 y A de 2026-12-01) ─────

    /// <summary>
    /// TwoFactorAuthenticatorSignInAsync no mira si el TOTP está activado: sin esta guarda,
    /// una clave sin activar serviría para entrar. Sin marca de alta no hay nada que verificar.
    /// </summary>
    [Fact]
    public void Sin_TOTP_activado_y_sin_marca_de_alta_no_se_ofrece_verificar()
    {
        _signIn.Usuarios.TotpActivado = false;

        var cut = Render<LoginCon2fa>();

        cut.FindAll("#codigo").Should().BeEmpty();
        cut.FindAll("#codigo-alta").Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/cuenta/iniciar-sesion");
    }

    /// <summary>
    /// Decisión A de 2026-12-01 (fallo cerrado): Microsoft no da de alta el TOTP. La cookie de dos pasos de una primera
    /// vinculación de una cuenta sin TOTP, también la que el callback dejaba antes de la decisión con la marca del alta,
    /// vuelve al inicio con el aviso: ni se genera ni se enseña una clave, ni se activa el TOTP, ni se revoca nada.
    /// </summary>
    [Theory]
    [InlineData("GET", true)]
    [InlineData("POST", true)]
    [InlineData("GET", false)]
    public void Una_cookie_de_Microsoft_sin_TOTP_activado_no_da_de_alta_el_TOTP_y_vuelve_con_el_aviso(
        string metodo, bool conMarcaRetirada)
    {
        _signIn.Usuarios.TotpActivado = false;

        var cut = RenderizarConCookieDeMicrosoft(metodo, conMarcaRetirada);

        cut.FindAll("#codigo").Should().BeEmpty("sin TOTP activado no se verifica nada");
        cut.FindAll("#codigo-alta, img, code").Should().BeEmpty("no se enseña ninguna clave ni QR");
        _signIn.Usuarios.Reinicios.Should().Be(0, "no se genera una clave nueva");
        _signIn.Usuarios.Activaciones.Should().Be(0, "no se activa el TOTP");
        _signIn.Usuarios.Vinculos.Should().BeEmpty();
        _revocaciones.DemasCerradas.Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/cuenta/iniciar-sesion?errorSso=sin-totp",
            "la persona ve el aviso de que con Microsoft no se configura la verificación en dos pasos");
    }

    /// <summary>
    /// Con el TOTP ya activado, la cookie de dos pasos de Microsoft (aunque traiga la marca retirada) pide el código como
    /// cualquier inicio y no toca la clave.
    /// </summary>
    [Fact]
    public void Con_el_TOTP_ya_activado_la_cookie_de_Microsoft_pide_el_codigo_y_no_toca_la_clave()
    {
        var cut = RenderizarConCookieDeMicrosoft("GET", conMarcaRetirada: true);

        _signIn.Usuarios.Reinicios.Should().Be(0);
        cut.FindAll("#codigo").Should().ContainSingle();
        cut.FindAll("#codigo-alta").Should().BeEmpty();
    }

    [Fact]
    public async Task Superado_el_TOTP_de_una_primera_vinculacion_se_vincula_y_se_termina_en_el_destino()
    {
        _signIn.Resultado = SignInResult.Success;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
        var cut = RenderizarConCookieDeMicrosoft("POST", conMarcaRetirada: true);

        await EnviarCodigoAsync(cut);

        _signIn.Usuarios.Vinculos.Should().ContainSingle().Which.ProviderKey.Should().Be("sub-1");
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("/documentos").And.NotContain("configurar-2fa",
            "la marca retirada ya no desvía a la página del alta");
    }

    private IRenderedComponent<LoginCon2fa> RenderizarConCookieDeMicrosoft(string metodo, bool conMarcaRetirada)
    {
        var principal = InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(Guid.NewGuid(),
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft"));
        if (conMarcaRetirada)
            ((System.Security.Claims.ClaimsIdentity)principal.Identity!).AddClaim(
                new System.Security.Claims.Claim(InicioSesionMicrosoftTests.MarcaAltaTotpRetirada, "1"));
        var contexto = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(new AutenticacionDosPasosFalsa(principal))
                .BuildServiceProvider(),
        };
        contexto.Request.Method = metodo;
        return Render<LoginCon2fa>(p => p.AddCascadingValue(contexto));
    }
    private sealed class AutenticacionDosPasosFalsa(System.Security.Claims.ClaimsPrincipal principal) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, scheme ?? string.Empty)));
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, System.Security.Claims.ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private IRenderedComponent<LoginCon2fa> RenderizarModoRecuperacion()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/verificar-2fa?modo=recuperacion");
        var cut = Render<LoginCon2fa>();
        cut.FindAll("#codigo").Should().BeEmpty("control del instrumento: estamos en el modo de recuperación");
        return cut;
    }

    private static async Task EnviarRecuperacionAsync(IRenderedComponent<LoginCon2fa> cut, string codigo)
    {
        await cut.Find("#recuperacion").ChangeAsync(new ChangeEventArgs { Value = codigo });
        await cut.Find("form").SubmitAsync();
    }

    private static async Task EnviarCodigoAsync(IRenderedComponent<LoginCon2fa> cut)
    {
        await cut.Find("#codigo").ChangeAsync(new ChangeEventArgs { Value = "123456" });
        await cut.Find("form").SubmitAsync();
    }

    /// <summary>
    /// <see cref="SignInManager{TUser}"/> es una clase concreta; sus métodos son
    /// virtuales, así que se sustituyen solo los dos que usa la página.
    /// </summary>
    private sealed class SignInManagerFalso : SignInManager<ApplicationUser>
    {
        public ApplicationUser Pendiente { get; } = new() { Id = Guid.NewGuid() };

        public SignInManagerFalso() : this(new UsuariosConBloqueoFalso())
        {
        }

        private SignInManagerFalso(UsuariosConBloqueoFalso usuarios)
            : base(usuarios, new HttpContextAccessor(),
                new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
                Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
                new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
                new DefaultUserConfirmation<ApplicationUser>())
        {
            Usuarios = usuarios;
        }

        public UsuariosConBloqueoFalso Usuarios { get; }

        public SignInResult Resultado { get; set; } = SignInResult.Failed;

        public SignInResult ResultadoRecuperacion { get; set; } = SignInResult.Failed;

        public List<string> CodigosRecuperacionProbados { get; } = [];

        public override Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
        {
            CodigosRecuperacionProbados.Add(recoveryCode);
            return Task.FromResult(ResultadoRecuperacion);
        }

        public bool SesionCerrada { get; private set; }

        public int LlamadasVerificacion { get; private set; }

        public override Task SignOutAsync()
        {
            SesionCerrada = true;
            return Task.CompletedTask;
        }

        public override Task<ApplicationUser?> GetTwoFactorAuthenticationUserAsync() =>
            Task.FromResult<ApplicationUser?>(Pendiente);

        public override Task<SignInResult> TwoFactorAuthenticatorSignInAsync(string code, bool isPersistent, bool rememberClient)
        {
            LlamadasVerificacion++;
            return Task.FromResult(Resultado);
        }
    }

    /// <summary>
    /// Cerrojo de prueba que siempre rechaza, como si otra petición ya
    /// estuviera dentro: nunca ejecuta <c>trabajo</c>, así que si
    /// <c>LoginCon2fa</c> llamara a <c>SignInManager</c> de todos modos sería
    /// un error de cableado en la página, no del cerrojo.
    /// </summary>
    private sealed class CerrojoQueRechazaFalso : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>
    /// Cerrojo de prueba que siempre concede: una sola instancia de bUnit
    /// entre los dos envíos no compite consigo misma, así que el cerrojo real
    /// (Postgres) no aporta nada aquí — ejecuta el trabajo directamente, para
    /// no depender de una base de datos en un test de renderizado.
    /// </summary>
    private sealed class CerrojoSiempreConcedidoFalso : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Solo el bloqueo y el contador de fallos, que es lo que la página consulta
    /// en el modo de recuperación; el almacén no se usa.
    /// </summary>
    private sealed class UsuariosConBloqueoFalso() : UserManager<ApplicationUser>(
        new AlmacenSinUso(), Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
        NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public bool Bloqueado { get; set; }
        public int Fallos { get; private set; }
        public int? BloquearTrasFallos { get; set; }
        public bool RegistroFalla { get; set; }

        // Quien llega a la verificación tiene el TOTP activado, salvo la primera vinculación
        // de Microsoft que aún lo tiene que dar de alta.
        public bool TotpActivado { get; set; } = true;
        public int Reinicios { get; private set; }
        public int Activaciones { get; private set; }
        public bool ReinicioFalla { get; set; }
        public bool ActivacionFalla { get; set; }
        public List<UserLoginInfo> Vinculos { get; } = [];
        public const string ClaveAutenticador = "JBSWY3DPEHPK3PXP";
        public const string CodigoValido = "654321";

        public override Task<bool> IsLockedOutAsync(ApplicationUser user) => Task.FromResult(Bloqueado);

        public override Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user) => Task.FromResult(TotpActivado);

        public override Task<IdentityResult> ResetAuthenticatorKeyAsync(ApplicationUser user)
        {
            Reinicios++;
            return Task.FromResult(ReinicioFalla ? IdentityResult.Failed() : IdentityResult.Success);
        }

        public override Task<string?> GetAuthenticatorKeyAsync(ApplicationUser user) => Task.FromResult<string?>(ClaveAutenticador);

        public override Task<bool> VerifyTwoFactorTokenAsync(ApplicationUser user, string tokenProvider, string token) =>
            Task.FromResult(token == CodigoValido);

        public override Task<IdentityResult> SetTwoFactorEnabledAsync(ApplicationUser user, bool enabled)
        {
            if (ActivacionFalla) return Task.FromResult(IdentityResult.Failed(new IdentityError { Description = "fallo" }));
            Activaciones++;
            TotpActivado = enabled;
            return Task.FromResult(IdentityResult.Success);
        }

        public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user) =>
            Task.FromResult<IList<UserLoginInfo>>([.. Vinculos]);

        public override Task<ApplicationUser?> FindByLoginAsync(string loginProvider, string providerKey) =>
            Task.FromResult<ApplicationUser?>(null);

        public override Task<IdentityResult> AddLoginAsync(ApplicationUser user, UserLoginInfo login)
        {
            Vinculos.Add(login);
            return Task.FromResult(IdentityResult.Success);
        }

        public override Task<IdentityResult> AccessFailedAsync(ApplicationUser user)
        {
            // Como UpdateAsync al perder la concurrencia optimista: no cuenta y lo dice.
            if (RegistroFalla)
                return Task.FromResult(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));
            Fallos++;
            if (Fallos >= BloquearTrasFallos) Bloqueado = true;
            return Task.FromResult(IdentityResult.Success);
        }
    }

    /// <summary>El UserManager solo existe para construir el SignInManager; no se consulta.</summary>
    private sealed class AlmacenSinUso : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Recoge lo que se escribe en la categoría de auditoría de autenticación.</summary>
    private sealed class RegistroCapturado : ILoggerProvider
    {
        public List<string> Mensajes { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Registro(this, categoryName);

        public void Dispose() { }

        private sealed class Registro(RegistroCapturado dueno, string categoria) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (categoria == AuditoriaAutenticacion.CategoriaLog)
                    dueno.Mensajes.Add(formatter(state, exception));
            }
        }
    }
}
