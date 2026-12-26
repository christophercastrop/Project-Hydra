using Bunit;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account.Pages;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pantalla de acceso contra el artefacto aprobado «Luz de agua»: lo que el
/// artefacto fija (lockup, lema, «Iniciar sesión», escena con interruptor de movimiento)
/// y lo que el código ya hacía y el artefacto no pinta (SSO condicional, sus
/// errores, el enlace de olvido). Los selectores #email, #password y el único
/// botón de envío son los que usa Ayudas.IniciarSesionAsync en todos los E2E.
/// </summary>
public class AccesoLuzDeAguaTests : BunitContext
{
    private readonly AzureAdOptions _azureAd = new();

    public AccesoLuzDeAguaTests()
    {
        var usuarios = new UserManager<ApplicationUser>(
            new AlmacenSinUso(), Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);
        var signIn = new SignInManager<ApplicationUser>(
            usuarios, new HttpContextAccessor(),
            new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
            Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
            new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
            new DefaultUserConfirmation<ApplicationUser>());

        Services.AddSingleton(usuarios);
        Services.AddSingleton(signIn);
        Services.AddSingleton<IOptions<AzureAdOptions>>(Opciones.Create(_azureAd));
        Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        Services.AddLocalization();
    }

    [Fact]
    public void Pinta_el_lockup_como_titulo_el_lema_y_el_formulario_que_usan_los_E2E()
    {
        var cut = Render<Login>();

        var titulo = cut.Find("h1");
        var lockup = titulo.QuerySelector("img")!;
        lockup.GetAttribute("src").Should().Be("img/marca/talveg-lockup-oscuro.svg");
        lockup.GetAttribute("alt").Should().Be("TALVEG", "el nombre accesible del título es la palabra que dibuja el lockup");

        cut.Find(".acceso-lema").TextContent.Should().Be("Coordinación de actividades empresariales");
        cut.Find("label[for=email]").TextContent.Should().Be("Correo electrónico");
        cut.Find("label[for=password]").TextContent.Should().Be("Contraseña");
        cut.Find("#email").GetAttribute("autocomplete").Should().Be("username");
        cut.Find("#email").GetAttribute("type").Should().Be("email", "teclado de correo en móvil");
        cut.Find("form").HasAttribute("novalidate").Should().BeTrue(
            "con type=email y sin novalidate la burbuja nativa taparía los mensajes del servidor");
        cut.Find("#password").GetAttribute("type").Should().Be("password");

        var envios = cut.FindAll("button[type=submit]");
        envios.Should().ContainSingle("Ayudas.IniciarSesionAsync pulsa el único botón de envío");
        envios[0].TextContent.Should().Be("Iniciar sesión");

        var olvido = cut.Find(".acceso-olvido a");
        olvido.TextContent.Should().Be("¿Olvidaste tu contraseña?");
        olvido.GetAttribute("href").Should().Be("/cuenta/olvide-contrasena");
    }

    /// <summary>
    /// Los demás tests renderizan Login y AccesoLayout por separado: sin este,
    /// volver a AuthLayout dejaría todo en verde con la pantalla sin escena.
    /// </summary>
    [Fact]
    public void Login_se_monta_en_la_escena_de_acceso()
    {
        typeof(Login).GetCustomAttributes(typeof(LayoutAttribute), inherit: true)
            .Cast<LayoutAttribute>().Should().ContainSingle()
            .Which.LayoutType.Should().Be(typeof(AccesoLayout));
    }

    [Fact]
    public void Sin_SSO_configurado_no_ofrece_Microsoft_ni_avisa_de_acceso_de_consulta()
    {
        var cut = Render<Login>();

        cut.FindAll("a[href^='/cuenta/iniciar-sesion-microsoft']").Should().BeEmpty();
        cut.FindAll("a.acceso-microsoft, .acceso-separador").Should().BeEmpty();
        cut.Markup.Should().NotContain("Microsoft");
        cut.FindAll(".acceso-nota").Should().BeEmpty();
    }

    [Fact]
    public void Con_SSO_configurado_ofrece_continuar_con_Microsoft_conservando_el_destino_y_avisa_de_la_consulta()
    {
        ConfigurarSso();
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/cuenta/iniciar-sesion?ReturnUrl=%2Fdocumentos%3Fvista%3Dmia");

        var cut = Render<Login>();

        var boton = cut.Find("a.acceso-microsoft");
        boton.TextContent.Trim().Should().Be("Iniciar sesión con Microsoft");
        boton.GetAttribute("href").Should().Be("/cuenta/iniciar-sesion-microsoft?returnUrl=%2Fdocumentos%3Fvista%3Dmia");
        cut.Find(".acceso-nota").TextContent.Should().Be(
            "Si tu organización entra con Microsoft, con correo y contraseña solo podrás consultar, salvo en Control de acceso, que puede registrar entradas y salidas.");
    }

    [Fact]
    public void El_boton_de_Microsoft_sale_por_navegacion_completa_porque_el_desafio_redirige_fuera_del_sitio()
    {
        ConfigurarSso();

        Render<Login>().Find("a.acceso-microsoft").GetAttribute("data-enhance-nav").Should().Be("false");
    }

    [Fact]
    public void El_boton_de_Microsoft_lleva_el_logotipo_oficial_decorativo_sin_deformarlo()
    {
        ConfigurarSso();

        var cut = Render<Login>();

        var logo = cut.Find("a.acceso-microsoft svg");
        logo.GetAttribute("aria-hidden").Should().Be("true", "el nombre accesible lo da el texto del botón");
        logo.GetAttribute("width").Should().Be("21");
        logo.GetAttribute("height").Should().Be("21");
        logo.GetAttribute("viewBox").Should().Be("0 0 21 21");
        logo.QuerySelectorAll("rect").Select(r => r.GetAttribute("fill")).Should()
            .Equal("#F25022", "#7FBA00", "#00A4EF", "#FFB900");
        logo.QuerySelectorAll("rect").Should().OnlyContain(r =>
            r.GetAttribute("width") == "10" && r.GetAttribute("height") == "10");
        cut.Markup.Should().NotContain("<script", "la CSP es script-src 'self'");
    }

    [Fact]
    public void El_boton_de_Microsoft_se_dice_en_catalan()
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            ConfigurarSso();

            var cut = Render<Login>();

            cut.Find("a.acceso-microsoft").TextContent.Trim().Should().Be("Inicia la sessió amb Microsoft");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_error_de_SSO_sin_cuenta_nombra_la_marca_y_no_el_literal_de_Razor()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/iniciar-sesion?ErrorSso=sin-cuenta");

        var cut = Render<Login>();

        var alerta = cut.Find("[role=alert]");
        alerta.TextContent.Should().Be(
            $"Tu cuenta de Microsoft no está dada de alta en {Marca.Nombre}. Pide a tu Administrador que te dé de alta.");
        alerta.TextContent.Should().NotContain("@", "una cadena C# no evalúa Razor: el nombre tiene que interpolarse");
    }

    [Fact]
    public void El_error_de_SSO_sin_cuenta_se_dice_en_catalan()
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/iniciar-sesion?ErrorSso=sin-cuenta");

            var cut = Render<Login>();

            cut.Find("[role=alert]").TextContent.Should().Be(
                $"El teu compte de Microsoft no està donat d'alta a {Marca.Nombre}. Demana al teu Administrador que et doni d'alta.");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_error_de_SSO_sin_segundo_factor_dice_a_quien_pedirlo()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/iniciar-sesion?ErrorSso=sin-mfa");

        var cut = Render<Login>();

        cut.Find("[role=alert]").TextContent.Should().Be(
            $"Tu inicio de sesión con Microsoft no incluyó la verificación en dos pasos, y tu cuenta de {Marca.Nombre} no la tiene configurada. Pide a tu Administrador que active la verificación en dos pasos en Microsoft.");
    }

    [Fact]
    public void El_error_de_SSO_fallido_se_dice_como_alerta()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/iniciar-sesion?ErrorSso=fallo");

        var cut = Render<Login>();

        cut.Find("[role=alert]").TextContent.Should()
            .Be("No pudimos completar el inicio de sesión con Microsoft. Intenta nuevamente.");
    }

    [Fact]
    public void La_escena_deja_el_lienzo_fuera_del_arbol_accesible_y_el_interruptor_oculto_hasta_que_haya_guion()
    {
        var cut = Render<AccesoLayout>(p => p.Add(l => l.Body, (RenderFragment)(b => b.AddMarkupContent(0, "<p id=cuerpo>cuerpo</p>"))));

        cut.Find("canvas[data-acceso-agua]").GetAttribute("aria-hidden").Should().Be("true");
        cut.Find("[data-acceso-referencia] canvas[data-acceso-agua]").Should().NotBeNull(
            "el lienzo vive en la escena de referencia del artefacto, que es lo que se amplía");
        cut.Find("[data-acceso-referencia]").GetAttribute("aria-hidden").Should().Be("true");
        cut.Find("main #cuerpo").Should().NotBeNull("el contenido de la página va en el punto de referencia principal");

        var interruptor = cut.Find("button[data-acceso-mov]");
        interruptor.GetAttribute("type").Should().Be("button", "dentro o fuera de un formulario, no puede enviarlo");
        interruptor.HasAttribute("hidden").Should().BeTrue("sin acceso-agua.js el botón no haría nada");
        interruptor.GetAttribute("aria-pressed").Should().Be("true");
        interruptor.QuerySelector("[data-acceso-mov-texto]")!.TextContent.Should().Be("Desactivar el movimiento del fondo");

        var aviso = cut.Find("[data-acceso-aviso]");
        aviso.GetAttribute("role").Should().Be("status");
        aviso.GetAttribute("aria-live").Should().Be("polite");
    }

    private void ConfigurarSso()
    {
        _azureAd.TenantId = "tenant";
        _azureAd.ClientId = "cliente-app";
        _azureAd.ClientSecret = "secreto";
        _azureAd.TenantHydraId = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
    }

    // D-09: con sesión iniciada la página de login redirige en vez de mostrarse.
    [Theory]
    [InlineData(null, "/")]
    [InlineData("/trabajadores", "/trabajadores")]
    [InlineData("//atacante.example", "/")]
    public void Con_sesion_iniciada_el_login_redirige_al_destino_saneado(string? returnUrl, string esperado)
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        var contexto = ContextoHttp("GET", autenticado: true);
        if (returnUrl is not null)
            nav.NavigateTo("/cuenta/iniciar-sesion?returnUrl=" + Uri.EscapeDataString(returnUrl));

        Render<Login>(p => p.AddCascadingValue(contexto));

        new Uri(nav.Uri).AbsolutePath.Should().Be(esperado);
    }

    [Fact]
    public void Con_sesion_un_returnUrl_que_apunta_al_propio_login_va_al_inicio_sin_bucle()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/cuenta/iniciar-sesion?returnUrl=" + Uri.EscapeDataString("/cuenta/iniciar-sesion"));

        Render<Login>(p => p.AddCascadingValue(ContextoHttp("GET", autenticado: true)));

        new Uri(nav.Uri).AbsolutePath.Should().Be("/");
    }

    [Fact]
    public void Sin_sesion_el_login_se_muestra_y_no_redirige()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        var uriInicial = nav.Uri;

        var cut = Render<Login>(p => p.AddCascadingValue(ContextoHttp("GET", autenticado: false)));

        nav.Uri.Should().Be(uriInicial);
        cut.FindAll("button[type=submit]").Should().ContainSingle();
    }

    [Fact]
    public void El_POST_del_formulario_no_redirige_aunque_el_contexto_traiga_identidad()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        var uriInicial = nav.Uri;

        Render<Login>(p => p.AddCascadingValue(ContextoHttp("POST", autenticado: true)));

        nav.Uri.Should().Be(uriInicial, "el POST lo resuelve IniciarSesionAsync, no el guard de GET");
    }

    private static Microsoft.AspNetCore.Http.HttpContext ContextoHttp(string metodo, bool autenticado)
    {
        var contexto = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        contexto.Request.Method = metodo;
        if (autenticado)
            contexto.User = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity("Cookies"));
        return contexto;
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
}
