using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Cubre /documentos/subida-masiva (SubidaMasiva.razor) — sin ningún E2E
/// hasta ahora. A diferencia de las otras 4 pantallas de este bloque, esta
/// no sube un Excel: arrastra archivos (PDF/imagen/Word/.zip) y detecta
/// Trabajador + TipoDocumento por archivo (DetectarCamposDocumentoCommand). La IA
/// solo propone: todo archivo queda "Pendiente de confirmar" con lo detectado
/// prellenado y el Documento no existe hasta que una persona lo confirma
/// (decisión del propietario, 2026-09-19; antes, confianza >=95 lo creaba solo).
///
/// DeteccionPreviaDocumentoOptions.Activa es false por defecto (mismo
/// criterio "inerte por defecto" que el resto de integraciones de IA — ver
/// DetectarCamposDocumentoCommandHandler) y WebAppFixture no la activa, así
/// que en este entorno de test la detección devuelve confianza 0 siempre:
/// el archivo subido termina "Pendiente de confirmar" de forma
/// determinista, sin depender de que una IA real acierte. El test cubre por
/// tanto la rama de confirmación manual, que es la única alcanzable aquí; la
/// propuesta completa de la IA (y que no crea nada sin confirmar) la fijan los
/// bUnit de SubidaMasivaGen2Tests, porque ProveedorFalsoDocumentAI devuelve
/// confianza 50 y sin campos y no puede producir una propuesta completa.
///
/// SubidaMasiva.razor sí declara [Authorize(Roles=...)]: Administrador,
/// DireccionCae, CoordinadorCae, GestorCae y Consulta pueden abrir la
/// pantalla — a diferencia de "Importar documentos" (Administrador-only,
/// envuelto en AuthorizeView en Documentos.razor), no es de un solo rol. La
/// escritura real no la decide ese atributo: la bloquea
/// AutorizacionEscrituraBehavior sobre CrearDocumentoCommand, cuya lista
/// blanca no incluye Consulta (recibe Autorizacion.SoloLectura antes de que
/// el handler llegue a ejecutarse — ver
/// CrearDocumentoCommandBloqueadoParaConsultaTests, que compone el mediador
/// real para probarlo). El segundo test de esta clase confirma con un
/// usuario real que no es Administrador que la pantalla es alcanzable — no
/// es una suposición leída del código, es el comportamiento real.
/// </summary>
[Collection("AppCollection")]
public class SubidaMasivaTests(WebAppFixture fixture)
{
    [Fact]
    public async Task Subida_multiple_deja_el_archivo_pendiente_de_confirmar_y_crea_el_Documento_al_confirmar()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var razonSocialCliente = $"SubidaMasiva Cliente {sufijo}";
        var razonSocialEmpresa = $"SubidaMasiva Empresa {sufijo}";
        var nombreTrabajador = "Trabajador";
        var apellidosTrabajador = $"SubidaMasiva {sufijo}";
        var dniTrabajador = Ayudas.GenerarDniValido(88_300_001);

        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();
        var drawer = page.Locator(".drawer-panel");

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);

        // --- Preparación: Cliente → Empresa → Trabajador reales, mismo patrón que FlujoCriticoTests ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes");
        await page.GetByRole(AriaRole.Button, new() { Name = "+ Nuevo Cliente", Exact = true }).First.ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialCliente);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_994_101));
        await Ayudas.CompletarActividadYPrevencionAsync(page);
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // D-P11: el Tenant admite una sola Empresa propia activa; la de un test anterior deja de ser propia antes de esta alta.
        await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/empresas");
        await page.GetByRole(AriaRole.Button, new() { Name = "+ Nueva empresa", Exact = true }).First.ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialEmpresa);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_994_102));
        await drawer.GetByPlaceholder("Buscar…").FillAsync(razonSocialCliente);
        await drawer.GetByLabel(razonSocialCliente).CheckAsync();
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        await page.GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador", Exact = true }).First.ClickAsync();
        await Ayudas.SeleccionarEmpresaEnDrawerTrabajadorAsync(drawer, razonSocialEmpresa);
        await drawer.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(dniTrabajador);
        await drawer.GetByLabel("Nombre", new LocatorGetByLabelOptions { Exact = true }).FillAsync(nombreTrabajador);
        await drawer.GetByLabel("Apellidos").FillAsync(apellidosTrabajador);
        // El alta de Trabajador es un panel de tres pasos: en el primero el pie solo ofrece «Siguiente» y el secundario
        // «Guardar y terminar» (el mismo guardado); «Guardar» a secas solo existe en el último paso.
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar y terminar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Subida múltiple: un único PDF, sin detección IA activa en el entorno de test ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos/subida-masiva");

        var rutaPdf = Ayudas.GenerarPdfDePruebaEnDisco();
        try
        {
            await page.Locator(".zona-soltar-archivo-input").SetInputFilesAsync(rutaPdf);

            var item = page.Locator(".item-subida-masiva");
            await item.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            await Expect(item).ToContainTextAsync("Pendiente de confirmar", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
            await Expect(page.Locator(".progreso-subida-masiva")).ToContainTextAsync("1 por confirmar");

            // El visor pide el PDF de verdad: por la tubería entera y con la política de seguridad del navegador puesta.
            var vistaPrevia = await page.RunAndWaitForResponseAsync(
                () => item.GetByRole(AriaRole.Button, new() { Name = "Gestionar", Exact = true }).ClickAsync(),
                r => r.Url.Contains("/documentos/subida-masiva/vista-previa/", StringComparison.Ordinal));
            Assert.Equal(200, vistaPrevia.Status);
            Assert.Equal("application/pdf", vistaPrevia.Headers["content-type"]);
            await using (var otraSesion = await fixture.Browser.NewContextAsync())
            {
                await Ayudas.IniciarSesionAsync(await otraSesion.NewPageAsync(), fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
                await AfirmarQueNoSeSirveAsync(otraSesion, vistaPrevia.Url);
            }

            var confirmacion = item.Locator(".item-subida-masiva-confirmacion");
            await confirmacion.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

            await Expect(confirmacion.Locator(".error-campo-subida")).ToBeVisibleAsync();
            await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page,
                confirmacion.GetByLabel("Trabajador", new LocatorGetByLabelOptions { Exact = true }),
                $"{nombreTrabajador} {apellidosTrabajador} ({razonSocialEmpresa})");
            await Expect(confirmacion.Locator(".error-campo-subida")).Not.ToBeVisibleAsync();

            await confirmacion.GetByLabel("Tipo de documento").SelectOptionAsync(new SelectOptionValue { Label = "Certificado de aptitud médica" });

            // Sin fecha leída del archivo el campo NO se rellena con la de hoy: la persona la indica o no hay Documento.
            await Expect(confirmacion.GetByLabel("Fecha de emisión")).ToHaveValueAsync("");
            await confirmacion.GetByRole(AriaRole.Button, new() { Name = "Confirmar y crear", Exact = true }).ClickAsync();
            // Barrera antes de afirmar la ausencia: sin ver el aviso, "no está Creado" podría cumplirse antes de que el clic se procese.
            await Expect(page.GetByText("Indica la fecha de emisión antes de confirmar.")).ToBeVisibleAsync();
            await Expect(item).ToContainTextAsync("Pendiente de confirmar");
            await Expect(item).Not.ToContainTextAsync("Creado tras confirmar");

            await Ayudas.RellenarFechaAsync(confirmacion.GetByLabel("Fecha de emisión"), Ayudas.HoyDeNegocio());
            await confirmacion.GetByRole(AriaRole.Button, new() { Name = "Confirmar y crear", Exact = true }).ClickAsync();

            await Expect(item).ToContainTextAsync("Creado", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
            await AfirmarQueNoSeSirveAsync(contexto, vistaPrevia.Url);
        }
        finally
        {
            File.Delete(rutaPdf);
        }

        // --- Verificación real: el Documento existe en /documentos ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos");
        await page.GetByPlaceholder("Filtrar esta pantalla: Documento o propietario").FillAsync(apellidosTrabajador);
        var fila = page.Locator("tr", new PageLocatorOptions { HasText = apellidosTrabajador });
        await fila.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(fila).ToContainTextAsync("Certificado de aptitud médica");
        traza.Superada();
    }

    /// <summary>
    /// Defecto del 2026-09-22 (sesión de la PR #795): un archivo de más de 10 MB lanzaba una
    /// IOException sin capturar en OpenReadStream y el lote entero se perdía sin aviso, también
    /// los archivos válidos que iban con él. Con el navegador real: el grande aparece como error
    /// con su nombre y el límite, y el válido del mismo lote llega a "Pendiente de confirmar".
    /// </summary>
    [Fact]
    public async Task Un_archivo_de_mas_de_10_MB_se_avisa_y_el_valido_del_mismo_lote_sigue_adelante()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos/subida-masiva");

        var rutaPdf = Ayudas.GenerarPdfDePruebaEnDisco();
        var rutaGrande = Path.Combine(Path.GetTempPath(), $"grande-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(rutaGrande, new byte[(10 * 1024 * 1024) + 1]);
        try
        {
            await page.Locator(".zona-soltar-archivo-input").SetInputFilesAsync([rutaGrande, rutaPdf]);

            var items = page.Locator(".item-subida-masiva");
            await Expect(items).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });

            var filaGrande = items.Filter(new LocatorFilterOptions { HasText = Path.GetFileName(rutaGrande) });
            await Expect(filaGrande.Locator(".item-subida-masiva-error")).ToHaveTextAsync(
                $"«{Path.GetFileName(rutaGrande)}» supera el límite de 10 MB por archivo y no se ha subido.");

            var filaValida = items.Filter(new LocatorFilterOptions { HasText = Path.GetFileName(rutaPdf) });
            await Expect(filaValida).ToContainTextAsync("Pendiente de confirmar", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
            await Expect(page.Locator(".progreso-subida-masiva")).ToContainTextAsync("1 con error");
        }
        finally
        {
            File.Delete(rutaPdf);
            File.Delete(rutaGrande);
        }
    }

    /// <summary>
    /// SubidaMasiva.razor restringe por rol (a diferencia de "Importar
    /// documentos", Administrador-only) pero no es Administrador-only:
    /// sigue alcanzable por cualquiera de los cuatro roles internos con
    /// capacidad de escritura más Consulta — este test comprueba GestorCae
    /// como representante de "no Administrador-only", no el único caso
    /// posible.
    /// </summary>
    [Fact]
    public async Task Subida_multiple_es_alcanzable_por_un_rol_interno_que_no_es_Administrador()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos/subida-masiva");

        Assert.DoesNotContain("/acceso-denegado", page.Url);
        await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Subida múltiple de documentos" })
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
    }

    /// <summary>
    /// Frontera corregida (reconciliación de ramas, 2026-08-24): hasta ahora
    /// el rol Cliente —pensado para ver únicamente su propio Cliente en solo
    /// lectura, ver Roles.cs— llegaba igual que cualquier otro rol porque la
    /// página no filtraba por rol. Esto no era una fuga de datos (la capa de
    /// alcance y AutorizacionEscrituraBehavior ya lo contenían) pero sí un
    /// hueco de mínimo privilegio: exponía el shell de una herramienta
    /// interna a un rol que nunca navega hasta ella (NavMenu no le ofrece
    /// enlace). Ver PaginasInternasExcluyenAlRolClienteTests.
    /// </summary>
    [Fact]
    public async Task Subida_multiple_no_es_alcanzable_por_el_rol_Cliente()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("cliente", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos/subida-masiva");

        Assert.Contains("/acceso-denegado", page.Url);
    }

    /// <summary>Un 404 sin cuerpo: ni el PDF ni la página de «no encontrado» de la aplicación dentro del visor.</summary>
    private static async Task AfirmarQueNoSeSirveAsync(IBrowserContext sesion, string direccion)
    {
        var respuesta = await sesion.APIRequest.GetAsync(direccion, new APIRequestContextOptions { MaxRedirects = 0 });
        Assert.Equal(404, respuesta.Status);
        Assert.Empty(await respuesta.BodyAsync());
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
