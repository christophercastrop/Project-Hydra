using System.Diagnostics;
using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// El Administrador del Operador CAE externo opera sobre Pizza Planet y comprueba su liquidación.
/// La reclamación se dirige a la Empresa empleadora. La cuota mensual corresponde al Tenant
/// beneficiario de la operación, con independencia de cuántas reclamaciones haya enviado.
/// </summary>
[Collection("AppCollectionEscenariosDireccion")]
public class RecorridoOutboundE2ETests(WebAppFixtureEscenariosDireccion fixture)
{
    private const string Beneficiario = "Pizza Planet S.L.";
    private const string Empleadora = "Limpiezas Raccoon S.L.";
    private const string Trabajadora = "Paula Campos Lara";
    private const string Certificado = "Certificado de aptitud médica";
    private const string Correo = "agenda.raccoon@e2e.test";

    [Fact]
    public async Task Del_requisito_del_Centro_y_su_reclamacion_al_cierre_mensual_y_la_referencia_de_factura()
    {
        var tenant = await fixture.LeerValorSqlAsync(
            """SELECT "Id"::text FROM "Tenants" WHERE "Nombre" = @nombre""", ("nombre", Beneficiario));
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(
            page, fixture.BaseUrl, Ayudas.EmailAdministradorConsultora, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, Beneficiario);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenant);

        await ExigirCertificadoVigenteAsync(page, tenant);
        await ReclamarALaEmpleadoraAsync(page, tenant);
        await ComprobarLiquidacionAsync(page, tenant);
        traza.Superada();
    }

    private async Task ExigirCertificadoVigenteAsync(IPage page, string tenant)
    {
        // EscenariosDireccionDemoSeeder: el puesto c2 de Umbrella tiene el certificado vencido
        // y trabaja en el segundo Centro. El catálogo ya exige el tipo de documento por defecto.
        var centro = await fixture.LeerValorSqlAsync(
            """
            SELECT c."Id"::text FROM "Centros" c
            JOIN "Asignaciones" a ON a."TenantId" = c."TenantId" AND a."CentroId" = c."Id"
            JOIN "Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
            WHERE c."TenantId" = @tenant::uuid AND c."CodigoCentro" = 'DIR-502'
              AND t."Nombre" || ' ' || t."Apellidos" = @nombre
            """,
            ("tenant", tenant), ("nombre", Trabajadora));
        var url = $"{fixture.BaseUrl}/centros/{centro}?pestana=requisitos";
        await Ayudas.NavegarYEsperarAsync(page, url);
        await page.GetByRole(AriaRole.Button, new() { Name = "Gestionar requisitos", Exact = true }).ClickAsync();
        var editar = page.GetByRole(AriaRole.Button, new() { Name = $"Editar ajustes de {Certificado}", Exact = true });
        var fila = page.Locator(".requisitos-fila").Filter(new() { Has = editar });
        await editar.ClickAsync();
        var bloqueo = fila.GetByRole(AriaRole.Checkbox, new() { Name = "Bloquea el acceso" });
        await Expect(bloqueo).Not.ToBeCheckedAsync();
        await bloqueo.CheckAsync();
        await fila.GetByRole(AriaRole.Button, new() { Name = "Guardar ajustes", Exact = true }).ClickAsync();
        await Expect(page.Locator(".toast-exito .toast-mensaje")).ToHaveTextAsync("Requisito guardado en este centro.");

        await Ayudas.NavegarYEsperarAsync(page, url);
        var requisito = page.Locator("[data-bloque='trabajador'] .centro-requisito").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Link, new() { Name = Certificado, Exact = true })
        });
        await Expect(requisito.Locator("[data-estado='bloquea']")).ToBeVisibleAsync();
    }

    private async Task ReclamarALaEmpleadoraAsync(IPage page, string tenant)
    {
        var url = $"{fixture.BaseUrl}/documentos?pestana=reclamaciones";
        await Ayudas.NavegarYEsperarAsync(page, url);
        var nueva = page.GetByRole(AriaRole.Tab, new() { Name = "+ Nueva reclamación", Exact = true });
        await nueva.ClickAsync();
        var tarjeta = page.Locator(".tarjeta-reclamacion").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Heading, new() { Name = Empleadora, Exact = true })
        });
        var vencido = tarjeta.Locator("tbody tr").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Cell, new() { Name = Certificado })
        });
        await Expect(vencido).ToContainTextAsync("Vencido");
        await Expect(vencido.GetByRole(AriaRole.Checkbox)).ToBeCheckedAsync();
        await Expect(vencido.GetByRole(AriaRole.Cell, new() { Name = Trabajadora, Exact = true })).ToBeVisibleAsync();

        await tarjeta.GetByRole(AriaRole.Button, new() { Name = "Añadir contacto", Exact = true }).ClickAsync();
        var agenda = page.Locator("[role=dialog] .drawer-cuerpo");
        await agenda.GetByLabel("Nombre").FillAsync("Agenda Raccoon");
        await agenda.GetByLabel("Email").FillAsync(Correo);
        await page.Locator("[role=dialog] .drawer-pie").GetByRole(AriaRole.Button,
            new() { Name = "Guardar y terminar", Exact = true }).ClickAsync();
        await Expect(tarjeta.GetByRole(AriaRole.Checkbox, new() { Name = Correo })).ToBeCheckedAsync();

        await ConfirmarReclamacionAsync(tarjeta, page);
        await Expect(page.Locator(".toast.toast-error")).ToContainTextAsync("No pudimos enviar el correo de la reclamación");
        await Expect(tarjeta).ToContainTextAsync("Nunca reclamado.");

        // Con el correo cerrado, el primer intento solo deja el registro técnico. Simulamos el
        // acuse del transporte antes del reintento. Es el comando real el que debe recuperar
        // el envío de esta cuenta, registrar la reclamación y hacerla visible en el historial.
        var envio = await fixture.LeerValorSqlAsync(
            """
            SELECT min(e."Id"::text) FROM "EnviosReclamacion" e JOIN "AspNetUsers" u ON u."Id" = e."UsuarioId"
            WHERE e."TenantId" = @t::uuid AND u."NormalizedEmail" = upper(@cuenta)
              AND e."ReclamacionDocumentalId" IS NULL AND cardinality(e."Entregados") = 0
            HAVING count(*) = 1
            """,
            ("t", tenant), ("cuenta", Ayudas.EmailAdministradorConsultora));
        var acuses = await fixture.EjecutarSqlAsync(
            """
            UPDATE "EnviosReclamacion" e SET "Entregados" = ARRAY[@correo], "Version" = gen_random_uuid()
            WHERE e."TenantId" = @t::uuid AND e."Id" = @envio::uuid
              AND e."ReclamacionDocumentalId" IS NULL AND cardinality(e."Entregados") = 0
            """,
            ("correo", Correo), ("t", tenant), ("envio", envio));
        Assert.Equal(1, acuses);
        await Ayudas.NavegarYEsperarAsync(page, url);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Nunca reclamado", Exact = true })).ToBeVisibleAsync();
        await nueva.ClickAsync();
        await ConfirmarReclamacionAsync(tarjeta, page);
        await Expect(tarjeta).ToContainTextAsync("Última reclamación: hoy.");

        await Ayudas.NavegarYEsperarAsync(page, url);
        var enviada = page.Locator(".reclamaciones-enviadas").GetByRole(AriaRole.Row, new() { Name = Correo });
        await Expect(enviada).ToHaveCountAsync(1);
        await Expect(enviada).ToContainTextAsync(Empleadora);
        await Expect(enviada.Locator(".reclamaciones-enviadas-documentos")).ToHaveTextAsync("1");
        Assert.Equal("1", await fixture.LeerValorSqlAsync(
            """
            SELECT count(*)::text FROM "EnviosReclamacion" e
            JOIN "ReclamacionesDocumentales" r ON r."TenantId" = e."TenantId" AND r."Id" = e."ReclamacionDocumentalId"
            WHERE e."TenantId" = @t::uuid AND e."Id" = @envio::uuid AND r."DestinatarioEmail" = @correo
            """,
            ("t", tenant), ("envio", envio), ("correo", Correo)));
    }

    private static async Task ConfirmarReclamacionAsync(ILocator tarjeta, IPage page)
    {
        await tarjeta.GetByRole(AriaRole.Button, new() { Name = "Enviar reclamación (1)", Exact = true }).ClickAsync();
        var revision = page.GetByRole(AriaRole.Dialog, new() { Name = "Revisar antes de enviar", Exact = true });
        await Expect(revision).ToContainTextAsync(Correo);
        var cuerpo = revision.Locator(".reclamacion-revision-cuerpo");
        await Expect(cuerpo).ToContainTextAsync(Trabajadora);
        await Expect(cuerpo).ToContainTextAsync(Certificado);
        await revision.GetByRole(AriaRole.Button, new() { Name = "Confirmar y enviar", Exact = true }).ClickAsync();
    }

    private async Task ComprobarLiquidacionAsync(IPage page, string tenant)
    {
        var hoy = Ayudas.HoyDeNegocio();
        var mes = new DateOnly(hoy.Year, hoy.Month, 1).AddMonths(-1);
        var periodo = mes.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var referencia = $"E2E-PP-{periodo}";

        // La siembra inicia la operación hace 30 días. El día 31 puede no tocar el mes anterior.
        // Solo en ese caso extendemos la vigencia de prueba. El cierre lo hace el servicio al arrancar.
        await fixture.EjecutarSqlAsync(
            """
            UPDATE "AsignacionesOperacion" SET "VigenciaDesde" = @inicio::timestamp AT TIME ZONE 'Europe/Madrid'
            WHERE "PropietarioTenantId" = @t::uuid AND NOT "EsRaiz" AND "Servicio" = 'Outbound'
              AND "OperadorTenantId" = (SELECT "Id" FROM "Tenants" WHERE "Nombre" = @operador)
              AND "VigenciaDesde" >= ((@inicio::date + interval '1 month') AT TIME ZONE 'Europe/Madrid')
            """,
            ("inicio", $"{periodo}-01"), ("t", tenant), ("operador", Ayudas.NombreTenantConsultora));

        var url = $"{fixture.BaseUrl}/facturacion";
        await Ayudas.NavegarYEsperarAsync(page, url);
        var empresa = page.Locator(".fct-lista-tarjeta").GetByRole(AriaRole.Option, new() { Name = Beneficiario });
        await empresa.ClickAsync();
        var detalle = page.Locator(".fct-detalle");
        var cabecera = detalle.GetByRole(AriaRole.Heading, new() { Name = Beneficiario, Exact = true });
        await Expect(cabecera).ToBeVisibleAsync();
        // Si Madrid cambió de mes durante la carga, el mes seleccionado ya puede
        // admitir cobros. Abrimos el nuevo mes en curso y mantenemos el cierre preparado.
        if (Ayudas.HoyDeNegocio().Month != hoy.Month)
        {
            await Ayudas.NavegarYEsperarAsync(page, url);
            await empresa.ClickAsync();
            await Expect(cabecera).ToBeVisibleAsync();
        }
        await Expect(page.Locator(".fct-estado [data-estado='en-curso']")).ToBeVisibleAsync();
        await Expect(detalle.Locator(".fct-cobro select")).ToHaveCountAsync(0);

        await AbrirCierreAsync(page, empresa, mes);
        var cobro = detalle.Locator(".fct-cobro");
        await Expect(cobro).ToHaveAttributeAsync("data-cobro", "pendiente");
        await cobro.Locator("select").SelectOptionAsync("Cobrada");
        var campo = cobro.Locator("input[type=text]");
        await campo.FillAsync(referencia);
        await campo.BlurAsync();
        await cobro.GetByRole(AriaRole.Button, new() { Name = "Guardar cobro", Exact = true }).ClickAsync();
        await Expect(cobro.Locator(".fct-cobro-referencia")).ToHaveTextAsync($"Factura {referencia}");

        await Ayudas.NavegarYEsperarAsync(page, url);
        await AbrirCierreAsync(page, empresa, mes);
        await Expect(cobro).ToHaveAttributeAsync("data-cobro", "cobrada");
        await Expect(campo).ToHaveValueAsync(referencia);

        var enlace = page.Locator($"a[href='/facturacion/liquidacion-operador.csv?anyo={mes.Year}&mes={mes.Month}']");
        var descarga = await page.RunAndWaitForDownloadAsync(() => enlace.ClickAsync());
        await using var flujo = await descarga.CreateReadStreamAsync();
        using var lector = new StreamReader(flujo);
        var filas = (await lector.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        var propias = filas.Where(f => f.Contains($";{Beneficiario};", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(propias);
        Assert.All(propias, fila =>
        {
            Assert.Contains($";{periodo};Cerrado;", fila);
            Assert.Contains($";Cobrada;{referencia};", fila);
        });
        Assert.DoesNotContain(filas.Except(propias), fila => fila.Contains(referencia, StringComparison.Ordinal));
    }

    private static async Task AbrirCierreAsync(IPage page, ILocator empresa, DateOnly mes)
    {
        var cultura = CultureInfo.GetCultureInfo("es-ES");
        var titulo = cultura.TextInfo.ToTitleCase(mes.ToString("MMMM yyyy", cultura));
        var boton = page.Locator($".fct-mes[title='{titulo}']");
        var estado = page.Locator(".fct-estado [data-estado]");
        // El cierre de arranque es asíncrono. La pantalla solo vuelve a consultar al cambiar de mes.
        var espera = Stopwatch.StartNew();
        while (true)
        {
            await boton.ClickAsync();
            await Expect(boton).ToHaveAttributeAsync("aria-pressed", "true");
            await Expect(estado).ToBeVisibleAsync();
            if (await estado.GetAttributeAsync("data-estado") != "sin-cerrar" || espera.Elapsed >= TimeSpan.FromSeconds(30))
                break;

            await Ayudas.NavegarYEsperarAsync(page, page.Url);
        }
        await Expect(estado).ToHaveAttributeAsync("data-estado", "cerrado");
        await empresa.ClickAsync();
        await Expect(page.Locator(".fct-detalle h2")).ToHaveTextAsync(Beneficiario);
        await Expect(page.Locator(".fct-detalle-sub")).ToHaveTextAsync(titulo);
        await Expect(page.Locator(".fct-congelada")).ToBeVisibleAsync();
    }
}
