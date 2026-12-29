using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    [Theory]
    [InlineData("empresas-contratistas")]
    [InlineData("trabajadores")]
    [InlineData("centros")]
    [InlineData("contratos")]
    [InlineData("validacion")]
    public async Task Filtros_Inbound_cada_panel_abierto_cabe_en_la_ventana(string ruta)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await EntrarEnDemoAsync(contexto, CorreoAdministradorTce, Ayudas.ContrasenaUsuariosPrueba);
        await AbrirAsync(pagina, ruta);
        if (ruta == "validacion")
        {
            await pagina.Locator(".dpv-mas").ClickAsync();
            await Expect(pagina.Locator(".dpv-mas")).ToHaveAttributeAsync("aria-expanded", "true");
        }

        var filtros = pagina.Locator(".pfb-disparador");
        await Expect(filtros).Not.ToHaveCountAsync(0);
        var disparadores = await filtros.AllAsync();
        Assert.NotEmpty(disparadores);
        foreach (var ancho in new[] { 768, 800, 900, 1024, 390, 1440 })
        {
            await pagina.SetViewportSizeAsync(ancho, 900);
            foreach (var disparador in disparadores)
            {
                await Expect(disparador).ToBeVisibleAsync();
                await disparador.ClickAsync();
                var panel = pagina.Locator(".pfb-panel");
                await Expect(panel.Locator(".pfb-buscar")).ToBeVisibleAsync();
                var etiqueta = await panel.GetAttributeAsync("aria-label");
                // Un panel fijo también puede salirse sin aumentar el scrollWidth de la página.
                var bordes = await panel.EvaluateAsync<double[]>("""
                    async panel => {
                        await document.fonts.ready;
                        const { left, right } = panel.getBoundingClientRect();
                        return [left, right, document.documentElement.clientWidth];
                    }
                    """);
                Assert.True(bordes[0] >= 0 && bordes[1] <= bordes[2],
                    $"{ruta}, filtro {etiqueta} a {ancho} px. Panel [{bordes[0]}, {bordes[1]}], ventana [0, {bordes[2]}].");
                await panel.GetByRole(AriaRole.Option, new() { Selected = true }).ClickAsync();
                await Expect(panel).ToHaveCountAsync(0);
            }
        }
    }

    [Fact]
    public async Task Configuracion_Inbound_muestra_el_apartado_activo_y_destaca_el_nombre_en_movil()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await EntrarEnDemoAsync(contexto, CorreoAdministradorTce, Ayudas.ContrasenaUsuariosPrueba);
        await pagina.SetViewportSizeAsync(390, 844);
        foreach (var ruta in new[] { "centros", "empresas-contratistas", "trabajadores" })
        {
            await AbrirAsync(pagina, ruta);
            var activa = pagina.Locator($".panel-configuracion [aria-current=page][href='inbound/{ruta}']");
            await Expect(activa).ToBeVisibleAsync();
            Assert.True(await activa.EvaluateAsync<bool>("""
                a => {
                    const entrada = a.getBoundingClientRect();
                    const barra = a.closest('.panel-configuracion').getBoundingClientRect();
                    return entrada.left >= barra.left - 1 && entrada.right <= barra.right + 1;
                }
                """), ruta);
        }
        var nombres = pagina.Locator("tr[data-trabajador] .nombre-fila-entidad");
        await Expect(nombres).Not.ToHaveCountAsync(0);
        var nombresDeFila = await nombres.AllAsync();
        Assert.NotEmpty(nombresDeFila);
        foreach (var nombre in nombresDeFila)
            await Expect(nombre).ToHaveCSSAsync("font-weight", "600");
    }

    [Fact]
    public async Task Vista_rapida_Inbound_respeta_las_columnas_y_sombrea_la_ficha_completa()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await EntrarEnDemoAsync(contexto, CorreoAdministradorTce, Ayudas.ContrasenaUsuariosPrueba);
        await pagina.SetViewportSizeAsync(1440, 900);
        await AbrirAsync(pagina, "plantillas");
        await pagina.Locator("tr[data-plantilla]").GetByRole(AriaRole.Button, new() { Name = CentroZaragoza }).ClickAsync();
        var fila = pagina.Locator(".pl-vista tr[data-requisito]").Filter(new()
        {
            Has = pagina.GetByRole(AriaRole.Checkbox, new() { Name = "Formación PRL del puesto" })
        });
        var origen = fila.Locator(".badge");
        await Expect(origen).ToBeVisibleAsync();
        await Expect(origen).ToHaveTextAsync("Propio de tu organización");
        Assert.True(await origen.EvaluateAsync<bool>("""
            badge => badge.getBoundingClientRect().right <= badge.closest('td').getBoundingClientRect().right
            """));
        var decision = pagina.Locator(".pl-th-sec");
        await Expect(decision).ToHaveCSSAsync("text-transform", "none");
        Assert.True(await decision.EvaluateAsync<bool>("s => getComputedStyle(s).fontSize === getComputedStyle(s.parentElement).fontSize"));

        await pagina.SetViewportSizeAsync(390, 844);
        await fila.HoverAsync();
        Assert.True(await fila.EvaluateAsync<bool>("fila => getComputedStyle(fila).backgroundColor !== 'rgba(0, 0, 0, 0)'"));
    }
}
