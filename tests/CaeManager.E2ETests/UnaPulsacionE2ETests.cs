using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Intro mantenido sobre un botón: el navegador repite el clic, y esos clics no se distinguen de uno nuevo en el servidor. Solo un
/// navegador real lo reproduce. Los botones se añaden a mano a una página de la aplicación, que carga el guion desde App.razor; que
/// <c>Boton</c> pinte la marca lo fija <c>BotonTests</c>.
/// </summary>
[Collection("AppCollection")]
public class UnaPulsacionE2ETests(WebAppFixture fixture)
{
    /// <summary>El caso sin marca es el control: si no repitiera, el otro no demostraría nada.</summary>
    [Theory]
    [InlineData(true, 1, 2)]
    [InlineData(false, 3, 4)]
    public async Task Intro_mantenido_solo_cuenta_una_vez_en_el_boton_marcado(bool marcado, int alMantener, int trasSoltarYPulsar)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await page.GotoAsync($"{fixture.BaseUrl}/cuenta/olvide-contrasena");
        await page.EvaluateAsync(
            """
            marcado => {
                window.clicsDePrueba = 0;
                const boton = document.createElement('button');
                boton.type = 'button';
                if (marcado) boton.setAttribute('data-una-pulsacion', '');
                boton.addEventListener('click', () => window.clicsDePrueba++);
                document.body.appendChild(boton);
                boton.focus();
            }
            """, marcado);

        // Una segunda pulsación sin soltar llega al navegador como repetición.
        await page.Keyboard.DownAsync("Enter");
        await page.Keyboard.DownAsync("Enter");
        await page.Keyboard.DownAsync("Enter");
        Assert.Equal(alMantener, await page.EvaluateAsync<int>("() => window.clicsDePrueba"));

        await page.Keyboard.UpAsync("Enter");
        await page.Keyboard.PressAsync("Enter");
        Assert.Equal(trasSoltarYPulsar, await page.EvaluateAsync<int>("() => window.clicsDePrueba"));
    }
}
