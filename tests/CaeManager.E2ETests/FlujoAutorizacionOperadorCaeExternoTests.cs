using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Incremento 1b del aprovisionamiento: el Administrador de un Tenant propietario que
/// YA existe autoriza a un Operador CAE externo que el Actor de Plataforma TALVEG le
/// sugiere por enlace. TALVEG solo preselecciona; la única escritura es el clic del
/// Administrador (<c>CrearDelegacionTenantCommand</c>).
///
/// <para>
/// Dos contextos de navegador sin cookies compartidas: el Actor de Plataforma
/// (<see cref="Ayudas.EmailAdministrador"/>, tras el acto fundacional) da de alta un
/// Operador CAE externo nuevo y copia su enlace de autorización; el Administrador del
/// Tenant de verificación B (<c>SegundoTenantSeeder</c>, sin delegaciones propias) lo
/// abre y autoriza. Operador nuevo por ejecución; cada fixture arranca con su propia base.
/// </para>
///
/// <para>
/// Revocar ya no es suyo: revocan el Gestor CAE, el Coordinador CAE, la Dirección CAE y el
/// Administrador del propio Operador CAE externo con alcance sobre el Tenant propietario
/// (decisiones de producto del 2026-10-26), así que al Administrador del Tenant propietario no
/// se le pinta «Revocar acceso». Que el Administrador del Operador CAE externo revoque y no
/// reactive se recorre en <c>FlujoAltaYRevocacionDelegacionTests</c>; aquí el
/// Operador CAE externo recién creado no tiene ninguna cuenta con sesión.
/// </para>
/// </summary>
[Collection("AppCollectionMultiTenant")]
public class FlujoAutorizacionOperadorCaeExternoTests(WebAppFixtureConSegundoTenant fixture)
{
    private const string EmailAdministradorSegundoTenant = "admin-segundo-tenant@caemanager.local";
    private const string ContrasenaAdministradorSegundoTenant = "SegundoTenant#2026";

    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_autoriza_el_Operador_sugerido_por_TALVEG_y_no_puede_revocarlo()
    {
        var nombreOperador = $"Operador CAE E2E {Guid.NewGuid().ToString("N")[..8]}";

        // --- Actor de Plataforma TALVEG: alta del Operador y enlace de autorización ---
        await using var contextoPlataforma = await fixture.Browser.NewContextAsync();
        await contextoPlataforma.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var plataforma = await contextoPlataforma.NewPageAsync();
        await Ayudas.IniciarSesionAsync(plataforma, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        await ActoFundacionalE2E.InicializarSiProcedeAsync(plataforma, fixture.BaseUrl);

        await Ayudas.NavegarYEsperarAsync(plataforma, $"{fixture.BaseUrl}/delegaciones");
        await plataforma.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Nuevo Operador CAE externo", Exact = true }).ClickAsync();
        var modalOperador = plataforma.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Nuevo Operador CAE externo", Exact = true });
        await modalOperador.GetByLabel("Nombre del Operador CAE externo", new LocatorGetByLabelOptions { Exact = true }).FillAsync(nombreOperador);
        // FS-22: el primer Administrador se indica en el mismo acto. Correo nuevo por
        // ejecución, como el nombre: el correo de una cuenta es único entre Tenants.
        await modalOperador.GetByLabel("Correo del primer Administrador", new LocatorGetByLabelOptions { Exact = true })
            .FillAsync($"primer-administrador-{Guid.NewGuid().ToString("N")[..8]}@operador-e2e.test");
        await modalOperador.GetByLabel("Nombre del primer Administrador", new LocatorGetByLabelOptions { Exact = true }).FillAsync("Marta Ruiz");
        await modalOperador.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Crear", Exact = true }).ClickAsync();
        await modalOperador.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // El alta enseña el enlace de activación de esa cuenta (no se envía correo); hasta
        // cerrarlo, su modal tapa las tarjetas.
        var modalActivacion = plataforma.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Operador CAE externo creado", Exact = true });
        await modalActivacion.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(modalActivacion.Locator(".operadores-cae-enlace")).ToContainTextAsync("/cuenta/restablecer-contrasena?userId=");
        await modalActivacion.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Hecho", Exact = true }).ClickAsync();
        await modalActivacion.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        var tarjetaOperador = plataforma.Locator(".operadores-cae-tarjeta", new PageLocatorOptions { Has = plataforma.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = nombreOperador, Exact = true }) });
        await tarjetaOperador.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Copiar enlace de autorización" }).ClickAsync();
        // El toast de BotonCopiar es la barrera: la escritura en el portapapeles es un
        // JSInterop asíncrono y leerlo justo tras el clic puede adelantarse (DeepLinksTests).
        await plataforma.GetByText("Se copió el enlace de autorización al portapapeles.").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        var enlace = await plataforma.EvaluateAsync<string>("navigator.clipboard.readText()");
        Assert.Contains("/delegaciones?autorizar=", enlace);

        // --- Administrador del Tenant propietario B: abre el enlace y autoriza ---
        await using var contextoB = await fixture.Browser.NewContextAsync();
        var paginaB = await contextoB.NewPageAsync();
        await Ayudas.IniciarSesionAsync(paginaB, fixture.BaseUrl, EmailAdministradorSegundoTenant, ContrasenaAdministradorSegundoTenant);
        await Ayudas.NavegarYEsperarAsync(paginaB, enlace);

        var modalAutorizar = paginaB.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Autorizar un Operador CAE externo", Exact = true });
        await modalAutorizar.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        var candidato = modalAutorizar.GetByRole(AriaRole.Option, new LocatorGetByRoleOptions { Name = nombreOperador });
        await Expect(candidato).ToHaveAttributeAsync("aria-selected", "true", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        await Expect(modalAutorizar).ToContainTextAsync("TALVEG te sugiere este Operador CAE externo");

        // Sugerir no es autorizar: hasta el clic, el Tenant B no tiene ningún vínculo.
        var tarjetaVinculo = paginaB.Locator(".delegaciones-tarjeta", new PageLocatorOptions { Has = paginaB.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = $"{nombreOperador} nos gestiona", Exact = true }) });
        Assert.Equal(0, await tarjetaVinculo.CountAsync());

        await modalAutorizar.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Autorizar", Exact = true }).ClickAsync();
        await modalAutorizar.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        await Ayudas.AbrirDetalleDeDelegacionAsync(paginaB, nombreOperador);
        await tarjetaVinculo.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(tarjetaVinculo).ToContainTextAsync("Activa");

        // Autorizó el acceso, pero revocarlo es del equipo del Operador CAE externo, no suyo.
        await Expect(tarjetaVinculo.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Revocar acceso", Exact = true }))
            .Not.ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}

internal static class ActoFundacionalE2E
{
    // La colección comparte la base de pruebas. Cualquiera de los recorridos puede ser el primero.
    public static async Task InicializarSiProcedeAsync(IPage page, string baseUrl)
    {
        await Ayudas.NavegarYEsperarAsync(page, $"{baseUrl}/configuracion/plataforma");
        var puerta = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Inicializar administración global" });
        var yaInicializada = page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "No hay nada que inicializar aquí" });
        await puerta.Or(yaInicializada).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        if (await puerta.CountAsync() > 0)
        {
            await puerta.ClickAsync();
            var confirmacion = page.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Confirmar el acto fundacional" });
            await confirmacion.GetByLabel(
                "Entiendo que este paso se ejecuta una sola vez y no vuelve a estar disponible.").CheckAsync();
            await confirmacion.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Sí, inicializar" }).ClickAsync();
            await Assertions.Expect(yaInicializada).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        }
    }
}
