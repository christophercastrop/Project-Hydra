using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionListados")]
public class BusquedaGlobalE2ETests(WebAppFixtureListados fixture)
{
    [Fact]
    public async Task Desde_Centros_la_busqueda_global_abre_la_ficha_del_Trabajador_elegido()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);

        // DatosPruebaSeeder puede repetir el nombre con sufijo «II». La lista identifica la ficha
        // exacta de forma independiente del buscador, sin fijar el Guid de la siembra.
        const string nombre = "Lisa Simpson";
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores?q={Uri.EscapeDataString(nombre)}");
        var lista = page.Locator(".marco-lista-trabajadores .lista-filas-acordeon");
        await Ayudas.EsperarListaListaAsync(lista);
        var fila = lista.Locator(".tarjeta-fila-acordeon", new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = $"Abrir la vista rápida de {nombre}", Exact = true })
        });
        var ruta = await fila.Locator("a.boton-360-pagina").GetAttributeAsync("href")
            ?? throw new InvalidOperationException("Falta el enlace a Trabajador 360.");
        Assert.StartsWith("/trabajadores/", ruta);

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
        await page.Locator(".barra-superior-derecha").GetByRole(AriaRole.Button, new() { Name = "Buscar", Exact = true }).ClickAsync();
        var dialogo = page.GetByRole(AriaRole.Dialog, new() { Name = "Buscar o ejecutar", Exact = true });
        await dialogo.GetByRole(AriaRole.Combobox, new() { Name = "Buscar o ejecutar", Exact = true }).FillAsync(nombre);
        var entidades = dialogo.GetByRole(AriaRole.Group, new() { Name = "Entidades", Exact = true });
        var resultado = entidades.Locator($"a[role=option][href='{ruta}']");
        await Expect(resultado.Locator(".buscador-item-titulo")).ToHaveTextAsync(nombre, new() { Timeout = 15_000 });
        await resultado.ClickAsync();
        await Expect(page).ToHaveURLAsync($"{fixture.BaseUrl}{ruta}", new() { Timeout = 15_000 });
        await Expect(page.Locator("[data-pieza='cabecera-identidad'] h1")).ToHaveTextAsync(nombre, new() { Timeout = 15_000 });
        await Expect(dialogo).ToHaveCountAsync(0);
        traza.Superada();
    }
}
