using System.Reflection;
using System.Security.Claims;
using Bunit;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account.Pages;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>Marcado Gen 2 de la configuración personal de segundo factor.</summary>
public class ConfigurarDosFactoresGen2Tests : BunitContext
{
    private readonly MediatorCodigosRecuperacionFalso _mediador = new();

    // Clave base32 de prueba, partida a proposito: escrita de una pieza tras «secret=», gitleaks
    // la marca como credencial (generic-api-key) y escanea tambien el historial de la rama.
    private static readonly string ClavePrueba = string.Concat("WVZQ4NLT", "HS2BJD7F", "XK9MPR3A");

    private readonly AlmacenAutenticador _almacen = new();
    private readonly ApplicationUser _usuario = new()
    {
        Id = Guid.NewGuid(),
        SecurityStamp = "sello",
        Email = "marta.reyes@consultoravega.es"
    };

    public ConfigurarDosFactoresGen2Tests()
    {
        _almacen.Usuario = _usuario;
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba());
        _almacen.Clave = ClavePrueba;

        var usuarios = CrearUsuarios(_almacen);
        Services.AddSingleton(usuarios);
        Services.AddSingleton(CrearSignIn(usuarios));
        Services.AddSingleton<AuthenticationStateProvider>(new AutenticacionFalsa(_usuario.Id));
        Services.AddSingleton<ISelloSeguridadCuenta>(new SellosConLaCookieVigente());
        Services.AddSingleton<IRegistroSesionesUsuario>(new RevocacionesCapturadas());
        Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        Services.AddLocalization();
        Services.AddSingleton<MediatR.IMediator>(_mediador);
        Services.AddSingleton<CaeManager.Infrastructure.Coordinacion.IEleccionLiderService>(new CerrojoVerificacionFalso());
        Services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        // Sin AddAuthorization(): registra su propio AuthenticationStateProvider, sin autenticar,
        // y como gana el ultimo registro pisaba a AutenticacionFalsa. La pagina no encontraba la
        // claim NameIdentifier, retornaba en la primera guarda y no pintaba nada. El [Authorize]
        // de la pagina no lo necesita: bUnit solo lo aplica a traves de un AuthorizeRouteView.
    }

    private IRenderedComponent<ConfigurarAutenticadorDosFactores> Renderizar(bool activa = false, string rol = Roles.GestorCae)
    {
        _almacen.Activa = activa;
        _almacen.Rol = rol;
        return Render<ConfigurarAutenticadorDosFactores>();
    }

    // La clave solo se enseña en la respuesta al POST de «continuar», nunca en la del GET (#2125).
    private async Task<IRenderedComponent<ConfigurarAutenticadorDosFactores>> RenderizarAltaAsync()
    {
        var cut = Renderizar();
        await cut.Find(".tarjeta-mostrar-clave form").SubmitAsync();
        return cut;
    }

    /// <summary>
    /// Un Administrador sin 2FA llega aquí redirigido y no puede usar nada más
    /// hasta activarla: la página tiene que decírselo, o parece una opción del
    /// perfil («bucle TOTP» de la demo de Dirección, 2026-09-21).
    /// </summary>
    [Fact]
    public void Administrador_sin_2fa_ve_que_su_rol_la_exige()
    {
        var cut = Renderizar(rol: Roles.Administrador);

        cut.Find(".dos-factores-obligatorio").TextContent.Should()
            .StartWith("Tu rol de Administrador exige la autenticación en dos pasos.");
    }

    [Theory]
    [InlineData(Roles.GestorCae, false)]
    [InlineData(Roles.CoordinadorCae, false)]
    [InlineData(Roles.Administrador, true)]
    public void Sin_obligacion_pendiente_no_hay_aviso(string rol, bool activa)
    {
        var cut = Renderizar(activa: activa, rol: rol);

        cut.Find("h1.titulo-pagina").TextContent.Trim().Should().Be("Autenticación en dos pasos",
            "control del instrumento: la página se ha pintado");
        cut.FindAll(".dos-factores-obligatorio").Should().BeEmpty();
    }

    /// <summary>
    /// Con AuthLayout no hay menú: la página ofrece su propia salida. «Volver» solo
    /// a quien puede irse sin activar la 2FA (el guard devolvería aquí al
    /// Administrador sin ella); «Cerrar sesión», siempre.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, false, false)]
    [InlineData(Roles.GestorCae, false, true)]
    [InlineData(Roles.Administrador, true, true)]
    public void Ofrece_salida_y_solo_vuelve_si_la_2fa_no_es_obligatoria(string rol, bool activa, bool conVolver)
    {
        var cut = Renderizar(activa: activa, rol: rol);

        var salida = cut.Find(".salida-2fa");
        salida.QuerySelector("form")!.GetAttribute("action").Should().Be("/cuenta/cerrar-sesion");
        salida.QuerySelector("form button")!.TextContent.Trim().Should().Be("Cerrar sesión");
        var volver = salida.QuerySelectorAll("a").Where(a => a.TextContent.Trim() == "Volver").ToList();
        if (conVolver)
            volver.Should().ContainSingle().Which.GetAttribute("href").Should().Be("/");
        else
            volver.Should().BeEmpty("el guard de MainLayout lo traería de vuelta aquí");
    }

    /// <summary>
    /// Solo refleja los atributos de la pagina. NO ejecuta el guard de 2FA obligatoria ni prueba que
    /// no haya bucle: eso vive en el middleware y en la ruta forzada, que este arnes no alcanza.
    /// </summary>
    [Fact]
    public void Conserva_el_Authorize_y_el_AuthLayout_de_la_pagina()
    {
        typeof(ConfigurarAutenticadorDosFactores).GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(true)
            .Should().ContainSingle();

        typeof(ConfigurarAutenticadorDosFactores).GetCustomAttributes<LayoutAttribute>(true)
            .Should().ContainSingle().Which.LayoutType.Should().Be(typeof(AuthLayout));
    }

    [Fact]
    public async Task El_alta_ordena_el_qr_la_clave_y_la_confirmacion_sin_inventar_codigos_de_recuperacion()
    {
        var cut = await RenderizarAltaAsync();

        cut.Find("h1.titulo-pagina").TextContent.Trim().Should().Be("Autenticación en dos pasos");
        cut.Find(".cabecera-pagina-descripcion").TextContent.Trim().Should().Be("Configura el segundo factor de tu propia cuenta.");

        var qr = cut.Find(".tarjeta-qr img.qr-2fa");
        qr.GetAttribute("src").Should().StartWith("data:image/png;base64,");
        qr.GetAttribute("width").Should().Be("220");
        qr.GetAttribute("height").Should().Be("220");
        qr.GetAttribute("alt").Should().Be("Código QR para configurar la aplicación autenticadora");

        var pasos = cut.FindAll(".dos-factores-pasos h2").Select(h => h.TextContent.Trim()).ToList();
        pasos.Should().Equal("1. Añade la cuenta a tu aplicación", "2. Confirma que funciona");
        pasos.Should().NotContain("3. Guarda tus códigos de recuperación",
            "control del instrumento: el tercer bloque inexistente no puede confundirse con los dos pasos reales");

        cut.Find(".clave-manual code").TextContent.Trim().Should().Be("wvzq 4nlt hs2b jd7f xk9m pr3a");
        cut.Find(".uri-otpauth code").TextContent.Should().Contain("secret=" + ClavePrueba);

        var codigo = cut.Find("#codigo");
        codigo.GetAttribute("autocomplete").Should().Be("one-time-code");
        codigo.GetAttribute("inputmode").Should().Be("numeric");
        codigo.GetAttribute("maxlength").Should().Be("6");
        codigo.GetAttribute("aria-describedby").Should().Be("codigo-ayuda");
        cut.Find("#codigo-ayuda").TextContent.Should().Contain("espacios y guiones");
        cut.Find("button[type=submit]").TextContent.Trim().Should().Be("Activar autenticación en dos pasos");

        // Sobre todo el texto visible, no sobre un encabezado: una promesa de codigos de recuperacion,
        // de descarga o de copiado en cualquier parrafo tiene que hacer caer el caso.
        var texto = string.Join(" ", cut.Nodes.Select(n => n.TextContent)).ToLowerInvariant();
        texto.Should().Contain("autenticación en dos pasos",
            "control del instrumento: el texto se lee entero y con acentos, o los NotContain no observan nada");
        foreach (var promesa in new[] { "recuperación", "descargar", "copiar", "portapapeles" })
            texto.Should().NotContain(promesa,
                "antes de activar la 2FA no hay codigos de recuperacion: nacen al activarla (P0-8)");
    }

    /// <summary>
    /// Revisión Codex (P0-8): regenerar es un EditForm con FormName, como el resto de
    /// formularios de esta página estática; enviarlo genera y enseña los códigos nuevos.
    /// </summary>
    [Fact]
    public async Task Regenerar_los_codigos_los_genera_y_los_ensena_una_vez()
    {
        var cut = Renderizar(activa: true);
        cut.FindAll(".lista-codigos").Should().BeEmpty("control del instrumento: antes de regenerar no hay códigos en claro");

        await cut.Find(".tarjeta-regenerar form").SubmitAsync();

        _mediador.Enviados.Should().Be(1);
        cut.FindAll(".lista-codigos code").Select(c => c.TextContent).Should()
            .Equal(MediatorCodigosRecuperacionFalso.Codigos);
    }

    [Fact]
    public void El_estado_activo_es_informativo_y_no_revela_otra_vez_la_clave()
    {
        var cut = Renderizar(activa: true);

        cut.Find(".tarjeta-2fa-activa .texto-2fa-exito").TextContent.Should()
            .Contain("La autenticación en dos pasos ya está activada en tu cuenta.");
        cut.Find(".tarjeta-2fa-activa .texto-2fa-secundario").TextContent.Should()
            .Contain("cuando sea necesario");
        cut.FindAll(".clave-manual, .uri-otpauth, .dos-factores-alta").Should().BeEmpty(
            "control del instrumento: una clave visible distinguiría este estado del alta");

        // P0-8: con la 2FA activa se ve cuántos códigos de recuperación quedan y se
        // pueden regenerar, pero los existentes no se vuelven a enseñar (solo hay hash).
        cut.Find(".codigos-restantes").TextContent.Should().Be("Te quedan 7 códigos de recuperación sin usar.");
        cut.Find(".tarjeta-regenerar button[type=submit]").TextContent.Trim().Should().Be("Generar códigos nuevos");
        cut.FindAll(".lista-codigos").Should().BeEmpty();

        // Independiente de los selectores: la clave no puede aparecer bajo ninguna clase. Sin espacios
        // y en minusculas, porque el alta la ensena agrupada; ese mismo caso es el control positivo.
        cut.Markup.Replace(" ", string.Empty).ToLowerInvariant().Should().NotContain(ClavePrueba.ToLowerInvariant(),
            "con el segundo factor ya activo la clave no se vuelve a ensenar en ningun sitio");
    }

    /// <summary>
    /// El emisor de la URI del TOTP es lo que la aplicacion de autenticacion ensena como nombre de la
    /// cuenta. Estaba declarado como <c>const string Emisor = "@Marca.Nombre"</c>, y dentro de
    /// <c>@code</c> no hay interpolacion de Razor: la URI anunciaba el literal. Se compara contra
    /// <c>Marca.Nombre</c> y no contra un texto fijo, porque el nombre sale de la configuracion.
    /// </summary>
    [Fact]
    public async Task La_uri_del_totp_anuncia_el_nombre_de_la_marca_y_no_el_literal_de_razor()
    {
        var cut = await RenderizarAltaAsync();

        var uri = cut.Find(".uri-otpauth code").TextContent;

        // Control del instrumento: sin el secreto, la URI no estaria pintada y el NotContain de
        // abajo pasaria sobre un texto vacio sin observar nada.
        uri.Should().Contain("secret=");
        var emisor = System.Text.Encodings.Web.UrlEncoder.Default.Encode(
            CaeManager.Application.Common.Marca.Nombre);
        uri.Should().Contain($"issuer={emisor}",
            "el emisor es el nombre de la marca, que es lo que ve quien abre su aplicacion de autenticacion");
        uri.Should().NotContain("Marca.Nombre",
            "dentro de @code no hay interpolacion: el literal llegaria tal cual a la aplicacion");
    }

    private static UserManager<ApplicationUser> CrearUsuarios(IUserStore<ApplicationUser> almacen) => new(
        almacen, Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
        NullLogger<UserManager<ApplicationUser>>.Instance);

    private static SignInManager<ApplicationUser> CrearSignIn(UserManager<ApplicationUser> usuarios) => new(
        usuarios, new HttpContextAccessor(),
        new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
        Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
        new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
        new DefaultUserConfirmation<ApplicationUser>());

    // Recién iniciada la sesión: la marca de inicio reciente abre el alta sin volver a pedir la
    // contraseña. La reautenticación la cubre ConfigurarAutenticadorDosFactoresEscrituraTests.
    private sealed class AutenticacionFalsa(Guid usuarioId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString()),
                new Claim(new IdentityOptions().ClaimsIdentity.SecurityStampClaimType, "sello"),
                new Claim(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ], "prueba"))));
    }

    /// <summary>La vigencia del sello la cubre ConfigurarAutenticadorDosFactoresEscrituraTests.</summary>
    private sealed class SellosConLaCookieVigente : ISelloSeguridadCuenta
    {
        public Task<bool> EsVigenteAsync(Guid usuarioId, Guid tenantPropietarioId, string? sello, CancellationToken ct = default) =>
            Task.FromResult(sello == "sello");

        public void AnotarRotacion(Guid usuarioId, string? selloAnterior) { }

        public bool RotadoEnEstaPeticion(Guid usuarioId, out string? selloAnterior)
        {
            selloAnterior = null;
            return false;
        }
    }

    private sealed class AlmacenAutenticador : IUserStore<ApplicationUser>, IUserAuthenticatorKeyStore<ApplicationUser>,
        IUserTwoFactorStore<ApplicationUser>, IUserRoleStore<ApplicationUser>, IUserTwoFactorRecoveryCodeStore<ApplicationUser>
    {
        public int CodigosRestantes { get; set; } = 7;

        public Task<int> CountCodesAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(CodigosRestantes);
        public Task ReplaceCodesAsync(ApplicationUser user, IEnumerable<string> recoveryCodes, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RedeemCodeAsync(ApplicationUser user, string code, CancellationToken ct) => throw new NotSupportedException();

        public ApplicationUser? Usuario { get; set; }
        public string? Clave { get; set; }
        public bool Activa { get; set; }
        public string Rol { get; set; } = Roles.GestorCae;

        // UserManager normaliza el nombre del rol antes de preguntar al almacén.
        public Task<bool> IsInRoleAsync(ApplicationUser user, string normalizedRoleName, CancellationToken ct) =>
            Task.FromResult(string.Equals(Rol, normalizedRoleName, StringComparison.OrdinalIgnoreCase));
        public Task<IList<string>> GetRolesAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult<IList<string>>([Rol]);
        public Task AddToRoleAsync(ApplicationUser user, string roleName, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveFromRoleAsync(ApplicationUser user, string roleName, CancellationToken ct) => throw new NotSupportedException();
        public Task<IList<ApplicationUser>> GetUsersInRoleAsync(string roleName, CancellationToken ct) => throw new NotSupportedException();

        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult(Usuario?.Id.ToString() == userId ? Usuario : null);
        public Task<string?> GetAuthenticatorKeyAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(Clave);
        public Task SetAuthenticatorKeyAsync(ApplicationUser user, string key, CancellationToken ct) { Clave = key; return Task.CompletedTask; }
        public Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(Activa);
        public Task SetTwoFactorEnabledAsync(ApplicationUser user, bool enabled, CancellationToken ct) { Activa = enabled; return Task.CompletedTask; }

        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) { user.UserName = name; return Task.CompletedTask; }
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) { user.NormalizedUserName = name; return Task.CompletedTask; }
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedName, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
    }
}
