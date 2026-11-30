using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// Visión de cartera (/vision-cartera) sin prerender (R-01). bUnit no reproduce el circuito, así que la propiedad que
/// el cambio de modo de render podría romper se fija aquí: con <c>prerender: false</c>,
/// <c>AntiforgeryStateProvider.GetAntiforgeryToken()</c> sigue devolviendo un token en el circuito y el formulario
/// «Cambiar organización» lo lleva en su campo oculto. Sin ese token el POST a /cuenta/cliente-activo daría 400.
/// </summary>
[Collection("AppCollection")]
public class VisionCarteraSinPrerenderTests(WebAppFixture fixture)
{
    [Fact]
    public async Task El_formulario_de_cambiar_organizacion_lleva_el_token_antifalsificacion_sin_prerender()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministradorConsultora, Ayudas.ContrasenaUsuariosPrueba);

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/vision-cartera");

        var token = page.Locator(".celda-accion-organizacion form[action='/cuenta/cliente-activo'] input[name=__RequestVerificationToken]").First;
        await Expect(token).ToHaveAttributeAsync("value", new Regex(".+"));
    }
}
