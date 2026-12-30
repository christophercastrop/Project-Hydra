using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

[Collection("AppCollectionMultiTenant")]
public class PlataformaE2ETests(WebAppFixtureConSegundoTenant fixture)
{
    [Fact]
    public async Task Administracion_global_distingue_al_Actor_real_del_Usuario_simulado_y_reserva_las_acciones_de_plataforma()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var plataforma = await AbrirComoAdminPlataformaAsync(contexto);
        await Expect(plataforma.GetByRole(AriaRole.Heading, new() { Name = "Administración global", Exact = true })).ToBeVisibleAsync();
        var identidad = plataforma.Locator(".administracion-global-identidad");
        await Expect(identidad.Locator("dt")).ToHaveTextAsync(new[] { "Actor real", "Usuario simulado", "Vía de acceso", "Capacidad activa" });
        Assert.Collection(await identidad.Locator("dd").AllTextContentsAsync(),
            actor => Assert.True(Guid.TryParse(actor, out var id) && id != Guid.Empty),
            simulado => Assert.Equal("Ninguno", simulado),
            via => Assert.Equal("Normal", via),
            capacidad => Assert.Equal("Ninguna", capacidad));
        await Expect(plataforma.Locator("a[href='/plataforma/alta-organizacion'] strong")).ToHaveTextAsync("Alta de organización");
        await Expect(plataforma.Locator("#rotacion-carnes")).ToHaveTextAsync("Clave de firma de los carnés de acceso");

        await using var otroContexto = await fixture.Browser.NewContextAsync();
        var gestorCae = await otroContexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(gestorCae, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(gestorCae, $"{fixture.BaseUrl}/configuracion/plataforma");
        // La respuesta al acto fundacional solo aparece al terminar la carga, también para quien carece de la concesión.
        await Expect(gestorCae.GetByRole(AriaRole.Heading, new() { Name = "No hay nada que inicializar aquí", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(gestorCae.Locator("a[href='/plataforma/alta-organizacion']")).ToHaveCountAsync(0);
        await Expect(gestorCae.Locator("#rotacion-carnes")).ToHaveCountAsync(0);
        traza.Superada();
    }

    [Fact]
    public async Task Cancelar_la_emergencia_descarta_el_motivo_y_la_rotacion_ordinaria_exige_uno_nuevo()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await AbrirComoAdminPlataformaAsync(contexto);
        var seccion = page.Locator("section[aria-labelledby='rotacion-carnes']");
        ILocator Boton(string nombre) => seccion.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true });
        var motivo = seccion.GetByLabel("Motivo para el registro de auditoría", new() { Exact = true });

        await Boton("Rotación de emergencia").ClickAsync();
        await Expect(seccion.Locator("strong")).ToContainTextAsync("Todos los carnés anteriores dejarán de funcionar de inmediato");
        var invalidar = Boton("Rotar e invalidar todos los carnés");
        await Expect(invalidar).ToBeDisabledAsync();
        await motivo.FillAsync("Simulacro de emergencia de la organización ficticia");
        await Expect(invalidar).ToBeEnabledAsync();
        await Boton("Cancelar").ClickAsync();
        await Expect(seccion.Locator("p[role=status]")).ToHaveCountAsync(0);

        await Boton("Rotación ordinaria").ClickAsync();
        await Expect(seccion.Locator("strong")).ToHaveTextAsync("Los carnés anteriores seguirán funcionando hasta que caduquen.");
        await Expect(motivo).ToHaveValueAsync("");
        var conservar = Boton("Rotar y conservar los carnés");
        await Expect(conservar).ToBeDisabledAsync();
        await motivo.FillAsync("Renovación programada de prueba");
        await Expect(conservar).ToBeEnabledAsync();
        await conservar.ClickAsync();
        await Expect(seccion.Locator("p[role=status]")).ToHaveTextAsync("Clave rotada. Se conservan los carnés anteriores.", new() { Timeout = 15_000 });
        await Expect(Boton("Rotación ordinaria")).ToBeEnabledAsync();
        traza.Superada();
    }

    private async Task<IPage> AbrirComoAdminPlataformaAsync(IBrowserContext contexto)
    {
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        await ActoFundacionalE2E.InicializarSiProcedeAsync(page, fixture.BaseUrl);
        // La página consulta la concesión al entrar. El acto fundacional solo actualiza su propia tarjeta.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/configuracion/plataforma");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "No hay nada que inicializar aquí", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        return page;
    }
}
