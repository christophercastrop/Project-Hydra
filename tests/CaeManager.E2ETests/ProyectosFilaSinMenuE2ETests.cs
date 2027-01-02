using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// Patrón de listados sin menú «⋯» (decisión 2026-10-08), en Proyectos: un clic en la fila abre la
/// vista rápida, el recuento de técnicos enseña su lista y cada técnico abre el panel en la pestaña
/// «Técnicos», el icono 360 lleva a la página completa, «Reabrir» pide su confirmación y la tecla «e»
/// edita la fila enfocada. Lo que bUnit no ve y aquí sí: que el clic de un control de dentro de la
/// fila (el recuento, el icono 360, «Reabrir») no llega a la fila en un navegador real.
/// </summary>
[Collection("AppCollectionListados")]
public class ProyectosFilaSinMenuE2ETests(WebAppFixtureListados fixture)
{
    private static readonly Regex PaginaProyecto = new(@"/proyectos/[0-9a-f-]{36}$");

    private static ILocator Filas(IPage page) => page.Locator("table.tabla-proyectos tbody tr");

    private static ILocator FilaDe(IPage page, string nombreProyecto) => Filas(page).Filter(new LocatorFilterOptions
    { Has = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = nombreProyecto, Exact = true }) });

    /// <summary>
    /// Abre Proyectos y elige el primer Cliente empresarial del catálogo sembrado que tenga algún
    /// proyecto con técnicos activos; devuelve el nombre de uno de esos proyectos.
    /// </summary>
    private async Task<(IPage Page, string NombreProyecto)> AbrirProyectosConTecnicosAsync(IBrowserContext contexto)
    {
        var page = await contexto.NewPageAsync();
        await page.SetViewportSizeAsync(1280, 800);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/proyectos");

        var selector = page.GetByRole(AriaRole.Button,
            new PageGetByRoleOptions { NameRegex = new Regex(@"^Cliente(?:$|:)") });
        var menu = await AbrirMenuClienteAsync(selector, page);
        var opciones = (await menu.GetByRole(AriaRole.Menuitemradio).AllTextContentsAsync())
            .Select(o => o.Trim()).Where(o => o.Length > 0 && o != "Todos").ToArray();
        await page.Keyboard.PressAsync("Escape");
        await Expect(menu).ToBeHiddenAsync();

        var conTecnicos = Filas(page).Filter(new LocatorFilterOptions { Has = page.Locator(".ventana-contexto-disparador") });
        foreach (var nombre in opciones)
        {
            menu = await AbrirMenuClienteAsync(selector, page);
            var opcion = menu.GetByRole(AriaRole.Menuitemradio, new LocatorGetByRoleOptions { Name = nombre, Exact = true });
            await opcion.FocusAsync();
            await opcion.PressAsync("Space");
            await Expect(menu).ToBeHiddenAsync();
            await Expect(selector).ToHaveAttributeAsync("aria-label", "Cliente: " + nombre);
            // La lista de ese Cliente empresarial ya está pintada (tabla o estado vacío) antes de leerla.
            await Expect(page.Locator("table.tabla-proyectos, .estado-vacio")).ToBeVisibleAsync();

            var nombres = (await conTecnicos.Locator("button.nombre-proyecto").AllTextContentsAsync())
                .Select(n => n.Trim()).Where(n => n.Length > 0).ToArray();
            if (nombres.Length > 0)
                return (page, nombres[0]);
        }

        Assert.Fail("Control positivo: ningún Cliente sembrado tiene un proyecto con técnicos activos.");
        return default;
    }

    private static async Task<ILocator> AbrirMenuClienteAsync(ILocator selector, IPage page)
    {
        await Expect(selector).ToBeVisibleAsync();
        await selector.FocusAsync();
        await selector.PressAsync("Space");
        var panelId = await selector.GetAttributeAsync("aria-controls");
        Assert.False(string.IsNullOrWhiteSpace(panelId), "Control positivo: selector con panel identificado.");
        var menu = page.Locator("#" + panelId);
        await Expect(menu).ToBeVisibleAsync();
        return menu;
    }

    private static Task<int> PulsacionesDelNombreAsync(IPage page) =>
        page.EvaluateAsync<int>("() => window.__pulsacionesDelNombre");

    [Fact]
    public async Task Estado_sigue_visible_a_1366_con_un_nombre_de_Centro_sin_espacios()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var (page, nombre) = await AbrirProyectosConTecnicosAsync(contexto);
        await page.SetViewportSizeAsync(1366, 800);
        var fila = FilaDe(page, nombre);
        await Expect(fila).ToHaveCountAsync(1);

        // Solo cambia el texto en esta pestaña. Se mide el estado del Proyecto, distinto del documental.
        var estado = fila.Locator("td[data-columna='estado-proyecto']");
        await Expect(estado).ToBeVisibleAsync();
        Assert.True(await estado.EvaluateAsync<bool>("""
            async celda => {
                await document.fonts.ready;
                celda.closest('tr').querySelector('.celda-centro-proyecto').textContent = 'W'.repeat(120);
                const limite = celda.closest('.contenedor-tabla-proyectos').getBoundingClientRect().right;
                const caja = celda.getBoundingClientRect();
                return caja.left >= 0 && caja.right <= Math.min(limite, window.innerWidth);
            }
            """), "Estado debe caber sin desplazar la tabla horizontalmente.");
    }

    [Fact]
    public async Task El_clic_en_la_fila_abre_la_vista_rapida_un_tecnico_abre_su_pestana_y_el_icono_360_navega()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var (page, nombre) = await AbrirProyectosConTecnicosAsync(contexto);
        var fila = FilaDe(page, nombre);
        var panel = page.Locator("aside.panel-proyecto");
        await Expect(fila).ToHaveCountAsync(1);

        await Expect(page.Locator("table.tabla-proyectos .menu-acciones-disparador")).ToHaveCountAsync(0);

        // El oyente «pulsarFila» de atajos-lista.js pulsa el botón del nombre dentro del mismo
        // clic: contar esas pulsaciones en el documento dice, sin esperas, si un clic llegó a la
        // fila. La cuenta vive en window y aguanta los repintados (aquí no hay navegación).
        await page.EvaluateAsync(@"() => {
            window.__pulsacionesDelNombre = 0;
            document.addEventListener('click', e => {
                if (e.target.closest?.('.nombre-abre-vista-rapida')) window.__pulsacionesDelNombre++;
            }, true);
        }");

        // Un punto de la fila que no es ningún control: la celda de fechas.
        await fila.Locator("td.celda-fecha-proyecto").ClickAsync();
        Assert.Equal(1, await PulsacionesDelNombreAsync(page));
        await Expect(panel.Locator(".nombre-cabecera-panel-proyecto")).ToHaveTextAsync(nombre);
        await Expect(panel.Locator(".rejilla-info-proyecto")).ToBeVisibleAsync();

        // El icono 360 de la cabecera del panel es un enlace a la página completa.
        await Expect(panel.Locator(".cabecera-panel-proyecto a.boton-360-pagina")).ToHaveAttributeAsync("href", PaginaProyecto);
        await panel.Locator("button.cerrar-panel-proyecto").ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);

        // El recuento de técnicos es un control de dentro: enseña su lista y NO abre la vista rápida.
        var ventana = fila.Locator(".celda-tecnicos-proyecto .ventana-contexto");
        await ventana.Locator(".ventana-contexto-disparador").ClickAsync();
        var lista = ventana.GetByRole(AriaRole.Group, new LocatorGetByRoleOptions { Name = "Técnicos activos", Exact = true });
        await Expect(lista).ToBeVisibleAsync();
        // La entrada del panel (@starting-style, --motion-base) ha terminado: el clic con ratón en un
        // técnico, más abajo, ya no lo encuentra en movimiento («not stable»), que es lo que hacía a
        // Playwright reintentar con un desplazamiento forzado.
        await Expect(lista).ToHaveCSSAsync("opacity", "1");
        await Expect(panel).ToHaveCountAsync(0);

        // El título y el pie de la ventana no son botones, pero quien pulsa ahí está usando la
        // ventana: tampoco abren la vista rápida.
        //
        // Los dos clics se despachan en vez de darse con el ratón, como en VisitasFilaSinMenuE2ETests:
        // lo que aquí se mide es que el oyente de la fila descarta lo que nace dentro de la ventana, no
        // que la ventana siga a la vista. Con el ratón real el título se pulsaba aún en la entrada del
        // panel (@starting-style, --motion-base); Playwright lo daba por «not stable», reintentaba
        // desplazando con alineación forzada y, con el scroll-behavior: smooth de base.css, el
        // desplazamiento seguía animándose después del clic. El clic en el título deja el foco en el
        // body, así que solo :hover sostenía la ventana: al alejarse del cursor se cerraba y el pie
        // quedaba «not visible» hasta el tiempo límite (issue #1726). Despachado, el foco sigue en el
        // disparador y :focus-within la mantiene abierta. Que el panel recibe el puntero lo sigue
        // comprobando el clic con ratón en un técnico.
        await lista.Locator(".ventana-contexto-titulo").DispatchEventAsync("click");
        await lista.Locator(".ventana-contexto-pie").DispatchEventAsync("click");
        Assert.Equal(1, await PulsacionesDelNombreAsync(page));
        await Expect(lista).ToBeVisibleAsync();
        await Expect(panel).ToHaveCountAsync(0);

        // Un técnico de la lista abre el panel del proyecto en la pestaña «Técnicos».
        var tecnicos = (await lista.Locator(".ventana-contexto-elemento-texto").AllTextContentsAsync())
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
        Assert.True(tecnicos.Length > 0, "Control positivo: la ventana de contexto nombra a los técnicos activos.");
        await lista.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = tecnicos[0] }).ClickAsync();
        await Expect(panel.Locator(".nombre-cabecera-panel-proyecto")).ToHaveTextAsync(nombre);
        await Expect(panel.Locator(".lista-tecnicos-proyecto")).ToContainTextAsync(tecnicos[0]);

        // El icono 360 de la fila lleva a la página, sin abrir la vista rápida por el camino. Con
        // el panel cerrado: abierto, a este ancho tapa el final de la fila, y su cabecera tiene
        // su propio icono 360.
        await panel.Locator("button.cerrar-panel-proyecto").ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await fila.Locator("a.boton-360-pagina").ClickAsync();
        // Aserción de URL, no WaitForURLAsync: aquel mira la URL y se suscribe después, y la navegación mejorada (sin documento nuevo) que cae entre ambos no la ve.
        await Expect(page).ToHaveURLAsync(PaginaProyecto, new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        await Expect(panel).ToHaveCountAsync(0);
    }

    /// <summary>
    /// «Reabrir» de la fila del Proyecto cerrado es un control de dentro: abre su confirmación y el clic no
    /// llega a la fila. bUnit no lo ve (tras el repintado del primer manejador no despacha el de la fila).
    /// No confirma: la siembra es compartida y el Proyecto se queda cerrado.
    /// </summary>
    [Fact]
    public async Task Reabrir_de_la_fila_pide_confirmacion_sin_abrir_la_vista_rapida()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await page.SetViewportSizeAsync(1280, 800);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/proyectos?estado=cerrados");
        var panel = page.Locator("aside.panel-proyecto");

        await Expect(Filas(page)).Not.ToHaveCountAsync(0);
        var nombre = (await Filas(page).Locator("button.nombre-proyecto").AllTextContentsAsync())
            .Select(n => n.Trim()).FirstOrDefault(n => n.Length > 0);
        Assert.False(string.IsNullOrWhiteSpace(nombre), "Control positivo: la siembra tiene algún Proyecto cerrado.");

        await page.EvaluateAsync(@"() => {
            window.__pulsacionesDelNombre = 0;
            document.addEventListener('click', e => {
                if (e.target.closest?.('.nombre-abre-vista-rapida')) window.__pulsacionesDelNombre++;
            }, true);
        }");

        await FilaDe(page, nombre!).GetByRole(AriaRole.Button,
            new LocatorGetByRoleOptions { Name = $"Reabrir el proyecto {nombre}", Exact = true }).ClickAsync();

        // La confirmación es la barrera: sale del mismo clic que, sin el corte, abriría también el panel.
        var confirmacion = page.GetByRole(AriaRole.Dialog).Filter(new LocatorFilterOptions
        { Has = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Reabrir proyecto", Exact = true }) });
        await Expect(confirmacion).ToBeVisibleAsync();
        await Expect(confirmacion).ToContainTextAsync(nombre!);
        Assert.Equal(0, await PulsacionesDelNombreAsync(page));
        await Expect(panel).ToHaveCountAsync(0);

        await confirmacion.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancelar", Exact = true }).ClickAsync();
        await Expect(confirmacion).ToBeHiddenAsync();
        await Expect(panel).ToHaveCountAsync(0);
        await Expect(FilaDe(page, nombre!)).ToHaveCountAsync(1);
    }

    [Fact]
    public async Task La_tecla_e_abre_en_edicion_la_fila_enfocada()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var (page, _) = await AbrirProyectosConTecnicosAsync(contexto);
        var panel = page.Locator("aside.panel-proyecto");

        // El foco sale de la pastilla del selector para que el módulo de atajos de lista reciba las teclas.
        await page.Locator("h1").ClickAsync();
        await page.Keyboard.PressAsync("j");
        var enfocada = page.Locator("table.tabla-proyectos tbody tr.fila-enfocada");
        await Ayudas.EsperarFocoRealEnFilaAsync(enfocada);
        var nombre = (await enfocada.Locator("button.nombre-proyecto").InnerTextAsync()).Trim();

        await page.Keyboard.PressAsync("e");

        await Expect(panel.Locator(".nombre-cabecera-panel-proyecto")).ToHaveTextAsync(nombre);
        await Expect(panel.GetByRole(AriaRole.Textbox, new LocatorGetByRoleOptions { Name = "Nombre", Exact = true }))
            .ToHaveValueAsync(nombre);
    }
}
