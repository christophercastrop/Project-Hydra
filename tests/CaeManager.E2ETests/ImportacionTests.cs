using System.IO.Compression;
using ClosedXML.Excel;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Cubre /importacion (Importacion.razor, el importador del "Cuadro de
/// Control CAE") — sin ningún E2E hasta ahora, el más complejo de las 5
/// pantallas de este bloque (4 hojas heterogéneas: Centros_Plataformas,
/// Empleados, la hoja de la filial, Asignaciones — ver ClosedXmlImportacionParser).
///
/// Este test guarda la invariante «nada se descarta en silencio»
/// (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, ratificada por DCR-12 decisión B, propietario
/// 2026-08-24) sobre el caso que más cuesta cumplirla. Como
/// Centros_Plataformas ya no puede crear Cliente/Centro nuevos (mismo motivo
/// que ImportarClientesTests — Fase 10 exige CIF/Empresa que este formato no
/// recoge), cualquier Asignación de la hoja Asignaciones que dependa de un
/// Centro nuevo de ese mismo archivo se queda sin su Centro: la búsqueda de
/// EjecutarImportacionCommandHandler indexa <c>centrosPorNombre</c> UNA vez
/// contra la base de datos, antes de procesar nada, así que el Centro que el
/// archivo declaraba pero no pudo crearse nunca aparece ahí.
///
/// Hasta el 2026-09-02 este test exigía exactamente lo contrario: se llamaba
/// "…pierde_la_Asignacion_en_silencio" y afirmaba, como resultado correcto,
/// que esa pérdida no dejaba rastro en
/// <see cref="CaeManager.Application.Importacion.ItemImportacionDto"/>
/// Omitidos. Se había escrito deliberadamente para congelar un defecto ya
/// conocido, y DCR-12 le retiró la autoridad: el contrato manda sobre el
/// test. Ahora exige lo que el contrato promete — la Asignación puede
/// omitirse, pero aparece en Omitidos nombrando el Centro que faltó y
/// distinguiendo que venía en este mismo archivo y no pudo crearse.
/// Asignaciones es la relación Trabajador↔Centro que decide qué acceso CAE
/// tiene cada trabajador: perderla sin traza no es un detalle menor.
/// </summary>
[Collection("AppCollection")]
public class ImportacionTests(WebAppFixture fixture)
{
    [Fact]
    public async Task Importacion_CAE_crea_Empresa_Trabajador_y_Documento_y_registra_la_Asignacion_omitida_con_su_motivo()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var nombreCentro = $"CAE Centro {sufijo}";
        var nombreTrabajador = "CAE";
        var apellidosTrabajador = $"Import {sufijo}";
        var dniTrabajador = Ayudas.GenerarDniValido(88_400_001);
        var fechaEmision = Ayudas.HoyDeNegocio().ToDateTime(TimeOnly.MinValue).AddDays(-30);

        var libro = new XLWorkbook();

        var hojaCentros = libro.Worksheets.Add("Centros_Plataformas");
        hojaCentros.Cell(5, 1).Value = "N";
        hojaCentros.Cell(5, 2).Value = nombreCentro;

        var hojaEmpleados = libro.Worksheets.Add("Empleados");
        hojaEmpleados.Cell(4, 1).Value = 1;
        hojaEmpleados.Cell(4, 2).Value = nombreTrabajador;
        hojaEmpleados.Cell(4, 3).Value = apellidosTrabajador;
        hojaEmpleados.Cell(4, 4).Value = dniTrabajador;
        hojaEmpleados.Cell(4, 7).Value = fechaEmision; // Columna G: Certificado de aptitud médica (ver ColumnasDocumentos).

        // Hoja obligatoria para el parser (ver ClosedXmlImportacionParser) —
        // sin datos, el bucle de las hojas de Trabajadores la deja vacía sin
        // generar ninguna Empresa ni Trabajador de esta hoja.
        libro.Worksheets.Add("Trabajadores de la filial");

        var hojaAsignaciones = libro.Worksheets.Add("Asignaciones");
        hojaAsignaciones.Cell(4, 4).Value = "Centro 1"; // Cabecera de la única columna de centro…
        hojaAsignaciones.Cell(4, 5).Value = "TOTAL CENTROS"; // …y el marcador que cierra el barrido de columnas.
        hojaAsignaciones.Cell(5, 1).Value = 1;
        hojaAsignaciones.Cell(5, 2).Value = nombreTrabajador;
        hojaAsignaciones.Cell(5, 3).Value = apellidosTrabajador;
        hojaAsignaciones.Cell(5, 4).Value = "X"; // Marca la asignación de esta fila a la única columna de centro.

        var rutaExcel = Ayudas.GuardarLibroDePruebaEnDisco(libro, "cuadro-control-cae.xlsx");

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        try
        {
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            // D-P11: el Tenant admite una sola Empresa propia activa; se libera antes del plan para que la hoja Empleados cree la suya.
            await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/importacion");

            // Sin historial visible el asistente propone la Combinada. Este libro usa la CAE completa.
            await page.GetByRole(AriaRole.Radio, new() { Name = "Importación CAE completa (multi-hoja)", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar con Importación CAE completa", Exact = true }).ClickAsync();
            await Ayudas.SubirArchivoDeImportacionAsync(page, rutaExcel);

            await Ayudas.EsperarPlanDeImportacionAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "Ver plan de importación", Exact = true }).ClickAsync();

            // --- Paso 3 "Revisar plan": el plan promete 4 altas, incluida la
            // Asignación (Importacion.razor.cs, ClavesPasos — el wizard
            // unificado de 5 pasos que sustituyó a los 4 por plantilla, tarea
            // #41, ya no usa el título "N. Revisa el plan de importación" de
            // aquellos ni tarjetas TarjetaMetrica por entidad: aquí el plan es
            // una única tabla ProyectarFilas con una fila "Crear X" por alta). El
            // Cliente empresarial y el Centro de Centros_Plataformas no cuentan
            // como creaciones: la escritura no los da de alta (REC-106), y el
            // plan los enseña como "No se creará". ---
            await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Revisar plan" })
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            var tablaPlan = page.Locator(".tabla-plan-importacion-envoltorio .tabla-datos");
            await Expect(page.GetByText("4 se crearán", new PageGetByTextOptions { Exact = true })).ToBeVisibleAsync();
            await Expect(page.GetByText("2 no se crearán", new PageGetByTextOptions { Exact = true })).ToBeVisibleAsync();
            await Expect(tablaPlan).ToContainTextAsync("No se creará");
            await Expect(tablaPlan).ToContainTextAsync("Crear empresa");
            await Expect(tablaPlan).ToContainTextAsync($"{nombreTrabajador} {apellidosTrabajador}");
            await Expect(tablaPlan).ToContainTextAsync("Crear documento");
            await Expect(tablaPlan).ToContainTextAsync("Crear asignación");

            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar a confirmar", Exact = true }).ClickAsync();
            await page.GetByLabel("He revisado el plan y quiero escribir estos datos", new() { Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Importar ahora", Exact = true }).ClickAsync();
            // «Importar ahora» abre el DialogoConfirmacion; escribe su botón.
            await page.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Sí, importar" }).ClickAsync();

            // --- Resultado: Empresa/Trabajador/Documento sí se crean, y las dos filas que
            // no pudieron importarse aparecen AMBAS en Omitidos con su motivo — la de
            // Cliente/Centro (le falta el CIF, que esta plantilla no recoge) y la
            // Asignación que se quedó sin su Centro. Antes de DCR-12 B esta última
            // desaparecía sin dejar rastro, y este test lo exigía así.
            // El reporte del wizard unificado agrega "Creados" en un único
            // número (Importacion.razor, paso 5) en vez de una tarjeta por
            // entidad — 3 (empresa + trabajador + documento).
            // ".titulo-reporte-importacion" en vez de un rol Heading:
            // es un <span>, no un <h#> — y a secas es ambiguo con el toast
            // "Importación completada." (con punto). ---
            await page.Locator(".titulo-reporte-importacion")
                .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            Assert.Equal("3", await Ayudas.LeerMetricaAsync(page, "Creados"));
            Assert.Equal("0", await Ayudas.LeerMetricaAsync(page, "Avisos"));
            Assert.Equal("2", await Ayudas.LeerMetricaAsync(page, "Omitidos"));

            var filasOmitidas = page.Locator(".tabla-datos tbody tr");
            await Expect(filasOmitidas).ToHaveCountAsync(2, new() { Timeout = 10_000 });
            foreach (var filaOmitida in await filasOmitidas.AllAsync())
                await Expect(filaOmitida).ToBeVisibleAsync(new() { Timeout = 10_000 });

            // La fila de Cliente/Centro, que ya se registraba antes de DCR-12 B.
            var filaClienteCentro = page.Locator(".tabla-datos tbody tr", new PageLocatorOptions { HasText = "CIF" });
            await Expect(filaClienteCentro).ToContainTextAsync(nombreCentro);

            // La Asignación: el contrato exige que quede registrada nombrando el
            // Centro que faltó, y que distinga que venía en este mismo archivo y no
            // pudo crearse (frente al Centro que el archivo ni siquiera declara).
            var filaAsignacion = page.Locator(".tabla-datos tbody tr", new PageLocatorOptions { HasText = "Asignaciones" });
            await Expect(filaAsignacion).ToHaveCountAsync(1);
            await Expect(filaAsignacion).ToContainTextAsync(nombreCentro);
            await Expect(filaAsignacion).ToContainTextAsync(dniTrabajador);
            await Expect(filaAsignacion).ToContainTextAsync("Centros_Plataformas");
        }
        finally
        {
            File.Delete(rutaExcel);
        }

        // --- Verificación real de las tres altas que sí ocurrieron ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/empresas");
        await page.GetByPlaceholder("Filtrar esta pantalla: razón social o CIF").FillAsync(Ayudas.EmpresaDeHojaEmpleadosImportacion);
        // Por el enlace del nombre, no por la fila entera: es lo que identifica a la Empresa de la fila, y
        // hasta que llega el filtro la lista las enseña todas.
        await page.GetByRole(AriaRole.Button, new() { Name = $"Abrir la vista rápida de {Ayudas.EmpresaDeHojaEmpleadosImportacion}", Exact = true })
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos");
        await page.GetByPlaceholder("Filtrar esta pantalla: Documento o propietario").FillAsync(apellidosTrabajador);
        var filaDocumento = page.Locator("tr", new PageLocatorOptions { HasText = apellidosTrabajador });
        await filaDocumento.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(filaDocumento).ToContainTextAsync("Certificado de aptitud médica");

        // --- Verificación real de lo que NO ocurrió: ni Cliente ni Centro existen con este nombre ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes");
        await page.GetByPlaceholder("Filtrar esta pantalla: nombre").FillAsync(nombreCentro);
        await Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Quitar filtro de búsqueda" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Ningún Cliente con estos filtros" })).ToBeVisibleAsync();
        await Expect(page.Locator("tr", new PageLocatorOptions { HasText = nombreCentro })).ToHaveCountAsync(0);

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
        await page.GetByPlaceholder("Filtrar esta pantalla: Centro, código, Cliente o Empresa").FillAsync(nombreCentro);
        await Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Quitar filtro de búsqueda" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Ningún resultado con estos filtros" })).ToBeVisibleAsync();
        // El nombre buscado ahora también sale en el chip del filtro activo («Búsqueda: …»), así que ya no
        // sirve afirmar que el texto no se ve en ningún sitio: se afirma que ninguna FILA de centro lo lleva
        // y que la lista dice que no hay coincidencias.
        await Expect(page.Locator(".tarjeta-fila-acordeon", new PageLocatorOptions { HasText = nombreCentro })).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "Ningún resultado con estos filtros" })).ToBeVisibleAsync();
    }

    /// <summary>
    /// Prueba de sensibilidad para el catch de
    /// <c>ManejarArchivoSeleccionadoAsync</c> (Importacion.razor.cs): antes de
    /// inyectar <c>ILogger&lt;Importacion&gt;</c> ese catch descartaba la
    /// excepción por completo, y el ÚNICO rastro de un análisis fallido era el
    /// texto de <c>.alerta-formulario</c> en la pantalla — nada llegaba al sink
    /// de fichero de Serilog (diagnosticado así al investigar el E2E
    /// inestable de ImportarClientesTests, donde esa rama de excepción
    /// indistinguible costó horas de hipótesis). Este test no basta con "el
    /// mensaje de error aparece": eso ya pasaba antes del arreglo. Exige que
    /// la excepción real quede también en App_Data/logs — verde antes del
    /// arreglo (mensaje visible) y rojo después de revertirlo (nada en el
    /// log) es la asimetría que demuestra que el catch ahora sí registra.
    /// </summary>
    [Fact]
    public async Task Importacion_archivo_ilegible_deja_rastro_de_la_excepcion_en_el_log_de_Serilog()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var nombreArchivo = $"archivo-ilegible-{sufijo}.xlsx";
        var rutaArchivo = Path.Combine(Path.GetTempPath(), nombreArchivo);
        // El log ya no lleva el nombre del archivo (S-D-7: puede contener datos personales), así que
        // el tamaño exacto hace de identificador de esta ejecución: relleno de longitud aleatoria.
        var relleno = new string('x', 10_000 + (int)(BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) % 1_000_000));
        // Un .zip legible sin libro dentro: el inspector lo deja pasar (no hay hojas que contar) y falla ClosedXML al
        // abrirlo, que es el error del sistema que deja rastro con pila. Un texto que ni es .zip lo rechaza ya el
        // inspector como denegación esperada (ArchivoRechazadoException, aviso sin pila ni tamaño), que es otro camino.
        using (var zip = ZipFile.Open(rutaArchivo, ZipArchiveMode.Create))
        {
            var parte = zip.CreateEntry("relleno.txt", CompressionLevel.NoCompression);
            await using var escritor = new StreamWriter(parte.Open());
            await escritor.WriteAsync("Esto no es un libro de Excel valido, fuerza la excepcion de ClosedXML al abrirlo. " + relleno);
        }
        var tamanoArchivo = new FileInfo(rutaArchivo).Length;

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();

        try
        {
            await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/importacion");

            await page.GetByRole(AriaRole.Radio, new() { Name = "Importación CAE completa (multi-hoja)", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Continuar con Importación CAE completa", Exact = true }).ClickAsync();
            await Ayudas.SubirArchivoDeImportacionAsync(page, rutaArchivo);

            await Expect(page.Locator(".alerta-formulario")).ToContainTextAsync(
                "No pudimos leer este archivo",
                new LocatorAssertionsToContainTextOptions { Timeout = 10_000 });

            var lineaDeLog = await Ayudas.EsperarLineaEnLogDeLaAppAsync(
                $"Error al analizar un archivo .xlsx de {tamanoArchivo} bytes", TimeSpan.FromSeconds(10));
            Assert.Contains("cae", lineaDeLog);
            Assert.DoesNotContain(nombreArchivo, lineaDeLog);
        }
        finally
        {
            File.Delete(rutaArchivo);
        }
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
