using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SetCookieHeaderValue = Microsoft.Net.Http.Headers.SetCookieHeaderValue;

namespace CaeManager.Web.Tests;

/// <summary>
/// Caducidad de la sesión (ver <see cref="CaducidadSesion"/>): 30 min sin interacción,
/// tope de 12 h desde el inicio que ni el refresco deslizante ni una reemisión con las
/// propiedades del ticket reinician, cookie no persistente y el circuito de Blazor
/// cortado en fallo cerrado. El recorrido de extremo a extremo usa el manejador de
/// cookies real sobre Kestrel con un reloj manual.
/// </summary>
public class CaducidadSesionTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Hsts_dura_un_anyo()
    {
        var servicios = new ServiceCollection();
        CaducidadSesion.ConfigurarHsts(servicios);
        using var proveedor = servicios.BuildServiceProvider();
        proveedor.GetRequiredService<IOptions<HstsOptions>>().Value.MaxAge.Should().Be(TimeSpan.FromDays(365));
    }

    [Theory]
    [InlineData("Production", CookieSecurePolicy.Always)]
    [InlineData("Staging", CookieSecurePolicy.Always)]
    [InlineData("Escaneo", CookieSecurePolicy.Always)]
    [InlineData("Development", CookieSecurePolicy.SameAsRequest)]
    public void Configura_la_cookie(string entorno, CookieSecurePolicy secure)
    {
        var opciones = new CookieAuthenticationOptions();
        CaducidadSesion.Configurar(opciones, Entorno(entorno));
        opciones.ExpireTimeSpan.Should().Be(TimeSpan.FromHours(8));
        opciones.SlidingExpiration.Should().BeTrue();
        opciones.Cookie.SecurePolicy.Should().Be(secure);
        opciones.Cookie.HttpOnly.Should().BeTrue();
        opciones.Cookie.SameSite.Should().NotBe(SameSiteMode.None);
    }

    [Fact]
    public async Task La_emision_y_la_revalidacion_conservan_el_inicio_original()
    {
        var opciones = new CookieAuthenticationOptions();
        // Como el SecurityStampValidator: reemplaza el principal por uno sin la marca.
        opciones.Events.OnValidatePrincipal = contexto =>
        {
            contexto.ReplacePrincipal(new ClaimsPrincipal(new ClaimsIdentity("cookie")));
            return Task.CompletedTask;
        };
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var reloj = new RelojManual(Ahora);
        using var servicios = new ServiceCollection().AddSingleton<TimeProvider>(reloj).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = servicios };
        var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
        var propiedades = new AuthenticationProperties { IsPersistent = true };
        var principal = new ClaimsPrincipal(new ClaimsIdentity([ClaimSid()], "cookie"));
        await opciones.Events.OnSigningIn(new CookieSigningInContext(http, esquema, opciones, principal, propiedades, new CookieOptions()));
        propiedades.Items[CaducidadSesion.MarcaInicio].Should().Be(Marca(Ahora));
        principal.FindFirst(CaducidadSesion.MarcaInicio)!.Value.Should().Be(Marca(Ahora));
        principal.FindFirst(CaducidadSesion.MarcaInteraccion)!.Value.Should().Be(Marca(Ahora));
        propiedades.IsPersistent.Should().BeFalse("ningún camino de inicio de sesión deja una cookie persistente");

        reloj.Ahora = Ahora.AddMinutes(20);
        var validar = new CookieValidatePrincipalContext(http, esquema, opciones, new AuthenticationTicket(principal, propiedades, esquema.Name));
        await opciones.Events.OnValidatePrincipal(validar);
        validar.Principal!.FindFirst(CaducidadSesion.MarcaInicio)!.Value.Should().Be(Marca(Ahora));
        validar.Principal!.FindFirst(CaducidadSesion.MarcaInteraccion)!.Value.Should().Be(Marca(Ahora),
            "una petición cualquiera no es una interacción");

        // RefreshSignInAsync reemite con las propiedades del ticket vigente.
        var renovado = new ClaimsPrincipal(new ClaimsIdentity("cookie"));
        await opciones.Events.OnSigningIn(new CookieSigningInContext(http, esquema, opciones, renovado, propiedades, new CookieOptions()));
        renovado.FindFirst(CaducidadSesion.MarcaInicio)!.Value.Should().Be(Marca(Ahora));
    }

    [Theory]
    [InlineData(719, true)]
    [InlineData(720, false)]
    [InlineData(721, false)]
    public async Task La_cookie_respeta_el_inicio_original_aunque_haya_actividad(int minutos, bool vigente)
    {
        var opciones = new CookieAuthenticationOptions();
        var llamadas = 0;
        opciones.Events.OnValidatePrincipal = _ => { llamadas++; return Task.CompletedTask; };
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var servicios = new ServiceCollection().AddSingleton<TimeProvider>(new RelojManual(Ahora))
            .AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        await using (servicios)
        {
            var http = new DefaultHttpContext { RequestServices = servicios };
            var propiedades = new AuthenticationProperties { IssuedUtc = Ahora.AddMinutes(-1), IsPersistent = true };
            propiedades.Items[CaducidadSesion.MarcaInicio] = Marca(Ahora.AddMinutes(-minutos));
            var principal = new ClaimsPrincipal(new ClaimsIdentity([ClaimSid()], "cookie"));
            var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
            var contexto = new CookieValidatePrincipalContext(http, esquema, opciones, new AuthenticationTicket(principal, propiedades, esquema.Name));
            await opciones.Events.OnValidatePrincipal(contexto);
            (contexto.Principal is not null).Should().Be(vigente);
            llamadas.Should().Be(vigente ? 1 : 0);
            servicios.GetRequiredService<IAuthenticationService>().As<AutenticacionFalsa>().Salidas.Should().Be(vigente ? 0 : 1);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-es-un-numero")]
    [InlineData("-5")]
    public async Task Una_cookie_sin_inicio_legible_se_rechaza(string? marca)
    {
        var opciones = new CookieAuthenticationOptions();
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var servicios = new ServiceCollection().AddSingleton<TimeProvider>(new RelojManual(Ahora))
            .AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        await using (servicios)
        {
            var http = new DefaultHttpContext { RequestServices = servicios };
            var propiedades = new AuthenticationProperties();
            if (marca is not null) propiedades.Items[CaducidadSesion.MarcaInicio] = marca;
            var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
            var contexto = new CookieValidatePrincipalContext(http, esquema, opciones,
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("cookie")), propiedades, esquema.Name));
            await opciones.Events.OnValidatePrincipal(contexto);
            contexto.Principal.Should().BeNull();
        }
    }

    /// <summary>
    /// La cookie emitida antes de la revocación en servidor no lleva identificador de sesión:
    /// se rechaza y se borra en la primera petición, aunque su hora de inicio valga, y sin llegar
    /// al SecurityStampValidator.
    /// </summary>
    [Fact]
    public async Task Una_cookie_sin_identificador_de_sesion_se_rechaza_y_se_borra()
    {
        var opciones = new CookieAuthenticationOptions();
        var llamadas = 0;
        opciones.Events.OnValidatePrincipal = _ => { llamadas++; return Task.CompletedTask; };
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var servicios = new ServiceCollection().AddSingleton<TimeProvider>(new RelojManual(Ahora))
            .AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        await using (servicios)
        {
            var http = new DefaultHttpContext { RequestServices = servicios };
            var propiedades = new AuthenticationProperties { IssuedUtc = Ahora.AddMinutes(-1), IsPersistent = true };
            propiedades.Items[CaducidadSesion.MarcaInicio] = Marca(Ahora.AddMinutes(-5));
            var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
            var contexto = new CookieValidatePrincipalContext(http, esquema, opciones, new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "cookie")), propiedades, esquema.Name));
            await opciones.Events.OnValidatePrincipal(contexto);
            contexto.Principal.Should().BeNull();
            llamadas.Should().Be(0);
            servicios.GetRequiredService<IAuthenticationService>().As<AutenticacionFalsa>().Salidas.Should().Be(1);
        }
    }

    [Fact]
    public async Task El_circuito_sin_identificador_de_sesion_falla_cerrado_sin_consultar_la_base()
    {
        // Sin IVigenciaSesionCuenta registrado: llegar a la base dejaría un aviso de error en el log.
        var registro = new RegistroDeAvisos();
        var servicios = new ServiceCollection().BuildServiceProvider();
        using var proveedor = new ProveedorAutenticacionRevalidada(new FabricaDeRegistro(registro),
            servicios.GetRequiredService<IServiceScopeFactory>(), Options.Create(new SecurityStampValidatorOptions()), new RelojManual(Ahora));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(CaducidadSesion.MarcaInicio, Marca(Ahora.AddMinutes(-5)))], "cookie"));
        var metodo = typeof(ProveedorAutenticacionRevalidada).GetMethod("ValidateAuthenticationStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        (await (Task<bool>)metodo.Invoke(proveedor, [new AuthenticationState(principal), CancellationToken.None])!).Should().BeFalse();
        proveedor.SesionInvalidada.Should().BeTrue();
        registro.Avisos.Should().Be(0);
    }

    private static Claim ClaimSid() =>
        new(CaeManager.Infrastructure.Identity.SignInManagerCuentaDesactivada.ClaimSid, Guid.NewGuid().ToString("N"));

    public enum Reemision { SoloSenales, ConPropiedadesDelTicket }

    /// <summary>
    /// Manejador de cookies real, con interacción cada 20 min, sin memoria compartida y sin
    /// otra petición en más de ocho horas. A las 11 h 59 min sigue
    /// valiendo y a las 12 h 1 min, con la cookie más reciente, se rechaza y se borra.
    /// </summary>
    [Theory]
    [InlineData(Reemision.SoloSenales)]
    [InlineData(Reemision.ConPropiedadesDelTicket)]
    public async Task Reemitir_la_cookie_no_reinicia_el_tope_de_doce_horas(Reemision reemision)
    {
        var reloj = new RelojManual(Ahora);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(reloj);
        var sid = ClaimSid();
        builder.Services.AddAuthentication("aplicacion").AddCookie("aplicacion");
        builder.Services.Configure<CookieAuthenticationOptions>("aplicacion",
            opciones => CaducidadSesion.Configurar(opciones, builder.Environment));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapGet("/entrar", (HttpContext contexto) => contexto.SignInAsync("aplicacion",
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), sid], "aplicacion")),
            new AuthenticationProperties { IsPersistent = true }));
        app.MapGet("/refrescar", async (HttpContext contexto) =>
        {
            var actual = await contexto.AuthenticateAsync("aplicacion");
            await contexto.SignInAsync("aplicacion",
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), sid], "aplicacion")), actual.Properties);
        });
        app.MapGet("/yo", (HttpContext contexto) => contexto.User.Identity?.IsAuthenticated == true
            ? Results.Text(contexto.User.FindFirst(CaducidadSesion.MarcaInicio)?.Value)
            : Results.Unauthorized());
        app.MapPost(CaducidadSesion.RutaSenalInteraccion, () => Results.NoContent());
        await app.StartAsync();
        using var manejador = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var cliente = new HttpClient(manejador) { BaseAddress = new Uri(app.Urls.Single()) };

        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;

        async Task InteractuarHasta(DateTimeOffset destino)
        {
            while (reloj.Ahora < destino)
            {
                var siguiente = reloj.Ahora.AddMinutes(20);
                reloj.Ahora = siguiente < destino ? siguiente : destino;
                using var senal = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
                cookie = ConActividad(cookie, senal);
            }
        }

        await InteractuarHasta(Ahora.AddHours(5));
        if (reemision == Reemision.ConPropiedadesDelTicket)
        {
            using var renovacion = await Pedir(cliente, "/refrescar", cookie);
            renovacion.StatusCode.Should().Be(HttpStatusCode.OK);
            cookie = CookieDe(renovacion)!;
        }

        await InteractuarHasta(Ahora.AddMinutes(719));
        using (var antes = await Pedir(cliente, "/yo", cookie))
        {
            antes.StatusCode.Should().Be(HttpStatusCode.OK);
            (await antes.Content.ReadAsStringAsync()).Should().Be(Marca(Ahora), "la hora de inicio es la del primer inicio de sesión");
            cookie = CookieDe(antes) ?? cookie;
        }

        reloj.Ahora = Ahora.AddMinutes(721);
        using var despues = await Pedir(cliente, "/yo", cookie);
        despues.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ComprobarBorradoDeAplicacion(despues);
    }

    [Theory]
    [InlineData(719, true)]
    [InlineData(720, false)]
    [InlineData(721, false)]
    [InlineData(-1, false)]
    public void El_principal_vale_menos_de_doce_horas_desde_el_inicio(int minutos, bool vigente) =>
        CaducidadSesion.EsVigente(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(CaducidadSesion.MarcaInicio, Marca(Ahora.AddMinutes(-minutos)))], "cookie")), Ahora).Should().Be(vigente);

    [Fact]
    public async Task El_circuito_caducado_falla_cerrado_sin_consultar_la_base()
    {
        // Sin IVigenciaSesionCuenta registrado: llegar a la base dejaría un aviso de error en el log.
        var registro = new RegistroDeAvisos();
        var servicios = new ServiceCollection().BuildServiceProvider();
        using var proveedor = new ProveedorAutenticacionRevalidada(new FabricaDeRegistro(registro),
            servicios.GetRequiredService<IServiceScopeFactory>(), Options.Create(new SecurityStampValidatorOptions()), new RelojManual(Ahora));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(CaducidadSesion.MarcaInicio, Marca(Ahora.AddMinutes(-721)))], "cookie"));
        var metodo = typeof(ProveedorAutenticacionRevalidada).GetMethod("ValidateAuthenticationStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var resultado = (Task<bool>)metodo.Invoke(proveedor, [new AuthenticationState(principal), CancellationToken.None])!;
        (await resultado).Should().BeFalse();
        proveedor.SesionInvalidada.Should().BeTrue();
        registro.Avisos.Should().Be(0);
    }

    [Fact]
    public async Task El_circuito_sin_hora_de_inicio_falla_cerrado()
    {
        // Sin IVigenciaSesionCuenta registrado: llegar a la base dejaría un aviso de error en el log.
        var registro = new RegistroDeAvisos();
        var servicios = new ServiceCollection().BuildServiceProvider();
        using var proveedor = new ProveedorAutenticacionRevalidada(new FabricaDeRegistro(registro),
            servicios.GetRequiredService<IServiceScopeFactory>(), Options.Create(new SecurityStampValidatorOptions()), new RelojManual(Ahora));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "cookie"));
        var metodo = typeof(ProveedorAutenticacionRevalidada).GetMethod("ValidateAuthenticationStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        (await (Task<bool>)metodo.Invoke(proveedor, [new AuthenticationState(principal), CancellationToken.None])!).Should().BeFalse();
        proveedor.SesionInvalidada.Should().BeTrue();
        registro.Avisos.Should().Be(0);
    }

    /// <summary>
    /// Manejador de cookies real. Las peticiones corrientes, también las que reemiten la
    /// cookie deslizante pasada la mitad de su vida, no mueven el plazo; la señal sí, y
    /// deja el plazo completo por delante aunque llegue justo antes de agotarse.
    /// </summary>
    [Fact]
    public async Task Solo_la_senal_de_interaccion_mueve_el_plazo_de_inactividad()
    {
        var (app, cliente, reloj) = await ArrancarAsync();
        await using var _ = app;
        var entrada = await cliente.GetAsync("/entrar");
        entrada.Headers.GetValues("Set-Cookie").Should().ContainSingle(c => c.StartsWith(".AspNetCore.aplicacion=", StringComparison.Ordinal))
            .Which.Should().NotContain("expires", "la cookie no persistente termina al cerrar el navegador");
        var cookie = CookieDe(entrada)!;

        reloj.Ahora = Ahora.AddMinutes(29);
        using (var senal = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post))
        {
            senal.StatusCode.Should().Be(HttpStatusCode.OK);
            cookie = ConActividad(cookie, senal);
        }

        reloj.Ahora = Ahora.AddMinutes(58);
        using (var peticion = await Pedir(cliente, "/yo", cookie))
        {
            peticion.StatusCode.Should().Be(HttpStatusCode.OK, "han pasado 29 min desde la última señal");
            cookie = CookieDe(peticion) ?? cookie;
        }

        reloj.Ahora = Ahora.AddMinutes(59);
        using var caducada = await Pedir(cliente, "/yo", cookie);
        caducada.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "una petición corriente no es interacción");
        ComprobarBorradoDeAplicacion(caducada);
    }

    [Fact]
    public async Task Cerrar_sesion_encadena_el_delegado_y_borra_la_marca_con_los_atributos_de_emision()
    {
        var salidas = 0;
        var (app, cliente, _) = await ArrancarAsync(configurar: opciones =>
        {
            opciones.Cookie.Path = "/prueba";
            opciones.Cookie.Domain = "ejemplo.test";
            opciones.Events.OnSigningOut = _ =>
            {
                salidas++;
                return Task.CompletedTask;
            };
        });
        await using var servidor = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;
        using var senal = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
        using var salida = await Pedir(cliente, "/salir", ConActividad(cookie, senal), HttpMethod.Post);

        salida.StatusCode.Should().Be(HttpStatusCode.OK);
        salidas.Should().Be(1);
        ComprobarBorradoDeAplicacion(salida);
        var emitida = SetCookieHeaderValue.Parse(senal.Headers.GetValues("Set-Cookie").Single());
        var borrada = SetCookieHeaderValue.Parse(salida.Headers.GetValues("Set-Cookie").Should()
            .ContainSingle(c => c.StartsWith("Talveg.ActividadSesion=", StringComparison.Ordinal)).Which);
        borrada.Expires.Should().Be(DateTimeOffset.UnixEpoch);
        borrada.Value.ToString().Should().BeEmpty();
        borrada.Path.Should().Be(emitida.Path);
        borrada.Domain.Should().Be(emitida.Domain);
        borrada.HttpOnly.Should().Be(emitida.HttpOnly);
        borrada.Secure.Should().Be(emitida.Secure);
        borrada.SameSite.Should().Be(emitida.SameSite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_senal_durante_la_activacion_cuenta_sin_renovar_ni_borrar_la_cookie_al_reejecutar(bool rechazar)
    {
        bool? renovacionSolicitada = null;
        bool? principalRechazado = null;
        async Task Validador(CookieValidatePrincipalContext contexto)
        {
            var reejecucion = contexto.Request.Path == "/not-found";
            await RevalidarSello(contexto, revocada: reejecucion && rechazar);
            if (reejecucion)
            {
                renovacionSolicitada = contexto.ShouldRenew;
                principalRechazado = contexto.Principal is null;
            }
        }

        var (app, cliente, reloj) = await ArrancarAsync(Validador, claimsExtra:
            [new Claim(TenantClaimsPrincipalFactory.TipoClaimRequiereActivacion, "true")], conPaginasDeEstado: true);
        await using var servidor = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddSeconds(61);

        using var respuesta = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);

        respuesta.StatusCode.Should().Be(HttpStatusCode.BadRequest, "el POST reejecutado en /not-found no lleva token antifalsificación");
        renovacionSolicitada.Should().Be(!rechazar, "el nuevo ámbito vuelve a validar el sello tras 61 segundos");
        principalRechazado.Should().Be(rechazar);
        CookieDe(respuesta).Should().BeNull("solo Items conserva que /not-found empezó como señal, tanto al renovar como al borrar");
        ConActividad(cookie, respuesta);
    }

    [Fact]
    public async Task Otra_instancia_solo_admite_la_marca_protegida_de_la_misma_sesion()
    {
        var claves = new EphemeralDataProtectionProvider();
        var (primera, origen, reloj) = await ArrancarAsync(proteccion: claves);
        await using var appOrigen = primera;
        var (segunda, destino, otroReloj) = await ArrancarAsync(proteccion: claves);
        await using var appDestino = segunda;
        var propia = CookieDe(await origen.GetAsync("/entrar"))!;
        var ajena = CookieDe(await destino.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddMinutes(29);
        using var senal = await Pedir(origen, CaducidadSesion.RutaSenalInteraccion, propia, HttpMethod.Post);
        var conMarca = ConActividad(propia, senal);
        var marca = conMarca.Split("; ")[1];

        otroReloj.Ahora = Ahora.AddMinutes(58);
        (await Pedir(destino, "/yo", propia)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Pedir(destino, "/yo", ajena + "; " + marca)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Pedir(destino, "/yo", conMarca[..^8])).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Pedir(destino, "/yo", conMarca)).StatusCode.Should().Be(HttpStatusCode.OK);
        otroReloj.Ahora = Ahora.AddMinutes(59);
        (await Pedir(destino, "/yo", conMarca)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Una_marca_futura_se_ignora_sin_invalidar_un_ticket_aun_vigente()
    {
        var claves = new EphemeralDataProtectionProvider();
        var (primera, origen, reloj) = await ArrancarAsync(proteccion: claves);
        await using var appOrigen = primera;
        var (segunda, destino, otroReloj) = await ArrancarAsync(proteccion: claves);
        await using var appDestino = segunda;
        var cookie = CookieDe(await origen.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddMinutes(20);
        using var senal = await Pedir(origen, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
        otroReloj.Ahora = Ahora.AddMinutes(19);

        using var respuesta = await Pedir(destino, "/yo", ConActividad(cookie, senal));
        respuesta.StatusCode.Should().Be(HttpStatusCode.OK, "si la marca futura llegara a SigueActiva, rechazaría la sesión");
    }

    private static async Task<string> SoloSenalesTrasOchoHoras(HttpClient cliente, RelojManual reloj)
    {
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;
        // Una señal cada 29 minutos, dentro del plazo máximo, y la última justo antes de que venza el ticket.
        for (var minuto = 29; minuto < 479 + 29; minuto += 29)
        {
            reloj.Ahora = Ahora.AddMinutes(Math.Min(minuto, 479));
            using var senal = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
            cookie = ConActividad(cookie, senal);
        }

        reloj.Ahora = Ahora.AddMinutes(481);
        return cookie;
    }

    [Fact]
    public async Task Solo_la_revalidacion_renueva_por_ocho_horas_el_ticket_reactivado()
    {
        var (app, cliente, reloj) = await ArrancarAsync(contexto => RevalidarSello(contexto, revocada: false),
            configurar: opciones => OmitirRevalidacionDeStampEnRuta.Configurar(opciones, "/Error"));
        await using var servidor = app;
        var cookie = await SoloSenalesTrasOchoHoras(cliente, reloj);

        using var error = await Pedir(cliente, "/Error", cookie);
        error.StatusCode.Should().Be(HttpStatusCode.OK);
        CookieDe(error).Should().BeNull("en /Error no se revalida el sello");

        using var respuesta = await Pedir(cliente, "/yo", cookie);
        respuesta.StatusCode.Should().Be(HttpStatusCode.OK);
        var renovada = CookieDe(respuesta);
        renovada.Should().NotBeNullOrEmpty();
        var propiedades = Formato(app).Unprotect(renovada!.Split('=')[1])!.Properties;
        propiedades.IssuedUtc.Should().Be(reloj.Ahora);
        (propiedades.ExpiresUtc - propiedades.IssuedUtc).Should().Be(TimeSpan.FromHours(8));
    }

    [Theory]
    [InlineData(true, 8, HttpStatusCode.OK)]
    [InlineData(false, 8, HttpStatusCode.Unauthorized)]
    [InlineData(true, 7, HttpStatusCode.Unauthorized)]
    public async Task La_lectura_solo_reactiva_el_ticket_renovable_de_ocho_horas_y_no_lo_desliza(
        bool permitirRefresco, int horas, HttpStatusCode esperado)
    {
        // Sin validador ni la protección adicional de /Error, para aislar OnCheckSlidingExpiration.
        var (app, cliente, reloj) = await ArrancarAsync();
        await using var servidor = app;
        var cookie = await SoloSenalesTrasOchoHoras(cliente, reloj);
        var partes = cookie.Split("; ");
        var formato = Formato(app);
        var ticket = formato.Unprotect(partes[0].Split('=')[1])!;
        ticket.Properties.AllowRefresh = permitirRefresco;
        ticket.Properties.ExpiresUtc = Ahora.AddHours(horas);

        using var respuesta = await Pedir(cliente, "/yo", $".AspNetCore.aplicacion={formato.Protect(ticket)}; {partes[1]}");
        respuesta.StatusCode.Should().Be(esperado);
        CookieDe(respuesta).Should().BeNull("sin revalidación no se renueva un ticket reactivado");
    }

    [Fact]
    public async Task Una_senal_tardia_no_revive_la_sesion_ni_cuenta_por_get()
    {
        var (app, cliente, reloj) = await ArrancarAsync();
        await using var _ = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;

        reloj.Ahora = Ahora.AddMinutes(20);
        using (var get = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie))
        {
            get.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
            cookie = CookieDe(get) ?? cookie;
        }

        reloj.Ahora = Ahora.AddMinutes(30);
        using var tardia = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
        tardia.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        tardia.Headers.Contains("Set-Cookie").Should().BeFalse();
        using var despues = await Pedir(cliente, "/yo", cookie);
        despues.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Al desplegar, la cookie vigente aún no lleva marca de interacción: no se cierra esa sesión.</summary>
    [Fact]
    public async Task La_cookie_anterior_a_la_marca_de_interaccion_la_recibe_sin_cerrar_la_sesion()
    {
        var opciones = new CookieAuthenticationOptions();
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var actividad = new ActividadSesiones();
        await using var servicios = new ServiceCollection().AddSingleton<TimeProvider>(new RelojManual(Ahora))
            .AddSingleton(actividad).AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = servicios };
        var propiedades = new AuthenticationProperties { IssuedUtc = Ahora.AddHours(-6), IsPersistent = true };
        propiedades.Items[CaducidadSesion.MarcaInicio] = Marca(Ahora.AddHours(-6));
        var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
        var contexto = new CookieValidatePrincipalContext(http, esquema, opciones,
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([ClaimSid()], "cookie")), propiedades, esquema.Name));

        await opciones.Events.OnValidatePrincipal(contexto);

        contexto.Principal.Should().NotBeNull();
        propiedades.Items[CaducidadSesion.MarcaInteraccion].Should().Be(Marca(Ahora));
        propiedades.IsPersistent.Should().BeFalse("la cookie anterior deja de ser persistente en su siguiente reemisión");
        contexto.ShouldRenew.Should().BeFalse("en /Error no se reemite: lo guarda la siguiente revalidación del sello");
    }

    [Theory]
    [InlineData("same-site")]
    [InlineData("cross-site")]
    [InlineData(null)]
    public async Task Una_senal_de_otro_origen_no_mueve_el_plazo(string? sitio)
    {
        var (app, cliente, reloj) = await ArrancarAsync();
        await using var _ = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;

        reloj.Ahora = Ahora.AddMinutes(20);
        using (var ajena = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post, sitio))
            cookie = CookieDe(ajena) ?? cookie;

        reloj.Ahora = Ahora.AddMinutes(31);
        using var despues = await Pedir(cliente, "/yo", cookie);
        despues.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// Respuestas cruzadas: el último <c>Set-Cookie</c> puede ser el de una petición que salió
    /// antes de la señal. La marca anotada en el servidor impide que eso cierre la sesión.
    /// </summary>
    [Fact]
    public async Task La_cookie_con_la_marca_retrasada_vale_si_la_senal_esta_anotada()
    {
        var (app, cliente, reloj) = await ArrancarAsync();
        await using var _ = app;
        var cookieAntigua = CookieDe(await cliente.GetAsync("/entrar"))!;

        reloj.Ahora = Ahora.AddMinutes(29);
        (await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookieAntigua, HttpMethod.Post)).Dispose();

        reloj.Ahora = Ahora.AddMinutes(31);
        using var cruzada = await Pedir(cliente, "/yo", cookieAntigua);
        cruzada.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// El validador falso aplica la regla del <c>SecurityStampValidator</c>: revalida sin
    /// <c>IssuedUtc</c> o pasado el intervalo, y al revalidar reemplaza el principal por uno sin
    /// las marcas. Señales cada 50 s, menos que el intervalo, no aplazan esa revalidación, y la
    /// reemisión que sigue a una revalidación correcta conserva las marcas.
    /// </summary>
    private static Task RevalidarSello(CookieValidatePrincipalContext contexto, bool revocada)
    {
        var ahora = contexto.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (contexto.Properties.IssuedUtc is { } emitida && ahora - emitida <= TimeSpan.FromSeconds(60))
            return Task.CompletedTask;
        if (revocada)
        {
            contexto.RejectPrincipal();
            return contexto.HttpContext.SignOutAsync(contexto.Scheme.Name);
        }
        contexto.ReplacePrincipal(new ClaimsPrincipal(new ClaimsIdentity(
            contexto.Principal!.Claims.Where(c => c.Type is not (CaducidadSesion.MarcaInicio or CaducidadSesion.MarcaInteraccion)), "aplicacion")));
        contexto.ShouldRenew = true;
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Las_senales_seguidas_no_aplazan_la_revalidacion_del_sello()
    {
        var revocada = false;
        var (app, cliente, reloj) = await ArrancarAsync(contexto => RevalidarSello(contexto, revocada));
        await using var _ = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;

        reloj.Ahora = Ahora.AddSeconds(50);
        using (var viva = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post))
            cookie = ConActividad(cookie, viva);

        reloj.Ahora = Ahora.AddSeconds(70);
        using (var conMarcas = await Pedir(cliente, "/yo", cookie))
        {
            conMarcas.StatusCode.Should().Be(HttpStatusCode.OK, "la reemisión tras revalidar conserva las marcas");
            cookie = CookieDe(conMarcas)!;
        }

        revocada = true;
        reloj.Ahora = Ahora.AddSeconds(100);
        using var rechazada = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);
        rechazada.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        rechazada.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    /// <summary>
    /// Una copia de la cookie sin marca se puede presentar otra vez sin aceptar la renovada: el
    /// plazo cuenta desde la primera vez que se vio, no desde cada presentación.
    /// </summary>
    [Fact]
    public async Task Volver_a_presentar_la_cookie_sin_marca_no_renueva_el_plazo()
    {
        var opciones = new CookieAuthenticationOptions();
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        var reloj = new RelojManual(Ahora);
        await using var servicios = new ServiceCollection().AddSingleton<TimeProvider>(reloj)
            .AddSingleton(new ActividadSesiones()).AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        var sid = ClaimSid();
        var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));

        async Task<CookieValidatePrincipalContext> PresentarAsync()
        {
            var propiedades = new AuthenticationProperties { IssuedUtc = Ahora.AddHours(-6) };
            propiedades.Items[CaducidadSesion.MarcaInicio] = Marca(Ahora.AddHours(-6));
            var contexto = new CookieValidatePrincipalContext(new DefaultHttpContext { RequestServices = servicios }, esquema, opciones,
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([sid], "cookie")), propiedades, esquema.Name));
            await opciones.Events.OnValidatePrincipal(contexto);
            return contexto;
        }

        (await PresentarAsync()).Principal.Should().NotBeNull();

        reloj.Ahora = Ahora.AddMinutes(29);
        var segunda = await PresentarAsync();
        segunda.Principal.Should().NotBeNull();
        segunda.Properties.Items[CaducidadSesion.MarcaInteraccion].Should().Be(Marca(Ahora));

        reloj.Ahora = Ahora.AddMinutes(30);
        (await PresentarAsync()).Principal.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-es-un-numero")]
    [InlineData("-5")]
    public async Task Una_cookie_con_marca_de_interaccion_ilegible_se_rechaza(string marca)
    {
        var opciones = new CookieAuthenticationOptions();
        CaducidadSesion.Configurar(opciones, Entorno("Production"));
        await using var servicios = new ServiceCollection().AddSingleton<TimeProvider>(new RelojManual(Ahora))
            .AddSingleton<IAuthenticationService, AutenticacionFalsa>().BuildServiceProvider();
        var propiedades = new AuthenticationProperties();
        propiedades.Items[CaducidadSesion.MarcaInicio] = Marca(Ahora.AddMinutes(-5));
        propiedades.Items[CaducidadSesion.MarcaInteraccion] = marca;
        var esquema = new AuthenticationScheme("aplicacion", null, typeof(CookieAuthenticationHandler));
        var contexto = new CookieValidatePrincipalContext(new DefaultHttpContext { RequestServices = servicios }, esquema, opciones,
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([ClaimSid()], "cookie")), propiedades, esquema.Name));

        await opciones.Events.OnValidatePrincipal(contexto);

        contexto.Principal.Should().BeNull();
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, false)]
    [InlineData(31, false)]
    [InlineData(-1, false)]
    public void El_principal_sigue_activo_menos_de_treinta_minutos_desde_la_interaccion(int minutos, bool activa) =>
        CaducidadSesion.SigueActiva(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(CaducidadSesion.MarcaInteraccion, Marca(Ahora.AddMinutes(-minutos)))], "cookie")), null, Ahora).Should().Be(activa);

    /// <summary>El plazo del ticket manda; un dato que no se entiende nunca da más de 30 minutos.</summary>
    [Theory]
    [InlineData("10", 9, true)]
    [InlineData("10", 10, false)]
    [InlineData("20", 19, true)]
    [InlineData("20", 20, false)]
    [InlineData("30", 29, true)]
    [InlineData("31", 30, false)]
    [InlineData("480", 29, true)]
    [InlineData("480", 30, false)]
    [InlineData("4", 29, true)]
    [InlineData("4", 30, false)]
    [InlineData("no-es-un-numero", 31, false)]
    [InlineData("-45", 31, false)]
    [InlineData("99999999999", 31, false)]
    [InlineData("", 31, false)]
    public void El_plazo_es_el_del_Tenant_y_uno_invalido_vale_treinta_minutos(string plazo, int minutos, bool activa) =>
        CaducidadSesion.SigueActiva(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(CaducidadSesion.MarcaInteraccion, Marca(Ahora.AddMinutes(-minutos))),
            new Claim(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, plazo),
        ], "cookie")), null, Ahora).Should().Be(activa);

    /// <summary>
    /// La revalidación trae un plazo más corto del Tenant. La señal que la dispara no salva
    /// una sesión que con ese plazo ya había caducado.
    /// </summary>
    [Theory]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public async Task La_senal_no_salva_la_sesion_vencida_con_el_plazo_nuevo(int minutos, bool renueva)
    {
        Task Validador(CookieValidatePrincipalContext contexto)
        {
            contexto.ReplacePrincipal(new ClaimsPrincipal(new ClaimsIdentity(
                contexto.Principal!.Claims
                    .Where(c => c.Type is not (CaducidadSesion.MarcaInicio or CaducidadSesion.MarcaInteraccion))
                    .Append(new Claim(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, "5")), "aplicacion")));
            contexto.ShouldRenew = true;
            return Task.CompletedTask;
        }
        var (app, cliente, reloj) = await ArrancarAsync(Validador);
        await using var _ = app;
        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddMinutes(minutos);

        using var respuesta = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, cookie, HttpMethod.Post);

        respuesta.StatusCode.Should().Be(renueva ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        CookieDe(respuesta).Should().BeNull();
        respuesta.Headers.Contains("Set-Cookie").Should().Be(renueva);
    }

    [Fact]
    public async Task Al_recargar_tras_veinte_minutos_la_marca_del_circuito_aporta_el_plazo_ampliado_del_Tenant()
    {
        var (app, cliente, reloj) = await ArrancarAsync(RevalidarConTreintaMinutos, [new Claim(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, "10")]);
        await using var _ = app;
        var ticket = CookieDe(await cliente.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddMinutes(1);
        using var senal = await Pedir(cliente, CaducidadSesion.RutaSenalInteraccion, ticket, HttpMethod.Post);
        CookieDe(senal).Should().BeNull("la señal solo emite la marca, el ticket sigue con diez minutos");
        var conMarca = ConActividad(ticket, senal);

        reloj.Ahora = reloj.Ahora.AddMinutes(20);
        (await Pedir(cliente, "/yo", ticket)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Pedir(cliente, "/yo", conMarca)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>El Tenant pasó de diez a treinta minutos después de emitir el ticket: el principal releído trae ya el nuevo.</summary>
    private static Task RevalidarConTreintaMinutos(CookieValidatePrincipalContext contexto)
    {
        const string tipo = TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad;
        var claims = contexto.Principal!.Claims.Where(c => c.Type != tipo).Append(new Claim(tipo, "30"));
        contexto.ReplacePrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "aplicacion")));
        contexto.ShouldRenew = true;
        return Task.CompletedTask;
    }

    /// <summary>Una marca con un plazo que el ajuste ya no admite cuenta como actividad, pero no aporta su plazo.</summary>
    [Theory]
    [InlineData(30, 25, HttpStatusCode.OK)]
    [InlineData(480, 9, HttpStatusCode.OK)]
    [InlineData(480, 25, HttpStatusCode.Unauthorized)]
    public async Task La_marca_de_actividad_no_aporta_un_plazo_fuera_del_rango_vigente(int plazo, int minutos, HttpStatusCode esperado)
    {
        var (app, cliente, reloj) = await ArrancarAsync(
            RevalidarConTreintaMinutos, [new Claim(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, "10")]);
        await using var _ = app;
        var ticket = CookieDe(await cliente.GetAsync("/entrar"))!;
        var momento = Ahora.AddMinutes(1);
        var opciones = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("aplicacion");
        var sid = SignInManagerCuentaDesactivada.LeerSid(Formato(app).Unprotect(ticket.Split('=', 2)[1])!.Principal);
        var marca = opciones.DataProtectionProvider!.CreateProtector("Talveg.ActividadSesion.v1", opciones.Cookie.Name!)
            .Protect(JsonSerializer.Serialize(new { Sid = sid, Inicio = Ahora, Momento = momento, Minutos = plazo }));

        reloj.Ahora = momento.AddMinutes(minutos);

        (await Pedir(cliente, "/yo", $"{ticket}; Talveg.ActividadSesion={marca}")).StatusCode.Should().Be(esperado);
    }

    /// <summary>La cookie aplica el plazo del Tenant igual que el circuito, en las dos direcciones.</summary>
    [Theory]
    [InlineData("10", 9, HttpStatusCode.OK)]
    [InlineData("10", 11, HttpStatusCode.Unauthorized)]
    [InlineData("30", 29, HttpStatusCode.OK)]
    [InlineData("30", 31, HttpStatusCode.Unauthorized)]
    [InlineData("480", 29, HttpStatusCode.OK)] // Un ticket emitido con un máximo anterior.
    [InlineData("480", 31, HttpStatusCode.Unauthorized)]
    public async Task La_cookie_aplica_el_plazo_del_Tenant(string plazo, int minutos, HttpStatusCode esperado)
    {
        var (app, cliente, reloj) = await ArrancarAsync(claimsExtra:
            [new Claim(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, plazo)]);
        await using var _ = app;

        var cookie = CookieDe(await cliente.GetAsync("/entrar"))!;
        reloj.Ahora = Ahora.AddMinutes(minutos);

        (await Pedir(cliente, "/yo", cookie)).StatusCode.Should().Be(esperado);
    }

    [Theory]
    [InlineData(30, 30, 20, false, false, true)]   // Plazo igual: sigue.
    [InlineData(30, 5, 6, false, false, false)]    // Plazo reducido y ya vencido: se corta.
    [InlineData(30, 5, 4, false, false, true)]     // Plazo reducido sin vencer: sigue.
    [InlineData(30, 30, 20, false, true, false)]   // Activación nueva: se corta.
    [InlineData(30, 30, 20, true, true, true)]     // Ya en activación: la está resolviendo.
    public void El_circuito_toma_el_ajuste_vigente_del_Tenant(
        int plazoDelCircuito, int plazoVigente, int minutos, bool activacionEnCircuito, bool activacionVigente, bool admitido)
    {
        Claim[] Claims(int plazo, bool activacion) =>
        [
            new(CaducidadSesion.MarcaInteraccion, Ahora.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            new(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, plazo.ToString(CultureInfo.InvariantCulture)),
            .. activacion ? [new Claim(TenantClaimsPrincipalFactory.TipoClaimRequiereActivacion, "true")] : Array.Empty<Claim>(),
        ];

        CaducidadSesion.CircuitoAdmitido(
                new ClaimsPrincipal(new ClaimsIdentity(Claims(plazoDelCircuito, activacionEnCircuito), "aplicacion")),
                new ClaimsPrincipal(new ClaimsIdentity(Claims(plazoVigente, activacionVigente), "aplicacion")),
                null,
                Ahora.AddMinutes(minutos))
            .Should().Be(admitido);
    }

    [Fact]
    public void Sin_marca_de_interaccion_cuenta_el_inicio_de_sesion() =>
        CaducidadSesion.SigueActiva(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(CaducidadSesion.MarcaInicio, Marca(Ahora.AddMinutes(-31)))], "cookie")), null, Ahora).Should().BeFalse();

    /// <summary>
    /// El principal del circuito se queda como al conectarse. Solo la señal anotada lo
    /// mantiene vivo: el circuito abierto, por sí mismo, caduca sin consultar la base.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(31, false)]
    [InlineData(29, null)]
    public async Task El_circuito_abierto_caduca_sin_senal_aunque_siga_conectado(int? minutosDesdeSenal, bool? vigente)
    {
        var sid = Guid.NewGuid();
        var actividad = new ActividadSesiones();
        if (minutosDesdeSenal is { } minutos)
            actividad.Anotar(sid, Ahora.AddMinutes(-minutos));
        var registro = new RegistroDeAvisos();
        var servicios = new ServiceCollection().BuildServiceProvider();
        using var proveedor = new ProveedorAutenticacionRevalidada(new FabricaDeRegistro(registro),
            servicios.GetRequiredService<IServiceScopeFactory>(), Options.Create(new SecurityStampValidatorOptions()),
            new RelojManual(Ahora), actividad);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "1"),
                new Claim(CaeManager.Infrastructure.Identity.SignInManagerCuentaDesactivada.ClaimSid, sid.ToString("N")),
                new Claim(CaducidadSesion.MarcaInicio, Marca(Ahora.AddMinutes(-90))),
                new Claim(CaducidadSesion.MarcaInteraccion, Marca(Ahora.AddMinutes(-60))),
            ], "cookie"));
        var metodo = typeof(ProveedorAutenticacionRevalidada).GetMethod("ValidateAuthenticationStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        if (vigente == false)
        {
            (await (Task<bool>)metodo.Invoke(proveedor, [new AuthenticationState(principal), CancellationToken.None])!).Should().BeFalse();
            proveedor.SesionInvalidada.Should().BeTrue();
            registro.Avisos.Should().Be(0);
            return;
        }

        // Con señal reciente, pasa el plazo y llega a consultar el sello: aquí, sin IVigenciaSesionCuenta
        // registrado, ese paso falla cerrado con un aviso, que es lo que distingue los dos caminos.
        (await (Task<bool>)metodo.Invoke(proveedor, [new AuthenticationState(principal), CancellationToken.None])!).Should().BeFalse();
        registro.Avisos.Should().Be(1);
    }

    [Fact]
    public void El_registro_de_actividad_retira_las_sesiones_ya_caducadas()
    {
        var actividad = new ActividadSesiones();
        var antigua = Guid.NewGuid();
        var reciente = Guid.NewGuid();
        actividad.Anotar(antigua, Ahora.AddHours(-13));
        actividad.Anotar(reciente, Ahora.AddHours(-1));

        for (var i = 0; i < 1024; i++)
            actividad.Anotar(Guid.NewGuid(), Ahora);

        actividad.Leer(antigua).Should().BeNull();
        actividad.Leer(reciente).Should().Be(Ahora.AddHours(-1));
    }

    private static async Task<(WebApplication App, HttpClient Cliente, RelojManual Reloj)> ArrancarAsync(
        Func<CookieValidatePrincipalContext, Task>? validador = null, Claim[]? claimsExtra = null,
        IDataProtectionProvider? proteccion = null, bool conPaginasDeEstado = false,
        Action<CookieAuthenticationOptions>? configurar = null)
    {
        var reloj = new RelojManual(Ahora);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(reloj);
        var sid = ClaimSid();
        builder.Services.AddAuthentication("aplicacion").AddCookie("aplicacion");
        builder.Services.AddSingleton<ActividadSesiones>();
        if (proteccion is not null)
            builder.Services.AddSingleton(proteccion);
        if (conPaginasDeEstado)
        {
            builder.Services.AddRazorComponents();
            builder.Services.AddAntiforgery();
            builder.Services.AddAuthorization();
        }
        builder.Services.Configure<CookieAuthenticationOptions>("aplicacion", opciones =>
        {
            if (validador is not null)
                opciones.Events.OnValidatePrincipal = validador;
            configurar?.Invoke(opciones);
            CaducidadSesion.Configurar(opciones, builder.Environment);
        });
        var app = builder.Build();
        if (conPaginasDeEstado)
            app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.UseAuthentication();
        if (conPaginasDeEstado)
        {
            // Forzar OnStarting (la renovación diferida) antes de que las páginas de estado
            // restauren la ruta original. El borrado ya ocurre al rechazar en /not-found.
            app.Use(async (contexto, siguiente) =>
            {
                await siguiente(contexto);
                if (contexto.Request.Path == "/not-found")
                    await contexto.Response.StartAsync();
            });
            app.UseCuentaAMedioActivarSinAcceso();
            app.UseAuthorization();
            app.UseRechazoDeAntiforgeryReejecutado();
            app.UseAntiforgery();
            app.MapRazorComponents<RechazoDeAntiforgeryEnPostDeCuentaTests.PaginaNoEncontradaPrueba>();
        }
        app.MapGet("/entrar", (HttpContext contexto) => contexto.SignInAsync("aplicacion",
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), sid, .. claimsExtra ?? []], "aplicacion")),
            new AuthenticationProperties { IsPersistent = true }));
        app.MapPost("/salir", (HttpContext contexto) => contexto.SignOutAsync("aplicacion"));
        app.MapGet("/Error", (HttpContext contexto) => contexto.User.Identity?.IsAuthenticated == true ? Results.Ok() : Results.Unauthorized());
        app.MapGet("/yo", (HttpContext contexto) => contexto.User.Identity?.IsAuthenticated == true ? Results.Ok() : Results.Unauthorized());
        app.MapPost(CaducidadSesion.RutaSenalInteraccion, (HttpContext contexto) =>
            contexto.User.Identity?.IsAuthenticated == true ? Results.Ok() : Results.Unauthorized());
        await app.StartAsync();
        var cliente = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        return (app, cliente, reloj);
    }

    private static async Task<HttpResponseMessage> Pedir(
        HttpClient cliente, string ruta, string cookie, HttpMethod? metodo = null, string? sitio = "same-origin")
    {
        using var peticion = new HttpRequestMessage(metodo ?? HttpMethod.Get, ruta);
        peticion.Headers.Add("Cookie", cookie);
        if (sitio is not null)
            peticion.Headers.Add("Sec-Fetch-Site", sitio);
        return await cliente.SendAsync(peticion);
    }

    private static string ConActividad(string cookie, HttpResponseMessage respuesta)
    {
        var cabecera = respuesta.Headers.GetValues("Set-Cookie").Should().ContainSingle().Which;
        cabecera.Should().StartWith("Talveg.ActividadSesion=").And.ContainEquivalentOf("httponly")
            .And.ContainEquivalentOf("samesite=lax").And.NotContainEquivalentOf("expires");
        return cookie.Split(';')[0] + "; " + cabecera.Split(';')[0];
    }

    private static ISecureDataFormat<AuthenticationTicket> Formato(WebApplication app) =>
        app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("aplicacion").TicketDataFormat;

    private static void ComprobarBorradoDeAplicacion(HttpResponseMessage respuesta) =>
        respuesta.Headers.GetValues("Set-Cookie").Should().ContainSingle(c =>
            c.StartsWith(".AspNetCore.aplicacion=", StringComparison.Ordinal)
            && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private static string? CookieDe(HttpResponseMessage respuesta) =>
        respuesta.Headers.TryGetValues("Set-Cookie", out var valores)
            ? valores.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith(".AspNetCore.aplicacion=", StringComparison.Ordinal))
            : null;

    private static IHostEnvironment Entorno(string nombre) => new HostingEnvironment { EnvironmentName = nombre };
    private static string Marca(DateTimeOffset fecha) => fecha.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private sealed class RelojManual(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class RegistroDeAvisos : ILogger
    {
        public int Avisos { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Avisos++;
        }
    }

    private sealed class FabricaDeRegistro(ILogger registro) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => registro;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class AutenticacionFalsa : IAuthenticationService
    {
        public int Salidas { get; private set; }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) { Salidas++; return Task.CompletedTask; }
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => throw new NotImplementedException();
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotImplementedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotImplementedException();
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => throw new NotImplementedException();
    }
}
