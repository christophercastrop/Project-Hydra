using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    [Fact]
    public async Task La_Gestora_CAE_consulta_las_revisiones_de_identidad_y_solo_la_administracion_del_Tenant_TCE_puede_configurarlas()
    {
        await using var contextoGestora = await fixture.Browser.NewContextAsync();
        var gestora = await EntrarAsync(contextoGestora, EmailGestoraTce);
        var contrato = await ContratoActivoDeZaragozaAsync();
        var consulta = await ConsultarAsync(gestora);
        await Expect(consulta.GetByRole(AriaRole.Checkbox)).ToHaveCountAsync(0);
        await Expect(consulta.Locator("[data-accion=confirmar-ajuste-revision-identidad]")).ToHaveCountAsync(0);

        await using var contextoAdministracion = await fixture.Browser.NewContextAsync();
        var administracion = await EntrarAsync(contextoAdministracion, "admin.deltasur.inbound@caemanager.local");
        var panel = await ConsultarAsync(administracion);
        var opcion = panel.GetByRole(AriaRole.Checkbox);
        var confirmar = panel.Locator("[data-accion=confirmar-ajuste-revision-identidad]");
        await Expect(opcion).ToBeEnabledAsync();
        await Expect(panel).ToContainTextAsync("Desactivar la opción mantiene las revisiones pendientes.");
        await Expect(confirmar).ToHaveCountAsync(0);
        var inicial = await opcion.IsCheckedAsync();
        await opcion.SetCheckedAsync(!inicial);
        await Expect(confirmar).ToBeEnabledAsync();
        await Expect(confirmar).ToHaveTextAsync("Guardar para todos los contratos de Centros Delta Sur S.A.");
        await opcion.SetCheckedAsync(inicial);
        await Expect(confirmar).ToHaveCountAsync(0);

        // El cambio afecta a todos los contratos del Cliente empresarial. Una nueva consulta
        // distingue el valor guardado del estado local de la casilla.
        try
        {
            await GuardarAsync(!inicial);
            await ConsultarAsync(administracion);
            await Expect(opcion).ToBeCheckedAsync(new() { Checked = !inicial });
        }
        finally
        {
            await ConsultarAsync(administracion);
            if (await opcion.IsCheckedAsync() != inicial)
                await GuardarAsync(inicial);
            await ConsultarAsync(administracion);
            await Expect(opcion).ToBeCheckedAsync(new() { Checked = inicial });
        }

        async Task GuardarAsync(bool valor)
        {
            await opcion.SetCheckedAsync(valor);
            await confirmar.ClickAsync();
            await Expect(panel).ToContainTextAsync("Se ha guardado la decisión.", new() { Timeout = EsperaMs });
            await Expect(confirmar).ToHaveCountAsync(0);
        }

        async Task<ILocator> ConsultarAsync(IPage pagina)
        {
            await AbrirAsync(pagina, $"contratos/{contrato}");
            var seccion = pagina.Locator("section[aria-labelledby=revision-identidad]");
            await Expect(seccion).ToHaveAccessibleNameAsync("Cambio del documento de identidad");
            await Expect(seccion.GetByRole(AriaRole.Status)).ToHaveCountAsync(0);
            await seccion.GetByRole(AriaRole.Button).ClickAsync();
            await Expect(seccion.GetByRole(AriaRole.Status)).ToHaveTextAsync("En este contrato no hay revisiones de identidad pendientes.");
            return seccion;
        }
    }

    [Fact]
    public async Task Desde_el_CIF_de_la_Empresa_contratista_se_llega_al_contrato_activo_con_la_propia_actividad_resuelta()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var gestora = await EntrarAsync(contexto, EmailGestoraTce);
        var contrato = await ContratoActivoDeZaragozaAsync();
        var cif = Ayudas.GenerarCifValido(8_300_001);
        await AbrirAsync(gestora, "empresas-contratistas");
        var filas = gestora.Locator("tr[data-empresa]");
        var buscar = gestora.Locator("[data-filtro-pantalla]");
        // El CIF de Ribera tiene los mismos primeros dígitos. El listado debe cambiar de Empresa.
        var ribera = Ayudas.GenerarCifValido(8_300_002);
        await buscar.FillAsync(ribera);
        await Expect(filas).ToHaveCountAsync(1);
        await Expect(filas).ToContainTextAsync(ribera);
        await buscar.FillAsync(cif);
        await Expect(filas).ToHaveCountAsync(1);
        await Expect(filas).ToContainTextAsync(cif);
        await Expect(filas).ToContainTextAsync(CentroZaragoza);
        var abrir = filas.Locator("[data-accion=abrir-empresa-contratista]");
        await Expect(abrir).ToHaveAccessibleNameAsync($"Abrir la ficha de {EmpresaContratista}");
        await abrir.ClickAsync();
        var ficha = gestora.GetByRole(AriaRole.Dialog);
        await Expect(ficha.Locator("[data-pieza=ficha-empresa-contratista]")).ToContainTextAsync(cif);
        var enlace = ficha.Locator($"a[href='/inbound/contratos/{contrato}']");
        await Expect(enlace).ToHaveTextAsync(CentroZaragoza);
        await enlace.ClickAsync();
        await Expect(gestora).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/contratos/{contrato}");
        await Expect(gestora.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync(cif);
        await Expect(gestora.Locator("[data-pieza=datos-contrato]")).ToContainTextAsync(CentroZaragoza);
        await gestora.Locator("[data-accion=editar-condiciones]").ClickAsync();
        var condiciones = gestora.GetByRole(AriaRole.Dialog);
        await Expect(condiciones).ToHaveAccessibleNameAsync("Editar contrato de acceso");
        await Expect(condiciones.Locator("input[name=cond-propia]")).ToHaveCountAsync(2);
        var marcada = condiciones.Locator("input[name=cond-propia]:checked");
        var alternativa = condiciones.Locator("input[name=cond-propia]:not(:checked)");
        await Expect(marcada).ToHaveAccessibleNameAsync("Sí");
        await Expect(alternativa).ToHaveAccessibleNameAsync("No");
        await alternativa.ClickAsync();
        await Expect(marcada).ToHaveAccessibleNameAsync("No");
        await alternativa.ClickAsync();
        await Expect(marcada).ToHaveAccessibleNameAsync("Sí");
    }

    private Task<string> ContratoActivoDeZaragozaAsync() =>
        fixture.LeerValorSqlAsync("""
            SELECT (SELECT c."Id"::text
                      FROM "ContratosAcceso" c
                      JOIN "Centros" z ON (z."TenantId", z."Id") = (c."TenantId", c."CentroId")
                      JOIN "Empresas" e ON (e."TenantId", e."Id") = (c."TenantId", c."EmpresaContratistaId")
                     WHERE c."Estado" = 'Activo' AND z."Nombre" = @centro AND e."Cif" = @cif)
            """, ("centro", CentroZaragoza), ("cif", Ayudas.GenerarCifValido(8_300_001)));
}
