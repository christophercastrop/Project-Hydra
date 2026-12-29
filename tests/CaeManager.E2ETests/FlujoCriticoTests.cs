using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Cubre el flujo de negocio crítico end-to-end, priorizado explícitamente
/// por el usuario sobre la cobertura módulo a módulo (ver Project-Hydra-Negocio/tecnico/ROADMAP.md,
/// "Iniciativa de hardening" § Tests E2E automatizados): login → crear
/// Cliente → crear Empresa asociada → crear Trabajador de esa Empresa →
/// subir un Documento suyo → el semáforo de vigencia muestra el estado
/// correcto. Un único test deliberadamente largo en vez de varios tests
/// pequeños con estado compartido — cada paso depende del anterior
/// (Empresa necesita el Cliente, Trabajador necesita la Empresa, Documento
/// necesita el Trabajador) y dividirlo solo añadiría fragilidad de orden de
/// ejecución sin ganar nada.
/// </summary>
[Collection("AppCollection")]
public class FlujoCriticoTests(WebAppFixture fixture)
{
    [Fact]
    public async Task Flujo_completo_login_cliente_empresa_trabajador_documento_semaforo()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var razonSocialCliente = $"Cliente E2E {sufijo}";
        var razonSocialEmpresa = $"Empresa E2E {sufijo}";
        var nombreTrabajador = "Trabajador";
        var apellidosTrabajador = $"E2E {sufijo}";
        var dniTrabajador = Ayudas.GenerarDniValido(88_000_001);

        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);

        var drawer = page.Locator(".drawer-panel");

        // --- Crear Cliente ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes");

        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo Cliente", Exact = true }).ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialCliente);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_999_901));
        await Ayudas.CompletarActividadYPrevencionAsync(page);
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Crear Empresa asociada al Cliente ---
        // D-P11: el Tenant admite una sola Empresa propia activa; la de un test anterior deja de ser propia antes de esta alta.
        await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/empresas");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nueva empresa", Exact = true }).ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialEmpresa);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_999_902));

        // El selector de Clientes es una lista de checkboxes con buscador (ver
        // SelectorMultiple.razor) — se filtra por el nombre exacto que
        // acabamos de crear en vez de buscar entre los 200 clientes sembrados.
        await drawer.GetByPlaceholder("Buscar…").FillAsync(razonSocialCliente);
        await drawer.GetByLabel(razonSocialCliente).CheckAsync();

        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();

        // Desde Centro 360 § 0.10 el Drawer de "Editar" se retiró de las
        // listas (la edición pasó al Context Workspace) — el de aquí es
        // solo-creación y se cierra normalmente al guardar, sin cambiar de
        // título.
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Crear Trabajador de esa Empresa ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador", Exact = true }).ClickAsync();

        // El radio "Empresa" ya viene marcado por defecto (ver Trabajadores.razor.cs, _tipoEmpleador = "empresa").
        // GetByLabel("Empresa") es ambiguo dentro del drawer: además del
        // <select> de CampoSelect, el propio radio de "tipo de empleador"
        // también se llama "Empresa" — se desambigua por rol (combobox vs.
        // radio) en vez de por texto.
        //
        // DDL-076 (tramo 3.2b): en perfil Cliente Directo con una única
        // Empresa, el selector se resuelve en silencio — no aparece ningún
        // combobox, solo un CampoInfo de solo lectura. Cuál de las dos ramas
        // renderiza depende de cuántas Empresas existan ya en el tenant
        // compartido de "AppCollection" en ese instante (no solo de esta),
        // así que comprobar comboEmpresa.CountAsync() nada más abrir el
        // drawer es una carrera real — visto en CI, no una hipótesis: Blazor
        // puede no haber terminado de decidir la rama todavía. Se espera
        // primero a que cualquiera de las dos esté realmente visible.
        await Ayudas.SeleccionarEmpresaEnDrawerTrabajadorAsync(drawer, razonSocialEmpresa);
        await drawer.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(dniTrabajador);
        await drawer.GetByLabel("Nombre", new LocatorGetByLabelOptions { Exact = true }).FillAsync(nombreTrabajador);
        await drawer.GetByLabel("Apellidos").FillAsync(apellidosTrabajador);

        // El alta es un panel de tres pasos (Lo básico, Trabajo, Contacto): se recorren y el último paso termina con «Guardar»
        // exacto (en los pasos anteriores el primario es «Siguiente» y «Guardar y terminar» es un secundario).
        var pie = drawer.Locator(".drawer-pie");
        await pie.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Siguiente", Exact = true }).ClickAsync();
        await Assertions.Expect(drawer.Locator(".indicador-pasos-panel .indicador-pasos-activo")).ToContainTextAsync("Trabajo");
        await pie.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Siguiente", Exact = true }).ClickAsync();
        await Assertions.Expect(drawer.Locator(".indicador-pasos-panel .indicador-pasos-activo")).ToContainTextAsync("Contacto");
        await pie.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Subir Documento del Trabajador con vencimiento a 10 días (Urgente: umbral rojo = 15 días) ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo documento", Exact = true }).ClickAsync();

        // Ámbito por defecto ya es Trabajador (ver Documentos.razor.cs, _ambitoAplicacion).
        // El selector de Trabajador es el combobox del kit (CampoBuscarSelect): se busca y se pulsa la opción.
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page,
            drawer.GetByLabel("Trabajador", new LocatorGetByLabelOptions { Exact = true }),
            $"{nombreTrabajador} {apellidosTrabajador} ({razonSocialEmpresa})");

        // El aviso de datos de salud sigue al tipo elegido, incluso al cambiarlo sin cerrar el panel.
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page, drawer.GetByLabel("Tipo de documento"), "Certificado de aptitud médica");
        var aviso = drawer.Locator(".aviso-certificado-aptitud[role=note]");
        await Assertions.Expect(aviso).ToBeVisibleAsync();
        await Assertions.Expect(aviso).ToContainTextAsync("Sube solo el certificado de aptitud, nunca el informe médico ni los resultados de las pruebas.");
        await Assertions.Expect(aviso).ToContainTextAsync("se guarda todo lo que subas");

        // "Formación PRL de convenio" no tiene vencimiento automático (ver
        // TipoDocumentoSeedData) — habilita el campo de fecha de vencimiento
        // manual, indispensable para fijar determinísticamente el estado del
        // semáforo en vez de depender del cálculo automático por meses.
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page, drawer.GetByLabel("Tipo de documento"), "Formación PRL de convenio");
        await Assertions.Expect(aviso).ToHaveCountAsync(0);

        var hoy = Ayudas.HoyDeNegocio();
        // Exact: true — sin esto, GetByLabel hace match por substring y también
        // resuelve el botón "Copiar fecha de emisión a vencimiento" (mismo
        // patrón que "Trabajador" más arriba, ver DrawerGestionDocumento.razor).
        await Ayudas.RellenarFechaAsync(drawer.GetByLabel("Fecha de emisión", new LocatorGetByLabelOptions { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(drawer.GetByLabel("Fecha de vencimiento"), hoy.AddDays(10));

        var rutaPdf = Ayudas.GenerarPdfDePruebaEnDisco();
        try
        {
            await drawer.Locator("input[type=\"file\"]").SetInputFilesAsync(rutaPdf);
            await drawer.GetByText("Archivo adjuntado correctamente.").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

            await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
            await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });
        }
        finally
        {
            File.Delete(rutaPdf);
        }

        // --- El semáforo de vigencia muestra "Urgente" para este Documento ---
        // La búsqueda del grid filtra por PropietarioNombre/TipoDocumentoNombre,
        // no por DNI (ver ObtenerDocumentosQueryHandler) — se busca por los
        // apellidos únicos del trabajador de prueba. No hace falta esperar el
        // debounce de CampoTexto (300ms) a mano: el WaitForAsync de más abajo
        // reintenta hasta encontrar la fila, que solo aparece una vez que el
        // grid recibe la búsqueda ya filtrada.
        await page.GetByPlaceholder("Filtrar esta pantalla: Documento o propietario").FillAsync(apellidosTrabajador);

        var fila = page.GetByRole(AriaRole.Row, new() { Name = apellidosTrabajador });
        await fila.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        // Desde el 2026-10-08 Urgente y Próximo comparten la pastilla «Por vencer» (ámbar); lo que
        // dice que está a 10 días —dentro del umbral rojo— es el relativo de «Vence» (Estado ya no lo repite).
        var insigniaEstado = fila.Locator(".badge-advertencia");
        await insigniaEstado.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        Assert.Equal("Por vencer", (await insigniaEstado.InnerTextAsync()).Trim());
        Assert.Matches("^en (9|10|11) días$", (await fila.Locator(".documentos-vigencia-subtitulo").InnerTextAsync()).Trim());
        traza.Superada();
    }
}
