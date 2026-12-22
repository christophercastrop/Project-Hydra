using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>Lo que comparten las dos clases: anotar qué se anima, sin tocar el módulo.</summary>
internal static class ViajeFicha
{
    /// <summary>
    /// Deja en <c>window.viajes</c> lo que viaja («nombre», «estado», «::before», «superficie») y sus milisegundos. Las
    /// demás filas del listado también son superficies, pero solo aparecen con un fundido de opacidad: no cuentan.
    /// </summary>
    public const string Anotar = """
        window.viajes = [];
        const animar = Element.prototype.animate;
        Element.prototype.animate = function (fotogramas, opciones) {
            const que = opciones.pseudoElement ?? this.dataset.viaja ?? (this.dataset.viaje ? 'superficie' : null);
            if (que && !('opacity' in fotogramas[0])) window.viajes.push(que + ' ' + opciones.duration);
            return animar.call(this, fotogramas, opciones);
        };
        """;

    public static readonly string[] Completo = ["::before 360", "superficie 360", "nombre 360", "estado 360"];

    public static Task<string[]> LeerAsync(IPage page) => page.EvaluateAsync<string[]>("window.viajes.splice(0)");
}

/// <summary>
/// «De la fila a la ficha» (viaje-ficha.js, DDL-084) con el módulo, los tokens y el CSS reales sobre una página que
/// imita la navegación mejorada: aquí el tiempo hasta el destino lo pone la prueba y no el servidor. De la colección solo usa el navegador.
/// </summary>
[Collection("AppCollectionListados")]
public class ViajeFichaModuloE2ETests(WebAppFixtureListados fixture)
{
    private const string Pagina = """
        <!doctype html><html lang="es"><head>
        <link rel="stylesheet" href="/tokens.css"><link rel="stylesheet" href="/base.css"></head><body><main id="m"></main>
        <script>
        const oyentes = []; window.Blazor = { addEventListener: (_, f) => oyentes.push(f) };
        window.espera = 60; window.sinFila = false;
        const fila = id => `<div data-viaje="fila"><button data-viaja="nombre">Persona ${id}</button><span class="badge" data-viaja="estado">Vencido</span>
            <a class="boton-360-pagina" href="/trabajadores/${id}">360</a></div>`;
        const ficha = id => `<header data-viaje="ficha"><h1 data-viaja="nombre">Persona ${id}</h1><span class="badge" data-viaja="estado">Vencido</span></header><p id="resto">Resto</p>`;
        function pintar() {
            const id = location.pathname.split('/')[2], m = document.getElementById('m');
            m.innerHTML = '<div class="contenedor-pagina"><button id="volver">Trabajadores</button></div>';
            oyentes.forEach(f => f());
            setTimeout(() => m.firstChild.insertAdjacentHTML('beforeend', id ? ficha(id) : fila('1') + (window.sinFila ? '' : fila('2')) + '<p id="listo"></p>'), window.espera);
        }
        const ir = ruta => { history.pushState(null, '', ruta); setTimeout(pintar, 20); };
        document.addEventListener('click', e => {
            const a = e.target.closest('a');
            if (a && !e.ctrlKey) { e.preventDefault(); ir(a.getAttribute('href')); }
            if (e.target.id === 'volver') setTimeout(() => ir('/trabajadores'), 20);
        });
        addEventListener('popstate', () => setTimeout(pintar, 20));
        pintar();
        </script><script src="/viaje-ficha.js"></script></body></html>
        """;

    private const string Enlace = "a[href='/trabajadores/2']";

    private async Task<IPage> AbrirAsync(IBrowserContext contexto)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CaeManager.slnx"))) dir = dir.Parent;
        var estaticos = Path.Combine(dir!.FullName, "src", "CaeManager.Web", "wwwroot");
        var page = await contexto.NewPageAsync();
        await contexto.RouteAsync("http://talveg.test/**", async ruta =>
        {
            var nombre = Path.GetFileName(new Uri(ruta.Request.Url).AbsolutePath);
            var tipo = Path.GetExtension(nombre) switch { ".js" => "js", ".css" => "css", _ => null };
            await ruta.FulfillAsync(tipo is null
                ? new() { ContentType = "text/html", Body = Pagina }
                : new() { ContentType = tipo == "js" ? "text/javascript" : "text/css", Body = await File.ReadAllTextAsync(Path.Combine(estaticos, tipo, nombre)) });
        });
        await page.AddInitScriptAsync(ViajeFicha.Anotar);
        await page.GotoAsync("http://talveg.test/trabajadores");
        await Expect(page.Locator(Enlace)).ToBeVisibleAsync();
        return page;
    }

    private static async Task AbrirFichaAsync(IPage page)
    {
        await page.Locator(Enlace).ClickAsync();
        await Expect(page.Locator("#resto")).ToBeVisibleAsync();
    }

    /// <summary>Nada en curso, nada oculto y un solo encabezado: la página queda como sin viaje.</summary>
    private static async Task ComprobarReposoAsync(IPage page)
    {
        await Expect(page.Locator("[data-viaje-en-curso]")).ToHaveCountAsync(0);
        await page.WaitForFunctionAsync("document.getAnimations().length === 0");
        Assert.True(await page.EvaluateAsync<bool>("[...document.querySelectorAll('#m *')].every(e => getComputedStyle(e).opacity === '1' && !e.getAttribute('style'))"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_fila_viaja_a_la_ficha_y_vuelve_por_las_migas_o_con_atras(bool atras)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await AbrirAsync(contexto);

        await AbrirFichaAsync(page);
        Assert.Equal(ViajeFicha.Completo, await ViajeFicha.LeerAsync(page));
        await ComprobarReposoAsync(page);
        await Expect(page.Locator("h1")).ToHaveCountAsync(1);

        if (atras) await page.EvaluateAsync("history.back()");
        else await page.Locator("#volver").ClickAsync();
        await Expect(page.Locator(Enlace)).ToBeVisibleAsync();
        Assert.Equal(ViajeFicha.Completo, await ViajeFicha.LeerAsync(page));
        await ComprobarReposoAsync(page);
    }

    [Fact]
    public async Task Con_movimiento_reducido_no_hay_viaje_ni_ida_ni_vuelta()
    {
        await using var contexto = await fixture.Browser.NewContextAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        var page = await AbrirAsync(contexto);
        await AbrirFichaAsync(page);
        await page.Locator("#volver").ClickAsync();
        await Expect(page.Locator(Enlace)).ToBeVisibleAsync();
        Assert.Empty(await ViajeFicha.LeerAsync(page));
    }

    [Theory]
    [InlineData("window.sinFila = true")]
    [InlineData("window.espera = 1200")]
    [InlineData("Element.prototype.animate = () => { throw new Error('sin soporte'); }")]
    public async Task Sin_fila_fuera_de_plazo_o_sin_soporte_se_vuelve_sin_viaje(string condicion)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await AbrirAsync(contexto);
        await AbrirFichaAsync(page);
        await ComprobarReposoAsync(page);
        await ViajeFicha.LeerAsync(page);

        await page.EvaluateAsync($"() => {{ {condicion}; }}");
        await page.Locator("#volver").ClickAsync();
        await Expect(page.Locator("#listo")).ToBeAttachedAsync();
        Assert.Empty(await ViajeFicha.LeerAsync(page));
        await ComprobarReposoAsync(page);
    }

    [Fact]
    public async Task Ctrl_y_clic_abre_otra_pestana_sin_viaje_y_una_segunda_navegacion_cancela_el_primero()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await AbrirAsync(contexto);
        var otra = await contexto.RunAndWaitForPageAsync(() => page.Locator(Enlace).ClickAsync(new() { Modifiers = [KeyboardModifier.Control] }));
        await otra.CloseAsync();
        await Expect(page).ToHaveURLAsync("http://talveg.test/trabajadores");
        Assert.Empty(await ViajeFicha.LeerAsync(page));

        // Se vuelve en el mismo instante en que arranca el viaje de ida: no puede quedar nada de él.
        var enCurso = await page.EvaluateAsync<int[]>($$"""
            () => new Promise(listo => {
                new MutationObserver((_, o) => {
                    if (!document.querySelector('[data-viaje-en-curso]')) return;
                    o.disconnect();
                    const antes = document.getAnimations().length;
                    document.getElementById('volver').click();
                    listo([antes, document.getAnimations().length, document.querySelectorAll('[data-viaje-en-curso]').length]);
                }).observe(document.body, { attributes: true, subtree: true });
                document.querySelector("{{Enlace}}").click();
            })
            """);
        Assert.True(enCurso[0] > 0);
        Assert.Equal([0, 0], enCurso[1..]);
        await Expect(page.Locator(Enlace)).ToBeVisibleAsync();
        await ComprobarReposoAsync(page);
    }
}

/// <summary>El mismo viaje en la aplicación: navegación mejorada, circuito y CSP reales.</summary>
[Collection("AppCollectionListados")]
public class ViajeFichaTrabajadoresE2ETests(WebAppFixtureListados fixture)
{
    // El plazo se mide con performance.now(). Aquí va cien veces más despacio: se prueba el enganche, no lo rápido que
    // sea el servidor de CI (el plazo en sí lo fija ViajeFichaModuloE2ETests).
    private const string RelojLento = "const ahora = performance.now.bind(performance); performance.now = () => ahora() / 100;";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_boton_360_abre_la_ficha_y_las_migas_vuelven_con_viaje_salvo_con_movimiento_reducido(bool reducido)
    {
        await using var contexto = await fixture.Browser.NewContextAsync(new() { ReducedMotion = reducido ? ReducedMotion.Reduce : ReducedMotion.NoPreference });
        var page = await contexto.NewPageAsync();
        await page.AddInitScriptAsync(ViajeFicha.Anotar + RelojLento);
        await page.SetViewportSizeAsync(1280, 800);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        await Ayudas.EsperarListaListaAsync(page.Locator(".marco-lista-trabajadores .lista-filas-acordeon"));
        await ViajeFicha.LeerAsync(page);

        // Vale cualquier fila a la vista: se toma la ruta de una y se localiza por ella.
        var rutas = await page.Locator(".marco-lista-trabajadores [data-viaje='fila'] a.boton-360-pagina").EvaluateAllAsync<string[]>("es => es.map(e => e.getAttribute('href'))");
        var href = rutas[0];
        await page.Locator($".marco-lista-trabajadores a.boton-360-pagina[href='{href}']").ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(Regex.Escape(href) + "$"), new() { Timeout = 30_000 });
        await Expect(page.Locator("[data-viaje='ficha'] h1")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await ComprobarViajeAsync(page, reducido);

        await page.Locator("nav button.breadcrumb-enlace").ClickAsync();
        await Expect(page.Locator($".marco-lista-trabajadores a.boton-360-pagina[href='{href}']")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await ComprobarViajeAsync(page, reducido);
    }

    private static async Task ComprobarViajeAsync(IPage page, bool reducido)
    {
        var viaje = await ViajeFicha.LeerAsync(page);
        if (reducido) Assert.Empty(viaje);
        else Assert.Equal(ViajeFicha.Completo, viaje);
        await Expect(page.Locator("[data-viaje-en-curso]")).ToHaveCountAsync(0);
    }
}