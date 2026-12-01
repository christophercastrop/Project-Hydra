using System.Globalization;
using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;

namespace CaeManager.Web.Tests;

/// <summary>
/// La marca de inicio de sesión (<see cref="SignInManagerCuentaDesactivada.ClaimAutenticacionSesion"/>)
/// que el alta del TOTP lee como autenticación reciente (ASVS 4.0.3 V3.7.1): su ventana, y que la
/// revalidación periódica de la cookie la copia sin rejuvenecerla ni inventarla.
/// </summary>
public class MarcaAutenticacionRecienteTests
{
    private const string Instante = "1700000000";

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(12 * 60, false)]
    [InlineData(-4, true)]
    [InlineData(-6, false)]
    public void Solo_es_reciente_dentro_de_la_ventana(int minutosDesdeElInicio, bool esperado)
    {
        var ahora = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);
        var marca = ahora.AddMinutes(-minutosDesdeElInicio).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        SignInManagerCuentaDesactivada.AutenticacionEsReciente(Principal("cuenta", marca), ahora).Should().Be(esperado);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-es-un-instante")]
    [InlineData("-5")]
    public void Sin_una_marca_legible_no_es_reciente(string? marca)
    {
        SignInManagerCuentaDesactivada.AutenticacionEsReciente(Principal("cuenta", marca), DateTimeOffset.UtcNow)
            .Should().BeFalse();
    }

    [Fact]
    public void La_marca_del_TOTP_no_cuenta_como_inicio_de_sesion_reciente()
    {
        var ahora = DateTimeOffset.UtcNow;
        var identidad = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "cuenta")], "Prueba");
        identidad.AddClaim(new Claim(SignInManagerCuentaDesactivada.ClaimTotpSesion,
            ahora.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));

        SignInManagerCuentaDesactivada.AutenticacionEsReciente(new ClaimsPrincipal(identidad), ahora).Should().BeFalse();
    }

    [Fact]
    public async Task Al_revalidar_copia_la_marca_de_la_cookie_validada_con_su_instante()
    {
        var contexto = Contexto(actual: Principal("cuenta", Instante), nuevo: Principal("cuenta", null));

        await Gancho()(contexto);

        contexto.NewPrincipal!.FindAll(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion)
            .Select(c => c.Value).Should().Equal([Instante]);
    }

    [Fact]
    public async Task Al_revalidar_no_la_inventa_si_la_cookie_no_la_traia()
    {
        var contexto = Contexto(actual: Principal("cuenta", null), nuevo: Principal("cuenta", null));

        await Gancho()(contexto);

        contexto.NewPrincipal!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeFalse();
    }

    [Fact]
    public async Task Al_revalidar_descarta_la_marca_que_traiga_el_principal_rehecho()
    {
        var contexto = Contexto(actual: Principal("cuenta", null), nuevo: Principal("cuenta", "9999999999"));

        await Gancho()(contexto);

        contexto.NewPrincipal!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeFalse();
    }

    [Fact]
    public async Task Al_revalidar_no_copia_la_marca_de_otra_cuenta()
    {
        var contexto = Contexto(actual: Principal("otra", Instante), nuevo: Principal("cuenta", null));

        await Gancho()(contexto);

        contexto.NewPrincipal!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeFalse();
    }

    /// <summary>
    /// Revisión Codex de la #33 (MEDIA): una cookie de Microsoft emitida cuando el inicio con Microsoft aún concedía la
    /// marca la trae vigente. Al revalidar no se copia a una sesión de Microsoft, la identifique el proveedor externo o la
    /// marca de inicio con SSO, en la cookie validada o en el principal rehecho.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Al_revalidar_no_copia_la_marca_vigente_a_una_sesion_de_Microsoft(
        bool proveedorEnLaCookie, bool marcaSsoEnLaCookie, bool marcaSsoEnElRehecho)
    {
        var actual = Principal("cuenta", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var nuevo = Principal("cuenta", null);
        if (proveedorEnLaCookie) ((ClaimsIdentity)actual.Identity!).AddClaim(ProveedorMicrosoft);
        if (marcaSsoEnLaCookie) ((ClaimsIdentity)actual.Identity!).AddClaim(MarcaSso);
        if (marcaSsoEnElRehecho) ((ClaimsIdentity)nuevo.Identity!).AddClaim(MarcaSso);
        SignInManagerCuentaDesactivada.AutenticacionEsReciente(actual, DateTimeOffset.UtcNow).Should().BeTrue(
            "control: la marca heredada está vigente");
        var contexto = Contexto(actual, nuevo);

        await Gancho()(contexto);

        contexto.NewPrincipal!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeFalse(
            "una sesión de Microsoft no conserva la marca de autenticación reciente (decisión A de 2026-12-01)");
    }

    [Fact]
    public void Solo_el_proveedor_de_Microsoft_o_la_marca_SSO_hacen_una_sesion_de_Microsoft()
    {
        SignInManagerCuentaDesactivada.EsSesionDeMicrosoft(Principal("cuenta", Instante)).Should().BeFalse("contraseña");
        SignInManagerCuentaDesactivada.EsSesionDeMicrosoft(null).Should().BeFalse();
        SignInManagerCuentaDesactivada.EsSesionDeMicrosoft(new ClaimsPrincipal(new ClaimsIdentity([ProveedorMicrosoft]))).Should().BeTrue();
        SignInManagerCuentaDesactivada.EsSesionDeMicrosoft(new ClaimsPrincipal(new ClaimsIdentity([MarcaSso]))).Should().BeTrue();
        SignInManagerCuentaDesactivada.EsSesionDeMicrosoft(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin, "otro")]))).Should().BeFalse();
    }

    [Fact]
    public async Task Al_revalidar_respeta_el_gancho_anterior()
    {
        var anteriorLlamado = false;
        var opciones = new SecurityStampValidatorOptions
        {
            OnRefreshingPrincipal = _ => { anteriorLlamado = true; return Task.CompletedTask; },
        };
        SignInManagerCuentaDesactivada.ConservarMarcaAutenticacionAlRevalidar(opciones);

        await opciones.OnRefreshingPrincipal!(Contexto(Principal("cuenta", Instante), Principal("cuenta", null)));

        anteriorLlamado.Should().BeTrue();
    }

    // #1831 (decisión de 2026-11-11) y decisión A de 2026-12-01: la marca solo la conceden la contraseña y el TOTP
    // de TALVEG. Un inicio con Microsoft no la concede nunca, tampoco si vuelve de un desafío con prompt=login.

    private static readonly Claim Contrasena = new("amr", "pwd");
    private static readonly Claim ProveedorMicrosoft = new(ClaimTypes.AuthenticationMethod, AzureAdOptions.Esquema);
    private static readonly Claim MarcaSso = new(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin,
        RestriccionLoginLocalClaimsTransformation.MetodoLoginSso);

    [Fact]
    public void El_inicio_con_contrasena_y_el_TOTP_de_TALVEG_conceden_la_marca()
    {
        SignInManagerCuentaDesactivada.InicioConcedeMarcaReciente([Contrasena], totpEnEstaPeticion: false)
            .Should().BeTrue("contraseña de TALVEG");
        SignInManagerCuentaDesactivada.InicioConcedeMarcaReciente([new Claim("amr", "mfa")], totpEnEstaPeticion: true)
            .Should().BeTrue("contraseña y TOTP de TALVEG");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Un_inicio_con_Microsoft_sin_el_TOTP_de_TALVEG_no_concede_la_marca(bool conProveedor, bool conMarcaSso)
    {
        List<Claim> claims = [new Claim("amr", "mfa")];
        if (conProveedor) claims.Add(ProveedorMicrosoft);
        if (conMarcaSso) claims.Add(MarcaSso);

        SignInManagerCuentaDesactivada.InicioConcedeMarcaReciente(claims, totpEnEstaPeticion: false)
            .Should().BeFalse("Microsoft no acredita una autenticación reciente: puede ser un SSO silencioso o un desafío retenido");
    }

    [Fact]
    public void Tras_Microsoft_la_marca_la_concede_solo_el_TOTP_de_TALVEG()
    {
        SignInManagerCuentaDesactivada.InicioConcedeMarcaReciente([new Claim("amr", "mfa"), ProveedorMicrosoft], totpEnEstaPeticion: true)
            .Should().BeTrue("el TOTP de TALVEG es una autenticación ante TALVEG, no ante Microsoft");
    }

    private static Func<SecurityStampRefreshingPrincipalContext, Task> Gancho()
    {
        var opciones = new SecurityStampValidatorOptions();
        SignInManagerCuentaDesactivada.ConservarMarcaAutenticacionAlRevalidar(opciones);
        return opciones.OnRefreshingPrincipal!;
    }

    private static SecurityStampRefreshingPrincipalContext Contexto(ClaimsPrincipal actual, ClaimsPrincipal nuevo) =>
        new() { CurrentPrincipal = actual, NewPrincipal = nuevo };

    private static ClaimsPrincipal Principal(string cuenta, string? marca)
    {
        var identidad = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, cuenta)], "Prueba");
        if (marca is not null)
            identidad.AddClaim(new Claim(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion, marca));
        return new ClaimsPrincipal(identidad);
    }
}
