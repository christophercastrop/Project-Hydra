using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Fundido entre pestañas (DDL-084, <c>js/pestanas-fundido.js</c>) sobre una ficha real, Tipo de
/// documento 360. Solo un navegador puede probar que la copia del panel saliente se retira, que
/// cambiar deprisa no acumula copias ni deja el panel transparente, y que con movimiento reducido o
/// sin el guion el cambio es instantáneo.
/// </summary>
[Collection("AppCollection")]
public class FundidoPestanasE2ETests(WebAppFixture fixture)
{
    // Apunta lo que hace el guion en el mismo instante en que lo hace: la copia dura 120 ms y sondearla
    // desde fuera sería una carrera. Se registra después del guion, así que sus avisos llegan detrás.
    private const string Observar = """
        () => {
            const vista = window.__fundido = { cambios: 0, animaciones: 0, copias: 0, maximo: 0, sucias: 0 };
            const sucio = '[id], [name], [role="tabpanel"], [role="tab"], [data-testid], [aria-label]';
            // Dos observadores: el de atributos mira lo mismo que el del guion y en el mismo nodo, así se entrega
            // justo después de él y ve la animación recién puesta.
            new MutationObserver(registros => {
                for (const { target: destino } of registros) {
                    if (!destino.classList.contains('pestanas-panel')) continue;
                    vista.cambios++;
                    vista.animaciones += destino.getAnimations().length;
                }
            }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['aria-labelledby'] });
            new MutationObserver(registros => {
                for (const { target: destino, addedNodes } of registros) {
                    if (!destino.classList.contains('pestanas-eco')) continue;
                    for (const nodo of addedNodes) {
                        vista.copias++;
                        vista.maximo = Math.max(vista.maximo, destino.childElementCount);
                        vista.sucias += nodo.querySelectorAll(sucio).length + (nodo.matches(sucio) ? 1 : 0);
                    }
                }
            }).observe(document.documentElement, { subtree: true, childList: true });
        }
        """;

    [Fact]
    public async Task Cambiar_tres_veces_deprisa_no_acumula_copias_ni_deja_el_panel_transparente()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await AbrirFichaAsync(contexto);

        await CambiarTresVecesAsync(page);

        var panel = page.Locator(".pestanas-panel");
        await Assertions.Expect(page.Locator(".pestanas-eco > *")).ToHaveCountAsync(0);
        await Assertions.Expect(panel).ToHaveCSSAsync("opacity", "1");
        await Assertions.Expect(page.GetByRole(AriaRole.Tabpanel)).ToHaveCountAsync(1);
        // Control positivo: hubo entrada y copia saliente; y nunca dos a la vez ni con identificadores o nombres.
        Assert.True(await page.EvaluateAsync<int>("() => window.__fundido.animaciones") > 0);
        Assert.True(await page.EvaluateAsync<int>("() => window.__fundido.copias") > 0);
        Assert.Equal(1, await page.EvaluateAsync<int>("() => window.__fundido.maximo"));
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__fundido.sucias"));
    }

    [Fact]
    public async Task Con_movimiento_reducido_el_cambio_es_instantaneo()
    {
        await using var contexto = await fixture.Browser.NewContextAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await AbrirFichaAsync(contexto);

        await CambiarTresVecesAsync(page);

        Assert.True(await page.EvaluateAsync<int>("() => window.__fundido.cambios") >= 3);
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__fundido.animaciones"));
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__fundido.copias"));
    }

    [Fact]
    public async Task Si_el_guion_no_carga_las_pestanas_cambian_y_el_panel_se_ve_entero()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var cortadas = 0;
        await contexto.RouteAsync("**/js/pestanas-fundido*", ruta =>
        {
            cortadas++;
            return ruta.AbortAsync();
        });
        var page = await AbrirFichaAsync(contexto);

        await CambiarTresVecesAsync(page);

        Assert.True(cortadas > 0, "el guion no llegó a pedirse: el corte no probaría nada");
        await Assertions.Expect(page.Locator(".pestanas-panel")).ToHaveCSSAsync("opacity", "1");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__fundido.animaciones"));
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__fundido.copias"));
    }

    private async Task<IPage> AbrirFichaAsync(IBrowserContext contexto)
    {
        var page = await contexto.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos");
        await page.Locator("table tbody tr.fila-pulsable").First.Locator("a.boton-360-pagina").ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(
            new Regex(@"/documentos/tipos/[0-9a-f-]{36}$"), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Tabpanel)).ToBeVisibleAsync(new() { Timeout = 30_000 });
        return page;
    }

    private static async Task CambiarTresVecesAsync(IPage page)
    {
        await page.EvaluateAsync(Observar);
        var pestanas = page.GetByRole(AriaRole.Tablist).GetByRole(AriaRole.Tab);
        foreach (var indice in new[] { 1, 2, 0 })
            await Ayudas.SeleccionarPestanaAsync(page, pestanas.Nth(indice), $"pestaña {indice}");
    }
}
