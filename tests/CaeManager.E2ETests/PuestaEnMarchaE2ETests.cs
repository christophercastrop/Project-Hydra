using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

// Las pruebas de idioma no crean datos operativos en el Tenant propietario del Administrador
// inicial. Un único recorrido modifica ese Tenant para no depender del orden de ejecución.
[Collection("AppCollectionConCatalan")]
public class PuestaEnMarchaE2ETests(WebAppFixtureConCatalan fixture)
{
    [Fact]
    public async Task Del_Inicio_vacio_al_panel_con_el_primer_Trabajador()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var pagina = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/");

        var guia = pagina.Locator(".guia-inicio");
        await Expect(guia.Locator("li")).ToHaveCountAsync(3);
        await Expect(guia.Locator(".hecho")).ToHaveCountAsync(0);
        await Expect(guia.GetByRole(AriaRole.Button, new() { Name = "Nuevo trabajador" })).ToBeDisabledAsync();
        await Expect(guia.Locator("a[href='/trabajadores?accion=crear']")).ToHaveCountAsync(0);
        await Expect(guia.Locator("a[href='/empresas?accion=crear']")).ToHaveTextAsync("Crear mi Empresa");
        await guia.Locator("a[href='/importacion']").ClickAsync();
        await Expect(pagina.Locator(".nav-vistas-importacion")).ToBeVisibleAsync();

        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?accion=crear");
        var panel = pagina.Locator(".drawer-panel");
        var pie = panel.Locator(".drawer-pie");
        var terminar = pie.GetByRole(AriaRole.Button, new() { Name = "Guardar y terminar", Exact = true });
        await Expect(panel.Locator(".aviso-requisito")).ToContainTextAsync("Cada Trabajador pertenece a una Empresa.");
        await Expect(terminar).ToBeDisabledAsync();
        await Expect(pie.GetByRole(AriaRole.Button, new() { Name = "Siguiente", Exact = true })).ToBeDisabledAsync();
        await panel.Locator(".aviso-requisito a[href='/empresas?accion=crear']").ClickAsync();

        const string empresa = "Montajes del Canal";
        await panel.GetByLabel("Razón social").FillAsync(empresa);
        await panel.GetByLabel("Identificación fiscal *", new() { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_999_908));
        await pie.GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await Expect(panel).ToBeHiddenAsync(new() { Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/");
        await Expect(guia.Locator(".hecho")).ToHaveCountAsync(1);
        await Expect(guia.Locator(".hecho")).ToContainTextAsync("Da de alta tu Empresa");
        await Expect(guia.Locator(".hecho a, .hecho button")).ToHaveCountAsync(0);
        await guia.Locator("a[href='/trabajadores?accion=crear']").ClickAsync();
        await Ayudas.SeleccionarEmpresaEnDrawerTrabajadorAsync(panel, empresa);
        await Expect(panel.Locator(".aviso-requisito")).ToHaveCountAsync(0);
        await panel.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(Ayudas.GenerarDniValido(88_000_108));
        await panel.GetByLabel("Nombre", new() { Exact = true }).FillAsync("Elsa");
        await panel.GetByLabel("Apellidos").FillAsync("Ríos");
        await terminar.ClickAsync();
        await Expect(panel).ToBeHiddenAsync(new() { Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/");
        await Expect(pagina.Locator(".dashboard-resumen a[href='/trabajadores'] .tarjeta-metrica-valor")).ToHaveTextAsync("1");
        await Expect(guia).ToHaveCountAsync(0);
        traza.Superada();
    }

    [Fact]
    public async Task Sin_Visitas_ni_Centros_no_ofrece_historial_y_el_alta_explica_el_requisito()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/visitas");

        var vacio = pagina.Locator(".lista-design .estado-vacio");
        await Expect(vacio).ToContainTextAsync("Todavía no hay visitas programadas");
        await Expect(vacio).Not.ToContainTextAsync("Puede haber visitas ya finalizadas");
        await Expect(vacio).Not.ToContainTextAsync("Ver también las finalizadas");
        await vacio.GetByRole(AriaRole.Button, new() { Name = "+ Nueva visita" }).ClickAsync();
        var panel = pagina.Locator(".drawer-panel");
        await Expect(panel.Locator(".aviso-requisito a[href='/centros?accion=crear']")).ToBeVisibleAsync();
        await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true })).ToBeDisabledAsync();
    }
}
