using System.Net;
using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CaeManager.Web.Tests;

/// <summary>
/// Inicio de sesión corporativo con Microsoft Entra ID sin base de datos ni
/// credenciales: la regla de con qué cuenta entra una identidad de Microsoft, el
/// gate de configuración y la redirección real del manejador OpenID Connect hacia
/// Microsoft (servidor Kestrel en 127.0.0.1, metadatos estáticos: no sale a la red).
/// </summary>
public class InicioSesionMicrosoftTests
{
    [Theory]
    [InlineData("sin-mfa", false)]
    [InlineData("sin-cuenta", false)]
    [InlineData("invitada", false)]
    [InlineData("sin-mfa", true)]
    [InlineData("suspendido", false)]
    [InlineData("en-uso", false)]
    public async Task El_callback_rechaza_la_cookie_externa_de_prueba_o_manipulada(string caso, bool manipulada)
    {
        // La primera vinculación de una invitación pendiente (cuenta hallada por correo, sin
        // contraseña ni login externo) ya no se rechaza: va al TOTP o a su alta, ver
        // La_primera_vinculacion_nunca_entra_directa_ni_guarda_el_vinculo. «en-uso» (D-L6, ALTO
        // de Codex en la #2099): el correo coincide con una cuenta con contraseña y sin TOTP, y
        // el token trae MFA; antes se daba de alta un TOTP nuevo y se vinculaba.
        var cuenta = new ApplicationUser { TenantId = TenantDestino };
        var usuarios = new UsuariosConVinculos
        {
            DuenaDeLaIdentidad = caso is "sin-mfa" or "invitada" or "suspendido" ? cuenta : null,
            CuentaPorCorreo = caso == "en-uso" ? new ApplicationUser { TenantId = TenantDestino, PasswordHash = "hash-de-una-contrasena" } : null,
        };
        var vigilancia = new VigilanciaDePrueba();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddCookie(IdentityConstants.TwoFactorUserIdScheme);
        builder.Services.AddIdentityCore<ApplicationUser>().AddSignInManager();
        builder.Services.AddSingleton<UserManager<ApplicationUser>>(usuarios);
        builder.Services.Configure<AzureAdOptions>(o => o.TenantHydraId = TenantDestino);
        builder.Services.AddSingleton<CaeManager.Infrastructure.Seguridad.IVigilanciaInicioSesion>(vigilancia);
        builder.Services.AddSingleton<CaeManager.Application.Tenants.IEstadoOperativoTenant>(
            new EstadoOperativoDePrueba(caso == "suspendido" ? TenantDestino : null));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapIdentityEndpoints();
        // Solo el arnés emite esta cookie sintética; el callback y su autenticación son reales.
        app.MapGet("/externa-de-prueba", async (HttpContext contexto) =>
        {
            var principal = Externo((ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", TidPrueba),
                (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", caso == "en-uso" ? "mfa" : "pwd"),
                ("acct", caso == "invitada" ? "1" : "0"));
            var propiedades = new AuthenticationProperties();
            propiedades.Items["LoginProvider"] = IdentityEndpointsExtensions.EsquemaMicrosoft;
            await contexto.SignInAsync(IdentityConstants.ExternalScheme, principal, propiedades);
        });
        await app.StartAsync();
        using var manejador = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var cliente = new HttpClient(manejador) { BaseAddress = new Uri(app.Urls.Single()) };
        using var emision = await cliente.GetAsync("/externa-de-prueba");
        var cookie = emision.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        if (manipulada)
        {
            // Un solo carácter cambiado en mitad del valor protegido: la cookie deja de
            // descifrarse y el callback la trata como ausente.
            var inicioValor = cookie.IndexOf('=') + 1;
            var posicion = inicioValor + (cookie.Length - inicioValor) / 2;
            cookie = cookie[..posicion] + (cookie[posicion] == 'A' ? 'B' : 'A') + cookie[(posicion + 1)..];
        }
        using var peticion = new HttpRequestMessage(HttpMethod.Get, "/cuenta/microsoft-callback?returnUrl=%2Fdocumentos");
        peticion.Headers.Add("Cookie", cookie);

        using var respuesta = await cliente.SendAsync(peticion);

        respuesta.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var error = manipulada || caso == "invitada" ? "fallo" : caso is "suspendido" or "en-uso" ? "sin-cuenta" : caso;
        respuesta.Headers.Location!.OriginalString.Should().Be($"/cuenta/iniciar-sesion?errorSso={error}");
        usuarios.LlamadasAlta.Should().Be(0, "ningún rechazo puede guardar el vínculo");
        respuesta.Headers.TryGetValues("Set-Cookie", out var cookies);
        // También los trozos (.AspNetCore.Identity.ApplicationC1=…) de una sesión grande.
        (cookies ?? []).Should().NotContain(c =>
            c.StartsWith(".AspNetCore.Identity.Application", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0,
            "ningún rechazo emite una sesión de aplicación");
        (cookies ?? []).Should().NotContain(c =>
            c.StartsWith(".AspNetCore.Identity.TwoFactorUserId=", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0,
            "ningún rechazo deja un vínculo pendiente para LoginCon2fa, donde se daría de alta el TOTP");
        vigilancia.Resultados.Should().Equal(manipulada ? [] :
            [caso is "sin-mfa" or "suspendido" or "en-uso"
                ? CaeManager.Domain.Seguridad.ResultadoInicioSesion.Rechazado
                : CaeManager.Domain.Seguridad.ResultadoInicioSesion.Fallido]);
        await app.StopAsync();
    }

    /// <summary>
    /// Primera vinculación (decisión de 2026-10-28, ASVS 4.0.3 V2.1 y V3.7.1): la cuenta del
    /// Tenant destino se halla por correo y no tiene identidad de Microsoft. Nunca hay sesión
    /// directa ni se guarda el vínculo en el callback. Sin TOTP ni MFA de Microsoft, rechazo.
    /// Con MFA y sin TOTP, sin reautenticación se repite el desafío con prompt=login; con ella, la
    /// cookie de dos pasos lleva la marca del alta. Con TOTP, se pide sin reautenticar.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    public async Task La_primera_vinculacion_nunca_entra_directa_ni_guarda_el_vinculo(bool mfaMicrosoft, bool totp, bool reautenticada)
    {
        var opciones = OpcionesCompletas();
        var autorizacion = $"https://login.microsoftonline.com/{opciones.TenantId}/oauth2/v2.0/authorize";
        var usuarios = new UsuariosConVinculos { CuentaPorCorreo = new ApplicationUser { TenantId = TenantDestino }, TotpActivado = totp };
        var vigilancia = new VigilanciaDePrueba();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddCookie(IdentityConstants.TwoFactorUserIdScheme)
            .AddOpenIdConnect(IdentityEndpointsExtensions.EsquemaMicrosoft, o =>
            {
                InicioSesionMicrosoft.Configurar(o, opciones);
                o.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = $"https://login.microsoftonline.com/{opciones.TenantId}/v2.0",
                    AuthorizationEndpoint = autorizacion,
                    TokenEndpoint = $"https://login.microsoftonline.com/{opciones.TenantId}/oauth2/v2.0/token",
                };
            });
        builder.Services.AddIdentityCore<ApplicationUser>().AddSignInManager();
        builder.Services.AddSingleton<UserManager<ApplicationUser>>(usuarios);
        builder.Services.Configure<AzureAdOptions>(o => o.TenantHydraId = TenantDestino);
        builder.Services.AddSingleton<CaeManager.Infrastructure.Seguridad.IVigilanciaInicioSesion>(vigilancia);
        builder.Services.AddSingleton<CaeManager.Application.Tenants.IEstadoOperativoTenant>(
            new EstadoOperativoDePrueba(null));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapIdentityEndpoints();
        // Solo el arnés emite esta cookie sintética: con la marca, como la deja el desafío
        // con prompt=login al volver de Microsoft.
        app.MapGet("/externa-de-prueba", async (HttpContext contexto) =>
        {
            var principal = Externo((ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", TidPrueba),
                (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", mfaMicrosoft ? "mfa" : "pwd"));
            var propiedades = new AuthenticationProperties();
            propiedades.Items["LoginProvider"] = IdentityEndpointsExtensions.EsquemaMicrosoft;
            if (reautenticada)
                propiedades.Items[InicioSesionMicrosoft.ItemReautenticacion] = "1";
            await contexto.SignInAsync(IdentityConstants.ExternalScheme, principal, propiedades);
        });
        app.MapGet("/leer-dos-pasos", async (HttpContext contexto) =>
        {
            var principal = (await contexto.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Principal;
            return InicioSesionMicrosoft.VinculoPendiente(principal) is null ? "sin-vinculo"
                : InicioSesionMicrosoft.AltaTotpPendiente(principal) ? "alta" : "vinculo";
        });
        app.MapGet("/leer-clave-pendiente", async (HttpContext contexto) =>
            InicioSesionMicrosoft.VinculoPendiente(
                (await contexto.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Principal)?.ProviderKey ?? "");
        await app.StartAsync();
        using var manejador = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var cliente = new HttpClient(manejador) { BaseAddress = new Uri(app.Urls.Single()) };
        using var emision = await cliente.GetAsync("/externa-de-prueba");
        using var peticion = new HttpRequestMessage(HttpMethod.Get, "/cuenta/microsoft-callback?returnUrl=%2Fdocumentos");
        peticion.Headers.Add("Cookie", emision.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);

        using var respuesta = await cliente.SendAsync(peticion);

        respuesta.StatusCode.Should().Be(HttpStatusCode.Redirect);
        usuarios.LlamadasAlta.Should().Be(0, "el callback nunca guarda el vínculo de una primera vinculación");
        respuesta.Headers.TryGetValues("Set-Cookie", out var cookiesRespuesta);
        var cookies = (cookiesRespuesta ?? []).ToList();
        cookies.Should().NotContain(c =>
            c.StartsWith(".AspNetCore.Identity.Application", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0,
            "una primera vinculación nunca emite sesión de aplicación en el callback");
        var dosPasos = cookies.SingleOrDefault(c => c.StartsWith(".AspNetCore.Identity.TwoFactorUserId=", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0);

        if (!totp && !mfaMicrosoft)
        {
            respuesta.Headers.Location!.OriginalString.Should().Be("/cuenta/iniciar-sesion?errorSso=sin-mfa",
                "una contraseña de Entra sola no registra un factor nuevo en la cuenta");
            dosPasos.Should().BeNull();
            await app.StopAsync();
            return;
        }

        if (!totp && !reautenticada)
        {
            var destino = respuesta.Headers.Location!;
            destino.GetLeftPart(UriPartial.Path).Should().Be(autorizacion, "sin reautenticación se repite el desafío");
            QueryHelpers.ParseQuery(destino.Query)["prompt"].ToString().Should().Be("login");
            dosPasos.Should().BeNull("sin reautenticación no se deja nada pendiente");
            vigilancia.Resultados.Should().BeEmpty();
            await app.StopAsync();
            return;
        }

        respuesta.Headers.Location!.OriginalString.Should().Be("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
        dosPasos.Should().NotBeNull();
        using var lectura = new HttpRequestMessage(HttpMethod.Get, "/leer-dos-pasos");
        lectura.Headers.Add("Cookie", dosPasos!.Split(';')[0]);
        using var leida = await cliente.SendAsync(lectura);
        (await leida.Content.ReadAsStringAsync()).Should().Be(totp ? "vinculo" : "alta");
        using var lecturaClave = new HttpRequestMessage(HttpMethod.Get, "/leer-clave-pendiente");
        lecturaClave.Headers.Add("Cookie", dosPasos.Split(';')[0]);
        using var clave = await cliente.SendAsync(lecturaClave);
        (await clave.Content.ReadAsStringAsync()).Should().Be($"{OidPrueba}.{TidPrueba}",
            "el vínculo que se guardará es oid + tid, nunca el sub ni el correo");
        vigilancia.Resultados.Should().Equal([CaeManager.Domain.Seguridad.ResultadoInicioSesion.SegundoFactorRequerido]);
        await app.StopAsync();
    }

    /// <summary>
    /// Sesión directa con la identidad ya vinculada: un cambio de credencial durante el inicio deja sin cookie
    /// y SignInWithClaimsAsync no devuelve nada, así que el callback seguía de largo y anotaba un inicio correcto.
    /// La petición lleva además la cookie de una sesión anterior del mismo navegador: el rechazo no emitió
    /// ninguna que la sustituya, así que no se borra.
    /// </summary>
    [Fact]
    public Task El_callback_no_da_por_correcto_un_inicio_rechazado_por_el_sello() =>
        ComprobarCallbackRechazadoAsync<SignInManagerCuentaDesactivada>();

    /// <summary>Quien no sabe decir si el sello rechazó el inicio tampoco lo da por correcto.</summary>
    [Fact]
    public Task El_callback_no_da_por_correcto_un_inicio_de_un_SignInManager_de_otro_tipo() =>
        ComprobarCallbackRechazadoAsync<SignInManagerDeOtroTipo>();

    /// <summary>Control: con el sello vigente el mismo callback entra, y la guarda no lo confunde con un rechazo.</summary>
    [Fact]
    public async Task El_callback_con_el_sello_vigente_emite_la_sesion_y_la_da_por_correcta()
    {
        var vigilancia = new VigilanciaDePrueba();
        var sesiones = new SesionesDePrueba();

        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(selloVigente: true, vigilancia, sesiones);

        destino.Should().Be("/documentos");
        cookies.Should().ContainSingle(c => c.StartsWith(".AspNetCore.Identity.Application=", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0);
        vigilancia.Resultados.Should().Equal([CaeManager.Domain.Seguridad.ResultadoInicioSesion.Correcto]);
        sesiones.Registradas.Should().Be(1);
    }

    // ── #1831 (decisión de 2026-11-11): un SSO silencioso no concede la marca de autenticación reciente ──

    private static string? MarcaReciente(List<ClaimsPrincipal> emitidas) =>
        emitidas.Should().ContainSingle().Subject.FindFirst(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion)?.Value;

    [Fact]
    public async Task El_callback_sin_reautenticacion_emite_la_sesion_sin_la_marca_de_autenticacion_reciente()
    {
        var emitidas = new List<ClaimsPrincipal>();

        var (destino, _) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), emitidas: emitidas);

        destino.Should().Be("/documentos", "control: la sesión se emite");
        MarcaReciente(emitidas).Should().BeNull("Microsoft pudo reutilizar su sesión sin que nadie se autenticara");
    }

    private static string HaceMinutos(int minutos) =>
        DateTimeOffset.UtcNow.AddMinutes(-minutos).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task El_callback_de_una_reautenticacion_explicita_emite_la_sesion_con_la_marca()
    {
        var emitidas = new List<ClaimsPrincipal>();
        var antes = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(selloVigente: true, new VigilanciaDePrueba(),
            new SesionesDePrueba(), TokenVinculado(("amr", "mfa"), ("auth_time", HaceMinutos(2))), reautenticado: true, emitidas: emitidas);

        long.Parse(MarcaReciente(emitidas)!, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(antes);
    }

    /// <summary>
    /// Sin auth_time, la marca del state solo prueba que TALVEG pidió prompt=login, y quien tiene el navegador
    /// puede quitarlo de la URL: falla en cerrado. Con MapInboundClaims el manejador lo entrega renombrado.
    /// </summary>
    [Theory]
    [InlineData("auth_time", 60, false)]
    [InlineData("auth_time", 2, true)]
    [InlineData(ClaimTypes.AuthenticationInstant, 2, true)]
    [InlineData(ClaimTypes.AuthenticationInstant, 60, false)]
    [InlineData(null, 0, false)]
    public async Task La_reautenticacion_solo_cuenta_con_un_auth_time_reciente(string? tipo, int minutos, bool conMarca)
    {
        var emitidas = new List<ClaimsPrincipal>();
        (string, string)[] token = tipo is null ? TokenVinculado(("amr", "mfa")) : TokenVinculado(("amr", "mfa"), (tipo, HaceMinutos(minutos)));

        await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), token, reautenticado: true, emitidas: emitidas);

        (MarcaReciente(emitidas) is not null).Should().Be(conMarca);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, 2, false)]
    [InlineData(false, null, false)]
    public async Task Una_reautenticacion_que_no_concede_la_marca_deja_un_aviso(bool reautenticado, int? minutos, bool conAviso)
    {
        var avisos = new AvisosCapturados();
        (string, string)[] token = minutos is { } m ? TokenVinculado(("amr", "mfa"), ("auth_time", HaceMinutos(m))) : TokenVinculado(("amr", "mfa"));

        await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), token, reautenticado: reautenticado, avisos: avisos);

        avisos.Mensajes.Any(mensaje => mensaje.Contains("auth_time", StringComparison.Ordinal)).Should().Be(conAviso,
            "sin el aviso, el bucle de reautenticar sin recibir la marca no deja rastro");
    }

    [Theory]
    [InlineData("no-es-un-instante")]
    [InlineData("99999999999999999999")]
    public void Un_auth_time_ilegible_no_cuenta_como_reautenticacion(string valor)
    {
        var propiedades = PropiedadesDeVuelta(HaceMinutos(5));
        InicioSesionMicrosoft.ReautenticacionReciente(propiedades, Externo(("auth_time", HaceMinutos(1))), DateTimeOffset.UtcNow)
            .Should().BeTrue("control: con un auth_time legible y posterior al desafío sí cuenta");

        InicioSesionMicrosoft.ReautenticacionReciente(propiedades, Externo(("auth_time", valor)), DateTimeOffset.UtcNow).Should().BeFalse();
        InicioSesionMicrosoft.ReautenticacionReciente(propiedades, Externo(("auth_time", HaceMinutos(1)), (ClaimTypes.AuthenticationInstant, HaceMinutos(2))),
            DateTimeOffset.UtcNow).Should().BeFalse("dos instantes distintos no dicen cuál es el bueno");
        var sinMarca = new AuthenticationProperties();
        sinMarca.Items[InicioSesionMicrosoft.ItemInstanteDesafio] = HaceMinutos(5);
        InicioSesionMicrosoft.ReautenticacionReciente(sinMarca, Externo(("auth_time", HaceMinutos(1))), DateTimeOffset.UtcNow)
            .Should().BeFalse("sin la marca del state no hay reautenticación");
    }

    // ── Ronda Codex 2 de la PR #33: el auth_time tiene que ser de una autenticación posterior al desafío ──

    private static readonly DateTimeOffset Desafiado = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static string Unix(DateTimeOffset instante) =>
        instante.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Las propiedades de la cookie externa al volver de un desafío con prompt=login emitido en <paramref name="instanteDesafio"/>.</summary>
    private static AuthenticationProperties PropiedadesDeVuelta(string? instanteDesafio)
    {
        var propiedades = new AuthenticationProperties();
        propiedades.Items[InicioSesionMicrosoft.ItemReautenticacion] = "1";
        if (instanteDesafio is not null)
            propiedades.Items[InicioSesionMicrosoft.ItemInstanteDesafio] = instanteDesafio;
        return propiedades;
    }

    /// <summary>
    /// Quien tiene el navegador pide reautenticar, quita prompt=login de la URL y Microsoft hace SSO: el token trae el
    /// auth_time de la autenticación anterior al desafío. Reciente, pero no la de este desafío: no hay marca.
    /// </summary>
    [Theory]
    [InlineData(-120)]
    [InlineData(-61)]
    [InlineData(-600)]
    public void Un_auth_time_anterior_al_desafio_no_concede_la_marca(int segundosRespectoDelDesafio)
    {
        var ahora = Desafiado.AddSeconds(30);

        InicioSesionMicrosoft.ReautenticacionReciente(PropiedadesDeVuelta(Unix(Desafiado)),
                Externo(("auth_time", Unix(Desafiado.AddSeconds(segundosRespectoDelDesafio)))), ahora)
            .Should().BeFalse("la autenticación es anterior al desafío: Microsoft reutilizó una sesión sin pedir credenciales");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(29)]
    public void Un_auth_time_posterior_al_desafio_concede_la_marca(int segundosRespectoDelDesafio)
    {
        var ahora = Desafiado.AddSeconds(30);

        InicioSesionMicrosoft.ReautenticacionReciente(PropiedadesDeVuelta(Unix(Desafiado)),
                Externo(("auth_time", Unix(Desafiado.AddSeconds(segundosRespectoDelDesafio)))), ahora)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-es-un-instante")]
    [InlineData("-5")]
    [InlineData("99999999999999999999")]
    public void Sin_el_instante_del_desafio_en_el_state_no_hay_marca(string? instanteDesafio)
    {
        InicioSesionMicrosoft.ReautenticacionReciente(PropiedadesDeVuelta(instanteDesafio),
                Externo(("auth_time", Unix(Desafiado.AddSeconds(20)))), Desafiado.AddSeconds(30))
            .Should().BeFalse("sin el instante del desafío no hay con qué atar el auth_time: falla en cerrado");
    }

    /// <summary>
    /// El margen de reloj (60 s) en sus dos bordes: respecto del desafío (auth_time anterior) y respecto de la vuelta
    /// (auth_time futuro). Un segundo más allá ya no cuenta.
    /// </summary>
    [Theory]
    [InlineData(-60, 30, true)]
    [InlineData(-61, 30, false)]
    [InlineData(90, 30, true)]
    [InlineData(91, 30, false)]
    public void El_margen_de_reloj_se_respeta_en_los_bordes(int authTimeRespectoDelDesafio, int ahoraRespectoDelDesafio, bool conMarca)
    {
        InicioSesionMicrosoft.MargenRelojReautenticacion.Should().Be(TimeSpan.FromSeconds(60));

        InicioSesionMicrosoft.ReautenticacionReciente(PropiedadesDeVuelta(Unix(Desafiado)),
                Externo(("auth_time", Unix(Desafiado.AddSeconds(authTimeRespectoDelDesafio)))), Desafiado.AddSeconds(ahoraRespectoDelDesafio))
            .Should().Be(conMarca);
    }

    /// <summary>
    /// Un desafío retenido: quien guardó la URL sin prompt=login espera a que la persona se autentique en Microsoft por
    /// otro motivo. El auth_time es posterior al desafío y reciente, pero el desafío ya no está dentro de la ventana.
    /// </summary>
    [Theory]
    [InlineData(600, true)]
    [InlineData(601, false)]
    [InlineData(900, false)]
    public void Un_desafio_fuera_de_la_ventana_no_concede_la_marca(int segundosDesdeElDesafio, bool conMarca)
    {
        var ahora = Desafiado.AddSeconds(segundosDesdeElDesafio);

        InicioSesionMicrosoft.ReautenticacionReciente(PropiedadesDeVuelta(Unix(Desafiado)),
                Externo(("auth_time", Unix(ahora.AddSeconds(-10)))), ahora)
            .Should().Be(conMarca);
    }

    [Fact]
    public async Task El_callback_no_concede_la_marca_a_un_auth_time_anterior_al_desafio()
    {
        var emitidas = new List<ClaimsPrincipal>();

        var (destino, _) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(selloVigente: true, new VigilanciaDePrueba(),
            new SesionesDePrueba(), TokenVinculado(("amr", "mfa"), ("auth_time", HaceMinutos(2))), reautenticado: true, emitidas: emitidas,
            desafioHaceSegundos: 30);

        destino.Should().Be("/documentos", "control: la sesión se emite, solo que sin la marca");
        MarcaReciente(emitidas).Should().BeNull("la autenticación de hace 2 minutos es anterior al desafío de hace 30 segundos");
    }

    [Fact]
    public async Task El_callback_sin_el_instante_del_desafio_no_concede_la_marca()
    {
        var emitidas = new List<ClaimsPrincipal>();

        await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(selloVigente: true, new VigilanciaDePrueba(),
            new SesionesDePrueba(), TokenVinculado(("amr", "mfa"), ("auth_time", HaceMinutos(0))), reautenticado: true, emitidas: emitidas,
            desafioHaceSegundos: null);

        MarcaReciente(emitidas).Should().BeNull();
    }

    // ── Login corporativo: MFA probada en el token y vínculo por oid + tid (D-L6) ──

    private static (string, string)[] TokenVinculado(params (string, string)[] extra) =>
        [(ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", TidPrueba), (ClaimTypes.Email, "prueba@ejemplo.test"), .. extra];

    private static void SinSesionDeAplicacion(List<string> cookies, string porque) =>
        cookies.Should().NotContain(c => c.StartsWith(".AspNetCore.Identity.Application", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0, porque);

    /// <summary>Prueba 1: token sin MFA de una cuenta con TOTP configurado → se pide el TOTP de TALVEG, sin sesión antes.</summary>
    [Theory]
    [InlineData("pwd")]
    [InlineData("[\"pwd\",\"otp\"]")]
    [InlineData("wiaormfa")]
    public async Task Token_sin_MFA_de_una_cuenta_con_TOTP_pide_el_TOTP_de_TALVEG(string amr)
    {
        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), TokenVinculado(("amr", amr)), totp: true);

        destino.Should().Be("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
        SinSesionDeAplicacion(cookies, "sin MFA probada, la sesión espera al TOTP de TALVEG");
    }

    /// <summary>Prueba 2: amr de la lista cerrada, o el contexto de autenticación configurado en acrs → sesión sin TOTP.</summary>
    [Theory]
    [InlineData("amr", "mfa", null)]
    [InlineData("amr", "[\"pwd\",\"ngcmfa\"]", null)]
    [InlineData("http://schemas.microsoft.com/claims/authnmethodsreferences", "fido", null)]
    [InlineData("acrs", "c1", "c1")]
    public async Task Token_con_MFA_probada_no_pide_el_TOTP(string tipo, string valor, string? contexto)
    {
        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), TokenVinculado((tipo, valor)), totp: true, contexto: contexto);

        destino.Should().Be("/documentos");
        cookies.Should().ContainSingle(c => c.StartsWith(".AspNetCore.Identity.Application=", StringComparison.Ordinal)
            && c.Split(';')[0].Split('=', 2)[1].Length > 0);
    }

    /// <summary>Prueba 3: acr solo, aunque coincida con el contexto configurado, no prueba MFA.</summary>
    [Theory]
    [InlineData("acr")]
    [InlineData("http://schemas.microsoft.com/claims/authnclassreference")]
    public async Task Acr_solo_no_cuenta_como_MFA(string tipo)
    {
        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(),
            TokenVinculado((tipo, "c1"), (tipo, "1"), ("amr", "pwd")), totp: true, contexto: "c1");

        destino.Should().Be("/cuenta/verificar-2fa?ReturnUrl=%2Fdocumentos");
        SinSesionDeAplicacion(cookies, "acr dice el nivel pedido, no los métodos usados");
    }

    [Theory]
    [InlineData("sin-oid")]
    [InlineData("sin-tid")]
    [InlineData("otro-directorio")]
    public async Task Sin_oid_y_tid_del_directorio_configurado_no_se_entra(string caso)
    {
        (string, string)[] token = caso switch
        {
            "sin-oid" => [(ClaimTypes.NameIdentifier, "sub-prueba"), ("tid", TidPrueba), (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", "mfa")],
            "sin-tid" => [(ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", "mfa")],
            _ => [(ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", "0d0d0d0d-0000-4000-8000-000000000000"),
                (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", "mfa")],
        };

        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), token);

        destino.Should().Be("/cuenta/iniciar-sesion?errorSso=fallo");
        SinSesionDeAplicacion(cookies, "sin clave estable no hay con qué buscar el vínculo");
    }

    /// <summary>
    /// Camino de compatibilidad: un vínculo guardado antes de la clave oid + tid lleva el sub del manejador.
    /// La misma identidad sigue entrando; una identidad con otro sub y otro oid no lo encuentra.
    /// </summary>
    [Theory]
    [InlineData("sub-prueba", "/documentos")]
    [InlineData("sub-de-otra-persona", "/cuenta/iniciar-sesion?errorSso=sin-cuenta")]
    public async Task Un_vinculo_anterior_por_sub_sigue_valiendo_solo_para_su_identidad(string claveGuardada, string esperado)
    {
        var (destino, _) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(), claveVinculada: claveGuardada);

        destino.Should().Be(esperado);
    }

    /// <summary>
    /// Hallazgo MEDIO de Codex en la #2099: el callback exigía correo antes de buscar el vínculo. Una identidad
    /// ya vinculada entra aunque el token no traiga correo ni preferred_username; sin vínculo, no.
    /// </summary>
    [Theory]
    [InlineData(null, "/documentos")]
    [InlineData("ninguna", "/cuenta/iniciar-sesion?errorSso=fallo")]
    public async Task Sin_correo_en_el_token_entra_solo_la_identidad_ya_vinculada(string? claveVinculada, string esperado)
    {
        var (destino, cookies) = await PedirCallbackDirectoAsync<SignInManagerCuentaDesactivada>(
            selloVigente: true, new VigilanciaDePrueba(), new SesionesDePrueba(),
            [(ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", TidPrueba), ("amr", "mfa")],
            claveVinculada: claveVinculada);

        destino.Should().Be(esperado);
        if (claveVinculada is not null)
            SinSesionDeAplicacion(cookies, "sin vínculo ni correo no hay cuenta con la que entrar");
    }

    [Fact]
    public void El_correo_del_token_cae_a_preferred_username_si_email_falta_o_viene_vacio()
    {
        InicioSesionMicrosoft.CorreoDelToken(Externo((ClaimTypes.Email, "a@ejemplo.test"), ("preferred_username", "b@ejemplo.test")))
            .Should().Be("a@ejemplo.test");
        InicioSesionMicrosoft.CorreoDelToken(Externo((ClaimTypes.Email, " "), ("preferred_username", "b@ejemplo.test")))
            .Should().Be("b@ejemplo.test");
        InicioSesionMicrosoft.CorreoDelToken(Externo(("preferred_username", "b@ejemplo.test"))).Should().Be("b@ejemplo.test");
        InicioSesionMicrosoft.CorreoDelToken(Externo((ClaimTypes.Email, ""), ("preferred_username", ""))).Should().BeNull();
        InicioSesionMicrosoft.CorreoDelToken(Externo(("oid", OidPrueba))).Should().BeNull();
    }

    [Fact]
    public async Task El_vinculo_se_busca_primero_por_oid_y_tid()
    {
        var cuenta = new ApplicationUser { TenantId = TenantDestino };
        var usuarios = new UsuariosConVinculos { DuenaDeLaIdentidad = cuenta, ClaveVinculada = ClavePrueba };

        var (decision, encontrada) = await InicioSesionMicrosoft.ResolverCuentaAsync(usuarios,
            new UserLoginInfo(AzureAdOptions.Esquema, ClavePrueba, "Microsoft"), "prueba@ejemplo.test", TenantDestino, claveHeredada: "sub-prueba");

        decision.Should().Be(DecisionCuentaMicrosoft.EntrarConCuentaVinculada);
        encontrada.Should().BeSameAs(cuenta);
        usuarios.ClavesBuscadas.Should().Equal([ClavePrueba], "con vínculo por oid + tid no se mira la clave heredada");
    }

    /// <summary>Prueba 4: correo coincidente con una cuenta ya vinculada a otro oid → no vincula ni entra.</summary>
    [Theory]
    [InlineData("6f1e2d3c-4b5a-4968-8776-000000000999.9b1c2d3e-0000-4000-8000-00000000c0de")]
    [InlineData("sub-de-otra-persona")]
    public async Task Correo_coincidente_con_otro_oid_no_vincula(string claveDeLaOtraIdentidad)
    {
        var cuenta = new ApplicationUser { TenantId = TenantDestino };
        var usuarios = new UsuariosConVinculos { CuentaPorCorreo = cuenta, ClaveVinculada = "ninguna" };
        usuarios.Vinculos.Add(new UserLoginInfo(AzureAdOptions.Esquema, claveDeLaOtraIdentidad, "Microsoft"));

        var (decision, _) = await InicioSesionMicrosoft.ResolverCuentaAsync(usuarios,
            new UserLoginInfo(AzureAdOptions.Esquema, ClavePrueba, "Microsoft"), "prueba@ejemplo.test", TenantDestino, claveHeredada: "sub-prueba");

        decision.Should().Be(DecisionCuentaMicrosoft.RechazarCuentaVinculadaAOtraIdentidad);
        usuarios.LlamadasAlta.Should().Be(0);
    }

    [Fact]
    public void La_clave_estable_es_oid_y_tid_en_forma_canonica()
    {
        InicioSesionMicrosoft.ClaveIdentidadEstable(
            Externo(("oid", OidPrueba.ToUpperInvariant()), ("tid", TidPrueba)), TidPrueba).Should().Be(ClavePrueba);
        InicioSesionMicrosoft.ClaveIdentidadEstable(Externo(
            ("http://schemas.microsoft.com/identity/claims/objectidentifier", OidPrueba),
            ("http://schemas.microsoft.com/identity/claims/tenantid", TidPrueba)), null).Should().Be(ClavePrueba, "mapeo de entrada");
        InicioSesionMicrosoft.ClaveIdentidadEstable(
            Externo(("oid", OidPrueba), ("tid", TidPrueba)), "contoso.onmicrosoft.com").Should().Be(ClavePrueba,
            "con un nombre de dominio el emisor lo valida el manejador");
    }

    [Theory]
    [InlineData("no-es-un-guid", TidPrueba, null)]
    [InlineData(OidPrueba, "no-es-un-guid", null)]
    [InlineData("00000000-0000-0000-0000-000000000000", TidPrueba, null)]
    [InlineData(OidPrueba, "0d0d0d0d-0000-4000-8000-000000000000", TidPrueba)]
    public void Sin_oid_y_tid_validos_no_hay_clave(string oid, string tid, string? directorio)
    {
        InicioSesionMicrosoft.ClaveIdentidadEstable(Externo(("oid", oid), ("tid", tid)), directorio ?? TidPrueba).Should().BeNull();
        InicioSesionMicrosoft.ClaveIdentidadEstable(Externo(("oid", OidPrueba), ("oid", "6f1e2d3c-4b5a-4968-8776-000000000999"),
            ("tid", TidPrueba)), null).Should().BeNull("dos oid distintos");
        InicioSesionMicrosoft.ClaveIdentidadEstable(Externo(("email", "prueba@ejemplo.test")), null).Should().BeNull();
    }

    [Theory]
    [InlineData("mfa", true)]
    [InlineData("ngcmfa", true)]
    [InlineData("fido", true)]
    [InlineData("pwd", false)]
    [InlineData("otp", false)]
    [InlineData("wiaormfa", false)]
    [InlineData("MFA", false)]
    public void La_lista_de_metodos_amr_multifactor_es_cerrada(string metodo, bool esperado)
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("amr", "pwd"), ("amr", metodo)), null).Should().Be(esperado);
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acr", metodo), ("acr", "c1")), "c1").Should().BeFalse("acr nunca cuenta");
    }

    private static async Task ComprobarCallbackRechazadoAsync<TSignInManager>()
        where TSignInManager : SignInManager<ApplicationUser>
    {
        var vigilancia = new VigilanciaDePrueba();
        var sesiones = new SesionesDePrueba();

        var (destino, cookies) = await PedirCallbackDirectoAsync<TSignInManager>(selloVigente: false, vigilancia, sesiones);

        destino.Should().Be("/cuenta/iniciar-sesion?errorSso=fallo");
        cookies.Should().NotContain(c => c.StartsWith(".AspNetCore.Identity.Application", StringComparison.Ordinal),
            "ni una sesión nueva ni el borrado de la que ya tenía el navegador");
        cookies.Should().ContainSingle(c => c.StartsWith(".AspNetCore.Identity.External=;", StringComparison.Ordinal),
            "el principal de Microsoft no queda reutilizable en este callback");
        vigilancia.Resultados.Should().Equal([CaeManager.Domain.Seguridad.ResultadoInicioSesion.Rechazado]);
        sesiones.Registradas.Should().Be(0, "rechazado antes de registrar, no queda fila viva");
    }

    /// <summary>
    /// Callback de una identidad ya vinculada, desde un navegador con la cookie externa y la de una sesión
    /// anterior. Devuelve a dónde redirige y las Set-Cookie de esa respuesta.
    /// </summary>
    private static async Task<(string Destino, List<string> Cookies)> PedirCallbackDirectoAsync<TSignInManager>(
        bool selloVigente, VigilanciaDePrueba vigilancia, SesionesDePrueba sesiones,
        (string Tipo, string Valor)[]? token = null, bool totp = false, string? contexto = null, string? claveVinculada = null,
        bool reautenticado = false, List<ClaimsPrincipal>? emitidas = null, AvisosCapturados? avisos = null,
        int? desafioHaceSegundos = 300)
        where TSignInManager : SignInManager<ApplicationUser>
    {
        var cuenta = new ApplicationUser { TenantId = TenantDestino, SecurityStamp = "sello-cargado-antes-del-cambio" };
        var usuarios = new UsuariosConVinculos
        {
            DuenaDeLaIdentidad = cuenta,
            ClaveVinculada = claveVinculada,
            TotpActivado = totp,
        };
        token ??= [(ClaimTypes.NameIdentifier, "sub-prueba"), ("oid", OidPrueba), ("tid", TidPrueba),
            (ClaimTypes.Email, "prueba@ejemplo.test"), ("amr", "mfa")];
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        if (avisos is not null)
            builder.Logging.AddProvider(avisos);
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme, o => o.Events.OnSigningIn = c =>
            {
                emitidas?.Add(c.Principal!);
                return Task.CompletedTask;
            })
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddCookie(IdentityConstants.TwoFactorUserIdScheme);
        builder.Services.AddIdentityCore<ApplicationUser>().AddSignInManager<TSignInManager>();
        builder.Services.AddSingleton<UserManager<ApplicationUser>>(usuarios);
        builder.Services.AddSingleton<IUserClaimsPrincipalFactory<ApplicationUser>>(new PrincipalesDePrueba());
        builder.Services.Configure<AzureAdOptions>(o =>
        {
            o.TenantHydraId = TenantDestino;
            o.TenantId = TidPrueba;
            o.ContextoAutenticacionMfa = contexto;
        });
        builder.Services.AddSingleton<CaeManager.Infrastructure.Seguridad.IVigilanciaInicioSesion>(vigilancia);
        builder.Services.AddSingleton<IRegistroSesionesUsuario>(sesiones);
        builder.Services.AddSingleton<ISelloSeguridadCuenta>(new SellosDePrueba(selloVigente));
        builder.Services.AddSingleton<CaeManager.Application.Tenants.IEstadoOperativoTenant>(new EstadoOperativoDePrueba(null));
        builder.Services.AddSingleton<VerificacionContrasenaFicticia>();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapIdentityEndpoints();
        app.MapGet("/externa-de-prueba", async (HttpContext contexto) =>
        {
            var propiedades = new AuthenticationProperties();
            propiedades.Items["LoginProvider"] = IdentityEndpointsExtensions.EsquemaMicrosoft;
            if (reautenticado)
            {
                // Como lo deja PropiedadesDesafio: el instante del desafío viaja con la marca, salvo que el test lo quite.
                propiedades.Items[InicioSesionMicrosoft.ItemReautenticacion] = "1";
                if (desafioHaceSegundos is { } segundos)
                    propiedades.Items[InicioSesionMicrosoft.ItemInstanteDesafio] = DateTimeOffset.UtcNow.AddSeconds(-segundos)
                        .ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            await contexto.SignInAsync(IdentityConstants.ExternalScheme, Externo(token), propiedades);
        });
        app.MapGet("/sesion-previa-de-prueba", (HttpContext contexto) =>
            contexto.SignInAsync(IdentityConstants.ApplicationScheme, Externo((ClaimTypes.NameIdentifier, "sesion-previa"))));
        await app.StartAsync();
        using var manejador = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var cliente = new HttpClient(manejador) { BaseAddress = new Uri(app.Urls.Single()) };
        using var externa = await cliente.GetAsync("/externa-de-prueba");
        using var sesionPrevia = await cliente.GetAsync("/sesion-previa-de-prueba");
        emitidas?.Clear();
        using var peticion = new HttpRequestMessage(HttpMethod.Get, "/cuenta/microsoft-callback?returnUrl=%2Fdocumentos");
        peticion.Headers.Add("Cookie",
            $"{externa.Headers.GetValues("Set-Cookie").Single().Split(';')[0]}; {sesionPrevia.Headers.GetValues("Set-Cookie").Single().Split(';')[0]}");

        using var respuesta = await cliente.SendAsync(peticion);

        respuesta.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var resultado = (respuesta.Headers.Location!.OriginalString, respuesta.Headers.GetValues("Set-Cookie").ToList());
        await app.StopAsync();
        return resultado;
    }

    private sealed class SignInManagerDeOtroTipo(
        UserManager<ApplicationUser> usuarios,
        IHttpContextAccessor contexto,
        IUserClaimsPrincipalFactory<ApplicationUser> fabrica,
        IOptions<IdentityOptions> opciones,
        ILogger<SignInManager<ApplicationUser>> registro,
        IAuthenticationSchemeProvider esquemas,
        IUserConfirmation<ApplicationUser> confirmacion)
        : SignInManager<ApplicationUser>(usuarios, contexto, fabrica, opciones, registro, esquemas, confirmacion)
    {
        public override Task SignInWithClaimsAsync(
            ApplicationUser user, AuthenticationProperties? authenticationProperties, IEnumerable<Claim> additionalClaims) =>
            Task.CompletedTask;
    }

    /// <summary>Sin tocar el almacén de la cuenta, que en este arnés no existe.</summary>
    private sealed class PrincipalesDePrueba : IUserClaimsPrincipalFactory<ApplicationUser>
    {
        public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) =>
            Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "prueba")));
    }

    private sealed class SellosDePrueba(bool vigente) : ISelloSeguridadCuenta
    {
        public Task<bool> EsVigenteAsync(Guid usuarioId, Guid tenantPropietarioId, string? sello, CancellationToken ct = default) => Task.FromResult(vigente);
        public void AnotarRotacion(Guid usuarioId, string? selloAnterior) { }

        public bool RotadoEnEstaPeticion(Guid usuarioId, out string? selloAnterior)
        {
            selloAnterior = null;
            return false;
        }
    }

    /// <summary>Los avisos (Warning o más) de la categoría de auditoría de autenticación.</summary>
    private sealed class AvisosCapturados : ILoggerProvider, ILogger
    {
        public List<string> Mensajes { get; } = [];
        public ILogger CreateLogger(string categoryName) =>
            categoryName == AuditoriaAutenticacion.CategoriaLog ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                lock (Mensajes)
                    Mensajes.Add(formatter(state, exception));
        }

        public void Dispose() { }
    }

    private sealed class SesionesDePrueba : IRegistroSesionesUsuario
    {
        public int Registradas { get; private set; }

        public Task RegistrarAsync(Guid usuarioId, Guid tenantPropietarioId, Guid sid, CancellationToken ct = default)
        {
            Registradas++;
            return Task.CompletedTask;
        }

        public Task<bool> EstaVigenteAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> RevocarAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => Task.FromResult(true);
        public Task<int> CerrarTodasAsync(Guid usuarioId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> CerrarLasDemasAsync(Guid usuarioId, Guid? sidConservada, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class EstadoOperativoDePrueba(Guid? suspendido) : CaeManager.Application.Tenants.IEstadoOperativoTenant
    {
        public Task<bool> EstaSuspendidoAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == suspendido);
    }

    private sealed class VigilanciaDePrueba : CaeManager.Infrastructure.Seguridad.IVigilanciaInicioSesion
    {
        public List<CaeManager.Domain.Seguridad.ResultadoInicioSesion> Resultados { get; } = [];
        public Task<bool> PermiteOrigenAsync(Guid usuarioId, Guid tenantId, CancellationToken ct = default) => Task.FromResult(true);
        public Task RegistrarAsync(Guid? usuarioId, Guid? tenantId, CaeManager.Domain.Seguridad.MetodoInicioSesion metodo,
            CaeManager.Domain.Seguridad.ResultadoInicioSesion resultado,
            CaeManager.Domain.Seguridad.SenalesInicioSesion senalesConocidas = CaeManager.Domain.Seguridad.SenalesInicioSesion.Ninguna,
            CancellationToken ct = default)
        {
            Resultados.Add(resultado);
            return Task.CompletedTask;
        }
        public Task<CaeManager.Infrastructure.Seguridad.ResultadoNoHeSidoYo> ConfirmarNoHeSidoYoAsync(
            string usuarioId, string codigo, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("acct", "1", false, false)]
    [InlineData("acct", "1", true, true)]
    [InlineData("acct", "0", false, true)]
    [InlineData("otro", "1", false, true)]
    [InlineData("http://schemas.microsoft.com/ws/2010/07/identity/claims/accounttype", "1", false, false)]
    public void La_cuenta_invitada_requiere_configuracion_explicita(string tipo, string valor, bool permitir, bool esperado)
    {
        var opciones = new AzureAdOptions();
        opciones.PermitirInvitados.Should().BeFalse();
        opciones.PermitirInvitados = permitir;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(tipo, valor)], "Microsoft"));
        InicioSesionMicrosoft.PermiteCuenta(principal, opciones).Should().Be(esperado);
    }

    private static readonly Guid TenantDestino = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
    private static readonly Guid OtroTenant = Guid.Parse("00000000-0000-0000-0000-0000000000bb");

    // oid y tid de la identidad de Microsoft de prueba, ya en forma canónica.
    private const string OidPrueba = "6f1e2d3c-4b5a-4968-8776-655443322110";
    private const string TidPrueba = "9b1c2d3e-0000-4000-8000-00000000c0de";
    private static readonly string ClavePrueba = $"{OidPrueba}.{TidPrueba}";

    // ── Con qué cuenta entra una identidad de Microsoft ─────────────────────

    [Fact]
    public void Identidad_ya_vinculada_a_una_cuenta_del_Tenant_destino_entra()
    {
        InicioSesionMicrosoft.DecidirCuenta(TenantDestino, null, false, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.EntrarConCuentaVinculada);
    }

    [Fact]
    public void Identidad_vinculada_a_una_cuenta_de_otro_Tenant_no_entra()
    {
        InicioSesionMicrosoft.DecidirCuenta(OtroTenant, null, false, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.RechazarCuentaDeOtroTenant);
    }

    [Fact]
    public void El_vinculo_manda_sobre_el_correo()
    {
        // Aunque el correo apunte a otra cuenta, la identidad vinculada decide.
        InicioSesionMicrosoft.DecidirCuenta(TenantDestino, OtroTenant, true, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.EntrarConCuentaVinculada);
    }

    [Fact]
    public void Coincidencia_de_correo_con_una_cuenta_de_otro_Tenant_no_vincula_ni_entra()
    {
        // El caso que este cambio cierra: el correo de Entra es editable, y antes
        // bastaba con que coincidiera para entrar en la cuenta de otra organización
        // (o de Soporte TALVEG) sin su contraseña ni su segundo factor.
        InicioSesionMicrosoft.DecidirCuenta(null, OtroTenant, false, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.RechazarCuentaDeOtroTenant);
    }

    [Fact]
    public void Coincidencia_de_correo_con_una_cuenta_ya_vinculada_a_otra_identidad_no_entra()
    {
        InicioSesionMicrosoft.DecidirCuenta(null, TenantDestino, true, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.RechazarCuentaVinculadaAOtraIdentidad);
    }

    [Fact]
    public void Coincidencia_de_correo_en_el_Tenant_destino_sin_otra_identidad_vincula()
    {
        InicioSesionMicrosoft.DecidirCuenta(null, TenantDestino, false, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.VincularCuentaExistente);
    }

    /// <summary>
    /// D-L6, hallazgo ALTO de Codex en la #2099: el correo solo vincula el alta inicial por invitación. Una
    /// cuenta en uso sin vínculo de Microsoft no se vincula por correo, aunque sea del Tenant destino: su
    /// TOTP se daría de alta en el mismo paso y la identidad del directorio se quedaría con ella.
    /// </summary>
    [Fact]
    public void Coincidencia_de_correo_con_una_cuenta_en_uso_sin_vinculo_no_vincula()
    {
        InicioSesionMicrosoft.DecidirCuenta(null, TenantDestino, false, cuentaPorCorreoPendienteDeActivacion: false, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.RechazarCuentaEnUsoSinVinculo);
    }

    /// <summary>
    /// Con el UserManager: pendiente de activación es «sin contraseña y sin ningún login externo», la misma
    /// regla que <c>CuentaUsuario.PendienteActivacion</c>. Con contraseña, o con un login de otro proveedor,
    /// la cuenta está en uso y no se vincula por correo.
    /// </summary>
    [Theory]
    [InlineData(null, null, DecisionCuentaMicrosoft.VincularCuentaExistente)]
    [InlineData("hash-de-una-contrasena", null, DecisionCuentaMicrosoft.RechazarCuentaEnUsoSinVinculo)]
    [InlineData(null, "OtroProveedor", DecisionCuentaMicrosoft.RechazarCuentaEnUsoSinVinculo)]
    public async Task Solo_una_invitacion_pendiente_se_vincula_por_correo(string? contrasena, string? otroProveedor, DecisionCuentaMicrosoft esperada)
    {
        var cuenta = new ApplicationUser { TenantId = TenantDestino, PasswordHash = contrasena };
        var usuarios = new UsuariosConVinculos { CuentaPorCorreo = cuenta, ClaveVinculada = "ninguna" };
        if (otroProveedor is not null)
            usuarios.Vinculos.Add(new UserLoginInfo(otroProveedor, "clave-de-otro-proveedor", otroProveedor));

        var (decision, encontrada) = await InicioSesionMicrosoft.ResolverCuentaAsync(usuarios,
            new UserLoginInfo(AzureAdOptions.Esquema, ClavePrueba, "Microsoft"), "prueba@ejemplo.test", TenantDestino, claveHeredada: "sub-prueba");

        decision.Should().Be(esperada);
        encontrada.Should().BeSameAs(cuenta, "también el rechazo devuelve la cuenta, para la vigilancia de su Tenant");
        usuarios.LlamadasAlta.Should().Be(0);
    }

    /// <summary>
    /// Hallazgo MEDIO de Codex en la #2099: el correo solo se exige para el alta por invitación. Una identidad
    /// ya vinculada entra sin él; sin vínculo y sin correo se rechaza sin buscar ninguna cuenta por correo.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task El_correo_solo_se_exige_sin_vinculo(string? email)
    {
        var cuenta = new ApplicationUser { TenantId = TenantDestino };
        var vinculada = new UsuariosConVinculos { DuenaDeLaIdentidad = cuenta, ClaveVinculada = ClavePrueba, CuentaPorCorreo = cuenta };
        var sinVinculo = new UsuariosConVinculos { ClaveVinculada = "ninguna", CuentaPorCorreo = cuenta };
        var identidad = new UserLoginInfo(AzureAdOptions.Esquema, ClavePrueba, "Microsoft");

        (await InicioSesionMicrosoft.ResolverCuentaAsync(vinculada, identidad, email, TenantDestino, claveHeredada: "sub-prueba"))
            .Should().Be((DecisionCuentaMicrosoft.EntrarConCuentaVinculada, cuenta));
        (await InicioSesionMicrosoft.ResolverCuentaAsync(sinVinculo, identidad, email, TenantDestino, claveHeredada: "sub-prueba"))
            .Should().Be(((DecisionCuentaMicrosoft, ApplicationUser?))(DecisionCuentaMicrosoft.RechazarSinCorreo, null));
        sinVinculo.BusquedasPorCorreo.Should().Be(0);
        (await InicioSesionMicrosoft.ResolverCuentaAsync(sinVinculo, identidad, email, Guid.Empty)).Decision
            .Should().Be(DecisionCuentaMicrosoft.RechazarSinTenantDestino, "sin Tenant destino manda ese rechazo");
    }

    [Fact]
    public void Sin_cuenta_previa_se_rechaza_y_no_se_crea_nada()
    {
        // Invitación previa (D-3): antes había alta automática sin rol, y como el
        // correo de Entra no está verificado, abría cuenta a cualquiera del directorio.
        InicioSesionMicrosoft.DecidirCuenta(null, null, false, cuentaPorCorreoPendienteDeActivacion: true, TenantDestino)
            .Should().Be(DecisionCuentaMicrosoft.RechazarSinCuentaPrevia);
        Enum.GetNames<DecisionCuentaMicrosoft>().Should().NotContain(n => n.Contains("Crear", StringComparison.Ordinal),
            "ninguna decisión del inicio con Microsoft da de alta una cuenta");
    }

    [Theory]
    [InlineData(DecisionCuentaMicrosoft.EntrarConCuentaVinculada)]
    [InlineData(DecisionCuentaMicrosoft.VincularCuentaExistente)]
    public void Una_cuenta_desactivada_ni_entra_ni_se_vincula(DecisionCuentaMicrosoft decision)
    {
        var ahora = DateTimeOffset.UtcNow;
        var activa = new ApplicationUser { TenantId = TenantDestino };
        var desactivada = new ApplicationUser { TenantId = TenantDestino };
        desactivada.Desactivar();

        InicioSesionMicrosoft.ComprobarCuentaActiva(decision, activa, ahora).Should().Be(decision, "control positivo");
        InicioSesionMicrosoft.ComprobarCuentaActiva(decision, desactivada, ahora)
            .Should().Be(DecisionCuentaMicrosoft.RechazarCuentaDesactivada);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_Tenant_destino_se_rechaza_siempre(bool conCuentaVinculada)
    {
        InicioSesionMicrosoft.DecidirCuenta(conCuentaVinculada ? Guid.Empty : null, null, false, cuentaPorCorreoPendienteDeActivacion: true, Guid.Empty)
            .Should().Be(DecisionCuentaMicrosoft.RechazarSinTenantDestino);
    }

    // ── Gate de configuración ───────────────────────────────────────────────

    [Fact]
    public void Sin_TenantHydraId_el_esquema_sigue_registrado_y_se_avisa_de_que_falta()
    {
        // Fallo cerrado: quitarlo no puede apagar el gate, porque apagarlo levanta
        // la restricción del login local. El callback rechaza a todos y se avisa.
        var opciones = OpcionesCompletas();
        opciones.ProblemasDeConfiguracion().Should().BeEmpty("control positivo");

        foreach (Guid? sinTenant in new Guid?[] { null, Guid.Empty })
        {
            opciones.TenantHydraId = sinTenant;
            opciones.EstaConfigurado.Should().BeTrue();
            opciones.TieneTenantDestino.Should().BeFalse();
            opciones.ProblemasDeConfiguracion().Should().ContainSingle().Which.Should().Be("falta TenantHydraId");
        }
    }

    [Fact]
    public void Sin_ninguna_clave_no_se_avisa_de_TenantHydraId()
    {
        new AzureAdOptions().ProblemasDeConfiguracion().Should().BeEmpty("apagado es lo normal");
    }

    // ── Redirección a Microsoft ─────────────────────────────────────────────

    // Con reautenticar=true (alta del TOTP, ASVS V3.7.1) Microsoft debe volver a pedir las
    // credenciales: prompt=login. Sin él, el inicio normal no fuerza nada.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_boton_redirige_a_Microsoft_con_codigo_PKCE_estado_y_nonce(bool reautenticar)
    {
        var opciones = OpcionesCompletas();
        var autorizacion = $"https://login.microsoftonline.com/{opciones.TenantId}/oauth2/v2.0/authorize";

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = IdentityConstants.ApplicationScheme;
                o.DefaultSignInScheme = IdentityConstants.ExternalScheme;
            })
            .AddCookie(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddOpenIdConnect(IdentityEndpointsExtensions.EsquemaMicrosoft, o =>
            {
                InicioSesionMicrosoft.Configurar(o, opciones);
                // Metadatos estáticos: el manejador no consulta Microsoft.
                o.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = $"https://login.microsoftonline.com/{opciones.TenantId}/v2.0",
                    AuthorizationEndpoint = autorizacion,
                    TokenEndpoint = $"https://login.microsoftonline.com/{opciones.TenantId}/oauth2/v2.0/token",
                };
            });

        // El endpoint de producción (MapIdentityEndpoints) y su reloj registrado: el instante del desafío sale de aquí.
        var reloj = new RelojManual();
        builder.Services.AddSingleton<TimeProvider>(reloj);
        builder.Services.AddIdentityCore<ApplicationUser>().AddSignInManager();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapIdentityEndpoints();
        await app.StartAsync();

        var origen = app.Urls.Single();
        using var cliente = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var consulta = reautenticar ? "reautenticar=true&returnUrl=%2Fdocumentos" : "returnUrl=%2Fdocumentos";
        using var respuesta = await cliente.GetAsync($"{origen}/cuenta/iniciar-sesion-microsoft?{consulta}");

        respuesta.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var destino = respuesta.Headers.Location!;
        destino.GetLeftPart(UriPartial.Path).Should().Be(autorizacion);

        var parametros = QueryHelpers.ParseQuery(destino.Query);
        parametros["client_id"].ToString().Should().Be(opciones.ClientId);
        parametros["redirect_uri"].ToString().Should().Be($"{origen}{InicioSesionMicrosoft.RutaRespuesta}");
        parametros["response_type"].ToString().Should().Be("code");
        parametros["scope"].ToString().Split(' ').Should().BeEquivalentTo(["openid", "profile", "email"]);
        parametros["code_challenge_method"].ToString().Should().Be("S256");
        parametros["code_challenge"].ToString().Should().NotBeNullOrWhiteSpace();
        parametros["state"].ToString().Should().NotBeNullOrWhiteSpace();
        parametros["nonce"].ToString().Should().NotBeNullOrWhiteSpace();
        parametros.Should().NotContainKey("client_secret", "el secreto nunca viaja en la redirección del navegador");
        if (reautenticar)
            parametros["prompt"].ToString().Should().Be("login", "el alta del TOTP no se abre con la sesión silenciosa de Microsoft");
        else
            parametros.Should().NotContainKey("prompt");

        // El state protegido lleva la marca y el instante del desafío, del reloj registrado: es lo que vuelve al callback.
        var estado = app.Services.GetRequiredService<IOptionsMonitor<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>>()
            .Get(IdentityEndpointsExtensions.EsquemaMicrosoft).StateDataFormat.Unprotect(parametros["state"].ToString())!;
        if (reautenticar)
        {
            estado.Items.Should().Contain(InicioSesionMicrosoft.ItemReautenticacion, "1");
            estado.Items.Should().Contain(InicioSesionMicrosoft.ItemInstanteDesafio, Unix(reloj.GetUtcNow()));
        }
        else
        {
            estado.Items.Should().NotContainKey(InicioSesionMicrosoft.ItemReautenticacion);
            estado.Items.Should().NotContainKey(InicioSesionMicrosoft.ItemInstanteDesafio);
        }
        destino.Query.Should().NotContain(opciones.ClientSecret!);

        // Nonce y correlación en cookies HttpOnly: sin ellas no se valida la vuelta.
        var cookies = respuesta.Headers.GetValues("Set-Cookie").ToList();
        cookies.Should().Contain(c => c.StartsWith(".AspNetCore.OpenIdConnect.Nonce.", StringComparison.Ordinal) && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        cookies.Should().Contain(c => c.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal) && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        await app.StopAsync();
    }

    [Fact]
    public void La_autoridad_es_la_del_directorio_configurado()
    {
        var opciones = OpcionesCompletas();
        var oidc = new Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions();

        InicioSesionMicrosoft.Configurar(oidc, opciones);

        oidc.Authority.Should().Be($"https://login.microsoftonline.com/{opciones.TenantId}/v2.0");
        oidc.UsePkce.Should().BeTrue();
        oidc.SaveTokens.Should().BeFalse("los tokens de Microsoft no se guardan en la cookie de TALVEG");
        oidc.ProtocolValidator.RequireNonce.Should().BeTrue();
        oidc.TokenValidationParameters.ValidateIssuer.Should().BeTrue();
    }

    private static AzureAdOptions OpcionesCompletas() => new()
    {
        TenantId = "9b1c2d3e-0000-4000-8000-00000000c0de",
        ClientId = "11111111-2222-3333-4444-555555555555",
        ClientSecret = "valor-ficticio-no-es-un-secreto",
        TenantHydraId = TenantDestino,
    };

    // ── Segundo factor (D-2): acrs, si no amr con mfa, si no el TOTP de TALVEG ──

    private static ClaimsPrincipal Externo(params (string Tipo, string Valor)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Tipo, c.Valor)), "Microsoft"));

    [Fact]
    public void El_contexto_de_autenticacion_configurado_en_acrs_acredita_la_MFA()
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acrs", "c1"), ("amr", "pwd")), "c1").Should().BeTrue();
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acrs", "[\"c2\",\"c1\"]")), "c1").Should().BeTrue("lista JSON");
    }

    [Fact]
    public void Otro_contexto_en_acrs_no_acredita_la_MFA()
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acrs", "c2"), ("amr", "pwd")), "c1").Should().BeFalse();
    }

    [Fact]
    public void Sin_contexto_configurado_acrs_no_cuenta()
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acrs", "c1"), ("amr", "pwd")), null).Should().BeFalse();
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("acrs", "c1"), ("amr", "pwd")), " ").Should().BeFalse();
    }

    [Theory]
    [InlineData("amr")]
    [InlineData("http://schemas.microsoft.com/claims/authnmethodsreferences")]
    public void Sin_acrs_la_MFA_se_acredita_con_mfa_en_amr(string tipo)
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo((tipo, "pwd"), (tipo, "mfa")), "c1").Should().BeTrue();
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo((tipo, "[\"pwd\",\"mfa\"]")), null).Should().BeTrue("lista JSON");
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo((tipo, "pwd")), null).Should().BeFalse("solo contraseña");
    }

    [Fact]
    public void Sin_acrs_ni_amr_no_hay_MFA_de_Microsoft()
    {
        InicioSesionMicrosoft.MfaAcreditadaPorMicrosoft(Externo(("email", "mfa@ejemplo.test")), "c1").Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true, SegundoFactorMicrosoft.SesionDirecta)]
    [InlineData(true, false, SegundoFactorMicrosoft.SesionDirecta)]
    [InlineData(false, true, SegundoFactorMicrosoft.PedirTotp)]
    [InlineData(false, false, SegundoFactorMicrosoft.RechazarSinSegundoFactor)]
    public void Sin_MFA_de_Microsoft_se_pide_el_TOTP_y_sin_TOTP_no_hay_sesion(bool mfa, bool totp, SegundoFactorMicrosoft esperado)
    {
        InicioSesionMicrosoft.DecidirSegundoFactor(mfa, totp, vinculoNuevo: false).Should().Be(esperado);
    }

    // Decisión de 2026-10-28 (ASVS 4.0.3 V2.1): la primera vinculación exige siempre el TOTP
    // de TALVEG y nunca hay sesión directa. Sin TOTP, el alta exige la MFA de Microsoft.
    [Theory]
    [InlineData(true, true, SegundoFactorMicrosoft.PedirTotp)]
    [InlineData(false, true, SegundoFactorMicrosoft.PedirTotp)]
    [InlineData(true, false, SegundoFactorMicrosoft.DarDeAltaTotp)]
    [InlineData(false, false, SegundoFactorMicrosoft.RechazarSinSegundoFactor)]
    public void La_primera_vinculacion_exige_siempre_el_TOTP_de_TALVEG_y_sin_el_lo_da_de_alta(
        bool mfa, bool totp, SegundoFactorMicrosoft esperado)
    {
        InicioSesionMicrosoft.DecidirSegundoFactor(mfa, totp, vinculoNuevo: true).Should().Be(esperado);
    }

    [Fact]
    public void Solo_el_desafio_con_reautenticacion_lleva_la_marca_que_abre_el_alta()
    {
        var reloj = new RelojManual();
        reloj.Avanzar(TimeSpan.FromSeconds(42.7));
        var conReautenticacion = InicioSesionMicrosoft.PropiedadesDesafio("/documentos", reautenticar: true, reloj);
        conReautenticacion.Should().BeOfType<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectChallengeProperties>()
            .Which.Prompt.Should().Be(OpenIdConnectPrompt.Login);
        InicioSesionMicrosoft.VieneDeReautenticacion(conReautenticacion).Should().BeTrue();
        conReautenticacion.RedirectUri.Should().Be("/cuenta/microsoft-callback?returnUrl=%2Fdocumentos");
        conReautenticacion.Items[InicioSesionMicrosoft.ItemInstanteDesafio].Should().Be(Unix(reloj.GetUtcNow()),
            "el instante del desafío sale del reloj inyectado, en segundos Unix como auth_time");

        var sin = InicioSesionMicrosoft.PropiedadesDesafio("/documentos", reautenticar: false, reloj);
        InicioSesionMicrosoft.VieneDeReautenticacion(sin).Should().BeFalse();
        sin.Items.Should().NotContainKey(InicioSesionMicrosoft.ItemReautenticacion);
        sin.Items.Should().NotContainKey(InicioSesionMicrosoft.ItemInstanteDesafio);
        InicioSesionMicrosoft.VieneDeReautenticacion(null).Should().BeFalse();

        var otroValor = new AuthenticationProperties();
        otroValor.Items[InicioSesionMicrosoft.ItemReautenticacion] = "0";
        InicioSesionMicrosoft.VieneDeReautenticacion(otroValor).Should().BeFalse();
    }

    [Fact]
    public void La_marca_del_alta_solo_viaja_con_un_vinculo_pendiente_de_Microsoft()
    {
        var id = Guid.NewGuid();
        var vinculo = new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft");

        InicioSesionMicrosoft.AltaTotpPendiente(InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id, vinculo, altaTotp: true))
            .Should().BeTrue();
        InicioSesionMicrosoft.AltaTotpPendiente(InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id, vinculo))
            .Should().BeFalse("una cuenta con TOTP solo lo verifica");
        InicioSesionMicrosoft.AltaTotpPendiente(null).Should().BeFalse();

        var sinVinculo = () => InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id, null, altaTotp: true);
        sinVinculo.Should().Throw<ArgumentException>("el alta previa solo existe en una primera vinculación");

        // La cookie de dos pasos del inicio con contraseña no es de Microsoft: la marca no cuenta.
        var identidad = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
        identidad.AddClaim(new Claim(ClaimTypes.Name, id.ToString()));
        identidad.AddClaim(new Claim(InicioSesionMicrosoft.TipoClaimVinculoPendiente, "sub-1"));
        identidad.AddClaim(new Claim(InicioSesionMicrosoft.TipoClaimAltaTotpPendiente, "1"));
        InicioSesionMicrosoft.AltaTotpPendiente(new ClaimsPrincipal(identidad)).Should().BeFalse();
    }

    [Fact]
    public void El_vinculo_pendiente_viaja_en_la_cookie_de_dos_pasos_junto_a_la_cuenta()
    {
        var id = Guid.NewGuid();
        var principal = InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id,
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)"));

        principal.FindFirstValue(ClaimTypes.Name).Should().Be(id.ToString());
        var vinculo = InicioSesionMicrosoft.VinculoPendiente(principal);
        vinculo.Should().NotBeNull();
        vinculo!.LoginProvider.Should().Be(IdentityEndpointsExtensions.EsquemaMicrosoft);
        vinculo.ProviderKey.Should().Be("sub-1");
        vinculo.ProviderDisplayName.Should().Be("Microsoft (empresa)");

        InicioSesionMicrosoft.VinculoPendiente(InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id, null))
            .Should().BeNull("una identidad ya vinculada no deja vínculo pendiente");
        InicioSesionMicrosoft.VinculoPendiente(null).Should().BeNull();
    }

    [Fact]
    public void Un_vinculo_pendiente_en_una_cookie_de_dos_pasos_que_no_es_de_Microsoft_se_ignora()
    {
        var identidad = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
        identidad.AddClaim(new Claim(ClaimTypes.Name, Guid.NewGuid().ToString()));
        identidad.AddClaim(new Claim(InicioSesionMicrosoft.TipoClaimVinculoPendiente, "sub-1"));

        InicioSesionMicrosoft.VinculoPendiente(new ClaimsPrincipal(identidad)).Should().BeNull();
    }

    [Fact]
    public void Solo_se_deja_pendiente_un_vinculo_de_Microsoft()
    {
        var accion = () => InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(Guid.NewGuid(), new UserLoginInfo("Otro", "k", "Otro"));

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Tras_el_TOTP_se_vincula_si_la_cuenta_no_tiene_otra_identidad_de_Microsoft()
    {
        const string esquema = IdentityEndpointsExtensions.EsquemaMicrosoft;

        InicioSesionMicrosoft.DecidirVinculoTrasTotp([], "sub-1").Should().Be(DecisionVinculoTrasTotp.Vincular);
        InicioSesionMicrosoft.DecidirVinculoTrasTotp([new UserLoginInfo("Otro", "sub-2", "Otro")], "sub-1")
            .Should().Be(DecisionVinculoTrasTotp.Vincular);
        InicioSesionMicrosoft.DecidirVinculoTrasTotp([new UserLoginInfo(esquema, "sub-1", esquema)], "sub-1")
            .Should().Be(DecisionVinculoTrasTotp.YaVinculada);
        InicioSesionMicrosoft.DecidirVinculoTrasTotp([new UserLoginInfo(esquema, "sub-2", esquema)], "sub-1")
            .Should().Be(DecisionVinculoTrasTotp.RechazarOtraIdentidad, "una cuenta no lleva dos identidades de Microsoft");
    }

    [Fact]
    public void El_contexto_de_autenticacion_se_pide_a_Microsoft_en_el_token_de_ID()
    {
        InicioSesionMicrosoft.SolicitudContextoAutenticacion(null).Should().BeNull();
        InicioSesionMicrosoft.SolicitudContextoAutenticacion("").Should().BeNull();
        InicioSesionMicrosoft.SolicitudContextoAutenticacion(" c1 ").Should()
            .Be("{\"id_token\":{\"acrs\":{\"essential\":true,\"value\":\"c1\"}}}");
    }

    [Theory]
    [InlineData("c1", "{\"id_token\":{\"acrs\":{\"essential\":true,\"value\":\"c1\"}}}")]
    [InlineData(null, null)]
    public async Task Con_contexto_configurado_la_redireccion_a_Microsoft_lo_pide(string? contexto, string? esperado)
    {
        var opciones = new Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions();
        InicioSesionMicrosoft.Configurar(opciones, new AzureAdOptions
        {
            TenantId = "directorio",
            ClientId = "cliente",
            ClientSecret = "secreto",
            ContextoAutenticacionMfa = contexto,
        });
        var redireccion = new Microsoft.AspNetCore.Authentication.OpenIdConnect.RedirectContext(
            new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            new Microsoft.AspNetCore.Authentication.AuthenticationScheme(IdentityEndpointsExtensions.EsquemaMicrosoft, null,
                typeof(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectHandler)),
            opciones, new Microsoft.AspNetCore.Authentication.AuthenticationProperties())
        {
            ProtocolMessage = new OpenIdConnectMessage(),
        };

        await opciones.Events.RedirectToIdentityProvider(redireccion);

        redireccion.ProtocolMessage.GetParameter("claims").Should().Be(esperado);
    }

    [Fact]
    public void El_paso_del_TOTP_lleva_la_cuenta_y_el_proveedor_como_lo_escribe_Identity()
    {
        var id = Guid.NewGuid();
        var principal = InicioSesionMicrosoft.PrincipalSegundoFactorPendiente(id, null);

        principal.Identity!.AuthenticationType.Should().Be(IdentityConstants.TwoFactorUserIdScheme);
        principal.FindFirstValue(ClaimTypes.Name).Should().Be(id.ToString());
        principal.FindFirstValue(ClaimTypes.AuthenticationMethod).Should().Be(IdentityEndpointsExtensions.EsquemaMicrosoft);
    }

    [Fact]
    public void La_sesion_que_emite_Identity_tras_el_TOTP_del_inicio_con_Microsoft_lleva_la_marca_SSO()
    {
        var marca = new Claim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin, RestriccionLoginLocalClaimsTransformation.MetodoLoginSso);

        SignInManagerCuentaDesactivada.ConMarcaDeInicioConMicrosoft(
                [new Claim("amr", "mfa"), new Claim(ClaimTypes.AuthenticationMethod, IdentityEndpointsExtensions.EsquemaMicrosoft)])
            .Should().ContainSingle(c => c.Type == marca.Type && c.Value == marca.Value);

        SignInManagerCuentaDesactivada.ConMarcaDeInicioConMicrosoft([new Claim("amr", "mfa")])
            .Should().NotContain(c => c.Type == marca.Type, "el TOTP de un inicio con contraseña no es SSO");
        SignInManagerCuentaDesactivada.ConMarcaDeInicioConMicrosoft([new Claim(ClaimTypes.AuthenticationMethod, "Otro")])
            .Should().NotContain(c => c.Type == marca.Type);
        SignInManagerCuentaDesactivada.ConMarcaDeInicioConMicrosoft(
                [marca, new Claim(ClaimTypes.AuthenticationMethod, IdentityEndpointsExtensions.EsquemaMicrosoft)])
            .Should().ContainSingle(c => c.Type == marca.Type, "no se duplica");
    }

    [Fact]
    public async Task Tras_el_TOTP_el_vinculo_pendiente_se_guarda_en_la_cuenta()
    {
        var usuarios = new UsuariosConVinculos();
        var cuenta = new ApplicationUser { Id = Guid.NewGuid() };
        var vinculo = new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)");

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, cuenta, vinculo)).Should().BeTrue();
        usuarios.Vinculos.Should().ContainSingle(v => v.ProviderKey == "sub-1");

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, cuenta, vinculo)).Should().BeTrue("ya vinculada");
        usuarios.LlamadasAlta.Should().Be(1, "no se vuelve a guardar");
    }

    /// <summary>
    /// D-L6 (revisión puente de la #2099): si la invitación se activó, o la cuenta entró con otro login, entre el
    /// callback y el TOTP, la cuenta ya está en uso y el vínculo hallado por correo no se guarda.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Tras_el_TOTP_no_se_vincula_una_cuenta_activada_desde_el_callback(bool conContrasena, bool conOtroLogin)
    {
        var usuarios = new UsuariosConVinculos();
        if (conOtroLogin)
            usuarios.Vinculos.Add(new UserLoginInfo("OtroProveedor", "clave-de-otro-proveedor", "OtroProveedor"));
        var cuenta = new ApplicationUser { Id = Guid.NewGuid(), PasswordHash = conContrasena ? "hash-de-una-contrasena" : null };

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, cuenta,
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)"))).Should().BeFalse();
        usuarios.LlamadasAlta.Should().Be(0);
    }

    [Fact]
    public async Task Tras_el_TOTP_no_se_anade_una_segunda_identidad_de_Microsoft()
    {
        var usuarios = new UsuariosConVinculos();
        usuarios.Vinculos.Add(new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-2", "Microsoft (empresa)"));

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, new ApplicationUser { Id = Guid.NewGuid() },
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)"))).Should().BeFalse();
        usuarios.LlamadasAlta.Should().Be(0);
    }

    [Fact]
    public async Task Tras_el_TOTP_un_vinculo_que_no_se_guarda_no_cuenta_como_vinculado()
    {
        var usuarios = new UsuariosConVinculos { FallarAlta = true };

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, new ApplicationUser { Id = Guid.NewGuid() },
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)"))).Should().BeFalse();
    }

    [Fact]
    public async Task Tras_el_TOTP_una_identidad_ya_vinculada_a_otra_cuenta_no_se_vincula_ni_lanza()
    {
        // Otra cuenta se quedó la identidad entre el callback y el TOTP: no se vincula
        // ni se intenta guardar (la clave del vínculo es única y el choque lanzaría).
        var usuarios = new UsuariosConVinculos { DuenaDeLaIdentidad = new ApplicationUser { Id = Guid.NewGuid() } };

        (await InicioSesionMicrosoft.CompletarVinculoPendienteAsync(usuarios, new ApplicationUser { Id = Guid.NewGuid() },
            new UserLoginInfo(IdentityEndpointsExtensions.EsquemaMicrosoft, "sub-1", "Microsoft (empresa)"))).Should().BeFalse();
        usuarios.LlamadasAlta.Should().Be(0);
    }

    /// <summary>Solo los vínculos de una cuenta, en memoria: lo único que toca el vínculo tras el TOTP.</summary>
    private sealed class UsuariosConVinculos() : UserManager<ApplicationUser>(
        new AlmacenSinUso(), Microsoft.Extensions.Options.Options.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public List<UserLoginInfo> Vinculos { get; } = [];
        public bool FallarAlta { get; init; }
        public ApplicationUser? DuenaDeLaIdentidad { get; init; }
        public int LlamadasAlta { get; private set; }

        public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user) =>
            Task.FromResult<IList<UserLoginInfo>>([.. Vinculos]);

        /// <summary>Con valor, <see cref="DuenaDeLaIdentidad"/> solo se encuentra con esa clave de vínculo.</summary>
        public string? ClaveVinculada { get; init; }
        public List<string> ClavesBuscadas { get; } = [];

        public override Task<ApplicationUser?> FindByLoginAsync(string loginProvider, string providerKey)
        {
            ClavesBuscadas.Add(providerKey);
            return Task.FromResult(ClaveVinculada is null || ClaveVinculada == providerKey ? DuenaDeLaIdentidad : null);
        }

        public ApplicationUser? CuentaPorCorreo { get; init; }

        public int BusquedasPorCorreo { get; private set; }

        public override Task<ApplicationUser?> FindByEmailAsync(string email)
        {
            BusquedasPorCorreo++;
            return Task.FromResult(CuentaPorCorreo);
        }

        public bool TotpActivado { get; init; }

        public override Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user) => Task.FromResult(TotpActivado);

        public override Task<IList<string>> GetRolesAsync(ApplicationUser user) => Task.FromResult<IList<string>>(["Rol de prueba"]);

        public override Task<IdentityResult> AddLoginAsync(ApplicationUser user, UserLoginInfo login)
        {
            LlamadasAlta++;
            if (FallarAlta)
                return Task.FromResult(IdentityResult.Failed(new IdentityError { Description = "fallo" }));
            Vinculos.Add(login);
            return Task.FromResult(IdentityResult.Success);
        }
    }

    private sealed class AlmacenSinUso : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
