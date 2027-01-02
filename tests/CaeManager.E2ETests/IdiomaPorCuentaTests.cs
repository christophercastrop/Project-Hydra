using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Instancia propia con <c>Localizacion:CatalanHabilitado</c> encendido: el
/// catalán está apagado por defecto (decisión de producto del 2026-09-26) y la
/// infraestructura ca-ES se sigue probando con él encendido. Colección propia
/// porque estos tests cambian el idioma de cuentas de prueba compartidas.
/// </summary>
public sealed class WebAppFixtureConCatalan : WebAppFixture
{
    protected override IReadOnlyDictionary<string, string> VariablesDeEntornoAdicionales() =>
        new Dictionary<string, string> { ["Localizacion__CatalanHabilitado"] = "true" };
}

[CollectionDefinition("AppCollectionConCatalan")]
public class AppCollectionConCatalan : ICollectionFixture<WebAppFixtureConCatalan>;

/// <summary>
/// Idioma por cuenta (<c>ApplicationUser.Idioma</c>, es-ES por defecto, ca-ES
/// soportado) sobre el transporte real: los inicios de sesión emiten el
/// <c>Set-Cookie</c> de <c>.AspNetCore.Culture</c> desde la cuenta, el selector
/// la cambia solo tras persistir, cerrar sesión la borra, y la cultura de la
/// siguiente petición se ve en <c>&lt;html lang&gt;</c> y en
/// <c>Content-Language</c> — la única forma objetiva de verla mientras ca-ES
/// tenga el mismo texto que es-ES.
///
/// <para>
/// Límites del instrumento: el login con Microsoft no se ejercita aquí (no hay
/// proveedor OIDC de prueba); el cierre real del navegador tampoco —el estado
/// de Playwright conserva también las cookies de sesión—, así que la
/// persistencia se comprueba por la caducidad de la cookie.
/// </para>
///
/// <para>
/// Corre en su propia instancia con el catalán encendido
/// (<c>Localizacion:CatalanHabilitado</c>, apagado por defecto): lo que pasa
/// con él apagado lo prueba <c>IdiomaConCatalanApagadoTests</c> sobre la
/// instancia por defecto.
/// </para>
/// </summary>
[Collection("AppCollectionConCatalan")]
public class IdiomaPorCuentaTests(WebAppFixtureConCatalan fixture)
{
    private const string NombreCookie = ".AspNetCore.Culture";
    private const string ValorEspanol = "c%3Des-ES%7Cuic%3Des-ES";
    private const string ValorCatalan = "c%3Dca-ES%7Cuic%3Dca-ES";

    [Fact]
    public async Task El_idioma_vive_en_la_cuenta_y_cada_inicio_de_sesion_reconstruye_la_cookie()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        // Login local sin 2FA (Gestor CAE de prueba): la cuenta está en es-ES y el POST de login lo
        // proyecta en la cookie.
        var setCookieLogin = await IniciarSesionLocalAsync(
            page, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);
        Assert.Contains(setCookieLogin, c => c.StartsWith($"{NombreCookie}={ValorEspanol};"));
        Assert.Equal("es-ES", await CulturaServidaAsync(contexto));

        try
        {
            // Selector → POST /cuenta/idioma → redirección → circuito nuevo en ca-ES.
            var respuestaCambio = await CambiarIdiomaAsync(page, "ca-ES");
            Assert.Contains(await SetCookieAsync(respuestaCambio), c => c.StartsWith($"{NombreCookie}={ValorCatalan};"));
            await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "ca-ES");
            Assert.Equal("ca-ES", await CulturaServidaAsync(contexto));

            // Persistente, no de sesión: caducidad a un año vista.
            var cookie = (await contexto.CookiesAsync()).Single(c => c.Name == NombreCookie);
            Assert.True(cookie.Expires > DateTimeOffset.UtcNow.AddDays(300).ToUnixTimeSeconds(),
                $"la cookie de cultura caduca en {cookie.Expires} (unix): una cookie de sesión se perdería al cerrar el navegador");
            Assert.Equal("/", cookie.Path);

            // Sin la cookie (otro navegador, cookies borradas) la sesión sigue
            // viva pero sale en es-ES: la cookie es solo una proyección…
            await contexto.ClearCookiesAsync(new BrowserContextClearCookiesOptions { Name = NombreCookie });
            Assert.Equal("es-ES", await CulturaServidaAsync(contexto));

            // …y el siguiente inicio de sesión la reconstruye desde la cuenta.
            var setCookieLogout = await CerrarSesionAsync(page);
            Assert.Contains(setCookieLogout, c => c.StartsWith($"{NombreCookie}=;") && c.Contains("path=/"));

            var setCookieRelogin = await IniciarSesionLocalAsync(
                page, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);
            Assert.Contains(setCookieRelogin, c => c.StartsWith($"{NombreCookie}={ValorCatalan};"));
            Assert.Equal("ca-ES", await CulturaServidaAsync(contexto));
        }
        finally
        {
            // La fixture es compartida por toda "AppCollectionConCatalan": la
            // cuenta vuelve a es-ES.
            await RestaurarEspanolAsync(page, Ayudas.EmailGestorRefrielectric);
        }
    }

    /// <summary>
    /// El circuito interactivo de Blazor formatea con la cultura de la cuenta,
    /// no solo el prerender: pasar de mes en Calendario es un evento del
    /// circuito, y el mes nuevo sale en catalán. Calendario es la primera
    /// pantalla migrada a recursos y la única que ya pinta algo distinto en
    /// ca-ES (los nombres de mes y de día de la cultura).
    /// </summary>
    [Fact]
    public async Task El_circuito_interactivo_usa_la_cultura_de_la_cuenta()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await IniciarSesionLocalAsync(page, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        try
        {
            await CambiarIdiomaAsync(page, "ca-ES");
            var antesDeAbrir = Ayudas.HoyDeNegocio();
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/calendario");

            // Se avanza hasta el primer mes cuyo nombre difiere entre las dos
            // culturas: «octubre» o «abril» se escriben igual en español y en
            // catalán, y con ellos el test pasaría aunque el circuito formateara
            // en es-ES.
            var catalan = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var espanol = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
            string Titulo(DateOnly fecha)
            {
                var texto = fecha.ToString("MMMM yyyy", catalan);
                return char.ToUpper(texto[0], catalan) + texto[1..];
            }

            // El calendario fija el mes al abrirse. Si cambió durante la navegación,
            // el título inicial distingue cuál de los dos recibió el circuito.
            var titulo = page.Locator(".calendario-titulo-mes");
            var inicio = Ayudas.HoyDeNegocio();
            if (antesDeAbrir.Month != inicio.Month && (await titulo.InnerTextAsync()).Trim() == Titulo(antesDeAbrir))
                inicio = antesDeAbrir;
            await Assertions.Expect(titulo).ToHaveTextAsync(Titulo(inicio));

            var meses = 1;
            while (inicio.AddMonths(meses).ToString("MMMM", catalan) ==
                   inicio.AddMonths(meses).ToString("MMMM", espanol))
                meses++;

            for (var i = 1; i <= meses; i++)
            {
                // La cuenta está en ca-ES, así que el aria-label sale del recurso
                // catalán (TextosCalendario.ca-ES.resx, clave MesSiguiente). El E2E
                // no referencia el proyecto Web y no puede leerlo, de ahí el literal.
                await page.Locator("button[aria-label='Mes següent']").ClickAsync();
                await Assertions.Expect(titulo).ToHaveTextAsync(Titulo(inicio.AddMonths(i)));
            }
        }
        finally
        {
            await RestaurarEspanolAsync(page, Ayudas.EmailGestorRefrielectric);
        }
    }

    [Fact]
    public async Task Dos_usuarios_consecutivos_en_el_mismo_navegador_no_heredan_el_idioma()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        await IniciarSesionLocalAsync(page, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        try
        {
            await CambiarIdiomaAsync(page, "ca-ES");
            await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "ca-ES");

            await CerrarSesionAsync(page);
            Assert.DoesNotContain(await contexto.CookiesAsync(), c => c.Name == NombreCookie);

            // Usuario B (Administrador con 2FA), cuenta en es-ES: entra en es-ES aunque el anterior
            // estuviera en ca-ES.
            var setCookieB = await IniciarSesionLocalAsync(page, Ayudas.EmailAdministradorConsultora, Ayudas.ContrasenaUsuariosPrueba);
            Assert.Contains(setCookieB, c => c.StartsWith($"{NombreCookie}={ValorEspanol};"));
            Assert.Equal("es-ES", await CulturaServidaAsync(contexto));

            await CerrarSesionAsync(page);
        }
        finally
        {
            await RestaurarEspanolAsync(page, Ayudas.EmailGestorRefrielectric);
        }
    }

    [Fact]
    public async Task PuestaEnMarcha_Consulta_ve_los_tres_pasos_sin_acciones_en_ambos_idiomas()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await contexto.NewPageAsync();
        const string cuenta = Ayudas.EmailOperadorConsultaConsultora;
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, cuenta, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/");

        // En su Tenant de origen, sin entrar en ninguno de los Tenants beneficiarios de la demo.
        var guia = pagina.Locator(".guia-inicio");
        await Assertions.Expect(guia.Locator("h2")).ToHaveTextAsync("Pon en marcha tu organización");
        await Assertions.Expect(guia.Locator(".permiso")).ToHaveCountAsync(3);
        await Assertions.Expect(guia.Locator("a, button")).ToHaveCountAsync(0);
        try
        {
            await CambiarIdiomaAsync(pagina, "ca-ES");
            await Assertions.Expect(guia.Locator("h2")).ToHaveTextAsync("Posa en marxa la teva organització");
            await Assertions.Expect(guia.Locator(".permiso")).ToHaveCountAsync(3);
            await Assertions.Expect(guia).ToContainTextAsync("Demana-ho al teu Administrador");
            await Assertions.Expect(guia.Locator("a, button")).ToHaveCountAsync(0);
        }
        finally
        {
            await RestaurarEspanolAsync(pagina, cuenta);
        }
    }

    [Fact]
    public async Task El_login_con_2FA_proyecta_el_idioma_de_la_cuenta_en_la_cookie()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        await page.GotoAsync($"{fixture.BaseUrl}/cuenta/iniciar-sesion");
        await page.FillAsync("#email", Ayudas.EmailAdministrador);
        await page.FillAsync("#password", Ayudas.ContrasenaAdministrador);
        var respuestaPassword = await page.RunAndWaitForResponseAsync(
            () => page.ClickAsync("button[type=\"submit\"]"), EsPostA("/cuenta/iniciar-sesion"));
        await Ayudas.EsperarUrlAsync(page, new Regex("/cuenta/verificar-2fa"));

        // Contraseña correcta pero pendiente de 2FA: todavía no hay sesión, así
        // que tampoco cookie de cultura.
        Assert.DoesNotContain(await SetCookieAsync(respuestaPassword), c => c.StartsWith($"{NombreCookie}="));

        await page.FillAsync("#codigo", await Ayudas.SiguienteCodigoTotpAsync(fixture.BaseUrl, Ayudas.EmailAdministrador));
        var respuesta2fa = await page.RunAndWaitForResponseAsync(
            () => page.ClickAsync("button[type=\"submit\"]"), EsPostA("/cuenta/verificar-2fa"));

        Assert.Contains(await SetCookieAsync(respuesta2fa), c => c.StartsWith($"{NombreCookie}={ValorEspanol};"));
        await page.Locator(".nav-principal").WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        Assert.Equal("es-ES", await CulturaServidaAsync(contexto));
    }

    [Fact]
    public async Task Cambiar_de_idioma_sin_token_antiforgery_se_rechaza_y_no_toca_nada()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        var respuesta = await contexto.APIRequest.PostAsync($"{fixture.BaseUrl}/cuenta/idioma", new APIRequestContextOptions
        {
            Form = contexto.APIRequest.CreateFormData().Append("idioma", "ca-ES").Append("returnUrl", "/"),
            MaxRedirects = 0,
        });

        Assert.Equal(400, respuesta.Status);
        Assert.DoesNotContain(SetCookie(respuesta), c => c.StartsWith($"{NombreCookie}="));
        Assert.Equal("es-ES", await CulturaServidaAsync(contexto));
    }

    // ── Ayudas ────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<string>> IniciarSesionLocalAsync(IPage page, string email, string password)
    {
        await page.GotoAsync($"{fixture.BaseUrl}/cuenta/iniciar-sesion");
        await page.FillAsync("#email", email);
        await page.FillAsync("#password", password);
        var respuesta = await page.RunAndWaitForResponseAsync(
            () => page.ClickAsync("button[type=\"submit\"]"), EsPostA("/cuenta/iniciar-sesion"));

        // Cuentas con 2FA (los Administradores de prueba): la sesión —y con
        // ella la cookie de cultura— la abre el POST del código, no el de la
        // contraseña.
        if (respuesta.Headers.GetValueOrDefault("location")?.Contains("/cuenta/verificar-2fa") == true)
        {
            await Ayudas.EsperarUrlAsync(page, new Regex("/cuenta/verificar-2fa"));
            await page.FillAsync("#codigo", await Ayudas.SiguienteCodigoTotpAsync(fixture.BaseUrl, email));
            respuesta = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("button[type=\"submit\"]"), EsPostA("/cuenta/verificar-2fa"));
        }

        try
        {
            await page.Locator(".nav-principal").WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        }
        catch (TimeoutException)
        {
            var cuerpo = await page.Locator("body").InnerTextAsync();
            throw new Xunit.Sdk.XunitException(
                $"El login de {email} no llegó a la aplicación: POST {respuesta.Status}, " +
                $"location «{respuesta.Headers.GetValueOrDefault("location")}», URL final {page.Url}. " +
                $"Página: {cuerpo[..Math.Min(cuerpo.Length, 400)]}");
        }

        return await SetCookieAsync(respuesta);
    }

    private static async Task<IResponse> CambiarIdiomaAsync(IPage page, string cultura)
    {
        // El envío al cambiar lo dispara el listener delegado de
        // microinteracciones.js, un <script> al final del <body>: el <select>
        // ya está en el DOM (y .nav-principal visible) antes de que ese
        // script se ejecute. Un cambio en esa ventana no envía nada y el POST
        // no llega nunca — medido en CI (run 36275744744: el script se pidió
        // 286 ms después del HTML y el servidor no vio ningún POST en 30 s).
        // DOMContentLoaded no se dispara hasta ejecutar los scripts síncronos, y
        // AbrirMenuDeUsuarioAsync lo espera antes de tocar nada.
        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        var respuesta = await page.RunAndWaitForResponseAsync(
            () => page.SelectOptionAsync("select.selector-idioma", cultura),
            EsPostA("/cuenta/idioma"));

        Assert.True(respuesta.Status is >= 300 and < 400,
            $"POST a /cuenta/idioma devolvió {respuesta.Status}: el idioma no se guardó en la cuenta");
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        return respuesta;
    }

    private static async Task<IReadOnlyList<string>> CerrarSesionAsync(IPage page)
    {
        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        var respuesta = await page.RunAndWaitForResponseAsync(
            () => page.ClickAsync(".boton-cerrar-sesion"), EsPostA("/cuenta/cerrar-sesion"));
        await Ayudas.EsperarUrlAsync(page, new Regex("/cuenta/iniciar-sesion"));
        return await SetCookieAsync(respuesta);
    }

    /// <summary>
    /// Sesión nueva de la cuenta (el login reconstruye la cookie desde ella, así
    /// que la página refleja lo que la cuenta tiene guardado, no lo que quedara
    /// en este navegador) y, si está en ca-ES, vuelta a es-ES.
    /// </summary>
    private async Task RestaurarEspanolAsync(IPage page, string email)
    {
        await Ayudas.NavegarYEsperarAsync(page, fixture.BaseUrl);
        if (await page.Locator("#menu-cuenta-boton").IsVisibleAsync())
            await CerrarSesionAsync(page);

        await IniciarSesionLocalAsync(page, email, Ayudas.ContrasenaUsuariosPrueba);

        if (await page.Locator("html").GetAttributeAsync("lang") is "ca-ES")
            await CambiarIdiomaAsync(page, "es-ES");
    }

    /// <summary>Cultura con la que el servidor sirve la siguiente petición HTML, sin ejecutar JS de cliente.</summary>
    private async Task<string> CulturaServidaAsync(IBrowserContext contexto)
    {
        var respuesta = await contexto.APIRequest.GetAsync(fixture.BaseUrl);
        Assert.Equal(200, respuesta.Status);

        var contentLanguage = respuesta.Headers.GetValueOrDefault("content-language");
        var html = await respuesta.TextAsync();
        var lang = System.Text.RegularExpressions.Regex.Match(html, "<html lang=\"([^\"]*)\"").Groups[1].Value;

        Assert.Equal(lang, contentLanguage);
        return lang;
    }

    private static async Task<IReadOnlyList<string>> SetCookieAsync(IResponse respuesta) =>
        (await respuesta.HeadersArrayAsync())
            .Where(h => h.Name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value)
            .ToList();

    private static IReadOnlyList<string> SetCookie(IAPIResponse respuesta) =>
        respuesta.HeadersArray
            .Where(h => h.Name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value)
            .ToList();

    private static Func<IResponse, bool> EsPostA(string ruta) =>
        r => r.Request.Method == "POST" && new Uri(r.Url).AbsolutePath == ruta;
}
