using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Seguridad.Incidentes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Seguridad;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Email;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Seguridad;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Components.Account.Pages;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Services;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas de cuenta (2FA, recuperar, restablecer y cambiar contraseña) en
/// la escena de acceso del login, y los requisitos de contraseña que se marcan en
/// vivo. Lo que el navegador hace con acceso-contrasena.js no se ve aquí (bUnit
/// no ejecuta JS): aquí se prueba lo que el servidor pinta y que las reglas
/// anunciadas son las que Identity exige de verdad.
/// </summary>
public class AccesoCuentaEscenaTests : BunitContext
{
    private readonly AlmacenFalso _almacen = new();
    private readonly UserManager<ApplicationUser> _usuarios;
    private readonly SesionesCapturadas _sesiones = new();

    public AccesoCuentaEscenaTests()
    {
        Services.AddSeguridadCuentaDePrueba();
        _usuarios = CrearUsuarios(_almacen, PoliticaDeLaApp());

        Services.AddSingleton(_usuarios);
        Services.AddSingleton(CrearSignIn(_usuarios));
        Services.AddSingleton<IOptions<IdentityOptions>>(Opciones.Create(PoliticaDeLaApp()));
        Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        Services.AddSingleton<IEmailService>(new EmailQueNoDebeUsarse());
        Services.AddSingleton<IEleccionLiderService>(new CerrojoSiempreConcedidoFalso());
        Services.AddSingleton<IRegistroSesionesUsuario>(_sesiones);
        Services.AddLocalization();
        AddAuthorization();
    }

    [Fact]
    public async Task Sesion_privilegiada_no_cambia_contrasena()
    {
        var seleccion = new SeleccionPrivilegiadaDePrueba();
        Services.AddSingleton<IClienteActivoSeleccionado>(seleccion);
        var avisos = new AvisosCapturados();
        Services.AddSingleton<ILoggerFactory>(new LoggerFactory([avisos]));
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.es", DebeCambiarContrasena = true };
        _almacen.Usuario = usuario;
        var hash = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hash;
        AddAuthorization().SetAuthorized(usuario.Email).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.HashContrasena.Should().Be(hash);
        usuario.DebeCambiarContrasena.Should().BeTrue();
        avisos.Mensajes.Should().ContainSingle().Which.Should().Contain(seleccion.SesionPrivilegiadaIdSeleccionada!.Value.ToString());
    }

    [Fact]
    public async Task Sesion_privilegiada_no_restablece_contrasena_con_enlace_valido()
    {
        Services.AddSingleton<IClienteActivoSeleccionado>(new SeleccionPrivilegiadaDePrueba());
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.es", DebeCambiarContrasena = true };
        _almacen.Usuario = usuario;
        var hash = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hash;
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");
        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.HashContrasena.Should().Be(hash);
        usuario.DebeCambiarContrasena.Should().BeTrue();
    }

    public enum SeleccionEnCookie { Viva, SinSesion, DeOtroUsuario, Ilegible, Retirada }

    /// <summary>
    /// Con la clase real, no con un doble: una cookie que nombra una Sesión Privilegiada solo cuenta con la sesión
    /// iniciada, el token legible y de ese usuario, y sin que la revalidación la haya retirado. «Ilegible» es la rama
    /// del token caducado (<c>CryptographicException</c> en <c>LeerCargaUtil</c>).
    /// </summary>
    private static ClienteActivoSeleccionado SeleccionDesdeCookie(SeleccionEnCookie caso, Guid usuarioId)
    {
        var proteccion = new EphemeralDataProtectionProvider();
        var emisor = caso == SeleccionEnCookie.Ilegible ? new EphemeralDataProtectionProvider() : proteccion;
        var usuarioDelToken = caso == SeleccionEnCookie.DeOtroUsuario ? Guid.NewGuid() : usuarioId;
        var contexto = new DefaultHttpContext
        {
            User = caso == SeleccionEnCookie.SinSesion
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString())], "test")),
        };
        contexto.Request.Headers.Cookie =
            $"{ClienteActivoSeleccionado.NombreCookie}={ClienteActivoSeleccionado.Proteger(emisor, usuarioDelToken, Guid.NewGuid(), null, Guid.NewGuid())}";

        var seleccion = new ClienteActivoSeleccionado(new HttpContextAccessor { HttpContext = contexto }, proteccion);
        if (caso == SeleccionEnCookie.Retirada)
        {
            seleccion.SesionPrivilegiadaIdSeleccionada.Should().NotBeNull("la selección estaba viva antes de retirarla");
            seleccion.Invalidar();
        }
        return seleccion;
    }

    private async Task<(IRenderedComponent<RestablecerContrasena> Pagina, string HashAnterior)> RestablecerConSeleccionAsync(SeleccionEnCookie caso)
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.es" };
        Services.AddSingleton<IClienteActivoSeleccionado>(SeleccionDesdeCookie(caso, usuario.Id));
        _almacen.Usuario = usuario;
        var hash = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hash;
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(new AutenticacionCapturada(new ClaimsPrincipal(new ClaimsIdentity()))).BuildServiceProvider();
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");

        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();
        return (cut, hash);
    }

    [Theory]
    [InlineData(SeleccionEnCookie.SinSesion)]
    [InlineData(SeleccionEnCookie.DeOtroUsuario)]
    [InlineData(SeleccionEnCookie.Ilegible)]
    [InlineData(SeleccionEnCookie.Retirada)]
    public async Task Una_cookie_residual_de_Sesion_Privilegiada_no_deja_a_nadie_sin_restablecer_su_contrasena(SeleccionEnCookie caso)
    {
        var (cut, hash) = await RestablecerConSeleccionAsync(caso);

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Contrase\u00f1a actualizada");
        _almacen.HashContrasena.Should().NotBe(hash);
    }

    [Fact]
    public async Task Una_seleccion_viva_leida_de_la_cookie_si_impide_restablecer_la_contrasena()
    {
        var avisos = new AvisosCapturados();
        Services.AddSingleton<ILoggerFactory>(new LoggerFactory([avisos]));

        var (cut, hash) = await RestablecerConSeleccionAsync(SeleccionEnCookie.Viva);

        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.HashContrasena.Should().Be(hash);
        avisos.Mensajes.Should().Contain(m => m.Contains("Sesión Privilegiada"));
    }

    private sealed class AvisosCapturados : ILoggerProvider, ILogger
    {
        public List<string> Mensajes { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Mensajes.Add(formatter(state, exception));
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData(typeof(LoginCon2fa))]
    [InlineData(typeof(OlvideContrasena))]
    [InlineData(typeof(RestablecerContrasena))]
    [InlineData(typeof(CambiarContrasena))]
    public void La_pantalla_se_monta_en_la_escena_de_acceso(Type pagina)
    {
        pagina.GetCustomAttributes(typeof(LayoutAttribute), inherit: true)
            .Cast<LayoutAttribute>().Should().ContainSingle()
            .Which.LayoutType.Should().Be(typeof(AccesoLayout));
    }

    /// <summary>
    /// El contrato de la lista: lo que se anuncia como pendiente es exactamente
    /// lo que el <see cref="PasswordValidator{TUser}"/> de Identity rechaza. Las
    /// muestras con «Á», «á» y «١» (dígito árabe) son las que separan ASCII de
    /// Unicode: con char.IsUpper la «Á» se anunciaba como mayúscula cumplida.
    /// </summary>
    [Theory]
    [InlineData("Abcdefghijk1")]
    [InlineData("abcdefghi1")]
    [InlineData("ABCDEFGHI1")]
    [InlineData("Abcdefghij")]
    [InlineData("Abc1")]
    [InlineData("Ábcdefghi1")]
    [InlineData("áBCDEFGHI1")]
    [InlineData("Abcdefghi١")]
    [InlineData("Abcdefgh1!")]
    [InlineData("aaaaaaaaaaA1")]
    [InlineData("")]
    public async Task Los_requisitos_pendientes_son_los_que_rechaza_Identity(string contrasena)
    {
        var todas = new IdentityOptions();
        todas.Password.RequiredLength = 8;
        todas.Password.RequiredUniqueChars = 4;

        foreach (var opciones in new[] { PoliticaDeLaApp(), todas })
        {
            var usuarios = CrearUsuarios(new AlmacenFalso(), opciones);
            var resultado = await new PasswordValidator<ApplicationUser>()
                .ValidateAsync(usuarios, new ApplicationUser(), contrasena);
            // Con RequiredUniqueChars = 1 (el valor por defecto) Identity rechaza
            // la cadena vacía también por «distintos»; la lista no lo anuncia a
            // propósito: solo lo dispara la vacía, y esa ya incumple la longitud.
            var rechazadas = resultado.Errors.Select(e => ClavePorCodigo[e.Code])
                .Where(c => c != "distintos" || opciones.Password.RequiredUniqueChars > 1);

            ReglasContrasena.Evaluar(opciones.Password, contrasena)
                .Where(r => !r.Cumplido).Select(r => r.Clave)
                .Should().BeEquivalentTo(rechazadas,
                    $"«{contrasena}» con longitud {opciones.Password.RequiredLength}: la lista no puede prometer lo que el servidor rechaza");
        }
    }

    [Fact]
    public void La_lista_de_requisitos_sale_de_la_politica_y_marca_lo_cumplido()
    {
        var vacia = Render<RequisitosContrasena>(p => p
            .Add(r => r.IdCampo, "password-nueva")
            .Add(r => r.Politica, PoliticaDeLaApp().Password));

        var lista = vacia.Find("ul#password-nueva-requisitos");
        lista.GetAttribute("data-requisitos-de").Should().Be("password-nueva");
        var items = lista.QuerySelectorAll("li");
        items.Select(li => li.GetAttribute("data-regla"))
            .Should().Equal("longitud", "mayuscula", "minuscula", "numero");
        items[0].GetAttribute("data-minimo").Should().Be("12");
        items[1].HasAttribute("data-minimo").Should().BeFalse();
        items[0].TextContent.Should().Contain("Al menos 12 caracteres").And.Contain("pendiente");
        items.Should().OnlyContain(li => !li.ClassList.Contains("acceso-requisito-cumplido"));
        vacia.Find("[data-requisitos-resumen=password-nueva]").GetAttribute("aria-live").Should().Be("polite");

        var cumplida = Render<RequisitosContrasena>(p => p
            .Add(r => r.IdCampo, "password-nueva")
            .Add(r => r.Politica, PoliticaDeLaApp().Password)
            .Add(r => r.Valor, "Abcdefghijk1"));

        cumplida.FindAll("li").Should().OnlyContain(li =>
            li.ClassList.Contains("acceso-requisito-cumplido") && li.TextContent.Contains("cumplido"));
    }

    /// <summary>
    /// Comprueba el marcado: que la lista de requisitos y el aviso de
    /// coincidencia existen con los atributos que <c>acceso-contrasena.js</c>
    /// necesita para engancharse. bUnit no ejecuta ese guion (ver el
    /// comentario de clase), así que esto NO demuestra que la marca en vivo
    /// funcione — quitar el listener 'input' del guion no lo haría fallar.
    /// Eso es responsabilidad de un E2E.
    /// </summary>
    [Fact]
    public async Task Restablecer_con_token_valido_pinta_el_correo_y_los_requisitos()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es" };
        _almacen.Usuario = usuario;
        await PrepararEnlaceDeRestablecerAsync(usuario, new AutenticacionCapturada(null));

        var cut = Render<RestablecerContrasena>();

        cut.Find("h1 img").GetAttribute("alt").Should().Be("TALVEG");
        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Nueva contraseña");
        cut.Find(".acceso-explica").TextContent.Should().Be($"Para la cuenta {usuario.Email}.");
        cut.FindComponent<EditForm>().Instance.FormName.Should().Be("restablecer-contrasena");
        cut.Find("#password-nueva").GetAttribute("aria-describedby").Should().Be("password-nueva-requisitos");
        cut.FindAll("ul#password-nueva-requisitos li").Should().HaveCount(4);
        var coincidencia = cut.Find("[data-coincidencia-de=password-confirmar]");
        coincidencia.GetAttribute("data-coincidencia-con").Should().Be("password-nueva");
        coincidencia.GetAttribute("aria-live").Should().Be("polite");
        cut.FindAll("button[type=submit]").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Guardar y entrar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restablecer_sin_sesion_con_token_de_otra_cuenta_no_distingue_si_existe_la_cuenta_del_enlace(bool esPost)
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = "hash-anterior";
        var usuarios = new UsuariosContador(_almacen, PoliticaDeLaApp());
        Services.AddSingleton<UserManager<ApplicationUser>>(usuarios);
        var avisos = new AvisosCapturados();
        using var registro = new LoggerFactory([avisos]);
        Services.AddSingleton<ILoggerFactory>(registro);
        var otraCuenta = new ApplicationUser { Id = Guid.NewGuid(), TenantId = Guid.NewGuid() };
        var token = await usuarios.GeneratePasswordResetTokenAsync(otraCuenta);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var contexto = new DefaultHttpContext();
        contexto.Request.Method = esPost ? HttpMethods.Post : HttpMethods.Get;

        navegacion.NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");
        var paginaConCuenta = Render<RestablecerContrasena>(p => p.AddCascadingValue<HttpContext>(contexto));
        var respuestaConCuenta = HtmlDeRestablecimiento(paginaConCuenta);

        paginaConCuenta.Find("h2.acceso-titulo").TextContent.Should().Be("Enlace no válido");
        paginaConCuenta.FindAll("form").Should().HaveCount(esPost ? 1 : 0);
        paginaConCuenta.FindAll("form:not([hidden]), input[type=password]").Should().BeEmpty();
        respuestaConCuenta.Should().NotContain(usuario.Email!).And.NotContain(usuario.Id.ToString());
        usuarios.LlamadasVerificarToken.Should().Be(1);

        var idInexistente = Guid.NewGuid();
        navegacion.NavigateTo($"/cuenta/restablecer-contrasena?userId={idInexistente}&code={codigo}");
        var paginaSinCuenta = Render<RestablecerContrasena>(p => p.AddCascadingValue<HttpContext>(contexto));
        HtmlDeRestablecimiento(paginaSinCuenta).Should().Be(respuestaConCuenta);
        usuarios.LlamadasVerificarToken.Should().Be(2, "Identity también verifica el token cuando falta la cuenta");

        if (esPost)
        {
            foreach (var pagina in new[] { paginaConCuenta, paginaSinCuenta })
            {
                ComprobarReceptorDelPostDeRestablecimiento(pagina);
                await pagina.Find("form[hidden][method=post]").SubmitAsync();
                HtmlDeRestablecimiento(pagina).Should().Be(respuestaConCuenta);
            }
        }

        static string Aviso(Guid id) => $"Restablecimiento de contraseña rechazado (token inválido o caducado, prevalidación): {id}";
        avisos.Mensajes.Should().Equal(esPost ? new[] { Aviso(usuario.Id), Aviso(idInexistente) } : Array.Empty<string>(),
            "las dos ramas registran el mismo aviso con el Id de la URL");
        usuarios.LlamadasReset.Should().Be(0);
        _almacen.HashContrasena.Should().Be("hash-anterior");
        _sesiones.DemasCerradas.Should().BeEmpty();
        _sesiones.CerradasTodas.Should().BeEmpty();
    }

    // bUnit numera los eventos por instancia. El HTML de SSR no lleva ese identificador.
    private static string HtmlDeRestablecimiento(IRenderedComponent<RestablecerContrasena> pagina) =>
        Regex.Replace(pagina.Markup, " blazor:onsubmit=\"[0-9]+\"", string.Empty);

    // El DOM de bUnit no expone @formname. SSR busca el NamedEvent y su atributo onsubmit en el mismo formulario.
#pragma warning disable BL0006
    private void ComprobarReceptorDelPostDeRestablecimiento(IRenderedComponent<RestablecerContrasena> pagina)
    {
        var marcos = ClavesDeRender.MarcosActuales(this, pagina.ComponentId);
        var formulario = Array.FindIndex(marcos.Array, 0, marcos.Count,
            marco => marco.FrameType == RenderTreeFrameType.Element && marco.ElementName == "form");
        formulario.Should().BeGreaterThanOrEqualTo(0);
        var contenido = marcos.Array.AsSpan(formulario + 1, marcos.Array[formulario].ElementSubtreeLength - 1).ToArray();
        var evento = contenido.Should().ContainSingle(marco => marco.FrameType == RenderTreeFrameType.NamedEvent).Subject;
        evento.NamedEventType.Should().Be("onsubmit");
        evento.NamedEventAssignedName.Should().Be("restablecer-contrasena");
        var receptor = contenido.Should().ContainSingle(marco =>
            marco.FrameType == RenderTreeFrameType.Attribute && marco.AttributeName == "onsubmit").Subject;
        receptor.AttributeEventHandlerId.Should().NotBe(0);
        var manejador = receptor.AttributeValue.Should().BeAssignableTo<Delegate>().Which;
        manejador.Method.Name.Should().Be("GuardarAsync");
        manejador.Target.Should().BeSameAs(pagina.Instance);
    }
#pragma warning restore BL0006

    [Fact]
    public void Cambiar_contrasena_anuncia_los_requisitos_de_la_nueva()
    {
        var cut = Render<CambiarContrasena>();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Cambiar contraseña");
        cut.Find("#password-nueva").GetAttribute("aria-describedby").Should().Be("password-nueva-requisitos");
        cut.FindAll("ul#password-nueva-requisitos li").Should().HaveCount(4);
        cut.Find("[data-coincidencia-de=password-confirmar]").Should().NotBeNull();
        cut.FindAll("#password-actual").Should().ContainSingle("la actual no lleva requisitos: ya existe");
    }

    /// <summary>
    /// FS-16: forzado por <c>DebeCambiarContrasena</c>, «Volver» rebotaría en el guard de
    /// MainLayout, así que la única salida es cerrar sesión. Quien llega desde «Mi cuenta»
    /// (<see cref="RutasMiCuenta.CambiarContrasena"/>) no está obligado a nada: se le dice
    /// otra cosa y puede volver sin cambiarla.
    /// </summary>
    [Fact]
    public void Cambiar_contrasena_forzado_no_ofrece_volver()
    {
        var cut = Render<CambiarContrasena>();

        cut.Markup.Should().Contain("Tienes que cambiar tu contraseña antes de continuar.");
        cut.FindAll(".acceso-alterno a").Should().BeEmpty();
        cut.FindAll("form").Should().ContainSingle(f => f.GetAttribute("action") == "/cuenta/cerrar-sesion");
    }

    [Fact]
    public void Cambiar_contrasena_desde_Mi_cuenta_no_dice_que_sea_obligatorio_y_deja_volver()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(RutasMiCuenta.CambiarContrasena);

        var cut = Render<CambiarContrasena>();

        cut.Markup.Should().NotContain("Tienes que cambiar tu contraseña antes de continuar.");
        cut.Markup.Should().Contain("Escribe tu contraseña actual y la que quieres usar a partir de ahora.");
        var volver = cut.Find(".acceso-alterno a");
        volver.GetAttribute("href").Should().Be("/");
        volver.GetAttribute("data-enhance-nav").Should().Be("false", "sale de AccesoLayout a MainLayout");
    }

    [Fact]
    public void La_verificacion_en_dos_pasos_tiene_titulo_y_salida_sin_estar_bloqueada()
    {
        Services.AddSingleton<SignInManager<ApplicationUser>>(new SignInManagerCon2faPendiente(new UsuariosContador(_almacen, PoliticaDeLaApp())));

        var cut = Render<LoginCon2fa>();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Verificación en dos pasos");
        cut.Find(".acceso-codigo #codigo").GetAttribute("autocomplete").Should().Be("one-time-code");
        cut.FindAll("button[type=submit]").Should().ContainSingle("Ayudas.IniciarSesionAsync pulsa el único envío tras rellenar #codigo");
        var salidas = cut.FindAll(".acceso-olvido a").Select(a => a.GetAttribute("href")).ToList();
        salidas.Should().Contain("/cuenta/iniciar-sesion");
        // P0-8 (FS-01): sin el móvil, la salida es un código de recuperación.
        salidas.Should().Contain(h => h!.Contains("/cuenta/verificar-2fa?") && h.Contains("modo=recuperacion"));
    }

    /// <summary>
    /// La página es SSR estática: un botón con @onclick no tiene circuito que lo
    /// ejecute. El reenvío tiene que ser un envío de formulario que lleve el
    /// correo, o no hace nada fuera de bUnit (aquí sí se ejecutaría y daría verde).
    /// </summary>
    [Fact]
    public async Task Recuperar_contrasena_reenvia_con_un_formulario_y_no_con_un_clic_sin_circuito()
    {
        var cut = Render<OlvideContrasena>();
        cut.Find("h2.acceso-titulo").TextContent.Should().Be("¿Olvidaste tu contraseña?");

        await cut.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "nadie@consultora.es" });
        await cut.Find("form").SubmitAsync();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Revisa tu correo");
        var reenvio = cut.Find("button.acceso-enlace-boton");
        reenvio.TextContent.Should().Be("vuelve a enviarlo");
        reenvio.GetAttribute("type").Should().Be("submit");
        reenvio.HasAttribute("blazor:onclick").Should().BeFalse("un @onclick no se ejecuta en una página estática");
        var formulario = reenvio.Closest("form");
        formulario.Should().NotBeNull();
        formulario!.QuerySelector("input[type=hidden][value='nadie@consultora.es']")
            .Should().NotBeNull("el segundo envío tiene que llevar el correo del primero");
    }

    [Fact]
    public async Task Recuperar_contrasena_envio_fallido_muestra_la_misma_respuesta_generica()
    {
        _almacen.Usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es" };
        var correo = new EmailServiceConfigurable(Result.Fallo(Error.Crear("Email.ErrorRed", "No pudimos enviar el correo.")));
        Services.AddSingleton<IEmailService>(correo);

        var cut = Render<OlvideContrasena>();
        await cut.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "marta.ruiz@consultora.es" });
        await cut.Find("form").SubmitAsync();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Revisa tu correo");
        var recuperacion = Services.GetRequiredService<CaeManager.Web.Services.RecuperacionContrasena>();
        await recuperacion.StartAsync(CancellationToken.None);
        try
        {
            await correo.Intento.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cut.Find("h2.acceso-titulo").TextContent.Should().Be("Revisa tu correo");
            cut.FindAll(".acceso-alerta").Should().BeEmpty();
        }
        finally
        {
            await recuperacion.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Fija la no-enumeración para el camino de éxito: cuenta real con envío
    /// correcto acaba en la MISMA pantalla que
    /// <see cref="Recuperar_contrasena_reenvia_con_un_formulario_y_no_con_un_clic_sin_circuito"/>
    /// usa para una cuenta inexistente («Revisa tu correo» en ambas). El fallo
    /// de envío conserva también esa misma respuesta genérica.
    /// </summary>
    [Fact]
    public async Task Recuperar_contrasena_cuenta_existente_y_envio_correcto_dice_revisa_tu_correo_igual_que_sin_cuenta()
    {
        _almacen.Usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es" };
        Services.AddSingleton<IEmailService>(new EmailServiceConfigurable(Result.Exito()));

        var cut = Render<OlvideContrasena>();
        await cut.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "marta.ruiz@consultora.es" });
        await cut.Find("form").SubmitAsync();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Revisa tu correo");
    }

    /// <summary>
    /// DECISIÓN D: <c>DebeCambiarContrasena=false</c> se fija ANTES de
    /// <c>ResetPasswordAsync</c>, sobre la misma instancia — así Identity la
    /// persiste en la MISMA actualización que la contraseña, sin un
    /// <c>UpdateAsync</c> posterior separado. Si esa única actualización
    /// falla (aquí, vía <see cref="AlmacenFalso.ResultadoUpdate"/>), la
    /// operación entera falla: no hay ya un escenario donde "la contraseña
    /// cambió pero la bandera no se persistió" — ese estado parcial es
    /// justo lo que la consolidación elimina. La pantalla tiene que enseñar
    /// el motivo de Identity y no anunciar el proceso como terminado (ni
    /// cerrar sesión).
    /// </summary>
    [Fact]
    public async Task Restablecer_contrasena_si_falla_persistir_el_usuario_no_dice_correcto()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es", DebeCambiarContrasena = true };
        _almacen.Usuario = usuario;
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");

        _almacen.ResultadoUpdate = IdentityResult.Failed(new IdentityError { Code = "FalloDePrueba", Description = "No se pudo guardar el usuario." });

        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("form").SubmitAsync();

        cut.FindAll("h2.acceso-titulo").Should().NotContain(h => h.TextContent == "Contraseña actualizada");
        cut.Find(".acceso-alerta").TextContent.Should().Be("No se pudo guardar el usuario.");
        _sesiones.CerradasTodas.Should().BeEmpty("sin credencial cambiada no se rota el sello: gastaría el enlace para reintentar");
    }

    /// <summary>
    /// Mismo razonamiento que arriba, en la pantalla de cambio obligatorio ya
    /// autenticado: la bandera se fija antes de <c>ChangePasswordAsync</c>, así
    /// que si la única actualización falla, <c>ChangePasswordAsync</c> falla
    /// entero y no se refresca la sesión ni se navega a "/" como si el cambio
    /// hubiera terminado.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_si_falla_persistir_el_usuario_no_navega_ni_refresca_sesion()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es", DebeCambiarContrasena = true };
        var contrasenaActual = "Abcdefghijk1";
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, contrasenaActual);
        _almacen.ResultadoUpdate = IdentityResult.Failed(new IdentityError { Code = "FalloDePrueba", Description = "No se pudo guardar el usuario." });

        AddAuthorization().SetAuthorized("marta.ruiz@consultora.es")
            .SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));

        var navegacion = Services.GetRequiredService<NavigationManager>();
        var uriDePartida = navegacion.Uri;

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = contrasenaActual });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();

        cut.Find(".acceso-alerta").TextContent.Should().Be("No se pudo guardar el usuario.");
        navegacion.Uri.Should().Be(uriDePartida, "un UpdateAsync fallido no puede terminar en NavigateTo(\"/\") como si el cambio hubiera terminado");
    }

    [Fact]
    public async Task Cambiar_contrasena_cuenta_fallos_y_respeta_el_bloqueo_temporal()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.es", DebeCambiarContrasena = true, LockoutEnabled = true };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghi1");
        AddAuthorization().SetAuthorized(usuario.Email).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "incorrecta" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();
        usuario.AccessFailedCount.Should().Be(1);
        usuario.DebeCambiarContrasena.Should().BeTrue();
        var mensaje = cut.Find(".acceso-alerta").TextContent;
        usuario.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(5);
        await cut.Find("form").SubmitAsync();
        usuario.AccessFailedCount.Should().Be(1);
        cut.Find(".acceso-alerta").TextContent.Should().Be(mensaje);
        usuario.LockoutEnd = DateTimeOffset.UtcNow.AddSeconds(-1);
        await cut.Find("form").SubmitAsync();
        usuario.AccessFailedCount.Should().Be(2);
    }

    [Fact]
    public async Task Cambiar_contrasena_con_la_cuenta_bloqueada_no_cambia_aunque_la_actual_sea_correcta_y_al_acertar_pone_el_contador_a_cero()
    {
        var usuario = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            Email = "marta@example.es",
            LockoutEnabled = true,
            AccessFailedCount = 2,
            LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        _almacen.Usuario = usuario;
        var hashInicial = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghi1");
        _almacen.HashContrasena = hashInicial;
        AddAuthorization().SetAuthorized(usuario.Email).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghi1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });

        await cut.Find("form").SubmitAsync();

        _almacen.HashContrasena.Should().Be(hashInicial, "con la cuenta bloqueada no se llega a ChangePasswordAsync");
        cut.Find(".acceso-alerta").TextContent.Should().Contain("No se pudo verificar la contraseña actual o la cuenta está bloqueada.");

        usuario.LockoutEnd = DateTimeOffset.UtcNow.AddSeconds(-1);
        await cut.Find("form").SubmitAsync();

        _almacen.HashContrasena.Should().NotBe(hashInicial);
        usuario.AccessFailedCount.Should().Be(0, "acertar la contraseña actual pone el contador a cero, como un login correcto");
    }

    /// <summary>
    /// DECISIÓN D: cerrojo no bloqueante compartido <c>credencial:{userId}</c>,
    /// adquirido ANTES de <c>ResetPasswordAsync</c>. Con el cerrojo ocupado, el
    /// rechazo tiene que pasar ANTES de tocar Identity — cero llamadas, ni un
    /// intento fallido ni uno con éxito. Mismo patrón que
    /// <c>VerificacionDosPasosBloqueoTests.Con_el_cerrojo_ocupado_no_se_llama_a_SignInManager_y_se_avisa_al_usuario</c>.
    /// </summary>
    [Fact]
    public async Task Restablecer_contrasena_con_el_cerrojo_ocupado_no_llama_a_ResetPasswordAsync()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es", DebeCambiarContrasena = true };
        _almacen.Usuario = usuario;
        var usuariosContador = new UsuariosContador(_almacen, PoliticaDeLaApp());
        var token = await usuariosContador.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(token));

        var cerrojo = new CerrojoQueRechazaFalso();
        Services.AddSingleton<UserManager<ApplicationUser>>(usuariosContador);
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");

        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("form").SubmitAsync();

        usuariosContador.LlamadasReset.Should().Be(0, "el rechazo del cerrojo pasa ANTES de tocar Identity");
        cut.Find(".acceso-alerta").TextContent.Should().Be(
            "Ya hay una operación sobre esta cuenta en curso. Espera un momento e inténtalo de nuevo.");
        usuario.DebeCambiarContrasena.Should().BeTrue(
            "con el cerrojo ocupado no se ejecuta el delegado: ni siquiera se toca la bandera en memoria");
        _sesiones.DemasCerradas.Should().BeEmpty("la revocación previa va dentro del cerrojo");
        cerrojo.ClaveRecibida.Should().Be($"credencial:{usuario.Id}",
            "la clave compartida con CambiarContrasena — y explícitamente NO con verificar-2fa:{userId}");
    }

    /// <summary>Mismo cerrojo compartido <c>credencial:{userId}</c>, en la pantalla de cambio ya autenticado.</summary>
    [Fact]
    public async Task Cambiar_contrasena_con_el_cerrojo_ocupado_no_llama_a_ChangePasswordAsync()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es", DebeCambiarContrasena = true };
        var contrasenaActual = "Abcdefghijk1";
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, contrasenaActual);
        var usuariosContador = new UsuariosContador(_almacen, PoliticaDeLaApp());
        var cerrojo = new CerrojoQueRechazaFalso();
        Services.AddSingleton<UserManager<ApplicationUser>>(usuariosContador);
        Services.AddSingleton<IEleccionLiderService>(cerrojo);

        AddAuthorization().SetAuthorized("marta.ruiz@consultora.es")
            .SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));

        var navegacion = Services.GetRequiredService<NavigationManager>();
        var uriDePartida = navegacion.Uri;

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = contrasenaActual });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvuts2Zzz" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvuts2Zzz" });
        await cut.Find("form").SubmitAsync();

        usuariosContador.LlamadasCambio.Should().Be(0, "el rechazo del cerrojo pasa ANTES de tocar Identity");
        cut.Find(".acceso-alerta").TextContent.Should().Be(
            "Ya hay una operación sobre esta cuenta en curso. Espera un momento e inténtalo de nuevo.");
        navegacion.Uri.Should().Be(uriDePartida, "sin ejecutar el delegado no hay ni refresco de sesión ni navegación");
        cerrojo.ClaveRecibida.Should().Be($"credencial:{usuario.Id}",
            "la clave compartida con RestablecerContrasena — y explícitamente NO con verificar-2fa:{userId}");
        usuario.DebeCambiarContrasena.Should().BeTrue(
            "con el cerrojo ocupado no se ejecuta el delegado: ni siquiera se toca la bandera en memoria");
    }

    private static readonly Dictionary<string, string> ClavePorCodigo = new()
    {
        ["PasswordTooShort"] = "longitud",
        ["PasswordRequiresUpper"] = "mayuscula",
        ["PasswordRequiresLower"] = "minuscula",
        ["PasswordRequiresDigit"] = "numero",
        ["PasswordRequiresNonAlphanumeric"] = "simbolo",
        ["PasswordRequiresUniqueChars"] = "distintos",
    };

    /// <summary>
    /// El formulario pedía MinLength(8) y la política de Identity exige 12: una
    /// contraseña de 9 pasaba la validación del formulario y llegaba a Identity. Ahora
    /// se comprueba con la misma política (IdentityOptions), antes de tocar Identity.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_rechaza_antes_de_Identity_lo_que_la_politica_no_admite()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta.ruiz@consultora.es", DebeCambiarContrasena = true };
        var contrasenaActual = "Abcdefghijk1";
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, contrasenaActual);

        AddAuthorization().SetAuthorized("marta.ruiz@consultora.es")
            .SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = contrasenaActual });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvuts2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvuts2" });
        await cut.Find("form").SubmitAsync();

        cut.Find(".acceso-alerta").TextContent.Should().Be("La contraseña nueva no cumple los requisitos: al menos 12 caracteres.");
        usuario.DebeCambiarContrasena.Should().BeTrue("no se ha tocado la cuenta");
    }

    [Fact]
    public void Cambiar_contrasena_ofrece_cerrar_sesion_como_salida()
    {
        Services.AddScoped<Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider, AntiforgeryDePrueba>();
        AddAuthorization().SetAuthorized("marta.ruiz@consultora.es");

        var cut = Render<CambiarContrasena>();

        var salida = cut.FindAll("form").Single(f => f.GetAttribute("action") == "/cuenta/cerrar-sesion");
        salida.GetAttribute("method").Should().Be("post");
        salida.QuerySelector("button")!.TextContent.Trim().Should().Be("Cerrar sesión");
    }

    private sealed class AntiforgeryDePrueba : Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider
    {
        public override Microsoft.AspNetCore.Components.Forms.AntiforgeryRequestToken? GetAntiforgeryToken() =>
            new("token-de-prueba", "__RequestVerificationToken");
    }

    /// <summary>La de InfrastructureServiceCollectionExtensions: 12 caracteres, sin símbolo.</summary>
    private static IdentityOptions PoliticaDeLaApp()
    {
        var opciones = new IdentityOptions();
        opciones.Password.RequiredLength = 12;
        opciones.Password.RequireNonAlphanumeric = false;
        return opciones;
    }

    [Fact]
    public async Task Recuperacion_responde_sin_buscar_la_cuenta_ni_esperar_el_correo()
    {
        var correo = new CorreoRegistrado();
        Services.AddSingleton<IEmailService>(correo);
        var conCuenta = Render<OlvideContrasena>();
        _almacen.Usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "ana@example.test" };
        await conCuenta.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "ana@example.test" });
        await conCuenta.Find("form").SubmitAsync();

        var sinCuenta = Render<OlvideContrasena>();
        await sinCuenta.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "nadie@example.test" });
        await sinCuenta.Find("form").SubmitAsync();

        sinCuenta.Find("h2.acceso-titulo").TextContent.Should().Be(conCuenta.Find("h2.acceso-titulo").TextContent);
        sinCuenta.Find(".acceso-explica").TextContent.Should().Be(conCuenta.Find(".acceso-explica").TextContent);
        _almacen.BusquedasCorreo.Should().Be(0);
        correo.Cuerpos.Should().BeEmpty();
    }

    [Fact]
    public async Task Recuperacion_rechaza_un_correo_mas_largo_que_una_direccion_sin_normalizarlo_ni_encolarlo()
    {
        var correo = new CorreoRegistrado();
        Services.AddSingleton<IEmailService>(correo);
        var cut = Render<OlvideContrasena>();
        var largo = new string('a', 300) + "@example.test";
        await cut.Find("#email").ChangeAsync(new ChangeEventArgs { Value = largo });
        await cut.Find("form").SubmitAsync();

        cut.Markup.Should().Contain("Introduce un correo válido.");
        cut.FindAll("h2.acceso-titulo").Should().NotContain(h => h.TextContent == "Revisa tu correo");

        var recuperacion = Services.GetRequiredService<CaeManager.Web.Services.RecuperacionContrasena>();
        recuperacion.Solicitar("BARRERA@EXAMPLE.TEST", new Uri("https://cuentas.example/"));
        await recuperacion.StartAsync(CancellationToken.None);
        try
        {
            await _almacen.Barrera.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _almacen.BusquedasCorreo.Should().Be(1, "solo la solicitud de control llegó a la cola");
            correo.Cuerpos.Should().BeEmpty();
        }
        finally
        {
            await recuperacion.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Recuperacion_limita_tres_por_hora_y_correo_normalizado_con_respuesta_identica()
    {
        Services.AddSingleton<NavigationManager>(new NavegacionRecuperacionManipulada());
        var reloj = new RelojRecuperacion();
        var correo = new CorreoRegistrado();
        Services.AddSingleton<TimeProvider>(reloj);
        Services.AddSingleton<IEmailService>(correo);
        _almacen.Usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "ana@example.test" };
        string? respuesta = null;
        foreach (var email in new[] { "ana@example.test", "ANA@example.test", "ana@EXAMPLE.test", "ana@example.test" })
        {
            var ultimo = Render<OlvideContrasena>();
            await ultimo.Find("#email").ChangeAsync(new ChangeEventArgs { Value = email });
            await ultimo.Find("form").SubmitAsync();
            var visible = ultimo.Find("h2.acceso-titulo").TextContent + ultimo.Find(".acceso-explica").TextContent;
            respuesta ??= visible;
            visible.Should().Be(respuesta);
        }

        var recuperacion = Services.GetRequiredService<CaeManager.Web.Services.RecuperacionContrasena>();
        recuperacion.Solicitar("BARRERA@EXAMPLE.TEST", new Uri("https://cuentas.example/"));
        await recuperacion.StartAsync(CancellationToken.None);
        try
        {
            await _almacen.Barrera.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _almacen.BusquedasCorreo.Should().Be(4);
            await correo.EsperarAsync(3);
            correo.Cuerpos.Should().HaveCount(3).And.OnlyContain(c => c.Contains("https://cuentas.example/cuenta/restablecer-contrasena?"));
            reloj.Ahora += TimeSpan.FromHours(1);
            recuperacion.Solicitar("ANA@EXAMPLE.TEST", new Uri("https://cuentas.example/"));
            await correo.EsperarAsync(1);
            correo.Cuerpos.Should().HaveCount(4);
        }
        finally
        {
            await recuperacion.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Recuperacion_sin_url_publica_fuera_de_development_no_busca_ni_envia()
    {
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces(null));
        var correo = new CorreoRegistrado();
        Services.AddSingleton<IEmailService>(correo);
        _almacen.Usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "ana@example.test" };
        var cut = Render<OlvideContrasena>();
        await cut.Find("#email").ChangeAsync(new ChangeEventArgs { Value = "ana@example.test" });
        await cut.Find("form").SubmitAsync();
        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Revisa tu correo");
        var recuperacion = Services.GetRequiredService<CaeManager.Web.Services.RecuperacionContrasena>();
        recuperacion.Solicitar("BARRERA@EXAMPLE.TEST", new Uri("https://cuentas.example/"));
        await recuperacion.StartAsync(CancellationToken.None);
        try
        {
            await _almacen.Barrera.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _almacen.BusquedasCorreo.Should().Be(1);
            correo.Cuerpos.Should().BeEmpty();
        }
        finally
        {
            await recuperacion.StopAsync(CancellationToken.None);
        }
    }

    private sealed class NavegacionRecuperacionManipulada : NavigationManager
    {
        public NavegacionRecuperacionManipulada() => Initialize("https://host-manipulado.example/", "https://host-manipulado.example/");
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new NotSupportedException();
    }
    private sealed class RelojRecuperacion : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 10, 23, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class CorreoRegistrado : IEmailService
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Cuerpos { get; } = new();
        private readonly System.Threading.Channels.Channel<bool> _envios = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        public async Task EsperarAsync(int cantidad)
        {
            for (var i = 0; i < cantidad; i++)
                await _envios.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            Cuerpos.Enqueue(cuerpoHtml);
            _envios.Writer.TryWrite(true);
            return Task.FromResult(Result.Exito());
        }
    }

    /// <summary>
    /// Registra un <see cref="DataProtectorTokenProvider{TUser}"/> real (con un
    /// <see cref="EphemeralDataProtectionProvider"/> en memoria, sin persistencia)
    /// bajo el nombre por defecto — necesario para que Generate/Reset/Verify
    /// PasswordResetToken hagan el viaje de ida y vuelta de verdad en los tests
    /// que ejercitan <c>RestablecerContrasena.GuardarAsync</c>, en vez de lanzar
    /// «no hay proveedor de tokens 'Default' registrado».
    /// </summary>
    private static UserManager<ApplicationUser> CrearUsuarios(IUserStore<ApplicationUser> almacen, IdentityOptions opciones)
    {
        var usuarios = new UserManager<ApplicationUser>(
            almacen, Opciones.Create(opciones), new PasswordHasher<ApplicationUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);
        usuarios.RegisterTokenProvider(TokenOptions.DefaultProvider,
            new DataProtectorTokenProvider<ApplicationUser>(
                new EphemeralDataProtectionProvider(),
                Opciones.Create(new DataProtectionTokenProviderOptions()),
                NullLogger<DataProtectorTokenProvider<ApplicationUser>>.Instance));
        return usuarios;
    }

    /// <summary>
    /// Un <see cref="HttpContext"/> con <see cref="IAuthenticationService"/> falso
    /// (sin operación) en <c>RequestServices</c> — sin él, <c>SignOutAsync</c> y
    /// <c>RefreshSignInAsync</c> lanzan «HttpContext must not be null» o «Unable to
    /// find the required services» en cuanto una página los llama de verdad, en
    /// vez de en el momento en que el defecto que se prueba debería hacerlos
    /// fallar.
    /// </summary>
    private static IHttpContextAccessor CrearHttpContextAccessor() => new HttpContextAccessor
    {
        HttpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(new AutenticacionSinOperacion())
                .BuildServiceProvider(),
        },
    };

    /// <summary>
    /// V3.3.3 en el cambio voluntario: ChangePasswordAsync rota el sello (las demás sesiones
    /// dejan de validar), las demás sesiones se revocan, esta se conserva, y RefreshSignInAsync
    /// reemite su cookie con el sello nuevo.
    /// La contraseña actual tiene 10 caracteres: las anteriores a la política de 12 siguen valiendo.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_rota_el_sello_revoca_las_demas_y_reemite_la_sesion_actual()
    {
        var sid = Guid.NewGuid();
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghi1");
        var selloAnterior = await _usuarios.GetSecurityStampAsync(usuario);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()),
             new Claim("AspNet.Identity.SecurityStamp", selloAnterior!)], "test"));
        var autenticacion = new AutenticacionCapturada(principal);
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(
            new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()),
            new Claim(SignInManagerCuentaDesactivada.ClaimSid, sid.ToString("N")));
        var signIn = Services.GetRequiredService<SignInManager<ApplicationUser>>();
        signIn.Context.RequestServices = new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghi1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("form").SubmitAsync();

        var selloNuevo = await _usuarios.GetSecurityStampAsync(usuario);
        selloNuevo.Should().NotBe(selloAnterior);
        (await signIn.ValidateSecurityStampAsync(principal)).Should().BeNull();
        autenticacion.Emitido.Should().NotBeNull();
        autenticacion.Emitido!.FindFirstValue("AspNet.Identity.SecurityStamp").Should().Be(selloNuevo);
        _sesiones.DemasCerradas.Should().Equal([(usuario.Id, (Guid?)sid), (usuario.Id, (Guid?)sid)], "se conserva solo la sesi\u00f3n de quien cambia su contrase\u00f1a");
        _sesiones.CerradasTodas.Should().BeEmpty();
    }

    /// <summary>
    /// Fallo en cerrado, como <see cref="CierreSesionEnServidor"/>: sin revocar las demás sesiones
    /// no se reemite la cookie ni se sigue como si hubiera ido bien.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_si_no_se_revocan_las_demas_falla_y_no_reemite_la_sesion()
    {
        _sesiones.Lanza = true;
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        var autenticacion = new AutenticacionCapturada(null);
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        var enviar = () => cut.Find("form").SubmitAsync();

        await enviar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo simulado");
        autenticacion.Emitido.Should().BeNull();
        _sesiones.DemasCerradas.Should().ContainSingle("es la revocación previa la que falla");
        (await _usuarios.CheckPasswordAsync(usuario, "Abcdefghijk1")).Should().BeTrue("si la previa falla, la contraseña no cambia");
    }

    /// <summary>
    /// Si la revocación posterior falla, el cambio ya está hecho y el contador de fallos ya está a cero:
    /// no se reemite la cookie.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_si_falla_la_revocacion_posterior_el_contador_ya_esta_a_cero_y_no_reemite()
    {
        _sesiones.LanzaEnDemasNumero = 2;
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test", AccessFailedCount = 3 };
        _almacen.Usuario = usuario;
        var hashAnterior = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hashAnterior;
        var autenticacion = new AutenticacionCapturada(null);
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        var enviar = () => cut.Find("form").SubmitAsync();

        await enviar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo simulado");
        usuario.AccessFailedCount.Should().Be(0);
        _almacen.HashContrasena.Should().NotBe(hashAnterior);
        _sesiones.DemasCerradas.Should().HaveCount(2);
        autenticacion.Emitido.Should().BeNull();
    }

    /// <summary>
    /// Una contraseña nueva que un validador rechaza, aunque pase las reglas anunciadas, no cierra
    /// ninguna sesión, y la persona ve el motivo del validador.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_rechazada_por_la_politica_no_revoca_ninguna_sesion()
    {
        _usuarios.PasswordValidators.Add(new ValidadorQueRechaza());
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        var hashAnterior = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hashAnterior;
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();

        _sesiones.DemasCerradas.Should().BeEmpty();
        _almacen.HashContrasena.Should().Be(hashAnterior);
        cut.Find(".acceso-alerta").TextContent.Should().Be("Rechazada por el validador.");
    }

    /// <summary>
    /// Dentro del cerrojo de credencial, para que un restablecimiento de la misma cuenta no se cruce;
    /// una vez antes de cambiar la contraseña y otra después, conservando la sesión de quien la cambia.
    /// </summary>
    [Fact]
    public async Task Cambiar_contrasena_revoca_las_demas_dentro_del_cerrojo_antes_y_despues_del_cambio()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        var hashAnterior = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        _almacen.HashContrasena = hashAnterior;
        var cerrojo = new CerrojoQueAnotaSiEstaDentro();
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        var enElCerrojo = new List<bool>();
        var hashAlRevocar = new List<string>();
        _sesiones.AlCerrarLasDemas = () =>
        {
            enElCerrojo.Add(cerrojo.Dentro);
            hashAlRevocar.Add(_almacen.HashContrasena!);
        };
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(new AutenticacionCapturada(null)).BuildServiceProvider();

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();

        enElCerrojo.Should().Equal([true, true], "fuera del cerrojo un restablecimiento podría cruzarse");
        hashAlRevocar.Should().HaveCount(2);
        hashAlRevocar[0].Should().Be(hashAnterior, "si la primera revocación falla, la credencial no ha cambiado");
        hashAlRevocar[1].Should().NotBe(hashAnterior, "la segunda se lleva lo abierto con la contraseña antigua");
    }

    private const string MensajeOperacionEnCurso = "Ya hay una operación sobre esta cuenta en curso. Espera un momento e inténtalo de nuevo.";

    /// <summary>
    /// Un restablecimiento termina mientras la petición espera el cerrojo: la copia de la página conserva
    /// el hash antiguo, así que compararla con ella aceptaría la contraseña antigua y revocaría sesiones
    /// abiertas después del restablecimiento. Lo mismo con una escritura ajena a la credencial, con la que
    /// <c>ChangePasswordAsync</c> fallaría ya revocadas las sesiones. Con la contraseña errónea, tampoco
    /// cuenta un fallo contra una verificación que no se ha hecho.
    /// </summary>
    [Theory]
    [InlineData("sello-rotado", "concurrencia", "Abcdefghijk1")]
    [InlineData("sello", "concurrencia-nueva", "Abcdefghijk1")]
    [InlineData("sello-rotado", "concurrencia-nueva", "Incorrecta1234")]
    public async Task Cambiar_contrasena_si_la_cuenta_cambio_antes_del_cerrojo_no_verifica_ni_revoca_ni_cuenta_el_fallo(
        string selloEnLaBase, string concurrenciaEnLaBase, string contrasenaActual)
    {
        var leida = CuentaLeidaAntesDelCerrojo();
        var enLaBase = new ApplicationUser
        {
            Id = leida.Id,
            Email = leida.Email,
            SecurityStamp = selloEnLaBase,
            ConcurrencyStamp = concurrenciaEnLaBase,
        };

        var (cut, hash, almacenDeLaPagina) = await EnviarCambioConCuentaTrasElCerrojoAsync(leida, enLaBase, contrasenaActual);

        _sesiones.DemasCerradas.Should().BeEmpty("la cuenta cambió: esta petición no revoca nada");
        leida.AccessFailedCount.Should().Be(0, "no se ha verificado la contraseña actual");
        almacenDeLaPagina.HashContrasena.Should().Be(hash);
        leida.DebeCambiarContrasena.Should().BeTrue();
        cut.Find(".acceso-alerta").TextContent.Should().Be(MensajeOperacionEnCurso);
    }

    [Fact]
    public async Task Cambiar_contrasena_si_la_cuenta_ya_no_existe_tras_el_cerrojo_no_revoca_nada()
    {
        var (cut, _, _) = await EnviarCambioConCuentaTrasElCerrojoAsync(CuentaLeidaAntesDelCerrojo(), null, "Abcdefghijk1");

        _sesiones.DemasCerradas.Should().BeEmpty();
        cut.Find(".acceso-alerta").TextContent.Should().Be(MensajeOperacionEnCurso);
    }

    /// <summary>Una relectura es otra instancia: lo que cuenta son los sellos, no que sea el mismo objeto.</summary>
    [Fact]
    public async Task Cambiar_contrasena_con_la_cuenta_igual_en_la_base_sigue_adelante()
    {
        var leida = CuentaLeidaAntesDelCerrojo();
        var enLaBase = new ApplicationUser
        {
            Id = leida.Id,
            Email = leida.Email,
            SecurityStamp = leida.SecurityStamp,
            ConcurrencyStamp = leida.ConcurrencyStamp,
        };

        var (_, hash, almacenDeLaPagina) = await EnviarCambioConCuentaTrasElCerrojoAsync(leida, enLaBase, "Abcdefghijk1");

        _sesiones.DemasCerradas.Should().HaveCount(2);
        almacenDeLaPagina.HashContrasena.Should().NotBe(hash);
    }

    private static ApplicationUser CuentaLeidaAntesDelCerrojo() => new()
    {
        Id = Guid.NewGuid(),
        Email = "marta@example.test",
        SecurityStamp = "sello",
        ConcurrencyStamp = "concurrencia",
        DebeCambiarContrasena = true,
        LockoutEnabled = true,
    };

    /// <summary>
    /// Cada ámbito de servicios tiene su almacén con la cuenta que había al abrirse, como el contexto de EF
    /// con su entidad rastreada: la página conserva <paramref name="leida"/> aunque la base ya tenga
    /// <paramref name="enLaBase"/>, y solo un ámbito propio ve lo nuevo.
    /// </summary>
    private async Task<(IRenderedComponent<CambiarContrasena> Pagina, string Hash, AlmacenFalso AlmacenDeLaPagina)> EnviarCambioConCuentaTrasElCerrojoAsync(
        ApplicationUser leida, ApplicationUser? enLaBase, string contrasenaActual)
    {
        var hash = new PasswordHasher<ApplicationUser>().HashPassword(leida, "Abcdefghijk1");
        var cuentaActual = leida;
        AlmacenFalso? almacenDeLaPagina = null;
        Services.AddScoped<UserManager<ApplicationUser>>(_ =>
        {
            var almacen = new AlmacenFalso { Usuario = cuentaActual, HashContrasena = hash };
            almacenDeLaPagina ??= almacen;
            return CrearUsuarios(almacen, PoliticaDeLaApp());
        });
        Services.AddSingleton<IEleccionLiderService>(new CerrojoQueAnotaSiEstaDentro { AntesDeConceder = () => cuentaActual = enLaBase });
        _almacen.Usuario = leida;
        AddAuthorization().SetAuthorized(leida.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, leida.Id.ToString()));
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(new AutenticacionCapturada(null)).BuildServiceProvider();

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = contrasenaActual });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();
        return (cut, hash, almacenDeLaPagina!);
    }

    /// <summary>Con la contraseña actual incorrecta no cambia nada: ninguna sesión se revoca.</summary>
    [Fact]
    public async Task Cambiar_contrasena_rechazado_no_revoca_ninguna_sesion()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(usuario, "Abcdefghijk1");
        AddAuthorization().SetAuthorized(usuario.Email!).SetClaims(new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()));

        var cut = Render<CambiarContrasena>();
        await cut.Find("#password-actual").ChangeAsync(new ChangeEventArgs { Value = "Incorrecta123" });
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Zyxwvutsrqp2" });
        await cut.Find("form").SubmitAsync();

        _sesiones.DemasCerradas.Should().BeEmpty();
    }

    /// <summary>
    /// V3.3.3 en el restablecimiento por enlace: ResetPasswordAsync rota el sello (las
    /// sesiones abiertas en otros navegadores dejan de validar), todas las sesiones de la
    /// cuenta se revocan y la página cierra además la del navegador donde se usó el enlace,
    /// sin reemitir ninguna cookie.
    /// </summary>
    [Fact]
    public async Task Restablecer_rota_el_sello_y_cierra_la_sesion_del_navegador_sin_reemitirla()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        var selloAnterior = await _usuarios.GetSecurityStampAsync(usuario);
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()),
             new Claim("AspNet.Identity.SecurityStamp", selloAnterior!)], "test"));
        var autenticacion = new AutenticacionCapturada(principal);
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");

        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("form").SubmitAsync();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Contrase\u00f1a actualizada");
        (await _usuarios.GetSecurityStampAsync(usuario)).Should().NotBe(selloAnterior);
        (await Services.GetRequiredService<SignInManager<ApplicationUser>>().ValidateSecurityStampAsync(principal))
            .Should().BeNull("la sesi\u00f3n con el sello anterior cae en la siguiente revalidaci\u00f3n");
        autenticacion.Emitido.Should().BeNull("el enlace no abre ni conserva sesi\u00f3n");
        autenticacion.Cierres.Should().BeGreaterThan(0, "la p\u00e1gina cierra la sesi\u00f3n del navegador");
        _sesiones.CerradasTodas.Should().Equal([usuario.Id], "sin revocar, una cookie robada se refresca dentro del intervalo de revalidaci\u00f3n");
    }

    /// <summary>
    /// Las filas de sesión se revocan dentro del cerrojo y antes de cambiar la credencial: sin sesión
    /// conservada, con la contraseña y el sello aún intactos, porque el token del enlace depende del sello.
    /// Después, la segunda pasada se lleva lo abierto con la contraseña antigua entre medias.
    /// </summary>
    [Fact]
    public async Task Restablecer_revoca_dentro_del_cerrojo_antes_de_cambiar_la_credencial_y_otra_vez_despues()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = "hash-anterior";
        var cerrojo = new CerrojoQueAnotaSiEstaDentro();
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        var enElCerrojo = false;
        var hashAlRevocar = "";
        var cerradasTodasAlRevocar = -1;
        _sesiones.AlCerrarLasDemas = () =>
        {
            enElCerrojo = cerrojo.Dentro;
            hashAlRevocar = _almacen.HashContrasena!;
            cerradasTodasAlRevocar = _sesiones.CerradasTodas.Count;
        };
        // Como la implementación real, que rota el sello: revocar con este método antes de cambiar la
        // credencial gastaría el enlace y la contraseña ya no cambiaría.
        var rotaEnElCerrojo = false;
        _sesiones.AlCerrarTodas = () =>
        {
            rotaEnElCerrojo = cerrojo.Dentro;
            _usuarios.UpdateSecurityStampAsync(usuario).GetAwaiter().GetResult();
        };
        await PrepararEnlaceDeRestablecerAsync(usuario, new AutenticacionCapturada(null));

        await EnviarRestablecerAsync("Abcdefghijk1");

        _almacen.HashContrasena.Should().NotBe("hash-anterior", "el token sigue valiendo tras la revocación previa");
        enElCerrojo.Should().BeTrue("fuera del cerrojo se cruzaría con otra operación de credencial");
        rotaEnElCerrojo.Should().BeTrue("fuera del cerrojo, rotar el sello se cruzaría con un cambio de contraseña concurrente");
        hashAlRevocar.Should().Be("hash-anterior", "si la revocación falla, la credencial no ha cambiado");
        cerradasTodasAlRevocar.Should().Be(0, "la revocación con rotación de sello va después");
        _sesiones.DemasCerradas.Should().Equal([(usuario.Id, (Guid?)null)], "el enlace no conserva ninguna sesión");
        _sesiones.CerradasTodas.Should().Equal([usuario.Id], "la segunda pasada, para lo abierto en la ventana intermedia");
    }

    /// <summary>
    /// Otra petición gasta el enlace entre la prevalidación y el cerrojo, y esta tiene la cuenta leída
    /// con el sello antiguo: dentro del cerrojo se relee, el token ya no vale, no se revoca nada y la
    /// persona ve el enlace inválido.
    /// </summary>
    [Fact]
    public async Task Restablecer_con_el_enlace_gastado_entre_la_prevalidacion_y_el_cerrojo_no_revoca_nada()
    {
        var leidaAntes = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test", SecurityStamp = "sello-antiguo" };
        _almacen.SelloEnLaEntidad = true;
        _almacen.Usuario = leidaAntes;
        _almacen.HashContrasena = "hash-de-la-otra-peticion";
        var cerrojo = new CerrojoQueAnotaSiEstaDentro
        {
            AntesDeConceder = () => _almacen.Usuario = new ApplicationUser { Id = leidaAntes.Id, Email = leidaAntes.Email, SecurityStamp = "sello-rotado" },
        };
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        var autenticacion = new AutenticacionCapturada(null);
        await PrepararEnlaceDeRestablecerAsync(leidaAntes, autenticacion);

        var cut = await EnviarRestablecerAsync("Abcdefghijk1");

        cerrojo.Entradas.Should().Be(1, "la prevalidación dio el enlace por bueno");
        _sesiones.DemasCerradas.Should().BeEmpty("con el enlace gastado no se revoca nada");
        _sesiones.CerradasTodas.Should().BeEmpty();
        _almacen.HashContrasena.Should().Be("hash-de-la-otra-peticion");
        cut.Markup.Should().NotContain("Contraseña actualizada");
        cut.FindAll("#password-nueva").Should().BeEmpty("el enlace inválido no vuelve a ofrecer el formulario");
    }

    /// <summary>
    /// La contraseña se cambia sobre la cuenta releída, no sobre la leída antes del cerrojo: lo que se
    /// guarda sale de la instancia que está al día.
    /// </summary>
    [Fact]
    public async Task Restablecer_cambia_la_contrasena_sobre_la_cuenta_releida()
    {
        var leidaAntes = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test", SecurityStamp = "sello", DebeCambiarContrasena = true };
        var releida = new ApplicationUser { Id = leidaAntes.Id, Email = leidaAntes.Email, SecurityStamp = "sello", DebeCambiarContrasena = true };
        _almacen.SelloEnLaEntidad = true;
        _almacen.Usuario = leidaAntes;
        var cerrojo = new CerrojoQueAnotaSiEstaDentro { AntesDeConceder = () => _almacen.Usuario = releida };
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        await PrepararEnlaceDeRestablecerAsync(leidaAntes, new AutenticacionCapturada(null));

        var cut = await EnviarRestablecerAsync("Abcdefghijk1");

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Contraseña actualizada");
        releida.DebeCambiarContrasena.Should().BeFalse();
        releida.SecurityStamp.Should().NotBe("sello", "ResetPasswordAsync rota el sello de la instancia que recibe");
        leidaAntes.SecurityStamp.Should().Be("sello");
    }

    /// <summary>
    /// Si la revocación previa falla, no ha cambiado nada: ni la contraseña, ni el sello, ni la marca de
    /// cambio obligatorio, y el mismo enlace sigue valiendo para reintentar.
    /// </summary>
    [Fact]
    public async Task Restablecer_si_falla_la_revocacion_previa_no_cambia_la_credencial_y_el_enlace_sigue_valiendo()
    {
        _sesiones.Lanza = true;
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test", DebeCambiarContrasena = true };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = "hash-anterior";
        var selloAnterior = await _usuarios.GetSecurityStampAsync(usuario);
        var autenticacion = new AutenticacionCapturada(null);
        await PrepararEnlaceDeRestablecerAsync(usuario, autenticacion);

        var enviar = () => EnviarRestablecerAsync("Abcdefghijk1");

        await enviar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo simulado");
        _almacen.HashContrasena.Should().Be("hash-anterior");
        (await _usuarios.GetSecurityStampAsync(usuario)).Should().Be(selloAnterior);
        usuario.DebeCambiarContrasena.Should().BeTrue();
        _sesiones.CerradasTodas.Should().BeEmpty();
        autenticacion.Cierres.Should().Be(0);

        _sesiones.Lanza = false;
        var cut = await EnviarRestablecerAsync("Abcdefghijk1");

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Contraseña actualizada", "el enlace no se ha gastado");
        _almacen.HashContrasena.Should().NotBe("hash-anterior");
    }

    /// <summary>
    /// Una contraseña que la política rechaza no cierra ninguna sesión ni entra en el cerrojo: el enlace
    /// sigue valiendo y la persona ve el mismo motivo que daría <c>ResetPasswordAsync</c>.
    /// </summary>
    [Fact]
    public async Task Restablecer_con_contrasena_rechazada_por_la_politica_no_cierra_sesiones()
    {
        _usuarios.PasswordValidators.Add(new PasswordValidator<ApplicationUser>());
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        _almacen.HashContrasena = "hash-anterior";
        var cerrojo = new CerrojoQueAnotaSiEstaDentro();
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        var token = await PrepararEnlaceDeRestablecerAsync(usuario, new AutenticacionCapturada(null));

        var cut = await EnviarRestablecerAsync("corta");

        _sesiones.DemasCerradas.Should().BeEmpty();
        _sesiones.CerradasTodas.Should().BeEmpty();
        cerrojo.Entradas.Should().Be(0, "una contraseña rechazada no ocupa el cerrojo");
        _almacen.HashContrasena.Should().Be("hash-anterior");
        cut.Find(".acceso-alerta").TextContent.Should().Contain("Passwords must be at least 12 characters");
        (await _usuarios.VerifyUserTokenAsync(usuario, _usuarios.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token)).Should().BeTrue();
    }

    private async Task<string> PrepararEnlaceDeRestablecerAsync(ApplicationUser usuario, AutenticacionCapturada autenticacion)
    {
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();
        return token;
    }

    private async Task<IRenderedComponent<RestablecerContrasena>> EnviarRestablecerAsync(string contrasena)
    {
        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = contrasena });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = contrasena });
        await cut.Find("form").SubmitAsync();
        return cut;
    }

    /// <summary>
    /// Fallo en cerrado, como <see cref="CierreSesionEnServidor"/>: la página no dice «actualizada» si la
    /// segunda pasada falla. La contraseña ya cambió y este enlace no vuelve a servir, pero las sesiones
    /// anteriores al cambio ya están revocadas por la pasada previa.
    /// </summary>
    [Fact]
    public async Task Restablecer_si_falla_la_revocacion_posterior_no_lo_da_por_hecho()
    {
        _sesiones.LanzaCerrarTodas = true;
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        var token = await _usuarios.GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/cuenta/restablecer-contrasena?userId={usuario.Id}&code={codigo}");
        var autenticacion = new AutenticacionCapturada(null);
        Services.GetRequiredService<SignInManager<ApplicationUser>>().Context.RequestServices =
            new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();

        var cut = Render<RestablecerContrasena>();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        var enviar = () => cut.Find("form").SubmitAsync();

        await enviar.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo simulado");
        cut.Markup.Should().NotContain("Contrase\u00f1a actualizada");
        autenticacion.Cierres.Should().Be(0);
        _sesiones.DemasCerradas.Should().ContainSingle("la pasada previa ya había corrido");
    }

    /// <summary>Un enlace rechazado no cambia la credencial: no revoca las sesiones de nadie.</summary>
    [Fact]
    public async Task Restablecer_si_el_enlace_se_invalida_tras_abrir_el_formulario_no_revoca_sesiones()
    {
        var usuario = new ApplicationUser { Id = Guid.NewGuid(), Email = "marta@example.test" };
        _almacen.Usuario = usuario;
        var cerrojo = new CerrojoQueAnotaSiEstaDentro();
        Services.AddSingleton<IEleccionLiderService>(cerrojo);
        await PrepararEnlaceDeRestablecerAsync(usuario, new AutenticacionCapturada(null));

        var cut = Render<RestablecerContrasena>();
        (await _usuarios.UpdateSecurityStampAsync(usuario)).Succeeded.Should().BeTrue();
        await cut.Find("#password-nueva").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("#password-confirmar").ChangeAsync(new ChangeEventArgs { Value = "Abcdefghijk1" });
        await cut.Find("form").SubmitAsync();

        cut.Find("h2.acceso-titulo").TextContent.Should().Be("Enlace no válido");
        cerrojo.Entradas.Should().Be(0);
        _sesiones.CerradasTodas.Should().BeEmpty();
        _sesiones.DemasCerradas.Should().BeEmpty("la revocación previa exige el token ya prevalidado");
    }

    /// <summary>
    /// «No he sido yo» invalida la contraseña y revoca las sesiones, no solo rota el sello; después salen
    /// la señal de incidente, el enlace de contraseña nueva y el aviso al Administrador.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_revoca_las_sesiones_y_da_senal_correo_y_aviso()
    {
        var escena = new EscenaNoHeSidoYo(this);

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.Protegida);
        _sesiones.CerradasTodas.Should().Equal([escena.Usuario.Id]);
        escena.Senales.NoReconocidos.Should().Equal([(escena.Usuario.Id, escena.Usuario.TenantId, true)]);
        var correoPersona = escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == escena.Usuario.Email).Subject;
        correoPersona.Asunto.Should().StartWith("Tu cuenta está protegida");
        correoPersona.Cuerpo.Should().Contain("/cuenta/restablecer-contrasena").And.Contain("Hemos cerrado todas tus sesiones");
        escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == EscenaNoHeSidoYo.CorreoAdministrador)
            .Which.Cuerpo.Should().Contain("Se han cerrado sus sesiones");
        var aviso = escena.Contexto.Guardadas.Should().ContainSingle().Subject;
        aviso.UsuarioDestinatarioId.Should().Be(EscenaNoHeSidoYo.Administrador);
        aviso.Titulo.Should().Be("Cuenta protegida por «no he sido yo»");
        escena.Registro.Errores.Should().BeEmpty();
    }

    /// <summary>
    /// La contraseña anterior deja de valer, pero la cuenta sigue activada: conserva un hash, que es lo que
    /// la distingue de una pendiente de activación. El enlace del correo crea la contraseña nueva.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_invalida_la_contrasena_conserva_la_cuenta_activada_y_el_enlace_crea_la_nueva()
    {
        var escena = new EscenaNoHeSidoYo(this);
        var hashAnterior = _almacen.HashContrasena;
        (await _usuarios.CheckPasswordAsync(escena.Usuario, "Abcdefghijk1")).Should().BeTrue("control: la contraseña valía antes");

        (await escena.ConfirmarAsync()).Should().Be(ResultadoNoHeSidoYo.Protegida);

        var guardada = await RecargarAsync();
        guardada.PasswordHash.Should().NotBeNullOrEmpty("sin hash figuraría como pendiente de activación").And.NotBe(hashAnterior);
        guardada.SecurityStamp.Should().NotBe("sello-inicial", "el sello rota con la contraseña");
        (await _usuarios.CheckPasswordAsync(guardada, "Abcdefghijk1")).Should().BeFalse();

        var restablecida = await _usuarios.ResetPasswordAsync(guardada, escena.TokenDelEnlaceDelCorreo(), "Lmnopqrstuv2");

        restablecida.Succeeded.Should().BeTrue("el enlace del correo sigue sirviendo");
        (await _usuarios.CheckPasswordAsync(await RecargarAsync(), "Lmnopqrstuv2")).Should().BeTrue();

        // Otra instancia con lo que se guardó, como la leería otra petición: la del comando no prueba el guardado.
        async Task<ApplicationUser> RecargarAsync()
        {
            _almacen.Usuario = _almacen.UltimaGuardada;
            var cuenta = await _usuarios.FindByIdAsync(escena.Usuario.Id.ToString());
            cuenta.Should().NotBeNull().And.NotBeSameAs(escena.Usuario);
            return cuenta!;
        }
    }

    /// <summary>Si la contraseña no se puede sustituir, no se sigue: ni sesiones, ni señal, ni correos.</summary>
    [Fact]
    public async Task No_he_sido_yo_si_no_se_guarda_la_contrasena_sustituida_no_sigue()
    {
        var escena = new EscenaNoHeSidoYo(this);
        var hashAnterior = _almacen.HashContrasena;
        _almacen.ResultadoUpdate = IdentityResult.Failed(new IdentityError { Description = "fallo simulado al guardar" });

        (await escena.ConfirmarAsync()).Should().Be(ResultadoNoHeSidoYo.EnlaceNoValido);

        _almacen.HashContrasena.Should().Be(hashAnterior);
        _sesiones.CerradasTodas.Should().BeEmpty();
        escena.Senales.NoReconocidos.Should().BeEmpty();
        escena.Correos.Enviados.Should().BeEmpty();
        escena.Registro.Errores.Should().ContainSingle().Which.Should().Contain("no se pudo invalidar la contraseña");
    }

    /// <summary>A una cuenta que solo entra con Microsoft no se le crea ninguna contraseña local.</summary>
    [Fact]
    public async Task No_he_sido_yo_no_crea_contrasena_en_una_cuenta_que_solo_entra_con_Microsoft()
    {
        var escena = new EscenaNoHeSidoYo(this, conContrasena: false);

        (await escena.ConfirmarAsync()).Should().Be(ResultadoNoHeSidoYo.ProtegidaCuentaMicrosoft);

        escena.Usuario.PasswordHash.Should().BeNull();
        _almacen.HashContrasena.Should().BeNull();
    }

    /// <summary>
    /// La contraseña ya no vale y el enlace ya no sirve cuando falla la revocación: la señal de seguridad,
    /// el enlace y el aviso salen igualmente, el fallo queda como error y nadie lee que las sesiones
    /// estén cerradas.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_si_no_se_revocan_las_sesiones_da_senal_correo_y_aviso_sin_decir_que_estan_cerradas()
    {
        _sesiones.Lanza = true;
        var escena = new EscenaNoHeSidoYo(this);

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        _sesiones.CerradasTodas.Should().Equal([escena.Usuario.Id]);
        escena.Registro.Errores.Should().ContainSingle().Which.Should().Contain("sin poder cerrar las sesiones");
        escena.Senales.NoReconocidos.Should().Equal([(escena.Usuario.Id, escena.Usuario.TenantId, true)]);
        var correoPersona = escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == escena.Usuario.Email).Subject;
        correoPersona.Asunto.Should().NotContain("protegida");
        correoPersona.Cuerpo.Should().Contain("/cuenta/restablecer-contrasena")
            .And.Contain("no hemos podido cerrar").And.NotContain("Hemos cerrado");
        escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == EscenaNoHeSidoYo.CorreoAdministrador)
            .Which.Cuerpo.Should().Contain("No se han podido cerrar sus sesiones");
        var aviso = escena.Contexto.Guardadas.Should().ContainSingle().Subject;
        aviso.UsuarioDestinatarioId.Should().Be(EscenaNoHeSidoYo.Administrador);
        aviso.Titulo.Should().NotContain("protegida");
    }

    /// <summary>
    /// Con el registro real: la rotación del sello falla al guardar, y eso deja en la entidad un sello
    /// que la base no tiene y en el contexto el cambio pendiente. El enlace tiene que firmarse con el
    /// sello guardado y el aviso no puede repetir la escritura fallida.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_si_falla_la_rotacion_del_sello_el_enlace_vale_y_el_aviso_se_guarda()
    {
        var escena = new EscenaNoHeSidoYo(this, conRegistroReal: true);
        _almacen.ComoEf = escena.Contexto;
        _almacen.GuardadosCorrectos = 1;

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        escena.Registro.Errores.Should().ContainSingle().Which.Should().Contain("sin poder cerrar las sesiones");
        escena.Senales.NoReconocidos.Should().ContainSingle();
        (await escena.ElEnlaceDelCorreoEsValidoAsync()).Should().BeTrue("el token tiene que firmarse con el sello guardado");
        escena.Contexto.Guardadas.Should().ContainSingle()
            .Which.UsuarioDestinatarioId.Should().Be(EscenaNoHeSidoYo.Administrador);
    }

    /// <summary>Ni releer la cuenta puede perder la señal, el correo ni el aviso.</summary>
    [Fact]
    public async Task No_he_sido_yo_si_tampoco_se_puede_releer_la_cuenta_da_senal_correo_y_aviso()
    {
        _sesiones.Lanza = true;
        var escena = new EscenaNoHeSidoYo(this);
        _almacen.BusquedasCorrectas = 1;

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        escena.Registro.Errores.Should().HaveCount(2);
        escena.Senales.NoReconocidos.Should().ContainSingle();
        escena.Correos.Enviados.Should().Contain(c => c.Destinatario == escena.Usuario.Email);
        escena.Contexto.Guardadas.Should().ContainSingle();
    }

    /// <summary>
    /// El enlace de contraseña nueva lleva un token de restablecimiento: su base es
    /// <c>Smtp:UrlBasePublica</c>, no el Host de la petición, que controla quien la envía
    /// (OWASP ASVS 4.0.3 V2.5, V5.1.5).
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_con_un_Host_forjado_manda_el_enlace_a_la_url_publica_configurada()
    {
        var escena = new EscenaNoHeSidoYo(this);

        await escena.ConfirmarAsync();

        var cuerpo = escena.Correos.Enviados.Single(c => c.Destinatario == escena.Usuario.Email).Cuerpo;
        cuerpo.Should().Contain("https://cuentas.example/cuenta/restablecer-contrasena?userId=")
            .And.NotContain(EscenaNoHeSidoYo.HostForjado);
        escena.Correos.Enviados.Should().NotContain(c => c.Cuerpo.Contains(EscenaNoHeSidoYo.HostForjado));
    }

    /// <summary>
    /// Fuera de Development, sin URL pública válida no hay enlace: nunca se recurre al Host de la
    /// petición. La persona queda protegida, sin correo, y el fallo se registra.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("http://cuentas.example/")]
    public async Task No_he_sido_yo_sin_url_publica_valida_fuera_de_Development_no_usa_el_Host_de_la_peticion(string? url)
    {
        var escena = new EscenaNoHeSidoYo(this, urlBasePublica: url);

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.ProtegidaSinCorreo);
        escena.Correos.Enviados.Should().NotContain(c => c.Destinatario == escena.Usuario.Email);
        escena.Correos.Enviados.Should().NotContain(c => c.Cuerpo.Contains(EscenaNoHeSidoYo.HostForjado));
        escena.Registro.Errores.Should().Contain(e => e.Contains("Smtp:UrlBasePublica"));
    }

    /// <summary>
    /// El aviso de inicio de sesión inusual lleva el token de «No he sido yo»: su enlace sale de
    /// <c>Smtp:UrlBasePublica</c> aunque la petición del inicio de sesión llegue con un Host forjado
    /// (OWASP ASVS 4.0.3 V2.5, V5.1.5).
    /// </summary>
    [Fact]
    public async Task El_aviso_de_inicio_inusual_con_un_Host_forjado_enlaza_a_la_url_publica_configurada()
    {
        var escena = new EscenaNoHeSidoYo(this);

        await escena.AvisarInicioInusualAsync();

        escena.Registro.Errores.Should().BeEmpty();
        var aviso = escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == escena.Usuario.Email).Subject;
        aviso.Cuerpo.Should().Contain("https://cuentas.example/cuenta/no-he-sido-yo?userId=")
            .And.NotContain(EscenaNoHeSidoYo.HostForjado);
        escena.Correos.Enviados.Should().NotContain(c => c.Cuerpo.Contains(EscenaNoHeSidoYo.HostForjado));
    }

    /// <summary>Fuera de Development, sin URL pública válida el aviso a la persona no sale: nunca con el Host de la petición.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("http://cuentas.example/")]
    public async Task El_aviso_de_inicio_inusual_sin_url_publica_valida_fuera_de_Development_no_usa_el_Host_de_la_peticion(string? url)
    {
        var escena = new EscenaNoHeSidoYo(this, urlBasePublica: url);

        await escena.AvisarInicioInusualAsync();

        escena.Correos.Enviados.Should().NotContain(c => c.Destinatario == escena.Usuario.Email);
        escena.Correos.Enviados.Should().NotContain(c => c.Cuerpo.Contains(EscenaNoHeSidoYo.HostForjado));
        escena.Registro.Errores.Should().Contain(e => e.Contains("Smtp:UrlBasePublica"));
    }

    /// <summary>
    /// Solo en Development y solo sin base configurada se usa la base de la petición (enlaces
    /// locales); con base configurada, también en Development manda la configurada.
    /// </summary>
    [Theory]
    [InlineData(null, "https://" + EscenaNoHeSidoYo.HostForjado + "/cuenta/no-he-sido-yo?userId=")]
    [InlineData("http://localhost:5186/", "http://localhost:5186/cuenta/no-he-sido-yo?userId=")]
    public async Task En_Development_el_aviso_usa_la_base_de_la_peticion_solo_sin_base_configurada(string? url, string enlaceEsperado)
    {
        var escena = new EscenaNoHeSidoYo(this, urlBasePublica: url, entorno: "Development");

        await escena.AvisarInicioInusualAsync();

        escena.Correos.Enviados.Single(c => c.Destinatario == escena.Usuario.Email).Cuerpo.Should().Contain(enlaceEsperado);
    }

    /// <summary>Una cuenta solo de Microsoft no recibe enlace, pero tampoco lee que esté protegida.</summary>
    [Fact]
    public async Task No_he_sido_yo_sin_revocar_en_una_cuenta_solo_Microsoft_da_senal_y_aviso_sin_enlace()
    {
        _sesiones.Lanza = true;
        var escena = new EscenaNoHeSidoYo(this, conContrasena: false);

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        escena.Senales.NoReconocidos.Should().Equal([(escena.Usuario.Id, escena.Usuario.TenantId, false)]);
        escena.Correos.Enviados.Should().NotContain(c => c.Destinatario == escena.Usuario.Email);
        escena.Correos.Enviados.Should().ContainSingle(c => c.Destinatario == EscenaNoHeSidoYo.CorreoAdministrador)
            .Which.Cuerpo.Should().Contain("No se han podido cerrar sus sesiones; entra con Microsoft");
        escena.Contexto.Guardadas.Should().ContainSingle();
    }

    /// <summary>Las sesiones sin cerrar pesan más que el correo perdido: la página no dice que estén cerradas.</summary>
    [Fact]
    public async Task No_he_sido_yo_sin_revocar_y_con_el_envio_fallido_no_se_queda_en_protegida_sin_correo()
    {
        _sesiones.Lanza = true;
        var escena = new EscenaNoHeSidoYo(this);
        escena.Correos.FallaPara = escena.Usuario.Email;

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        escena.Senales.NoReconocidos.Should().ContainSingle();
        escena.Contexto.Guardadas.Should().ContainSingle();
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: si el envío del enlace de contraseña nueva devuelve un <see cref="Result"/> fallido cuyo
    /// mensaje cita una dirección, el registro lleva el id de la cuenta y nada del mensaje ni de la dirección.
    /// Recorre el servicio real y captura todas las entradas de cualquier nivel.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_si_el_envio_del_enlace_devuelve_un_fallo_el_registro_no_lleva_su_mensaje_ni_la_direccion()
    {
        const string Fuga = "fuga@ejemplo.test";
        const string MensajeDelError = $"El SMTP rechazó el buzón {Fuga}: 550 usuario desconocido";
        _sesiones.Lanza = true;
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        escena.Correos.FallaPara = escena.Usuario.Email;
        escena.Correos.MensajeDelFallo = MensajeDelError;

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.SesionesSinCerrar);
        registro.Entradas.Should().Contain(
            e => e.Nivel == LogLevel.Warning && e.Contenido.Contains("No se pudo enviar el enlace de contraseña nueva"),
            "el envío fallido deja su aviso");
        registro.DebeEstarLimpioDeDatosPersonales(
            Fuga, Fuga.ToUpperInvariant(), "fuga", MensajeDelError, "El SMTP rechazó", "usuario desconocido",
            escena.Usuario.Email!);
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: si el envío del aviso de inicio de sesión inusual a la persona devuelve un
    /// <see cref="Result"/> fallido cuyo mensaje cita una dirección, el registro lleva el id de la cuenta y nada
    /// del mensaje ni de la dirección. Recorre el servicio real y captura todas las entradas de cualquier nivel.
    /// </summary>
    [Fact]
    public async Task Aviso_de_inicio_inusual_si_el_envio_a_la_persona_devuelve_un_fallo_el_registro_no_lleva_su_mensaje_ni_la_direccion()
    {
        const string Fuga = "fuga@ejemplo.test";
        const string MensajeDelError = $"El SMTP rechazó el buzón {Fuga}: 550 usuario desconocido";
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        escena.Correos.FallaPara = escena.Usuario.Email;
        escena.Correos.MensajeDelFallo = MensajeDelError;

        await escena.AvisarInicioInusualAsync();

        registro.Entradas.Should().ContainSingle(
            e => e.Nivel == LogLevel.Warning && e.Contenido.Contains("aviso de inicio de sesión inusual")
                && e.Contenido.Contains(escena.Usuario.Id.ToString()),
            "el envío fallido deja su aviso con el id de la cuenta");
        registro.DebeEstarLimpioDeDatosPersonales(
            Fuga, Fuga.ToUpperInvariant(), "fuga", MensajeDelError, "El SMTP rechazó", "usuario desconocido",
            escena.Usuario.Email!, "marta@");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: igual para el aviso de seguridad al Administrador del Tenant: un <see cref="Result"/>
    /// fallido con una dirección en el mensaje no llega al registro, que lleva solo el id del Administrador.
    /// </summary>
    [Fact]
    public async Task Aviso_al_Administrador_si_el_envio_devuelve_un_fallo_el_registro_no_lleva_su_mensaje_ni_la_direccion()
    {
        const string Fuga = "fuga@ejemplo.test";
        const string MensajeDelError = $"El SMTP rechazó el buzón {Fuga}: 550 usuario desconocido";
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        escena.Correos.FallaPara = EscenaNoHeSidoYo.CorreoAdministrador;
        escena.Correos.MensajeDelFallo = MensajeDelError;

        await escena.AvisarInicioInusualAsync();

        registro.Entradas.Should().ContainSingle(
            e => e.Nivel == LogLevel.Warning && e.Contenido.Contains("aviso de seguridad al Administrador")
                && e.Contenido.Contains(EscenaNoHeSidoYo.Administrador.ToString()),
            "el envío fallido deja su aviso con el id del Administrador");
        registro.DebeEstarLimpioDeDatosPersonales(
            Fuga, Fuga.ToUpperInvariant(), "fuga", MensajeDelError, "El SMTP rechazó", "usuario desconocido",
            EscenaNoHeSidoYo.CorreoAdministrador, "administrador@", escena.Usuario.Email!, "marta@");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: si el servicio de correo lanza al avisar al Administrador durante el registro de un
    /// inicio de sesión inusual, la excepción llega al <c>catch</c> exterior de <c>RegistrarAsync</c>: el registro
    /// lleva el id de la cuenta y el tipo de la excepción, ni la dirección ni la excepción entera.
    /// </summary>
    [Fact]
    public async Task Aviso_de_inicio_inusual_si_el_servicio_de_correo_lanza_el_registro_no_lleva_direcciones_ni_la_excepcion()
    {
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        escena.Correos.LanzaPara = EscenaNoHeSidoYo.CorreoAdministrador;

        await escena.AvisarInicioInusualAsync();

        registro.Entradas.Should().ContainSingle(
            e => e.Nivel == LogLevel.Error && e.Contenido.Contains("No se pudo registrar el inicio de sesión")
                && e.Contenido.Contains(escena.Usuario.Id.ToString()) && e.Contenido.Contains(nameof(InvalidOperationException)),
            "el fallo deja su entrada con el id de la cuenta y el tipo de la excepción");
        registro.DebeEstarLimpioDeDatosPersonales(
            EscenaNoHeSidoYo.CorreoAdministrador, "administrador@", escena.Usuario.Email!, "marta@", "550 el buzón", "no existe");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: si el aviso al Administrador lanza (el servicio de correo cita su dirección en el
    /// mensaje), el registro lleva el id de la cuenta y el tipo de la excepción, ni la dirección de nadie ni la
    /// excepción entera. La persona que pulsó «no he sido yo» queda protegida igualmente.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_si_falla_el_aviso_al_Administrador_el_registro_no_lleva_direcciones_ni_la_excepcion()
    {
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        escena.Correos.LanzaPara = EscenaNoHeSidoYo.CorreoAdministrador;

        var resultado = await escena.ConfirmarAsync();

        resultado.Should().Be(ResultadoNoHeSidoYo.Protegida);
        registro.Entradas.Should().Contain(e => e.Contenido.Contains("avisar al Administrador"));
        registro.DebeEstarLimpioDeDatosPersonales(
            EscenaNoHeSidoYo.CorreoAdministrador, "administrador@", escena.Usuario.Email!, "marta@", "550 el buzón", "no existe");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: el resto de la ruta «no he sido yo» (cerrar las sesiones y releer la cuenta tras el
    /// fallo) tampoco escribe la excepción entera: una excepción de datos o de Identity sobre la cuenta puede
    /// citar su correo.
    /// </summary>
    [Fact]
    public async Task No_he_sido_yo_si_fallan_el_cierre_de_sesiones_y_la_relectura_el_registro_no_lleva_la_excepcion()
    {
        _sesiones.Lanza = true;
        var registro = new RegistroQueCapturaTodo<VigilanciaInicioSesionService>();
        var escena = new EscenaNoHeSidoYo(this, registroCompleto: registro);
        _almacen.BusquedasCorrectas = 1;

        await escena.ConfirmarAsync();

        registro.Entradas.Should().Contain(e => e.Contenido.Contains("sin poder cerrar las sesiones"));
        registro.Entradas.Should().Contain(e => e.Contenido.Contains("releer la cuenta"));
        registro.DebeEstarLimpioDeDatosPersonales(
            escena.Usuario.Email!, "marta@", EscenaNoHeSidoYo.CorreoAdministrador, "fallo simulado");
    }

    /// <summary>
    /// Devolver 0 se leería como «no tenía sesiones» y quien llama diría que están cerradas. Revocar una
    /// sola no cambia: dice que no había una viva.
    /// </summary>
    [Fact]
    public async Task Cerrar_las_sesiones_de_una_cuenta_que_no_se_ve_lanza_en_vez_de_devolver_cero()
    {
        var registro = new RegistroSesionesUsuario(null!, _usuarios, null!, NullLogger<RegistroSesionesUsuario>.Instance);
        var cuenta = Guid.NewGuid();

        await FluentActions.Awaiting(() => registro.CerrarTodasAsync(cuenta)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => registro.CerrarLasDemasAsync(cuenta, null)).Should().ThrowAsync<InvalidOperationException>();
        (await registro.RevocarAsync(cuenta, Guid.NewGuid())).Should().BeFalse();
    }

    /// <summary>
    /// El servicio real de «No he sido yo», sin servidor de base de datos: la lectura de Administradores
    /// la responde un interceptor con uno solo, y lo que se iba a guardar se queda en
    /// <see cref="ContextoSinServidor.Guardadas"/>. Quién es Administrador lo mide la integración
    /// (<c>FronteraCuentaFirmadaTests</c>).
    /// </summary>
    private sealed class EscenaNoHeSidoYo
    {
        public static readonly Guid Administrador = Guid.NewGuid();
        public const string CorreoAdministrador = "administrador@example.test";

        private readonly VigilanciaInicioSesionService _vigilancia;
        private readonly UserManager<ApplicationUser> _usuarios;

        /// <summary>Host que fuerza quien envía la petición; ningún enlace debe llevarlo.</summary>
        public const string HostForjado = "atacante.example.test";

        public EscenaNoHeSidoYo(AccesoCuentaEscenaTests pruebas, bool conContrasena = true, bool conRegistroReal = false,
            string? urlBasePublica = "https://cuentas.example/", string entorno = "Production",
            ILogger<VigilanciaInicioSesionService>? registroCompleto = null)
        {
            _usuarios = pruebas._usuarios;
            Usuario = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                TenantId = Guid.NewGuid(),
                Email = "marta@example.test",
                EmailConfirmed = true,
                SecurityStamp = "sello-inicial",
            };
            pruebas._almacen.Usuario = Usuario;
            if (conContrasena)
                pruebas._almacen.HashContrasena = new PasswordHasher<ApplicationUser>().HashPassword(Usuario, "Abcdefghijk1");
            pruebas._usuarios.RegisterTokenProvider(ProveedorTokenNoHeSidoYo.Nombre, new TokenSiempreValido());

            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql("Host=localhost;Database=sin-servidor;Username=x;Password=x")
                .AddInterceptors(new ConexionSinServidor(), new LecturaDeAdministrador())
                .Options;
            Contexto = new ContextoSinServidor(opciones);

            IRegistroSesionesUsuario sesiones = conRegistroReal
                ? new RegistroSesionesUsuario(Contexto, pruebas._usuarios, null!, NullLogger<RegistroSesionesUsuario>.Instance)
                : pruebas._sesiones;
            var ambitos = new ServiceCollection()
                .AddSingleton(pruebas._usuarios)
                .AddSingleton(sesiones)
                .AddSingleton<IEmailService>(Correos)
                .AddSingleton<CaeManagerDbContext>(Contexto)
                .BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();

            var peticion = new DefaultHttpContext();
            peticion.Request.Scheme = "https";
            peticion.Request.Host = new HostString(HostForjado);
            _vigilancia = new VigilanciaInicioSesionService(
                new HttpContextAccessor { HttpContext = peticion }, ambitos, null!, null!, new ActorSinResolver(),
                Options.Create(new OpcionesInicioSesionSeguro()), registroCompleto ?? Registro, Senales,
                Options.Create(new SmtpEmailOptions { UrlBasePublica = urlBasePublica }),
                new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = entorno });
        }

        public ApplicationUser Usuario { get; }
        public ContextoSinServidor Contexto { get; }
        public SenalesCapturadas Senales { get; } = new();
        public CorreosCapturados Correos { get; } = new();
        public RegistroCapturado Registro { get; } = new();

        /// <summary>
        /// Inicio de sesión correcto con una señal ya conocida (país nuevo): sin origen capturado ni
        /// historial, basta para que <c>RegistrarAsync</c> lo dé por sospechoso y avise a la persona.
        /// </summary>
        public Task AvisarInicioInusualAsync() =>
            _vigilancia.RegistrarAsync(Usuario.Id, Usuario.TenantId, MetodoInicioSesion.Contrasena,
                ResultadoInicioSesion.Correcto, SenalesInicioSesion.PaisNuevo);

        public Task<ResultadoNoHeSidoYo> ConfirmarAsync() =>
            _vigilancia.ConfirmarNoHeSidoYoAsync(Usuario.Id.ToString(), WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("token")));

        /// <summary>El token de restablecimiento que lleva el enlace del correo a la persona.</summary>
        public string TokenDelEnlaceDelCorreo()
        {
            var cuerpo = Correos.Enviados.Single(c => c.Destinatario == Usuario.Email).Cuerpo;
            var codigo = cuerpo[(cuerpo.IndexOf("code=", StringComparison.Ordinal) + "code=".Length)..];
            codigo = codigo[..codigo.IndexOf('"')];
            return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(codigo));
        }

        /// <summary>Contra lo guardado, como cuando la persona abra el enlace en otra petición.</summary>
        public async Task<bool> ElEnlaceDelCorreoEsValidoAsync()
        {
            var token = TokenDelEnlaceDelCorreo();
            Contexto.ChangeTracker.Clear();
            var guardada = await _usuarios.FindByIdAsync(Usuario.Id.ToString());
            return await _usuarios.VerifyUserTokenAsync(guardada!, _usuarios.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);
        }
    }

    private sealed class ConexionSinServidor : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class LecturaDeAdministrador : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // El historial de inicios de sesión (RegistrarAsync) llega vacío: primer inicio conocido.
            if (command.CommandText.Contains("HuellaDispositivo", StringComparison.Ordinal))
                return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));

            var filas = new DataTable();
            filas.Columns.Add("Id", typeof(Guid));
            filas.Columns.Add("Email", typeof(string));
            filas.Columns.Add("LockoutEnd", typeof(DateTimeOffset));
            filas.Rows.Add(EscenaNoHeSidoYo.Administrador, EscenaNoHeSidoYo.CorreoAdministrador, DBNull.Value);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(filas.CreateDataReader()));
        }
    }

    private sealed class ContextoSinServidor(DbContextOptions<CaeManagerDbContext> opciones)
        : CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantEfectivoDePrueba(null))
    {
        public List<NotificacionUsuario> Guardadas { get; } = [];

        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            if (ChangeTracker.Entries<ApplicationUser>().Any(e => e.State == EntityState.Modified))
                throw new DbUpdateException("La escritura de la cuenta que ya falló se repite y vuelve a fallar.");
            Guardadas.AddRange(ChangeTracker.Entries<NotificacionUsuario>().Select(e => e.Entity));
            return Task.FromResult(Guardadas.Count);
        }
    }

    private sealed class ActorSinResolver : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => throw new NotSupportedException();
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
    }

    private sealed class SenalesCapturadas : ISenalesIncidenteSeguridad
    {
        public List<(Guid UsuarioId, Guid TenantId, bool TeniaContrasena)> NoReconocidos { get; } = [];

        public Task InicioSesionNoReconocidoAsync(Guid usuarioId, Guid tenantPropietarioId, bool teniaContrasena, CancellationToken ct = default)
        {
            NoReconocidos.Add((usuarioId, tenantPropietarioId, teniaContrasena));
            return Task.CompletedTask;
        }

        public Task ExportacionAsync(Guid actorRealUsuarioId, Guid? tenantId, int filas, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DocumentoSensibleAbiertoAsync(Guid actorRealUsuarioId, Guid? tenantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AccesoAOtroTenantRechazadoAsync(Guid usuarioId, Guid tenantOrigenId, Guid tenantObjetivoId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class CorreosCapturados : IEmailService
    {
        public List<(string Destinatario, string Asunto, string Cuerpo)> Enviados { get; } = [];
        public string? FallaPara { get; set; }

        /// <summary>Mensaje del <see cref="Result"/> fallido de <see cref="FallaPara"/>.</summary>
        public string MensajeDelFallo { get; set; } = "fallo simulado";

        /// <summary>Un servicio que revienta, con la dirección en el mensaje, en vez de devolver un resultado.</summary>
        public string? LanzaPara { get; set; }

        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default)
        {
            if (destinatarioEmail == LanzaPara)
                throw new InvalidOperationException($"550 el buzón {destinatarioEmail} no existe");
            if (destinatarioEmail == FallaPara)
                return Task.FromResult(Result.Fallo(Error.Crear("Correo.Fallo", MensajeDelFallo)));
            Enviados.Add((destinatarioEmail, asunto, cuerpoHtml));
            return Task.FromResult(Result.Exito());
        }
    }

    private sealed class RegistroCapturado : ILogger<VigilanciaInicioSesionService>
    {
        public List<string> Errores { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errores.Add(formatter(state, exception));
        }
    }

    private sealed class TokenSiempreValido : IUserTwoFactorTokenProvider<ApplicationUser>
    {
        public Task<string> GenerateAsync(string purpose, UserManager<ApplicationUser> manager, ApplicationUser user) => Task.FromResult("token");
        public Task<bool> ValidateAsync(string purpose, string token, UserManager<ApplicationUser> manager, ApplicationUser user) => Task.FromResult(true);
        public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<ApplicationUser> manager, ApplicationUser user) => Task.FromResult(false);
    }

    /// <summary>Solo lo que hacen las páginas de contraseña. Cada llamada queda anotada aunque luego lance.</summary>
    private sealed class SesionesCapturadas : IRegistroSesionesUsuario
    {
        public bool Lanza { get; set; }

        /// <summary>Solo la pasada que rota el sello, con la previa correcta.</summary>
        public bool LanzaCerrarTodas { get; set; }

        /// <summary>Solo esa llamada a <see cref="CerrarLasDemasAsync"/>, contando desde 1.</summary>
        public int? LanzaEnDemasNumero { get; set; }

        /// <summary>Para mirar en qué estado está lo demás en el instante de revocar.</summary>
        public Action? AlCerrarLasDemas { get; set; }

        /// <summary>Lo que la implementación real hace además de anotar: rotar el sello.</summary>
        public Action? AlCerrarTodas { get; set; }

        public List<Guid> CerradasTodas { get; } = [];
        public List<(Guid UsuarioId, Guid? SidConservada)> DemasCerradas { get; } = [];

        public Task<int> CerrarTodasAsync(Guid usuarioId, CancellationToken ct = default)
        {
            CerradasTodas.Add(usuarioId);
            AlCerrarTodas?.Invoke();
            return Lanza || LanzaCerrarTodas ? throw new InvalidOperationException("fallo simulado") : Task.FromResult(1);
        }

        public Task<int> CerrarLasDemasAsync(Guid usuarioId, Guid? sidConservada, CancellationToken ct = default)
        {
            DemasCerradas.Add((usuarioId, sidConservada));
            AlCerrarLasDemas?.Invoke();
            return Lanza || LanzaEnDemasNumero == DemasCerradas.Count
                ? throw new InvalidOperationException("fallo simulado")
                : Task.FromResult(1);
        }

        public Task<bool> EstaVigenteAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => Task.FromResult(true);
        public Task RegistrarAsync(Guid usuarioId, Guid tenantPropietarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RevocarAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class AutenticacionCapturada(ClaimsPrincipal? principal) : IAuthenticationService
    {
        public ClaimsPrincipal? Emitido { get; private set; }
        public int Cierres { get; private set; }
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(principal is null ? AuthenticateResult.NoResult() : AuthenticateResult.Success(new AuthenticationTicket(principal, new AuthenticationProperties(), IdentityConstants.ApplicationScheme)));
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) { Emitido = principal; return Task.CompletedTask; }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) { Cierres++; return Task.CompletedTask; }
    }

    private sealed class AutenticacionSinOperacion : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private static SignInManager<ApplicationUser> CrearSignIn(UserManager<ApplicationUser> usuarios) => new(
        usuarios, CrearHttpContextAccessor(),
        new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
        Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
        new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
        new DefaultUserConfirmation<ApplicationUser>());

    private sealed class SignInManagerCon2faPendiente(UserManager<ApplicationUser> usuarios) : SignInManager<ApplicationUser>(
        usuarios, new HttpContextAccessor(),
        new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
        Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
        new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
        new DefaultUserConfirmation<ApplicationUser>())
    {
        public override Task<ApplicationUser?> GetTwoFactorAuthenticationUserAsync() =>
            Task.FromResult<ApplicationUser?>(new ApplicationUser { Id = Guid.NewGuid() });
    }

    private sealed class EmailQueNoDebeUsarse : IEmailService
    {
        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("con una cuenta que no existe no se envía ningún correo");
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

    private sealed class ValidadorQueRechaza : IPasswordValidator<ApplicationUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "DePrueba", Description = "Rechazada por el validador." }));
    }

    private sealed class CerrojoQueAnotaSiEstaDentro : IEleccionLiderService
    {
        public bool Dentro { get; private set; }
        public int Entradas { get; private set; }

        /// <summary>Lo que ocurre entre la prevalidación de la página y que obtenga el cerrojo.</summary>
        public Action? AntesDeConceder { get; init; }

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            Entradas++;
            AntesDeConceder?.Invoke();
            Dentro = true;
            try
            {
                await trabajo(cancellationToken);
            }
            finally
            {
                Dentro = false;
            }
            return true;
        }
    }

    /// <summary>
    /// Cerrojo de prueba que siempre rechaza, como si otra petición ya
    /// estuviera dentro: nunca ejecuta <c>trabajo</c>, así que si la página
    /// llamara a Identity de todos modos sería un error de cableado en la
    /// página, no del cerrojo. Mismo patrón que
    /// <c>VerificacionDosPasosBloqueoTests.CerrojoQueRechazaFalso</c>. Guarda
    /// la <see cref="ClaveRecibida"/> para comprobar que las dos pantallas
    /// usan la MISMA clave compartida <c>credencial:{userId}</c> — hallazgo de
    /// revisión (Codex): sin esto, el test pasa igual aunque cada pantalla
    /// usara un prefijo distinto.
    /// </summary>
    private sealed class CerrojoQueRechazaFalso : IEleccionLiderService
    {
        public string? ClaveRecibida { get; private set; }

        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            ClaveRecibida = clave;
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// <see cref="UserManager{TUser}.ResetPasswordAsync"/> y
    /// <see cref="UserManager{TUser}.ChangePasswordAsync"/> son virtuales;
    /// contar las llamadas reales es la única forma de demostrar que, con el
    /// cerrojo ocupado, la página rechaza ANTES de tocar Identity — no basta
    /// con observar el mensaje de error, que también podría salir de un
    /// camino que sí llamó y descartó el resultado.
    /// </summary>
    private sealed class UsuariosContador : UserManager<ApplicationUser>
    {
        public UsuariosContador(IUserStore<ApplicationUser> almacen, IdentityOptions opciones) : base(
            almacen, Opciones.Create(opciones), new PasswordHasher<ApplicationUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<ApplicationUser>>.Instance)
        {
            RegisterTokenProvider(TokenOptions.DefaultProvider,
                new DataProtectorTokenProvider<ApplicationUser>(
                    new EphemeralDataProtectionProvider(),
                    Opciones.Create(new DataProtectionTokenProviderOptions()),
                    NullLogger<DataProtectorTokenProvider<ApplicationUser>>.Instance));
        }

        public int LlamadasReset { get; private set; }
        public int LlamadasCambio { get; private set; }
        public int LlamadasVerificarToken { get; private set; }

        public override Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user) => Task.FromResult(true);

        public override Task<bool> VerifyUserTokenAsync(ApplicationUser user, string tokenProvider, string purpose, string token)
        {
            LlamadasVerificarToken++;
            return base.VerifyUserTokenAsync(user, tokenProvider, purpose, token);
        }

        public override Task<IdentityResult> ResetPasswordAsync(ApplicationUser user, string token, string newPassword)
        {
            LlamadasReset++;
            return base.ResetPasswordAsync(user, token, newPassword);
        }

        public override Task<IdentityResult> ChangePasswordAsync(ApplicationUser user, string currentPassword, string newPassword)
        {
            LlamadasCambio++;
            return base.ChangePasswordAsync(user, currentPassword, newPassword);
        }
    }

    /// <summary>Devuelve siempre el mismo <see cref="Result"/>, para simular un envío que sí se intenta.</summary>
    private sealed class EmailServiceConfigurable(Result resultado) : IEmailService
    {
        public TaskCompletionSource Intento { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default) =>
            RegistrarIntento();
        private Task<Result> RegistrarIntento()
        {
            Intento.TrySetResult();
            return Task.FromResult(resultado);
        }
    }

    /// <summary>
    /// Lo que las páginas consultan: buscar por id y por correo, contraseña y
    /// security stamp (los necesita Identity para el viaje de ida y vuelta real
    /// de <c>ResetPasswordAsync</c>/<c>ChangePasswordAsync</c>: hashea, rota el
    /// stamp y persiste). También soporta <see cref="UpdateAsync"/> con un
    /// resultado configurable por <see cref="ResultadoUpdate"/>, para probar qué
    /// hace cada página cuando Identity no puede persistir el fin del cambio
    /// obligatorio.
    /// </summary>
    private sealed class AlmacenFalso :
        IUserStore<ApplicationUser>, IUserEmailStore<ApplicationUser>,
        IUserPasswordStore<ApplicationUser>, IUserSecurityStampStore<ApplicationUser>, IUserLockoutStore<ApplicationUser>
    {
        private string? _hashContrasena;
        private string _securityStamp = Guid.NewGuid().ToString();

        public ApplicationUser? Usuario { get; set; }
        public IdentityResult ResultadoUpdate { get; set; } = IdentityResult.Success;
        public Task<DateTimeOffset?> GetLockoutEndDateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.LockoutEnd);
        public Task SetLockoutEndDateAsync(ApplicationUser user, DateTimeOffset? end, CancellationToken ct) { user.LockoutEnd = end; return Task.CompletedTask; }
        public Task<int> IncrementAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(++user.AccessFailedCount);
        public Task ResetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) { user.AccessFailedCount = 0; return Task.CompletedTask; }
        public Task<int> GetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.AccessFailedCount);
        public Task<bool> GetLockoutEnabledAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.LockoutEnabled);
        public Task SetLockoutEnabledAsync(ApplicationUser user, bool enabled, CancellationToken ct) { user.LockoutEnabled = enabled; return Task.CompletedTask; }

        /// <summary>Para sembrar la contraseña inicial directamente en el test, sin pasar por CreateAsync (no soportado).</summary>
        public string? HashContrasena { get => _hashContrasena; set => _hashContrasena = value; }

        /// <summary>
        /// Con contexto, el almacén se comporta como el <c>UserStore</c> de EF: el sello vive en la entidad,
        /// la cuenta rastreada es la que se devuelve y lo guardado solo cambia si el guardado sale bien.
        /// </summary>
        public ContextoSinServidor? ComoEf { get; set; }

        /// <summary>
        /// El sello se lee de la instancia recibida, como en el <c>UserStore</c> de EF, para que una cuenta
        /// leída antes de otra escritura conserve el suyo aunque el almacén ya devuelva otra.
        /// </summary>
        public bool SelloEnLaEntidad { get; set; }

        /// <summary>Guardados que salen bien antes de que el siguiente falle y deje el cambio pendiente.</summary>
        public int? GuardadosCorrectos { get; set; }

        /// <summary>Búsquedas por identificador que salen bien antes de que las siguientes lancen.</summary>
        public int? BusquedasCorrectas { get; set; }

        /// <summary>Copia de la cuenta tal como la dejó el último guardado correcto; <c>null</c> si no hubo ninguno.</summary>
        public ApplicationUser? UltimaGuardada { get; private set; }

        private string? _selloGuardado;

        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct)
        {
            if (BusquedasCorrectas is { } busquedas)
            {
                if (busquedas == 0)
                    throw new InvalidOperationException("fallo simulado al buscar");
                BusquedasCorrectas = busquedas - 1;
            }

            if (Usuario is null || Usuario.Id.ToString() != userId)
                return Task.FromResult<ApplicationUser?>(null);
            if (ComoEf is null)
                return Task.FromResult<ApplicationUser?>(Usuario);

            _selloGuardado ??= Usuario.SecurityStamp;
            var rastreada = ComoEf.ChangeTracker.Entries<ApplicationUser>().SingleOrDefault()?.Entity;
            if (rastreada is not null)
                return Task.FromResult<ApplicationUser?>(rastreada);
            var leida = new ApplicationUser { Id = Usuario.Id, TenantId = Usuario.TenantId, Email = Usuario.Email, SecurityStamp = _selloGuardado };
            ComoEf.Attach(leida);
            return Task.FromResult<ApplicationUser?>(leida);
        }

        private int _busquedasCorreo;
        public int BusquedasCorreo => Volatile.Read(ref _busquedasCorreo);
        public TaskCompletionSource Barrera { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ApplicationUser?> FindByEmailAsync(string normalizedEmail, CancellationToken ct)
        {
            Interlocked.Increment(ref _busquedasCorreo);
            if (normalizedEmail == "BARRERA@EXAMPLE.TEST") Barrera.TrySetResult();
            return Task.FromResult(Usuario is not null && string.Equals(Usuario.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase)
                ? Usuario : null);
        }

        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email);
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email?.ToUpperInvariant());
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct) => Task.CompletedTask;
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>
        /// Identity ya llama a esto por su cuenta, UNA sola vez, dentro de
        /// ResetPasswordAsync/ChangePasswordAsync — DECISIÓN D consolidó ahí
        /// la persistencia de <c>DebeCambiarContrasena</c> (la página la fija
        /// ANTES de llamar, sobre la misma instancia), así que ya no hay una
        /// segunda escritura explícita separada. <see cref="ResultadoUpdate"/>
        /// gobierna esa única llamada. Como en el <c>UserStore</c> de EF, un
        /// guardado correcto persiste también el hash que lleve la entidad.
        /// </summary>
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct)
        {
            if (GuardadosCorrectos is not { } guardados)
            {
                if (ResultadoUpdate.Succeeded)
                {
                    _hashContrasena = user.PasswordHash ?? _hashContrasena;
                    UltimaGuardada = new ApplicationUser
                    {
                        Id = user.Id,
                        TenantId = user.TenantId,
                        Email = user.Email,
                        EmailConfirmed = user.EmailConfirmed,
                        PasswordHash = user.PasswordHash,
                        SecurityStamp = user.SecurityStamp,
                    };
                }
                return Task.FromResult(ResultadoUpdate);
            }

            if (guardados == 0)
            {
                ComoEf!.Entry(user).State = EntityState.Modified;
                return Task.FromResult(IdentityResult.Failed(new IdentityError { Description = "fallo simulado al guardar" }));
            }

            GuardadosCorrectos = guardados - 1;
            _selloGuardado = user.SecurityStamp;
            _hashContrasena = user.PasswordHash ?? _hashContrasena;
            return Task.FromResult(IdentityResult.Success);
        }

        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) => throw new NotSupportedException();
        public Task SetEmailAsync(ApplicationUser user, string? email, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetEmailAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email);
        public Task<bool> GetEmailConfirmedAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(true);
        public Task SetEmailConfirmedAsync(ApplicationUser user, bool confirmed, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetNormalizedEmailAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email?.ToUpperInvariant());
        public Task SetNormalizedEmailAsync(ApplicationUser user, string? normalizedEmail, CancellationToken ct) => Task.CompletedTask;

        public Task SetPasswordHashAsync(ApplicationUser user, string? passwordHash, CancellationToken ct)
        {
            _hashContrasena = passwordHash;
            user.PasswordHash = passwordHash;
            return Task.CompletedTask;
        }

        public Task<string?> GetPasswordHashAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(_hashContrasena);
        public Task<bool> HasPasswordAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(_hashContrasena is not null);

        public Task SetSecurityStampAsync(ApplicationUser user, string stamp, CancellationToken ct)
        {
            _securityStamp = stamp;
            user.SecurityStamp = stamp;
            return Task.CompletedTask;
        }

        public Task<string?> GetSecurityStampAsync(ApplicationUser user, CancellationToken ct) =>
            Task.FromResult<string?>(ComoEf is null && !SelloEnLaEntidad ? _securityStamp : user.SecurityStamp);
    }
}
