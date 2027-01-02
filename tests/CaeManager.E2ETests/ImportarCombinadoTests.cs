using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Cubre la plantilla Combinada del asistente unificado (/importacion,
/// Importacion.razor — Plantillas["combinada"]), alcanzada desde
/// /clientes/importar-combinado, que desde H-1 (2026-09-02) redirige ahí en
/// vez de renderizar su propia página (ImportarCombinado.razor pasó a ser un
/// stub de redirección — el hub absorbe las migraciones tabulares, 0 enlaces
/// entrantes propios). A diferencia de la plantilla simple de Clientes (ver
/// ImportarClientesTests), esta sí recoge CIF y Empresa, así que es la única
/// de las plantillas de un solo Excel que puede dar de alta Cliente y Centro
/// nuevos de verdad (ver ClosedXmlPlantillaCombinadaService y
/// EjecutarImportacionCombinadaCommandHandler) — un único libro de 4 hojas
/// (Clientes, Empresas, Centros, Trabajadores) encadena las cuatro altas.
///
/// La misma fila que prueba el alta también lleva, en la propia hoja
/// Clientes, una segunda fila con un CIF deliberadamente inválido (dígito de
/// control corrupto vía Ayudas.InvalidarCif) — es el caso "malformed CIF"
/// que este bloque de tests debe demostrar que la app detecta y omite en
/// vez de importar en silencio: la fila con CIF roto nunca llega a
/// PlanImportacionCombinadaDto.Clientes, así que ya aparece en Omitidos
/// desde el paso 2 (a diferencia de ImportarClientesTests, donde la omisión
/// solo se descubre al confirmar) y se confirma que jamás se creó el Cliente.
/// </summary>
[Collection("AppCollection")]
public class ImportarCombinadoTests(WebAppFixture fixture)
{
    [Fact]
    public async Task El_plan_omite_al_Cliente_empresarial_sin_criticidad_y_acepta_la_N_explicita()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var sinDato = $"Sin indicación {sufijo}";
        var noCritico = $"Indicación expresa {sufijo}";
        using var libro = new XLWorkbook();
        libro.Worksheets.Add("Clientes").Cell(1, 1).InsertData(new string[][]
        {
            ["Razón social", "CIF", "Crítico (C/N)", "CNAE", "Organización SPA"],
            [sinDato, Ayudas.GenerarCifValido(9_996_021), "", "43.21", "No tiene SPA"],
            [noCritico, Ayudas.GenerarCifValido(9_996_022), "N", "43.21", "No tiene SPA"]
        });
        libro.Worksheets.Add("Empresas").Cell(1, 1).InsertData(new[] { new[] { "Razón social", "Clientes asociados (separados por ;)" } });
        libro.Worksheets.Add("Centros").Cell(1, 1).InsertData(new[] { new[] { "Nombre", "Cliente", "Empresa" } });
        libro.Worksheets.Add("Trabajadores").Cell(1, 1).InsertData(new[] { new[] { "Nombre", "Apellidos", "DNI", "Empresa" } });

        var ruta = Ayudas.GuardarLibroDePruebaEnDisco(libro, "criticidad-combinada.xlsx");
        try
        {
            await using var contexto = await fixture.Browser.NewContextAsync();
            var page = await contexto.NewPageAsync();
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes/importar-combinado");
            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar con Combinada", Exact = true }).ClickAsync();
            await Ayudas.SubirArchivoDeImportacionAsync(page, ruta);
            await Ayudas.EsperarPlanDeImportacionAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Ver plan de importación", Exact = true }).ClickAsync();

            var altas = page.Locator(".arbol-plan-importacion [data-nodo-cliente]");
            await Expect(altas).ToHaveCountAsync(1);
            await Expect(altas).ToHaveAttributeAsync("data-nodo-cliente", noCritico);
            await Expect(page.GetByTestId("plan-omitir")).ToHaveTextAsync("1 se omitirán");
            var omitida = page.Locator(".tabla-plan-importacion-envoltorio tbody").GetByRole(AriaRole.Row, new() { Name = sinDato });
            await Expect(omitida).ToContainTextAsync("En la columna «Crítico (C/N)», escribe C si es crítico o N si no lo es.");
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public async Task El_plan_excluye_la_segunda_Empresa_propia_y_sus_dependientes_en_arbol_y_en_lista()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var clienteEmpresarial = $"Destino {sufijo}";
        var primera = $"Primera {sufijo}";
        var segunda = $"Segunda {sufijo}";
        var centro = $"Nave {sufijo}";
        var apellidos = $"Prueba {sufijo}";
        using var libro = new XLWorkbook();
        libro.Worksheets.Add("Clientes").Cell(1, 1).InsertData(new string[][]
        {
            ["Razón social", "CIF", "Crítico (C/N)", "CNAE", "Organización SPA"],
            [clienteEmpresarial, Ayudas.GenerarCifValido(9_996_011), "N", "43.21", "No tiene SPA"]
        });
        libro.Worksheets.Add("Empresas").Cell(1, 1).InsertData(new string[][]
        {
            ["Razón social", "Clientes asociados (separados por ;)"],
            [primera, clienteEmpresarial],
            [segunda, clienteEmpresarial]
        });
        libro.Worksheets.Add("Centros").Cell(1, 1).InsertData(new string[][]
        {
            ["Nombre", "Cliente", "Empresa"],
            [centro, clienteEmpresarial, segunda]
        });
        libro.Worksheets.Add("Trabajadores").Cell(1, 1).InsertData(new string[][]
        {
            ["Nombre", "Apellidos", "DNI", "Empresa"],
            ["Ana", apellidos, Ayudas.GenerarDniValido(88_100_011), segunda]
        });
        var ruta = Ayudas.GuardarLibroDePruebaEnDisco(libro, "limite-empresa.xlsx");
        try
        {
            await using var contexto = await fixture.Browser.NewContextAsync();
            var page = await contexto.NewPageAsync();
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes/importar-combinado");
            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar con Combinada", Exact = true }).ClickAsync();
            await Ayudas.SubirArchivoDeImportacionAsync(page, ruta);
            await Ayudas.EsperarPlanDeImportacionAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Ver plan de importación", Exact = true }).ClickAsync();

            var arbol = page.Locator(".arbol-plan-importacion");
            await Expect(arbol.Locator("[data-nodo-empresa]")).ToContainTextAsync(primera);
            await Expect(arbol.Locator("[data-nodo-hijo]")).ToHaveCountAsync(0);
            var crear = page.GetByTestId("plan-crear");
            var omitir = page.GetByTestId("plan-omitir");
            await Expect(crear).ToBeVisibleAsync();
            await Expect(crear).ToHaveTextAsync("2 se crearán");
            await Expect(omitir).ToBeVisibleAsync();
            await Expect(omitir).ToHaveTextAsync("3 se omitirán");

            var tabla = page.Locator(".tabla-plan-importacion-envoltorio tbody");
            var filas = tabla.GetByRole(AriaRole.Row);
            await Expect(filas).ToHaveCountAsync(3);
            var empresaOmitida = filas.Filter(new() { Has = page.GetByRole(AriaRole.Cell, new() { Name = segunda, Exact = true }) });
            await Expect(empresaOmitida).ToContainTextAsync("solo puede tener una activa");
            var motivo = $"La empresa \"{segunda}\" no se va a crear";
            var filaCentro = tabla.GetByRole(AriaRole.Row, new() { Name = centro });
            var filaTrabajador = tabla.GetByRole(AriaRole.Row, new() { Name = apellidos });
            await Expect(filaCentro).ToContainTextAsync(motivo);
            await Expect(filaTrabajador).ToContainTextAsync(motivo);

            await page.GetByRole(AriaRole.Button, new() { Name = "Lista plana", Exact = true }).ClickAsync();
            await Expect(arbol).ToHaveCountAsync(0);
            await Expect(filas).ToHaveCountAsync(5);
            await Expect(filaCentro).ToContainTextAsync(motivo);
            await Expect(filaTrabajador).ToContainTextAsync(motivo);
            var textos = await filas.AllTextContentsAsync();
            Assert.Equal(2, textos.Count(texto => texto.Contains(motivo, StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public async Task Importacion_combinada_crea_Cliente_Empresa_Centro_y_Trabajador_y_omite_la_fila_con_CIF_invalido()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var razonSocialCliente = $"Combinado Cliente {sufijo}";
        var cifCliente = Ayudas.GenerarCifValido(9_996_001);
        var razonSocialClienteInvalido = $"Combinado Cliente Invalido {sufijo}";
        var cifInvalido = Ayudas.InvalidarCif(Ayudas.GenerarCifValido(9_996_002));
        var razonSocialEmpresa = $"Combinado Empresa {sufijo}";
        var nombreCentro = $"Combinado Centro {sufijo}";
        var apellidosTrabajador = $"Combinado {sufijo}";
        var dniTrabajador = Ayudas.GenerarDniValido(88_100_001);

        var libro = new XLWorkbook();

        var hojaClientes = libro.Worksheets.Add("Clientes");
        hojaClientes.Cell(1, 1).Value = "Razón social";
        hojaClientes.Cell(1, 2).Value = "CIF";
        hojaClientes.Cell(1, 3).Value = "Crítico (C/N)";
        hojaClientes.Cell(1, 4).Value = "CNAE";
        hojaClientes.Cell(1, 5).Value = "Organización SPA";
        foreach (var fila in new[] { 2, 3 })
        {
            hojaClientes.Cell(fila, 4).Value = "43.21";
            hojaClientes.Cell(fila, 5).Value = "No tiene SPA";
        }
        hojaClientes.Cell(2, 1).Value = razonSocialCliente;
        hojaClientes.Cell(2, 2).Value = cifCliente;
        hojaClientes.Cell(2, 3).Value = "N";
        // Fila deliberadamente inválida — CIF con dígito de control roto.
        hojaClientes.Cell(3, 1).Value = razonSocialClienteInvalido;
        hojaClientes.Cell(3, 2).Value = cifInvalido;
        hojaClientes.Cell(3, 3).Value = "N";

        var hojaEmpresas = libro.Worksheets.Add("Empresas");
        hojaEmpresas.Cell(1, 1).Value = "Razón social";
        hojaEmpresas.Cell(1, 2).Value = "Clientes asociados (separados por ;)";
        hojaEmpresas.Cell(2, 1).Value = razonSocialEmpresa;
        hojaEmpresas.Cell(2, 2).Value = razonSocialCliente;

        var hojaCentros = libro.Worksheets.Add("Centros");
        hojaCentros.Cell(1, 1).Value = "Nombre";
        hojaCentros.Cell(1, 2).Value = "Cliente";
        hojaCentros.Cell(1, 3).Value = "Empresa";
        hojaCentros.Cell(2, 1).Value = nombreCentro;
        hojaCentros.Cell(2, 2).Value = razonSocialCliente;
        hojaCentros.Cell(2, 3).Value = razonSocialEmpresa;

        var hojaTrabajadores = libro.Worksheets.Add("Trabajadores");
        hojaTrabajadores.Cell(1, 1).Value = "Nombre";
        hojaTrabajadores.Cell(1, 2).Value = "Apellidos";
        hojaTrabajadores.Cell(1, 3).Value = "DNI";
        hojaTrabajadores.Cell(1, 4).Value = "Empresa";
        hojaTrabajadores.Cell(2, 1).Value = "Combinado";
        hojaTrabajadores.Cell(2, 2).Value = apellidosTrabajador;
        hojaTrabajadores.Cell(2, 3).Value = dniTrabajador;
        hojaTrabajadores.Cell(2, 4).Value = razonSocialEmpresa;

        var rutaExcel = Ayudas.GuardarLibroDePruebaEnDisco(libro, "importar-combinado.xlsx");

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        try
        {
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            // D-P11: el Tenant admite una sola Empresa propia activa; se libera antes del plan para que la hoja Empresas cree la suya.
            await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
            // /clientes/importar-combinado redirige aquí con la plantilla ya preseleccionada (H-1).
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes/importar-combinado");
            await Expect(page).ToHaveURLAsync(new Regex(@"/importacion\?plantilla=combinada$"));

            // El botón lleva el nombre corto de la plantilla, como el mockup
            // «Importar datos» (el título entero sigue en la zona de soltar).
            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar con Combinada", Exact = true }).ClickAsync();
            await Ayudas.SubirArchivoDeImportacionAsync(page, rutaExcel);

            // --- Paso 2 "Revisar plan": las 4 altas nuevas y la fila inválida ya aislada ---
            await Ayudas.EsperarPlanDeImportacionAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Ver plan de importación", Exact = true }).ClickAsync();

            // GetByText("Revisar plan") a secas es ambigua: el nombre del paso
            // 3 aparece tanto en el botón del stepper del wizard como en el <h2>
            // de esta sección — el rol Heading es inequívoco.
            await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Revisar plan" })
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            await Expect(page.GetByText("4 se crearán")).ToBeVisibleAsync();
            await Expect(page.GetByText("1 se omitirán")).ToBeVisibleAsync();

            var filaOmitidaEnPlan = page.Locator(".tabla-plan-importacion-envoltorio .tabla-datos tbody tr", new PageLocatorOptions { HasText = razonSocialClienteInvalido });
            await filaOmitidaEnPlan.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
            await Expect(filaOmitidaEnPlan).ToContainTextAsync("no es válida");

            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar a confirmar", Exact = true }).ClickAsync();
            await page.GetByLabel("He revisado el plan y quiero escribir estos datos", new() { Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Importar ahora", Exact = true }).ClickAsync();
            // «Importar ahora» abre el DialogoConfirmacion; escribe su botón.
            await page.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Sí, importar" }).ClickAsync();

            // --- Resultado: las 4 altas reales, la fila inválida sigue fuera ---
            await page.Locator(".titulo-reporte-importacion")
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            Assert.Equal("4", await Ayudas.LeerMetricaAsync(page, "Creados"));
            Assert.Equal("0", await Ayudas.LeerMetricaAsync(page, "Actualizados"));
            Assert.Equal("0", await Ayudas.LeerMetricaAsync(page, "Avisos"));
            Assert.Equal("1", await Ayudas.LeerMetricaAsync(page, "Omitidos"));

            // --- Verificación real: las 4 entidades existen, la inválida no ---
            // El Cliente empresarial importado se verifica en /clientes (ObtenerClientesQuery lista las Empresas con
            // EsCritico != null); /empresas solo lista Empresas propias (EsPropia). Buscar por el sufijo común deja
            // en la misma lista al válido y al de CIF inválido: con el positivo visible, la lista está cargada y
            // filtrada, así que la ausencia del inválido es una comprobación real y no un vacío por carga.
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes?q={Uri.EscapeDataString(sufijo)}");
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = $"Abrir la vista rápida de {razonSocialCliente}", Exact = true }))
                .ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = $"Abrir la vista rápida de {razonSocialClienteInvalido}", Exact = true }))
                .ToHaveCountAsync(0);

            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/empresas");
            await page.GetByPlaceholder("Filtrar esta pantalla: razón social o CIF").FillAsync(razonSocialEmpresa);
            await page.Locator(".tarjeta-fila-acordeon .enlace-nombre-fila", new PageLocatorOptions { HasText = razonSocialEmpresa })
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
            await page.GetByPlaceholder("Filtrar esta pantalla: Centro, código, Cliente o Empresa").FillAsync(nombreCentro);
            // Acotado a la lista: el nombre buscado también sale en el chip «Búsqueda: …».
            await page.Locator(".lista-filas-acordeon").GetByText(nombreCentro).WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
            await page.GetByPlaceholder("Filtrar esta pantalla: nombre, DNI o alias").FillAsync(apellidosTrabajador);
            await page.Locator(".marco-lista-trabajadores .tarjeta-fila-acordeon", new PageLocatorOptions { HasText = apellidosTrabajador })
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        }
        finally
        {
            File.Delete(rutaExcel);
        }
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
    private static IPageAssertions Expect(IPage page) => Assertions.Expect(page);
}
