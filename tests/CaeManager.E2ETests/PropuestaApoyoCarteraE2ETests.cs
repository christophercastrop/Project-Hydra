using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// Propuesta de apoyo de punta a punta, con dos sesiones de dos Gestores CAE del mismo Operador
/// CAE externo: la Gestora CAE principal de un Tenant propone desde «Dar acceso», el otro Gestor
/// CAE —que está trabajando en otro Tenant— la acepta desde la campana y abre el Tenant nuevo
/// por el POST revalidado de <c>/cuenta/cliente-activo</c>. Y el final del apoyo: ese Gestor CAE
/// se desasigna desde dentro del propio Tenant y el Tenant desaparece de su selector.
///
/// <para>
/// <b>Lo que solo esta capa prueba:</b> que la campana enseña la propuesta con otro Tenant activo
/// en la sesión real (cookie de Tenant, circuito, RLS de producción), y que la cartera recién
/// emitida autoriza de verdad el cambio de Tenant y la lectura de sus datos; y que, cerrada esa
/// cartera por «Desasignarme», la sesión real deja de ofrecer el Tenant y de leer sus datos. Las
/// reglas (quién propone, quién acepta, quién termina un apoyo, carreras) están en
/// Application.Tests e IntegrationTests.
/// </para>
///
/// <para>
/// Comparte fixture con <see cref="GestorCaeCarteraMultiTenantTests"/>. El Gestor CAE de apoyo
/// gana cartera en el Tenant A y la deja al final: queda una cartera cerrada y una propuesta
/// terminada. Ningún otro test de la colección usa esa cuenta. Los nombres duplican los de la siembra a propósito (este proyecto no referencia
/// Infrastructure).
/// </para>
/// </summary>
[Collection("AppCollectionGestorCaeCarteraMultiTenant")]
public class PropuestaApoyoCarteraE2ETests(WebAppFixtureGestorCaeCarteraMultiTenant fixture)
{
    private const string EmailGestoraPrincipal = "gestor.cartera.e2e@caemanager.local";
    private const string EmailGestorDeApoyo = "gestor.apoyo.e2e@caemanager.local";
    private const string NombreGestorDeApoyo = "Iván Roca (Gestor CAE de apoyo, E2E)";

    private const string TenantPropuesto = "Conservas Albatros S.L. (Tenant beneficiario E2E)";
    private const string TrabajadorDelTenantPropuesto = "Castany Olmo";
    private const string TrabajadorDelTenantActivo = "Ledesma Pardo";

    private static readonly LocatorAssertionsToBeVisibleOptions EsperaEnFrio = new() { Timeout = 30_000 };

    [Fact]
    public async Task La_principal_propone_el_apoyo_el_otro_Gestor_CAE_lo_acepta_desde_la_campana_abre_el_Tenant_y_al_desasignarse_lo_pierde()
    {
        var tenantPropuesto = await fixture.LeerValorSqlAsync(
            """SELECT "Id"::text FROM "Tenants" WHERE "Nombre" = @n""", ("n", TenantPropuesto));

        // ── A: la Gestora CAE principal propone desde «Dar acceso» ──
        await using (var contextoPrincipal = await fixture.Browser.NewContextAsync())
        {
            var page = await contextoPrincipal.NewPageAsync();
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestoraPrincipal, Ayudas.ContrasenaUsuariosPrueba);
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/cartera/solicitudes");

            // Por nombre accesible: el botón de cada fila lleva el del Tenant propietario.
            var darAcceso = page.GetByRole(AriaRole.Button, new() { Name = $"Dar acceso de apoyo a {TenantPropuesto}", Exact = true });
            var fila = page.Locator("[data-dar-acceso-operacion]").Filter(new() { Has = darAcceso });
            await Expect(fila).ToBeVisibleAsync(EsperaEnFrio);
            await darAcceso.ClickAsync();

            var desplegable = page.GetByLabel("Gestor CAE al que se lo propones", new() { Exact = true });
            await Expect(desplegable).ToBeVisibleAsync(EsperaEnFrio);
            await desplegable.SelectOptionAsync(new SelectOptionValue { Label = NombreGestorDeApoyo });
            await page.GetByRole(AriaRole.Button, new() { Name = "Proponer", Exact = true }).ClickAsync();

            await Expect(fila.Locator("[data-propuesta-enviada]")).ToContainTextAsync("sin responder todavía", new() { Timeout = 30_000 });
        }

        // ── B: el otro Gestor CAE, trabajando en otro Tenant, acepta desde la campana ──
        await using var contextoApoyo = await fixture.Browser.NewContextAsync();
        var pagina = await contextoApoyo.NewPageAsync();
        await Ayudas.IniciarSesionAsync(pagina, fixture.BaseUrl, EmailGestorDeApoyo, Ayudas.ContrasenaUsuariosPrueba);

        // Control: su Tenant activo es otro. Ve al Trabajador de ese Tenant y no al del propuesto.
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorDelTenantActivo}");
        await Expect(FilaDeTrabajador(pagina, TrabajadorDelTenantActivo)).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorDelTenantPropuesto}");
        await Expect(pagina.Locator(".estado-vacio")).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(FilaDeTrabajador(pagina, TrabajadorDelTenantPropuesto)).ToHaveCountAsync(0);

        await pagina.Locator("button.campana-boton").ClickAsync();
        // La propuesta es un tipo más de aviso de la campana: su clave es «apoyo:{id}».
        var propuesta = pagina.Locator("#panel-campana-avisos [data-aviso^='apoyo:']");
        await Expect(propuesta).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(propuesta).ToContainTextAsync($"te propone apoyo en {TenantPropuesto}");

        await propuesta.GetByRole(AriaRole.Button, new() { Name = $"Aceptar la propuesta de apoyo en {TenantPropuesto}", Exact = true }).ClickAsync();

        var aceptada = pagina.Locator("#panel-campana-avisos [data-propuesta-aceptada]");
        await Expect(aceptada).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(propuesta).ToHaveCountAsync(0);

        // Lo que la aceptación escribió: una cartera viva, sin la marca de principal y de rol Gestor CAE.
        Assert.Equal("false/GestorCae", await fixture.LeerValorSqlAsync(
            """
            SELECT string_agg(c."EsPrincipal"::text || '/' || c."Rol", ',')
            FROM "AsignacionesCartera" c
            JOIN "AspNetUsers" u ON u."Id" = c."UsuarioId"
            WHERE u."Email" = @e AND c."PropietarioTenantId"::text = @t
            """, ("e", EmailGestorDeApoyo), ("t", tenantPropuesto)));

        // ── B abre el Tenant: el POST revalidado, no un atajo ──
        var respuesta = await pagina.RunAndWaitForResponseAsync(
            () => aceptada.Locator("button[type=submit]").ClickAsync(),
            r => r.Url.Contains("/cuenta/cliente-activo") && r.Request.Method == "POST");
        Assert.True(respuesta.Status is >= 300 and < 400,
            $"POST a /cuenta/cliente-activo devolvió {respuesta.Status} al abrir «{TenantPropuesto}».");
        var destino = respuesta.Headers.GetValueOrDefault("location") ?? string.Empty;
        Assert.False(destino.Contains("acceso-denegado") || destino.Contains("iniciar-sesion"),
            $"El POST a /cuenta/cliente-activo redirigió a «{destino}»: la cartera recién aceptada no autorizó abrir «{TenantPropuesto}».");
        await Ayudas.EsperarCargaAsync(pagina, LoadState.NetworkIdle);

        await Expect(Ayudas.DisparadorSelectorTenant(pagina)).ToHaveAttributeAsync("data-tenant-id", tenantPropuesto, new() { Timeout = 30_000 });
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorDelTenantPropuesto}");
        await Expect(FilaDeTrabajador(pagina, TrabajadorDelTenantPropuesto)).ToHaveCountAsync(1, new() { Timeout = 30_000 });

        // ── B se desasigna, desde dentro del propio Tenant ──
        // Control positivo: el Tenant está en su selector antes de desasignarse.
        // Por el Id del Tenant (el value de la opción), no por su texto.
        var opcionDelTenant = pagina.Locator($".selector-tenant-panel [role=option][value='{tenantPropuesto}']");
        await Ayudas.AbrirSelectorTenantAsync(pagina);
        await Expect(opcionDelTenant).ToHaveCountAsync(1);
        await Ayudas.CerrarSelectorTenantAsync(pagina);

        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/cartera/solicitudes");
        // Por nombre accesible: el botón de cada acceso lleva el del Tenant propietario.
        var desasignarme = pagina.GetByRole(AriaRole.Button, new() { Name = $"Desasignarme de {TenantPropuesto}", Exact = true });
        var miApoyo = pagina.Locator("[data-mi-apoyo]").Filter(new() { Has = desasignarme });
        await Expect(miApoyo).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(miApoyo).ToContainTextAsync("Apoyo, a propuesta de", new() { Timeout = 30_000 });
        // Marca en este documento: solo desaparece cuando la página se vuelve a pedir entera (véase más abajo).
        await pagina.EvaluateAsync("() => { window.__antesDeLaRetirada = true; }");
        await desasignarme.ClickAsync();

        var confirmacion = pagina.GetByRole(AriaRole.Dialog, new() { Name = $"¿Desasignarte de {TenantPropuesto}?", Exact = true });
        await Expect(confirmacion).ToBeVisibleAsync(EsperaEnFrio);
        await confirmacion.GetByRole(AriaRole.Button, new() { Name = "Desasignarme", Exact = true }).ClickAsync();
        await Expect(pagina.Locator("[data-mi-apoyo]")).ToHaveCountAsync(0, new() { Timeout = 30_000 });

        // Lo que escribió: la cartera cerrada, la propuesta terminada y ni rastro de la fila heredada.
        Assert.Equal("Cerrada/RetiradaPorElOperador", await fixture.LeerValorSqlAsync(
            """
            SELECT string_agg(c."Estado" || '/' || c."MotivoCierre", ',')
            FROM "AsignacionesCartera" c
            JOIN "AspNetUsers" u ON u."Id" = c."UsuarioId"
            WHERE u."Email" = @e AND c."PropietarioTenantId"::text = @t
            """, ("e", EmailGestorDeApoyo), ("t", tenantPropuesto)));
        Assert.Equal("Terminada", await fixture.LeerValorSqlAsync(
            """
            SELECT string_agg(p."Estado", ',')
            FROM "PropuestasApoyoCartera" p
            JOIN "AspNetUsers" u ON u."Id" = p."DestinatarioUsuarioId"
            WHERE u."Email" = @e AND p."PropietarioTenantId"::text = @t
            """, ("e", EmailGestorDeApoyo), ("t", tenantPropuesto)));
        Assert.Equal("0", await fixture.LeerValorSqlAsync(
            """
            SELECT count(*)::text
            FROM "AsignacionesOperadorDelegado" f
            JOIN "DelegacionesTenant" d ON d."Id" = f."DelegacionTenantId"
            JOIN "AspNetUsers" u ON u."Id" = f."UsuarioId"
            WHERE u."Email" = @e AND d."TenantClienteId"::text = @t
            """, ("e", EmailGestorDeApoyo), ("t", tenantPropuesto)));

        // El circuito de B sigue con ese Tenant seleccionado. En su siguiente revalidación (cada 2 s en este fixture) ve que
        // la cartera se cerró, retira la selección y AccesoRetirado vuelve a pedir la página entera (forceLoad). Navegar
        // mientras tanto compite con esa recarga y Playwright aborta una de las dos (net::ERR_ABORTED, #794). Se espera
        // a lo observable: la marca de arriba solo desaparece cuando el documento nuevo sustituye al anterior, y el
        // nuevo avisa de que el acceso ya no está vigente. No se mira aquí el selector de Tenant: la recarga llega con
        // la cookie todavía puesta pero sin rol efectivo, la autorización de la página la deniega y /acceso-denegado,
        // donde la revalidación retira la selección y avisa, se pinta sin selector.
        await pagina.WaitForFunctionAsync("() => window.__antesDeLaRetirada === undefined", null, new() { Timeout = 30_000 });
        await Ayudas.EsperarCargaAsync(pagina, LoadState.NetworkIdle);
        await Expect(pagina.Locator(".aviso-fin-de-acceso")).ToContainTextAsync("Tu acceso a la organización que tenías seleccionada ya no está vigente.", new() { Timeout = 30_000 });

        // En la petición siguiente la sesión ya no está en ese Tenant ni lo ofrece. La recarga ya retiró
        // la selección, y en la cartera de B queda un solo Tenant beneficiario: esa petición lo activa por defecto
        // (TenantBeneficiarioPorDefectoMiddleware), que es donde estaba al iniciar sesión.
        // Control positivo: ve al Trabajador de ese Tenant. Sin esto, las ausencias de abajo pasarían también con la
        // página sin pintar o con la sesión fuera de todo Tenant.
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorDelTenantActivo}");
        await Expect(FilaDeTrabajador(pagina, TrabajadorDelTenantActivo)).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        // Con un solo Tenant en la cartera el selector no se pinta (ClientesAutorizados.SelectorVisible). Si el Tenant
        // propuesto siguiera entre los autorizados serían dos y el selector estaría, como antes de desasignarse.
        await Expect(Ayudas.DisparadorSelectorTenant(pagina)).ToHaveCountAsync(0);
        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorDelTenantPropuesto}");
        await Expect(pagina.Locator(".estado-vacio")).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(FilaDeTrabajador(pagina, TrabajadorDelTenantPropuesto)).ToHaveCountAsync(0);
        await Expect(Ayudas.DisparadorSelectorTenant(pagina)).ToHaveCountAsync(0);
    }

    /// <summary>La fila de la lista de Trabajadores que nombra a ese Trabajador: su botón de nombre, uno por fila.</summary>
    private static ILocator FilaDeTrabajador(IPage page, string apellidos) =>
        page.Locator(".marco-lista-trabajadores").GetByRole(AriaRole.Button,
            new() { NameRegex = new System.Text.RegularExpressions.Regex("^Abrir la vista rápida de .*" + System.Text.RegularExpressions.Regex.Escape(apellidos)) });
}
