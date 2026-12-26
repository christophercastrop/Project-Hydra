using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;

namespace CaeManager.E2ETests;

/// <summary>
/// La mitad de <c>CaducidadSesion</c> que solo existe en un navegador real: la cookie de
/// aplicación llega sin caducidad (termina al cerrar el navegador), <c>actividad-sesion.js</c>
/// envía la señal al hacer clic y el servidor la acepta con la sesión iniciada. Los plazos los
/// prueba <c>CaducidadSesionTests</c> con un reloj manual.
/// </summary>
[Collection("AppCollectionListados")]
public class InactividadSesionE2ETests(WebAppFixtureListados fixture)
{
    [Fact]
    public async Task La_cookie_no_es_persistente_y_un_clic_envia_la_senal_de_interaccion()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);

        var cookies = await contexto.CookiesAsync();
        Assert.Equal(-1, cookies.Single(c => c.Name == ".AspNetCore.Identity.Application").Expires);

        var senal = page.WaitForResponseAsync(r =>
            r.Request.Method == "POST" && r.Url.EndsWith("/sesion/actividad", StringComparison.Ordinal));
        await page.Locator("body").ClickAsync(new LocatorClickOptions { Position = new Position { X = 1, Y = 1 } });

        Assert.Equal(204, (await senal).Status);
    }

    [Fact]
    public async Task Una_senal_de_la_sesion_revocada_no_borra_las_cookies_auxiliares_de_Identity()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        var cookies = string.Join("; ", (await contexto.CookiesAsync()).Select(c => $"{c.Name}={c.Value}"));

        using var cliente = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(fixture.BaseUrl)
        };
        cliente.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        const string ruta = "/sesion/actividad";
        using var anonima = await cliente.PostAsync(ruta, null);
        Assert.InRange((int)anonima.StatusCode, 300, 499);
        cliente.DefaultRequestHeaders.Add("Cookie", cookies);
        using var vigente = await cliente.PostAsync(ruta, null);
        Assert.Equal(HttpStatusCode.NoContent, vigente.StatusCode);
        Assert.Contains(vigente.Headers.GetValues("Set-Cookie"), c => c.StartsWith("Talveg.ActividadSesion=", StringComparison.Ordinal));

        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        await page.ClickAsync(".boton-cerrar-sesion");
        await Ayudas.EsperarUrlAsync(page, new Regex("/cuenta/iniciar-sesion"));

        // El mismo ticket, ahora revocado, obliga al validador real a cerrar también los
        // esquemas auxiliares. Sin ProtegerCookiesAuxiliares en Program saldrían sus borrados.
        using var revocada = await cliente.PostAsync(ruta, null);
        Assert.Equal(anonima.StatusCode, revocada.StatusCode);
        if (revocada.Headers.TryGetValues("Set-Cookie", out var cabeceras))
            Assert.DoesNotContain(cabeceras.Select(c => c.Split('=')[0]),
                nombre => nombre.Contains("Identity.", StringComparison.Ordinal) || nombre == "Talveg.ActividadSesion");
    }
}
