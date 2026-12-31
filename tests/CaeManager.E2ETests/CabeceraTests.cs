using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// La cabecera rediseñada (menú de usuario con avatar, buscador con atajo, campana de avisos,
/// cabecera fija con sombra y banda de avisos). Comprueba el comportamiento interactivo que no
/// tiene prueba de componente: el menú de <c>wwwroot/js/cabecera.js</c> (apertura, Esc, clic fuera,
/// teclado) y la sombra al desplazar. El resto —iniciales, migas, chip, campana— lo cubren los
/// tests de componente de Web.Tests.
/// </summary>
[Collection("AppCollection")]
public class CabeceraTests(WebAppFixture fixture)
{
    [Fact]
    public async Task El_menu_de_usuario_abre_con_el_avatar_y_cierra_con_Esc_devolviendo_el_foco()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        var avatar = page.Locator("#menu-cuenta-boton");
        var panel = page.Locator("#menu-cuenta-panel");
        await Assertions.Expect(avatar).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(panel).ToBeHiddenAsync();

        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        await Assertions.Expect(avatar).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(panel.GetByRole(AriaRole.Menuitem, new() { Name = "Cerrar sesión" })).ToBeVisibleAsync();

        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(avatar).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(avatar).ToBeFocusedAsync();
    }

    [Fact]
    public async Task El_Gestor_CAE_abre_el_registro_de_derechos_desde_su_cuenta()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.AbrirMenuDeUsuarioAsync(page);

        var enlace = page.Locator("#menu-cuenta-panel").GetByRole(AriaRole.Menuitem,
            new() { Name = "Derechos del interesado", Exact = true });
        await Assertions.Expect(enlace).ToHaveAttributeAsync("href", "/derechos-interesado");
        await enlace.ClickAsync();
        var alta = page.Locator(".registro-derecho").GetByRole(AriaRole.Button,
            new() { Name = "Registrar solicitud", Exact = true });
        await Assertions.Expect(alta).ToBeVisibleAsync();
        await Assertions.Expect(alta).ToBeDisabledAsync();
    }

    [Fact]
    public async Task Un_clic_fuera_cierra_el_menu_de_usuario()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        await page.Locator("main#contenido-principal").ClickAsync(new() { Position = new Position { X = 5, Y = 5 } });

        await Assertions.Expect(page.Locator("#menu-cuenta-boton")).ToHaveAttributeAsync("aria-expanded", "false");
    }

    [Fact]
    public async Task La_cabecera_gana_sombra_al_desplazar_la_pagina_y_la_pierde_arriba()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await page.SetViewportSizeAsync(1280, 400);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        var cabecera = page.Locator(".cabecera-fija");
        await Assertions.Expect(cabecera).Not.ToHaveAttributeAsync("data-desplazada", "");

        // El que desplaza es main.contenido (el shell mide la ventana), no el documento. Se fuerza altura dentro de él:
        // la pantalla de aterrizaje puede ser más corta que el visor.
        await page.EvaluateAsync("""
            () => {
                const c = document.getElementById('contenido-principal');
                const relleno = document.createElement('div');
                relleno.style.height = '3000px';
                c.appendChild(relleno);
                c.scrollTop = 400;
            }
            """);
        await Assertions.Expect(cabecera).ToHaveAttributeAsync("data-desplazada", "");
        // El documento no desborda (sin doble barra): con el relleno dentro, lo que crece es main.contenido.
        Assert.True(await page.EvaluateAsync<bool>(
            "() => document.documentElement.scrollHeight <= document.documentElement.clientHeight"));

        await page.EvaluateAsync("document.getElementById('contenido-principal').scrollTop = 0");
        await Assertions.Expect(cabecera).Not.ToHaveAttributeAsync("data-desplazada", "");
    }

    [Fact]
    public async Task En_movil_la_cabecera_deja_solo_iconos_y_el_menu_de_usuario_sigue_ofreciendo_cerrar_sesion()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailGestorRefrielectric, Ayudas.ContrasenaUsuariosPrueba);

        // El login espera el menú lateral, que en móvil no existe: se entra en escritorio y se estrecha.
        await page.SetViewportSizeAsync(375, 812);
        await Ayudas.NavegarYEsperarAsync(page, fixture.BaseUrl);

        await Assertions.Expect(page.Locator(".boton-buscador-global-texto")).ToBeHiddenAsync();

        var desborde = await page.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth");
        Assert.False(desborde, "la cabecera en móvil no puede provocar desplazamiento horizontal");

        await Ayudas.AbrirMenuDeUsuarioAsync(page);
        await Assertions.Expect(page.Locator(".boton-cerrar-sesion")).ToBeVisibleAsync();

        // El panel de la campana se ancla al ancho de la pantalla: no puede salirse por la izquierda.
        await page.Locator("button.campana-boton").ClickAsync();
        var caja = await page.Locator("#panel-campana-avisos.abierto").BoundingBoxAsync();
        Assert.NotNull(caja);
        Assert.True(caja!.X >= 0 && caja.X + caja.Width <= 375, $"el panel de avisos se sale de la pantalla: x={caja.X}, ancho={caja.Width}");
    }
}
