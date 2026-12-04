using System.Globalization;
using System.Resources;
using System.Security.Claims;
using Bunit;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Components.Account.Pages;
using CaeManager.Web.Components.Account.Recursos;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las dos escrituras de Identity que ConfigurarAutenticadorDosFactores.razor
/// ignoraba: <c>ResetAuthenticatorKeyAsync</c> al cargar la pantalla y
/// <c>SetTwoFactorEnabledAsync</c> al activar. El almacén falso puede fallar a
/// voluntad en su <c>UpdateAsync</c> —el paso real donde Identity confirma
/// cualquiera de las dos escrituras—, igual que <c>AlmacenFalso</c> en
/// <see cref="AccesoCuentaEscenaTests"/>: aquí hace falta, además, que sepa de
/// clave de autenticador y de segundo factor.
/// </summary>
public partial class ConfigurarAutenticadorDosFactoresEscrituraTests : BunitContext
{
    private static readonly Guid UsuarioId = Guid.NewGuid();

    private readonly AlmacenAutenticadorFalso _almacen = new()
    {
        Usuario = new ApplicationUser { Id = UsuarioId, Email = "marta@arcospa.es", UserName = "marta@arcospa.es", SecurityStamp = SelloVigente },
    };

    private const string SelloVigente = "sello-vigente";

    private readonly GestorUsuariosFallaAVoluntad _gestor;
    private readonly SignInManagerFalso _signIn = new();
    private readonly RegistroCapturado _registro = new();
    private MediatorCodigosRecuperacionFalso _mediador = new();

    public ConfigurarAutenticadorDosFactoresEscrituraTests()
    {
        _gestor = new GestorUsuariosFallaAVoluntad(_almacen);
        _sellos.DeLaCuenta = () => _almacen.Usuario?.SecurityStamp;
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba());
        Services.AddSingleton<UserManager<ApplicationUser>>(_gestor);
        Services.AddSingleton<SignInManager<ApplicationUser>>(_signIn);
        Services.AddSingleton<ILoggerFactory>(new LoggerFactory([_registro]));
        Services.AddLocalization();
        Services.AddSingleton<MediatR.IMediator>(_mediador);
        Services.AddSingleton<AuthenticationStateProvider>(_autenticacion);
        Services.AddSingleton<ISelloSeguridadCuenta>(_sellos);
        Services.AddSingleton<IRegistroSesionesUsuario>(_revocaciones);
        Services.AddSingleton<CaeManager.Infrastructure.Coordinacion.IEleccionLiderService>(_cerrojo);
        Services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
    }

    private readonly CerrojoVerificacionFalso _cerrojo = new();
    private readonly AutenticacionFalsa _autenticacion = new(UsuarioId) { Sello = SelloVigente };
    private readonly SellosFalsos _sellos = new();
    private readonly RevocacionesCapturadas _revocaciones = new();

    private const string ContrasenaCorrecta = "Contrasena-De-Prueba-1";

    [Fact]
    public void Sesion_privilegiada_no_genera_clave_al_cargar()
    {
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(new SeleccionPrivilegiadaDePrueba());
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.ClaveGuardada.Should().BeNull();
        _registro.Mensajes.Should().Contain(m => m.Contains("Sesión Privilegiada"));
    }

    [Fact]
    public async Task Sesion_privilegiada_no_activa_factor_con_clave_existente()
    {
        var seleccion = new SeleccionPrivilegiadaDePrueba { SesionPrivilegiadaIdSeleccionada = null };
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(seleccion);
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);
        seleccion.SesionPrivilegiadaIdSeleccionada = Guid.NewGuid();
        await EnviarCodigoAsync(cut);
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.DosFactoresActivo.Should().BeFalse();
        _signIn.SesionReemitida.Should().BeFalse();
        _revocaciones.DemasCerradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sesion_privilegiada_no_reautentica_ni_genera_clave()
    {
        var seleccion = new SeleccionPrivilegiadaDePrueba { SesionPrivilegiadaIdSeleccionada = null };
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(seleccion);
        SinAutenticacionReciente();
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        seleccion.SesionPrivilegiadaIdSeleccionada = Guid.NewGuid();
        await EnviarContrasenaAsync(cut, ContrasenaCorrecta);
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _almacen.ClaveGuardada.Should().BeNull();
    }

    [Fact]
    public async Task Sesion_privilegiada_no_regenera_codigos()
    {
        var seleccion = new SeleccionPrivilegiadaDePrueba { SesionPrivilegiadaIdSeleccionada = null };
        Services.AddSingleton<CaeManager.Application.Common.IClienteActivoSeleccionado>(seleccion);
        _almacen.DosFactoresActivo = true;
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        seleccion.SesionPrivilegiadaIdSeleccionada = Guid.NewGuid();
        await cut.Find("#codigo-regenerar").ChangeAsync(new ChangeEventArgs { Value = "123456" });
        await cut.Find(".tarjeta-regenerar form").SubmitAsync();
        cut.Find("[role=alert]").TextContent.Should().Contain("Sesión Privilegiada");
        _mediador.CodigoAutenticador.Should().BeNull();
    }

    private void SinAutenticacionReciente(bool conContrasena = true)
    {
        _autenticacion.Reciente = false;
        _almacen.Usuario!.PasswordHash = conContrasena
            ? new PasswordHasher<ApplicationUser>().HashPassword(_almacen.Usuario, ContrasenaCorrecta)
            : null;
    }

    private static async Task EnviarContrasenaAsync(IRenderedComponent<ConfigurarAutenticadorDosFactores> cut, string contrasena)
    {
        await cut.Find("#contrasena-actual").ChangeAsync(new ChangeEventArgs { Value = contrasena });
        await cut.Find("form").SubmitAsync();
    }

    // ASVS 4.0.3 V2.5 / V3.7.1: dar de alta el factor exige una autenticación reciente.

    [Fact]
    public void Sin_autenticacion_reciente_pide_la_contrasena_y_no_genera_ni_ensena_la_clave()
    {
        SinAutenticacionReciente();

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.FindAll("#contrasena-actual").Should().ContainSingle();
        cut.Find("#contrasena-actual").GetAttribute("type").Should().Be("password");
        cut.FindAll("img.qr-2fa").Should().BeEmpty("una sesión sin autenticación reciente no ve la clave");
        cut.FindAll(".clave-manual").Should().BeEmpty();
        cut.FindAll(".uri-otpauth").Should().BeEmpty();
        cut.FindAll("#codigo").Should().BeEmpty("sin clave no hay código que confirmar");
        _almacen.ClaveGuardada.Should().BeNull("ni siquiera se genera una clave antes de reautenticar");
    }

    [Fact]
    public async Task Una_contrasena_erronea_cuenta_en_el_bloqueo_y_no_ensena_la_clave()
    {
        SinAutenticacionReciente();
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarContrasenaAsync(cut, "no-es-la-contrasena");

        _almacen.FallosAcceso.Should().Be(1, "un fallo de contraseña cuenta en el mismo bloqueo que el login");
        _cerrojo.ClaveRecibida.Should().Be($"verificar-2fa:{UsuarioId}", "comparte el cerrojo del segundo factor del login");
        cut.Find("[role=alert]").TextContent.Trim().Should().Be("No se pudo verificar la contraseña actual o la cuenta está bloqueada.");
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        _almacen.ClaveGuardada.Should().BeNull();
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("contraseña incorrecta o cuenta bloqueada"));
    }

    [Fact]
    public async Task Con_la_cuenta_bloqueada_ni_la_contrasena_correcta_abre_el_alta()
    {
        SinAutenticacionReciente();
        _almacen.FinBloqueo = DateTimeOffset.UtcNow.AddMinutes(5);
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarContrasenaAsync(cut, ContrasenaCorrecta);

        cut.Find("[role=alert]").TextContent.Trim().Should().Be("No se pudo verificar la contraseña actual o la cuenta está bloqueada.");
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        _almacen.FallosAcceso.Should().Be(0, "con la cuenta bloqueada no se comprueba nada");
    }

    [Fact]
    public async Task Con_otra_verificacion_en_curso_no_comprueba_la_contrasena()
    {
        SinAutenticacionReciente();
        _cerrojo.Concede = false;
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarContrasenaAsync(cut, "no-es-la-contrasena");

        _almacen.FallosAcceso.Should().Be(0);
        cut.Find("[role=alert]").TextContent.Should().Contain("Ya se está verificando esta cuenta");
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
    }

    [Fact]
    public async Task La_contrasena_correcta_ensena_la_clave_pone_a_cero_los_fallos_y_permite_el_alta()
    {
        SinAutenticacionReciente();
        _almacen.FallosAcceso = 2;
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarContrasenaAsync(cut, ContrasenaCorrecta);

        cut.FindAll("img.qr-2fa").Should().ContainSingle();
        cut.FindAll("#contrasena-actual").Should().BeEmpty();
        _almacen.FallosAcceso.Should().Be(0, "como un login correcto");
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Reautenticación con contraseña"));

        await EnviarCodigoAsync(cut);

        _almacen.DosFactoresActivo.Should().BeTrue();
        _signIn.SesionReemitida.Should().BeTrue();
    }

    [Fact]
    public async Task El_alta_forzada_justo_despues_del_login_no_vuelve_a_pedir_la_contrasena()
    {
        _gestor.EsAdministrador = true;
        _almacen.Usuario!.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(_almacen.Usuario, ContrasenaCorrecta);

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.FindAll("#contrasena-actual").Should().BeEmpty();
        cut.FindAll(".dos-factores-obligatorio").Should().ContainSingle();
        await MostrarClaveAsync(cut);
        cut.FindAll("#contrasena-actual").Should().BeEmpty();
        cut.FindAll("img.qr-2fa").Should().ContainSingle();
        cut.FindAll(".dos-factores-obligatorio").Should().ContainSingle();
        cut.Find("#prueba-reautenticacion").GetAttribute("value")
            .Should().NotBeNullOrEmpty("la prueba de autenticación reciente viaja con el código");
    }

    /// <summary>
    /// #2125 (ASVS 4.0.3 V14.4 y V9.1, BREACH): la clave es estable entre cargas y la respuesta a un GET refleja
    /// la consulta, así que un GET no la lleva aunque la sesión tenga autenticación reciente, ni la genera. Vale
    /// también con una clave ya generada y sin activar, que es la que un sitio ajeno podría ir adivinando.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_GET_con_autenticacion_reciente_no_lleva_la_clave_aunque_refleje_la_consulta(bool claveYaGenerada)
    {
        string? clave = null;
        if (claveYaGenerada)
        {
            await MostrarClaveAsync(Render<ConfigurarAutenticadorDosFactores>());
            clave = _almacen.ClaveGuardada;
            clave.Should().NotBeNullOrEmpty("control: el POST de continuar generó la clave");
        }
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?motivo=credenciales&returnUrl=" + Uri.EscapeDataString("/empresas/adivina"));

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        if (clave is not null)
        {
            cut.Markup.Should().NotContain(clave, "la clave estable no viaja en la respuesta a un GET");
            cut.Markup.Should().NotContain(ClaveAutenticadorTotp.FormatearClave(clave), "ni agrupada como se enseña");
        }
        _almacen.ClaveGuardada.Should().Be(clave, "un GET no genera ni rota la clave");
        cut.Markup.Should().NotContain("otpauth", "un GET no lleva la URI con el secreto");
        cut.FindAll("img.qr-2fa, .clave-manual, .uri-otpauth, #codigo, #prueba-reautenticacion").Should().BeEmpty();
        cut.FindAll(".tarjeta-mostrar-clave form").Should().ContainSingle("la clave se pide con un POST con antiforgery");
    }

    [Fact]
    public async Task El_POST_de_continuar_ensena_la_clave_guardada_y_la_prueba_que_viaja_con_el_codigo()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await MostrarClaveAsync(cut);

        cut.FindAll(".tarjeta-mostrar-clave").Should().BeEmpty();
        cut.Find(".clave-manual code").TextContent.Trim()
            .Should().Be(ClaveAutenticadorTotp.FormatearClave(_almacen.ClaveGuardada!));
        cut.Find("#prueba-reautenticacion").GetAttribute("value").Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Sin_autenticacion_reciente_el_Administrador_ve_el_aviso_y_la_contrasena()
    {
        SinAutenticacionReciente();
        _gestor.EsAdministrador = true;

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.FindAll(".dos-factores-obligatorio").Should().ContainSingle();
        cut.FindAll("#contrasena-actual").Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Sin_autenticacion_reciente_quien_entra_con_Microsoft_queda_denegado_con_un_aviso(
        bool sesionDeMicrosoft, bool conContrasena)
    {
        // Decisión A de 2026-12-01 (fallo cerrado): volver a iniciar sesión con Microsoft ya no concede la
        // autenticación reciente, así que no se ofrece; ofrecerlo sería un bucle sin salida.
        SinAutenticacionReciente(conContrasena);
        _autenticacion.Microsoft = sesionDeMicrosoft;
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?motivo=credenciales&returnUrl=%2Fsubcontratas%2F9c1d");

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.FindAll("#contrasena-actual").Should().BeEmpty(
            "la contraseña no sustituye al inicio con Microsoft, y una cuenta sin contraseña no tiene cuál dar");
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        cut.FindAll(".tarjeta-mostrar-clave").Should().BeEmpty("sin autenticación reciente no se llega a la clave");
        cut.FindAll(".tarjeta-reautenticacion a").Should().BeEmpty("no hay vuelta a Microsoft que conceda la autenticación reciente");
        cut.FindAll(".tarjeta-reautenticacion form").Should().BeEmpty();
        cut.Find(".tarjeta-reautenticacion [role=status]").TextContent.Should().Contain("sesión iniciada con Microsoft",
            "la denegación se explica en el idioma de la persona, sin jerga interna");
    }

    /// <summary>
    /// Revisión Codex de la #33 (MEDIA): una cookie de Microsoft emitida cuando el inicio con Microsoft aún concedía la
    /// marca de autenticación reciente la conserva vigente. La denegación de Microsoft va antes que esa marca: ni se ofrece
    /// continuar hasta la clave, ni se genera, ni se pide la contraseña.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Con_la_marca_reciente_heredada_quien_entro_con_Microsoft_queda_denegado(bool esAdministrador, bool soloProveedor)
    {
        _autenticacion.Reciente = true;
        _autenticacion.Microsoft = !soloProveedor;
        _autenticacion.ProveedorMicrosoft = soloProveedor;
        _gestor.EsAdministrador = esAdministrador;

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.FindAll(".tarjeta-mostrar-clave").Should().BeEmpty("la marca heredada de Microsoft no abre el alta");
        cut.FindAll("img.qr-2fa, .clave-manual, #codigo").Should().BeEmpty();
        cut.FindAll("#contrasena-actual").Should().BeEmpty("la contraseña no sustituye al inicio con Microsoft");
        _almacen.ClaveGuardada.Should().BeNull("no se genera ninguna clave");
        cut.Find(".tarjeta-reautenticacion [role=status]").TextContent.Should().Contain("sesión iniciada con Microsoft");
    }

    [Fact]
    public async Task Si_ResetAuthenticatorKeyAsync_falla_no_enseña_un_QR_que_el_servidor_no_guardo()
    {
        _almacen.FallaAlActualizar = true;
        _almacen.MensajeError = "El almacén no está disponible.";

        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);

        cut.Find("[role=alert]").TextContent.Should().Contain("El almacén no está disponible.");
        cut.FindAll("img.qr-2fa").Should().BeEmpty("la clave nunca quedó guardada: no hay QR que enseñar");
        cut.FindAll(".clave-manual").Should().BeEmpty("tampoco una clave manual que registrar a mano, por la misma razón");
        cut.FindAll("form").Where(f => f.GetAttribute("action") != "/cuenta/cerrar-sesion")
            .Should().BeEmpty("sin clave guardada no hay nada todavía que activar; solo queda la salida");
    }

    /// <summary>Control: sin fallo, la pantalla de siempre.</summary>
    [Fact]
    public async Task Si_ResetAuthenticatorKeyAsync_funciona_enseña_el_QR_de_verdad()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);

        cut.FindAll("img.qr-2fa").Should().ContainSingle();
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    /// <summary>
    /// La sesión pasó la carga y el cambio de credencial llega antes del código: la lectura vigente manda sobre
    /// la entidad de esta petición, que sigue llevando el sello de la cookie.
    /// </summary>
    [Fact]
    public async Task Una_sesion_con_sello_obsoleto_no_da_de_alta_el_factor()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);
        _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await EnviarCodigoAsync(cut);

        _almacen.DosFactoresActivo.Should().BeFalse("el factor quedaría activo aunque no se le reemita la cookie");
        _signIn.SesionReemitida.Should().BeFalse();
        ComprobarSalidaDeSesionObsoleta(cut);
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Alta de 2FA rechazada, la sesión lleva un sello obsoleto"));
        _revocaciones.DemasCerradas.Should().BeEmpty("una cookie con el sello obsoleto no puede cerrar las demás sesiones de la cuenta");
    }

    [Fact]
    public async Task Una_sesion_con_el_sello_vigente_da_de_alta_el_factor()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await EnviarCodigoAsync(cut);

        _almacen.DosFactoresActivo.Should().BeTrue();
    }

    /// <summary>
    /// La revocación de las demás sesiones va después de la reautenticación, del sello vigente y de un código
    /// válido: con un código erróneo, quien tenga la cookie no puede cerrar la sesión de la persona legítima.
    /// </summary>
    [Fact]
    public async Task Un_codigo_erroneo_no_activa_el_factor_ni_cierra_las_demas_sesiones()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);
        await cut.Find("#codigo").ChangeAsync(new ChangeEventArgs { Value = "000000" });
        await cut.Find(".tarjeta-confirmacion form").SubmitAsync();

        _almacen.DosFactoresActivo.Should().BeFalse();
        _revocaciones.DemasCerradas.Should().BeEmpty();
    }

    /// <summary>
    /// C4 H3: la cookie obsoleta generaba la clave, la veía, y la persona legítima daba de alta esa misma clave
    /// sin saberlo. Vale también para una clave ya generada y sin activar.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_sesion_con_sello_obsoleto_ni_genera_ni_ve_la_clave(bool claveYaGenerada)
    {
        if (claveYaGenerada)
            await MostrarClaveAsync(Render<ConfigurarAutenticadorDosFactores>());
        var claveAntes = _almacen.ClaveGuardada;
        var selloAntes = _almacen.Usuario!.SecurityStamp;
        _gestor.RotaElSelloAlGenerarLaClave = true;
        _autenticacion.Sello = "sello-obsoleto";

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        _almacen.ClaveGuardada.Should().Be(claveAntes);
        _almacen.Usuario.SecurityStamp.Should().Be(selloAntes, "generar la clave rotaría el sello");
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        cut.Markup.Should().NotContain("otpauth");
        ComprobarSalidaDeSesionObsoleta(cut);
        cut.FindAll("#prueba-reautenticacion").Should().BeEmpty("sin prueba de autenticación que la sesión pueda reenviar");
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Alta de 2FA rechazada al cargar"));
    }

    /// <summary>
    /// No hay nada que confirmar y /cuenta/iniciar-sesion devolvería al inicio a esta cookie, porque aún
    /// autentica: lo que sirve es cerrar la sesión.
    /// </summary>
    private static void ComprobarSalidaDeSesionObsoleta(IRenderedComponent<ConfigurarAutenticadorDosFactores> cut)
    {
        var alerta = cut.Find("[role=alert]").TextContent;
        alerta.Should().Contain("Cierra la sesión y vuelve a iniciarla");
        alerta.Should().NotContain("Vuelve a confirmarla");
        cut.FindAll("form[action='/cuenta/cerrar-sesion']").Should().ContainSingle();
    }

    /// <summary>
    /// Sin la traducción, ResourceManager caería al español en silencio: se compara la frase de cada idioma.
    /// </summary>
    [Theory]
    [InlineData("AltaDosFactoresSesionObsoleta", "es", "Cierra la sesión y vuelve a iniciarla")]
    [InlineData("AltaDosFactoresSesionObsoleta", "ca-ES", "Tanca la sessió i torna a iniciar-la")]
    [InlineData("VerificacionInicioRechazado", "es", "No se ha podido completar el inicio de sesión")]
    [InlineData("VerificacionInicioRechazado", "ca-ES", "No s’ha pogut completar l’inici de sessió")]
    public void Los_textos_de_cierre_existen_en_cada_idioma(string clave, string cultura, string esperado)
    {
        new ResourceManager(typeof(TextosCuenta))
            .GetString(clave, CultureInfo.GetCultureInfo(cultura))
            .Should().Contain(esperado);
    }

    /// <summary>
    /// El cambio de credencial ajeno llega después de la guarda y antes de la lectura de la clave. Sin clave
    /// previa es además una instancia desfasada que reinicia la clave: tampoco refresca la cookie.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_cambio_de_credencial_entre_la_guarda_y_la_lectura_no_enseña_la_clave(bool claveYaGenerada)
    {
        if (claveYaGenerada)
            await MostrarClaveAsync(Render<ConfigurarAutenticadorDosFactores>());
        _gestor.RotaElSelloAlGenerarLaClave = true;
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        // La guarda del POST de «continuar» lee una vez y ve el sello vigente; el cambio llega justo después.
        _sellos.TrasLaSiguienteLectura = () => _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await MostrarClaveAsync(cut);

        ComprobarQueNoSeEnsenaLaClave(cut);
        ComprobarSalidaDeSesionObsoleta(cut);
        _signIn.SesionReemitida.Should().BeFalse();
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Alta de 2FA rechazada tras leer la clave"));
    }

    [Fact]
    public async Task Un_cambio_de_credencial_tras_la_guarda_de_la_reautenticacion_no_enseña_la_clave()
    {
        SinAutenticacionReciente();
        _gestor.RotaElSelloAlGenerarLaClave = true;
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        _sellos.TrasLaSiguienteLectura = () => _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await EnviarContrasenaAsync(cut, ContrasenaCorrecta);

        ComprobarQueNoSeEnsenaLaClave(cut);
        ComprobarSalidaDeSesionObsoleta(cut);
        _signIn.SesionReemitida.Should().BeFalse();
    }

    [Fact]
    public async Task Una_cuenta_que_se_queda_sin_sello_al_generar_la_clave_no_la_enseña()
    {
        _gestor.VaciaElSelloAlGenerarLaClave = true;

        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);

        ComprobarQueNoSeEnsenaLaClave(cut);
        ComprobarSalidaDeSesionObsoleta(cut);
        _signIn.SesionReemitida.Should().BeFalse();
    }

    private static void ComprobarQueNoSeEnsenaLaClave(IRenderedComponent<ConfigurarAutenticadorDosFactores> cut)
    {
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        cut.Markup.Should().NotContain("otpauth");
    }

    /// <summary>La entidad y la cookie coinciden, pero la entidad se cargó antes del cambio de credencial.</summary>
    [Fact]
    public void La_sesion_se_compara_con_la_lectura_vigente_y_no_con_la_entidad_de_la_peticion()
    {
        _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        _almacen.ClaveGuardada.Should().BeNull();
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        cut.FindAll(".tarjeta-mostrar-clave").Should().BeEmpty("ni siquiera se ofrece pedir la clave");
    }

    [Fact]
    public void Dos_ausencias_de_sello_no_abren_el_alta()
    {
        _autenticacion.Sello = null;
        _almacen.Usuario!.SecurityStamp = null;
        _sellos.EnBase = null;

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        _almacen.ClaveGuardada.Should().BeNull();
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        cut.FindAll(".tarjeta-mostrar-clave").Should().BeEmpty("ni siquiera se ofrece pedir la clave");
    }

    /// <summary>
    /// #2125: el cambio de credencial llega entre el GET y el POST de «continuar». Ese POST no enseña ni genera
    /// la clave a la sesión que se quedó atrás.
    /// </summary>
    [Fact]
    public async Task Una_sesion_con_sello_obsoleto_no_obtiene_la_clave_al_pulsar_continuar()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await MostrarClaveAsync(cut);

        _almacen.ClaveGuardada.Should().BeNull();
        ComprobarQueNoSeEnsenaLaClave(cut);
        ComprobarSalidaDeSesionObsoleta(cut);
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Alta de 2FA rechazada al pedir la clave"));
    }

    /// <summary>
    /// El cambio de credencial llega entre la carga y la contraseña: acertarla no da la clave a una sesión que
    /// se quedó atrás, y no llega a comprobarse.
    /// </summary>
    [Fact]
    public async Task Una_sesion_con_sello_obsoleto_no_obtiene_la_clave_reautenticandose()
    {
        SinAutenticacionReciente();
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        _sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await EnviarContrasenaAsync(cut, ContrasenaCorrecta);

        _almacen.ClaveGuardada.Should().BeNull();
        cut.FindAll("img.qr-2fa").Should().BeEmpty();
        ComprobarSalidaDeSesionObsoleta(cut);
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("Reautenticación para el alta de 2FA rechazada, la sesión lleva un sello obsoleto"));
    }

    [Fact]
    public async Task Si_generar_la_clave_rota_el_sello_reemite_la_sesion_en_esa_misma_peticion()
    {
        _gestor.RotaElSelloAlGenerarLaClave = true;

        await MostrarClaveAsync(Render<ConfigurarAutenticadorDosFactores>());

        _signIn.SesionReemitida.Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_sello_no_cambia_al_cargar_no_reemite_la_sesion()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await MostrarClaveAsync(cut);

        cut.FindAll("img.qr-2fa").Should().ContainSingle("control: el POST de continuar sí cargó la clave");
        _signIn.SesionReemitida.Should().BeFalse();
    }

    [Fact]
    public async Task Si_generar_la_clave_falla_no_reemite_la_sesion()
    {
        _gestor.RotaElSelloAlGenerarLaClave = true;
        _almacen.FallaAlActualizar = true;
        _almacen.MensajeError = "El almacén no está disponible.";

        await MostrarClaveAsync(Render<ConfigurarAutenticadorDosFactores>());

        _signIn.SesionReemitida.Should().BeFalse("el sello rotado no llegó a la base");
    }

    [Fact]
    public async Task Si_SetTwoFactorEnabledAsync_falla_la_cuenta_sigue_sin_segundo_factor()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await MostrarClaveAsync(cut);
        var uriAntes = Services.GetRequiredService<NavigationManager>().Uri;
        _almacen.FallaAlActualizar = true;
        _almacen.MensajeError = "No se pudo actualizar la cuenta.";

        await EnviarCodigoAsync(cut);

        cut.Find("[role=alert]").TextContent.Should().Contain("No se pudo actualizar la cuenta.");
        _almacen.DosFactoresActivo.Should().BeFalse("la escritura falló: Identity nunca llegó a activarlo de verdad");
        _signIn.SesionReemitida.Should().BeFalse("no se reemite una sesión sobre una activación que no ocurrió");
        _registro.Mensajes.Should().BeEmpty("no se audita una activación que no pasó");
        Services.GetRequiredService<NavigationManager>().Uri.Should().Be(uriAntes, "un fallo no navega como si hubiera terminado");
    }

    [Fact]
    public async Task Si_SetTwoFactorEnabledAsync_funciona_activa_reemite_sesion_y_audita()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        _almacen.DosFactoresActivo.Should().BeTrue();
        _signIn.SesionReemitida.Should().BeTrue();
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("2FA activado"));
    }

    /// <summary>
    /// Decisión de 2026-11-11: activar el segundo factor revoca las demás sesiones de la cuenta y conserva
    /// la de esta cookie, que se reemite. Dos pasadas, como el cambio de contraseña: antes de activarlo
    /// (si falla, el segundo factor queda sin activar) y después (lo abierto en la ventana intermedia).
    /// </summary>
    [Fact]
    public async Task Activar_el_segundo_factor_revoca_las_demas_sesiones_y_conserva_la_actual()
    {
        var activoAlRevocar = new List<bool>();
        _revocaciones.AlCerrarLasDemas = () => activoAlRevocar.Add(_almacen.DosFactoresActivo);
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        _revocaciones.DemasCerradas.Should().Equal([(UsuarioId, (Guid?)_autenticacion.Sid), (UsuarioId, (Guid?)_autenticacion.Sid)],
            "la sesión de esta cookie sigue viva y las demás caen");
        activoAlRevocar.Should().Equal([false, true]);
        _signIn.SesionReemitida.Should().BeTrue("la sesión actual se reemite con el sello nuevo");
    }

    [Fact]
    public async Task Si_la_revocacion_previa_falla_el_segundo_factor_no_se_activa()
    {
        _revocaciones.LanzaEnNumero = 1;
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        var enviar = () => EnviarCodigoAsync(cut);

        await enviar.Should().ThrowAsync<InvalidOperationException>("un fallo de la revocación se propaga");
        _almacen.DosFactoresActivo.Should().BeFalse("sin revocar las demás sesiones no se activa");
        _signIn.SesionReemitida.Should().BeFalse();
        _registro.Mensajes.Should().NotContain(m => m.Contains("2FA activado"));
    }

    [Fact]
    public async Task Si_la_segunda_revocacion_falla_la_activacion_ya_hecha_consta_en_la_auditoria()
    {
        _revocaciones.LanzaEnNumero = 2;
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        var enviar = () => EnviarCodigoAsync(cut);

        await enviar.Should().ThrowAsync<InvalidOperationException>("un fallo de la revocación se propaga");
        _almacen.DosFactoresActivo.Should().BeTrue("la escritura ya ocurrió");
        _registro.Mensajes.Should().ContainSingle(m => m.Contains("2FA activado"), "un factor activo sin rastro en la auditoría no se ve");
    }

    /// <summary>
    /// P0-8 (FS-01): los códigos de recuperación nacen con la 2FA y se enseñan
    /// una sola vez, en esta misma respuesta. La salida a "/" ya no es automática:
    /// es el enlace de continuar, con carga completa (ver la página).
    /// </summary>
    [Fact]
    public async Task Al_activar_la_2FA_enseña_una_vez_los_codigos_de_recuperacion_y_una_salida()
    {
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("/cuenta/configurar-2fa");
        var uriAntes = navegacion.Uri;
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        _mediador.Enviados.Should().Be(1);
        cut.FindAll(".lista-codigos code").Select(c => c.TextContent).Should()
            .Equal(MediatorCodigosRecuperacionFalso.Codigos);
        cut.Find(".tarjeta-codigos-recuperacion h2").TextContent.Should().Be("3. Guarda tus códigos de recuperación");
        cut.Find(".aviso-administrador-unico").TextContent.Should().Contain(
            "nadie podrá devolverte el acceso",
            "opción C (25-09): sin segundo Administrador no hay vía de recuperación, y hay que decirlo aquí");
        var continuar = cut.Find("a.boton-continuar");
        continuar.GetAttribute("href").Should().Be("/");
        continuar.GetAttribute("data-enhance-nav").Should().Be("false",
            "el menú y los gates de rol solo se recalculan en una carga completa");
        cut.Find("a[download]").GetAttribute("href").Should().StartWith("data:text/plain;charset=utf-8,")
            .And.Contain(Uri.EscapeDataString(MediatorCodigosRecuperacionFalso.Codigos[0]));
        navegacion.Uri.Should().Be(uriAntes, "sin esperar al usuario, los códigos se perderían al navegar");
    }

    [Fact]
    public async Task Regenerar_envia_el_codigo_del_autenticador()
    {
        _almacen.DosFactoresActivo = true;
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await cut.Find("#codigo-regenerar").ChangeAsync(new ChangeEventArgs { Value = "123456" });
        await cut.Find(".tarjeta-regenerar form").SubmitAsync();
        _mediador.CodigoAutenticador.Should().Be("123456");
        _cerrojo.ClaveRecibida.Should().Be($"verificar-2fa:{UsuarioId}", "comparte el cerrojo del segundo factor del login");
    }

    [Fact]
    public async Task Tras_el_alta_los_codigos_se_generan_con_el_codigo_que_la_activo()
    {
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        _mediador.CodigoAutenticador.Should().Be(GestorUsuariosFallaAVoluntad.CodigoValido);
    }

    [Fact]
    public async Task Regenerar_con_otra_verificacion_en_curso_no_envia_el_comando()
    {
        _almacen.DosFactoresActivo = true;
        _cerrojo.Concede = false;
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await cut.Find("#codigo-regenerar").ChangeAsync(new ChangeEventArgs { Value = "123456" });
        await cut.Find(".tarjeta-regenerar form").SubmitAsync();

        _mediador.Enviados.Should().Be(0, "ni el código se verifica ni cuenta como intento");
        cut.Find(".alerta-login").TextContent.Should().Contain("Ya se está verificando un código");
    }

    [Fact]
    public async Task Regenerar_con_codigo_erroneo_o_cuenta_bloqueada_da_un_mensaje_uniforme()
    {
        _almacen.DosFactoresActivo = true;
        Services.AddSingleton<MediatR.IMediator>(new MediatorCodigosRecuperacionFalso(
            CaeManager.Domain.Common.Error.Crear("SegundoFactor.VerificacionFallida", "texto interno")));
        var cut = Render<ConfigurarAutenticadorDosFactores>();
        await cut.Find("#codigo-regenerar").ChangeAsync(new ChangeEventArgs { Value = "000000" });
        await cut.Find(".tarjeta-regenerar form").SubmitAsync();

        cut.Find(".alerta-login").TextContent.Trim().Should().Be("No se pudo verificar el código o la cuenta está bloqueada.");
    }

    [Fact]
    public async Task Si_generar_los_codigos_falla_la_2FA_queda_activa_y_sale_como_antes()
    {
        _mediador = new MediatorCodigosRecuperacionFalso(
            CaeManager.Domain.Common.Error.Crear("SegundoFactor.CodigosNoGuardados", "No pudimos guardar los códigos."));
        Services.AddSingleton<MediatR.IMediator>(_mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        // Se parte de otra ruta: en bUnit la inicial ya es "/", y comprobar que
        // se llegó ahí sin salir de ella no observaría nada.
        navegacion.NavigateTo("/cuenta/configurar-2fa");
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        _almacen.DosFactoresActivo.Should().BeTrue();
        cut.FindAll(".lista-codigos").Should().BeEmpty();
        navegacion.Uri.Should().Be(navegacion.BaseUri,
            "sin salida, quien llega forzado por la 2FA obligatoria se quedaría atrapado en esta pantalla");
        _registro.Mensajes.Should().Contain(m => m.Contains("sin códigos de recuperación"));
    }

    /// <summary>
    /// P1-I2 (hueco de #900): la ficha que mandó aquí por una credencial pasa su
    /// ruta, y al terminar se vuelve a ella en vez de al inicio.
    /// </summary>
    [Fact]
    public async Task Con_un_returnUrl_local_la_salida_tras_activar_vuelve_a_la_ficha()
    {
        const string ficha = "/empresas/3f2a?pestana=informacion&ver=1";
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?motivo=credenciales&returnUrl=" + Uri.EscapeDataString(ficha));
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        cut.Find("a.boton-continuar").GetAttribute("href").Should().Be(ficha);
    }

    /// <summary>
    /// Nunca una redirección abierta: una URL absoluta, relativa al protocolo,
    /// con barra invertida o con esquema se ignora y la salida es el inicio.
    /// </summary>
    [Theory]
    [InlineData("https://evil.example/empresas")]
    [InlineData("//evil.example/empresas")]
    [InlineData("/\\evil.example/empresas")]
    [InlineData("javascript:alert(1)")]
    [InlineData("empresas/3f2a")]
    [InlineData("/empresas\r\n/3f2a")]
    public async Task Un_returnUrl_que_no_es_una_ruta_local_se_ignora_y_la_salida_es_el_inicio(string returnUrl)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?motivo=credenciales&returnUrl=" + Uri.EscapeDataString(returnUrl));
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        cut.Find("a.boton-continuar").GetAttribute("href").Should().Be("/");
    }

    /// <summary>
    /// Quien llega forzado por la 2FA obligatoria (Administrador) termina aquí
    /// su inicio de sesión, y aterriza con la marca de un solo uso; el alta
    /// voluntaria (no Administrador) no es un login y sigue saliendo a «/».
    /// </summary>
    [Theory]
    [InlineData(true, "/?desde=login")]
    [InlineData(false, "/")]
    public async Task La_salida_tras_activar_lleva_la_marca_de_login_solo_si_la_2fa_era_obligatoria(bool obligatoria, string esperado)
    {
        _gestor.EsAdministrador = obligatoria;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/cuenta/configurar-2fa");
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        cut.Find("a.boton-continuar").GetAttribute("href").Should().Be(esperado);
    }

    [Fact]
    public async Task Forzado_por_la_2fa_obligatoria_un_returnUrl_local_manda_sobre_la_marca()
    {
        _gestor.EsAdministrador = true;
        const string ficha = "/empresas/3f2a";
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?returnUrl=" + Uri.EscapeDataString(ficha));
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        cut.Find("a.boton-continuar").GetAttribute("href").Should().Be(ficha);
    }

    [Fact]
    public async Task Forzado_por_la_2fa_obligatoria_un_returnUrl_no_local_se_ignora_y_aterriza_con_la_marca()
    {
        _gestor.EsAdministrador = true;
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?returnUrl=" + Uri.EscapeDataString("//evil.example"));
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        cut.Find("a.boton-continuar").GetAttribute("href").Should().Be("/?desde=login");
    }

    [Fact]
    public async Task Forzado_por_la_2fa_obligatoria_si_generar_los_codigos_falla_navega_con_la_marca()
    {
        _gestor.EsAdministrador = true;
        _mediador = new MediatorCodigosRecuperacionFalso(
            CaeManager.Domain.Common.Error.Crear("SegundoFactor.CodigosNoGuardados", "No pudimos guardar los códigos."));
        Services.AddSingleton<MediatR.IMediator>(_mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("/cuenta/configurar-2fa");
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        navegacion.Uri.Should().Be(navegacion.BaseUri + "?desde=login");
    }

    [Fact]
    public async Task Si_generar_los_codigos_falla_con_un_returnUrl_local_sale_a_la_ficha()
    {
        _mediador = new MediatorCodigosRecuperacionFalso(
            CaeManager.Domain.Common.Error.Crear("SegundoFactor.CodigosNoGuardados", "No pudimos guardar los códigos."));
        Services.AddSingleton<MediatR.IMediator>(_mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("/cuenta/configurar-2fa?motivo=credenciales&returnUrl=%2Fsubcontratas%2F9c1d");
        var cut = Render<ConfigurarAutenticadorDosFactores>();

        await EnviarCodigoAsync(cut);

        navegacion.Uri.Should().Be(navegacion.BaseUri + "subcontratas/9c1d");
    }

    /// <summary>
    /// Quien ya tiene el 2FA activo (lo activó en otra pestaña) y llega desde una
    /// ficha tiene por dónde volver; sin returnUrl la tarjeta no ofrece nada nuevo.
    /// </summary>
    [Theory]
    [InlineData("%2Fcentros%2F77", "/centros/77")]
    [InlineData("https%3A%2F%2Fevil.example", null)]
    [InlineData(null, null)]
    public void Con_el_2FA_ya_activo_la_vuelta_a_la_ficha_solo_se_ofrece_con_un_returnUrl_local(
        string? returnUrlCodificado, string? vueltaEsperada)
    {
        _almacen.DosFactoresActivo = true;
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/cuenta/configurar-2fa?motivo=credenciales" + (returnUrlCodificado is null ? "" : "&returnUrl=" + returnUrlCodificado));

        var cut = Render<ConfigurarAutenticadorDosFactores>();

        cut.WaitForElement(".tarjeta-2fa-activa");
        var volver = cut.FindAll(".tarjeta-2fa-activa a.boton-continuar");
        if (vueltaEsperada is null)
            volver.Should().BeEmpty();
        else
            volver.Should().ContainSingle().Which.GetAttribute("href").Should().Be(vueltaEsperada);
    }

    // Quien llega con autenticación reciente ve primero «continuar» (#2125): el código se escribe en la
    // respuesta a ese POST, que es la que enseña la clave.
    private static async Task EnviarCodigoAsync(IRenderedComponent<ConfigurarAutenticadorDosFactores> cut)
    {
        if (cut.FindAll(".tarjeta-mostrar-clave form").Count > 0)
            await MostrarClaveAsync(cut);
        await cut.Find("#codigo").ChangeAsync(new ChangeEventArgs { Value = GestorUsuariosFallaAVoluntad.CodigoValido });
        await cut.Find(".tarjeta-confirmacion form").SubmitAsync();
    }

    private static Task MostrarClaveAsync(IRenderedComponent<ConfigurarAutenticadorDosFactores> cut) =>
        cut.Find(".tarjeta-mostrar-clave form").SubmitAsync();

    /// <summary>La base de la que lee la página: lo que tenga la cuenta salvo que el test diga otra cosa.</summary>
    private sealed class SellosFalsos : ISelloSeguridadCuenta
    {
        private string? _enBase;
        private bool _fijado;

        public string? EnBase
        {
            get => _enBase;
            set { _enBase = value; _fijado = true; }
        }

        public Func<string?> DeLaCuenta { get; set; } = () => null;

        /// <summary>Lo que cambia en la base justo después de responder a la próxima lectura.</summary>
        public Action? TrasLaSiguienteLectura { get; set; }

        public Task<bool> EsVigenteAsync(Guid usuarioId, Guid tenantPropietarioId, string? sello, CancellationToken ct = default)
        {
            var vigente = _fijado ? _enBase : DeLaCuenta();
            var pendiente = TrasLaSiguienteLectura;
            TrasLaSiguienteLectura = null;
            pendiente?.Invoke();
            return Task.FromResult(!string.IsNullOrEmpty(sello) && sello == vigente);
        }

        public void AnotarRotacion(Guid usuarioId, string? selloAnterior) { }

        public bool RotadoEnEstaPeticion(Guid usuarioId, out string? selloAnterior)
        {
            selloAnterior = null;
            return false;
        }
    }

    /// <summary>
    /// Por defecto, una sesión recién iniciada con contraseña: la marca de inicio reciente abre el
    /// alta sin volver a pedirla, como en el alta forzada justo después del login.
    /// </summary>
    private sealed class AutenticacionFalsa(Guid usuarioId) : AuthenticationStateProvider
    {
        public bool Reciente { get; set; } = true;
        public bool Microsoft { get; set; }

        /// <summary>Microsoft identificado solo por el proveedor externo, sin la marca de inicio con SSO.</summary>
        public bool ProveedorMicrosoft { get; set; }
        public string? Sello { get; set; }

        /// <summary>La sesión de esta cookie, la que activar el segundo factor conserva.</summary>
        public Guid Sid { get; } = Guid.NewGuid();

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identidad = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString()),
                new Claim(SignInManagerCuentaDesactivada.ClaimSid, Sid.ToString("N"))], "prueba");
            if (Sello is not null)
                identidad.AddClaim(new Claim(new IdentityOptions().ClaimsIdentity.SecurityStampClaimType, Sello));
            var inicio = Reciente ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddHours(-1);
            identidad.AddClaim(new Claim(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion,
                inicio.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (Microsoft)
                identidad.AddClaim(new Claim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin,
                    RestriccionLoginLocalClaimsTransformation.MetodoLoginSso));
            if (ProveedorMicrosoft)
                identidad.AddClaim(new Claim(ClaimTypes.AuthenticationMethod, AzureAdOptions.Esquema));
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identidad)));
        }
    }

    /// <summary>
    /// <see cref="UserManager{TUser}"/> es una clase concreta; solo se sustituye
    /// el método que exige generar un TOTP real —lo que se prueba aquí es cómo
    /// reacciona la página al <see cref="IdentityResult"/> de la escritura, no
    /// el algoritmo TOTP en sí—. Reset/Set/Get siguen siendo los de verdad,
    /// corriendo contra <see cref="AlmacenAutenticadorFalso"/>.
    /// </summary>
    private sealed class GestorUsuariosFallaAVoluntad(IUserStore<ApplicationUser> almacen) : UserManager<ApplicationUser>(
        almacen, Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
        NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public const string CodigoValido = "123456";

        public override Task<bool> VerifyTwoFactorTokenAsync(ApplicationUser user, string tokenProvider, string token) =>
            Task.FromResult(token == CodigoValido);

        // El almacén falso no implementa IUserSecurityStampStore: esto hace lo que Identity con uno que sí.
        public bool RotaElSelloAlGenerarLaClave { get; set; }

        public bool VaciaElSelloAlGenerarLaClave { get; set; }

        public override Task<IdentityResult> ResetAuthenticatorKeyAsync(ApplicationUser user)
        {
            if (RotaElSelloAlGenerarLaClave)
                user.SecurityStamp = Guid.NewGuid().ToString();
            if (VaciaElSelloAlGenerarLaClave)
                user.SecurityStamp = null;
            return base.ResetAuthenticatorKeyAsync(user);
        }

        // La página pregunta el rol solo para decidir el aviso de 2FA obligatoria,
        // que aquí no se mide (lo cubre ConfigurarDosFactoresGen2Tests); el
        // almacén falso no implementa IUserRoleStore.
        public bool EsAdministrador { get; set; }

        public override Task<bool> IsInRoleAsync(ApplicationUser user, string role) =>
            Task.FromResult(EsAdministrador && role == Roles.Administrador);
    }

    /// <summary>
    /// Solo existe para que <see cref="SignInManagerFalso"/> tenga un
    /// <see cref="UserManager{TUser}"/> con el que construirse; la página no lo
    /// consulta a través de este SignInManager.
    /// </summary>
    private sealed class AlmacenSinUsoParaSignIn : IUserStore<ApplicationUser>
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

    /// <summary>
    /// <see cref="SignInManager{TUser}"/> es concreta; solo se sustituye
    /// <c>RefreshSignInAsync</c>, que en producción necesita un
    /// <see cref="HttpContext"/> de verdad con el que reemitir la cookie —aquí
    /// solo hace falta saber si se llamó.
    /// </summary>
    private sealed class SignInManagerFalso : SignInManager<ApplicationUser>
    {
        private static readonly UserManager<ApplicationUser> UsuariosParaConstruir = new(
            new AlmacenSinUsoParaSignIn(), Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);

        public SignInManagerFalso()
            : base(UsuariosParaConstruir, new HttpContextAccessor(),
                new UserClaimsPrincipalFactory<ApplicationUser>(UsuariosParaConstruir, Opciones.Create(new IdentityOptions())),
                Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
                new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
                new DefaultUserConfirmation<ApplicationUser>())
        {
        }

        public bool SesionReemitida { get; private set; }

        public override Task RefreshSignInAsync(ApplicationUser user)
        {
            SesionReemitida = true;
            return Task.CompletedTask;
        }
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

    /// <summary>
    /// Solo lo que <c>ResetAuthenticatorKeyAsync</c> y <c>SetTwoFactorEnabledAsync</c>
    /// tocan de verdad. El fallo se controla en <c>UpdateAsync</c> porque ahí es
    /// donde Identity confirma cualquiera de las dos escrituras — igual da cuál
    /// de ellas lo llame, cualquiera puede fallar a voluntad con
    /// <see cref="FallaAlActualizar"/>.
    /// </summary>
    private sealed class AlmacenAutenticadorFalso :
        IUserStore<ApplicationUser>,
        IUserEmailStore<ApplicationUser>,
        IUserAuthenticatorKeyStore<ApplicationUser>,
        IUserTwoFactorStore<ApplicationUser>,
        IUserTwoFactorRecoveryCodeStore<ApplicationUser>,
        IUserPasswordStore<ApplicationUser>,
        IUserLockoutStore<ApplicationUser>
    {
        // Reautenticación con contraseña antes del alta: el hash vive en el propio usuario, y el
        // bloqueo en estos dos campos, que es lo que AccessFailedAsync y el reinicio tocan.
        public int FallosAcceso { get; set; }
        public DateTimeOffset? FinBloqueo { get; set; }
        public string? ClaveGuardada => _claveAutenticador;

        public Task SetPasswordHashAsync(ApplicationUser user, string? passwordHash, CancellationToken ct)
        {
            user.PasswordHash = passwordHash;
            return Task.CompletedTask;
        }

        public Task<string?> GetPasswordHashAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.PasswordHash);
        public Task<bool> HasPasswordAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.PasswordHash is not null);
        public Task<DateTimeOffset?> GetLockoutEndDateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(FinBloqueo);

        public Task SetLockoutEndDateAsync(ApplicationUser user, DateTimeOffset? lockoutEnd, CancellationToken ct)
        {
            FinBloqueo = lockoutEnd;
            return Task.CompletedTask;
        }

        public Task<int> IncrementAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(++FallosAcceso);

        public Task ResetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct)
        {
            FallosAcceso = 0;
            return Task.CompletedTask;
        }

        public Task<int> GetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(FallosAcceso);
        public Task<bool> GetLockoutEnabledAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(true);
        public Task SetLockoutEnabledAsync(ApplicationUser user, bool enabled, CancellationToken ct) => Task.CompletedTask;

        // Solo para pintar la tarjeta de 2FA ya activo, que cuenta los códigos restantes.
        public Task ReplaceCodesAsync(ApplicationUser user, IEnumerable<string> recoveryCodes, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> RedeemCodeAsync(ApplicationUser user, string code, CancellationToken ct) => Task.FromResult(false);
        public Task<int> CountCodesAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(10);

        // Set...Async es el paso que Identity hace SIEMPRE, sobre la entidad en
        // memoria, antes de intentar guardar — igual que un DbContext rastrea un
        // cambio antes de SaveChangesAsync. Solo UpdateAsync (el guardado real)
        // decide si ese cambio pendiente se confirma o se descarta: si
        // FallaAlActualizar, el pendiente se tira y lo que se observa desde
        // fuera (DosFactoresActivo, la clave) no se mueve un ápice.
        private string? _claveAutenticadorPendiente;
        private string? _claveAutenticador;
        private bool _dosFactoresPendiente;

        public ApplicationUser? Usuario { get; set; }
        public bool FallaAlActualizar { get; set; }
        public string? MensajeError { get; set; }
        public bool DosFactoresActivo { get; set; }

        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult(Usuario is not null && Usuario.Id.ToString() == userId ? Usuario : null);

        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) =>
            Task.FromResult<ApplicationUser?>(null);

        public Task<ApplicationUser?> FindByEmailAsync(string normalizedEmail, CancellationToken ct) =>
            Task.FromResult<ApplicationUser?>(null);

        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);

        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct)
        {
            user.UserName = userName;
            return Task.CompletedTask;
        }

        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.NormalizedUserName);

        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct)
        {
            user.NormalizedUserName = normalizedName;
            return Task.CompletedTask;
        }

        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();

        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct)
        {
            if (FallaAlActualizar)
            {
                return Task.FromResult(IdentityResult.Failed(
                    new IdentityError { Code = "FalloDePrueba", Description = MensajeError ?? "No se pudo actualizar la cuenta." }));
            }

            if (_claveAutenticadorPendiente is not null)
                _claveAutenticador = _claveAutenticadorPendiente;
            DosFactoresActivo = _dosFactoresPendiente;

            return Task.FromResult(IdentityResult.Success);
        }

        public Task SetEmailAsync(ApplicationUser user, string? email, CancellationToken ct)
        {
            user.Email = email;
            return Task.CompletedTask;
        }

        public Task<string?> GetEmailAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email);
        public Task<bool> GetEmailConfirmedAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(true);
        public Task SetEmailConfirmedAsync(ApplicationUser user, bool confirmed, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetNormalizedEmailAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Email?.ToUpperInvariant());
        public Task SetNormalizedEmailAsync(ApplicationUser user, string? normalizedEmail, CancellationToken ct) => Task.CompletedTask;

        public Task SetAuthenticatorKeyAsync(ApplicationUser user, string key, CancellationToken ct)
        {
            _claveAutenticadorPendiente = key;
            return Task.CompletedTask;
        }

        public Task<string?> GetAuthenticatorKeyAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(_claveAutenticador);

        public Task SetTwoFactorEnabledAsync(ApplicationUser user, bool enabled, CancellationToken ct)
        {
            _dosFactoresPendiente = enabled;
            return Task.CompletedTask;
        }

        public Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(DosFactoresActivo);
    }
}
