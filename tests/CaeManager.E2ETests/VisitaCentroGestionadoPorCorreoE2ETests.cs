using System.IO.Compression;
using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// P1-X1: una Visita a un Centro que se gestiona por correo ofrece, sin conexión
/// M365, el texto de la solicitud de acceso para copiar y el zip con la
/// documentación vigente para descargar y adjuntar a mano.
///
/// La semilla no tiene ningún Centro gestionado solo por correo (sus canales de
/// correo conviven siempre con una plataforma principal), así que el test monta el
/// suyo: Empresa, Cliente, Centro y Trabajador por la interfaz, y el documento
/// subido por el mismo camino que <see cref="CentrosGestionarEnVivoE2ETests"/> —la
/// semilla no guarda archivos, y un documento sin archivo no entra en el zip—. El
/// canal de correo y la Visita se escriben por SQL: la interfaz de canales y el
/// formulario de Visita no son lo que este test mide.
/// </summary>
[Collection("AppCollection")]
public class VisitaCentroGestionadoPorCorreoE2ETests(WebAppFixture fixture)
{
    [Theory]
    [InlineData(180, false)]
    [InlineData(2, true)] // Vigente hoy, pero vence la víspera de la Visita.
    public async Task La_visita_copia_la_solicitud_de_acceso_y_descarga_el_zip_con_la_documentacion(
        int diasHastaVencer, bool esperaAviso)
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var nombreTipoDocumento = $"PorCorreo Tipo {sufijo}";
        var razonSocialCliente = $"PorCorreo Cliente {sufijo}";
        var razonSocialEmpresa = $"PorCorreo Empresa {sufijo}";
        var nombreCentro = $"PorCorreo Centro {sufijo}";
        var nombreTrabajador = "PorCorreo";
        var apellidosTrabajador = $"E2E {sufijo}";
        var nombreSegundo = "Segundo";
        var apellidosSegundo = $"Apoyo {sufijo}";
        var correoCentro = $"acceso.{sufijo}@correo-simulado.local";
        // Los dos casos comparten la base: cada uno da de alta sus propios CIF y DNI.
        var desplazamiento = esperaAviso ? 20 : 0;

        await using var contexto = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions { AcceptDownloads = true });
        await using var traza = TrazaAlFallar.Armar(contexto);
        await contexto.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);
        var drawer = page.Locator(".drawer-panel");

        // --- Tipo de documento requerido ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/tipos-documento");
        await page.Locator(".cabecera-pagina").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo tipo", Exact = true }).ClickAsync();
        await drawer.GetByLabel("Nombre").FillAsync(nombreTipoDocumento);
        await drawer.GetByLabel("¿Se pide?").SelectOptionAsync("Si");
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Guardar y aplicar" }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Empresa → Cliente → Centro ---
        // D-P11: el Tenant admite una sola Empresa propia activa; la de un test anterior deja de ser propia antes del paso 1.
        await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes/alta-guiada");
        await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "1. Empresa" }).WaitForAsync();
        await page.GetByLabel("Razón social").FillAsync(razonSocialEmpresa);
        await page.GetByLabel("Identificación fiscal *", new PageGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_994_702 + desplazamiento));
        await page.GetByRole(AriaRole.Button, new() { Name = "Guardar y continuar", Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "2. Cliente" }).WaitForAsync();
        await page.GetByLabel("Razón social").FillAsync(razonSocialCliente);
        await page.GetByLabel("Identificación fiscal *", new PageGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_994_701 + desplazamiento));
        await Ayudas.CompletarActividadYPrevencionAsync(page);
        await page.GetByRole(AriaRole.Button, new() { Name = "Guardar y continuar a Centro", Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "3. Centro" }).WaitForAsync();
        await page.GetByLabel("Nombre", new PageGetByLabelOptions { Exact = true }).FillAsync(nombreCentro);
        await page.GetByRole(AriaRole.Button, new() { Name = "Guardar centro", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Terminar aquí", Exact = true })).Not.ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

        // --- Trabajador asignado al Centro ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        async Task CrearTrabajadorAsync(string nombre, string apellidos, int semillaDni)
        {
            await page.Locator(".cabecera-listado-primaria").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador", Exact = true }).ClickAsync();
            var comboEmpresa = drawer.GetByRole(AriaRole.Combobox, new LocatorGetByRoleOptions { Name = "Empresa" });
            var empresaPrecargada = drawer.Locator(".campo-info-valor").GetByText(razonSocialEmpresa, new LocatorGetByTextOptions { Exact = true });
            await Expect(comboEmpresa.Or(empresaPrecargada)).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
            // Con la Empresa precargada la espera de arriba ya confirmó que se ve; con combo hay que elegirla.
            if (await comboEmpresa.IsVisibleAsync())
                await comboEmpresa.SelectOptionAsync(new SelectOptionValue { Label = razonSocialEmpresa });
            await drawer.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(Ayudas.GenerarDniValido(semillaDni));
            await drawer.GetByLabel("Nombre", new LocatorGetByLabelOptions { Exact = true }).FillAsync(nombre);
            await drawer.GetByLabel("Apellidos").FillAsync(apellidos);
            await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar y terminar", Exact = true }).ClickAsync();
            await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });
        }

        // El segundo no se asigna al Centro: basta con que esté en la base general del Tenant para
        // ser candidato en la pestaña «Trabajadores» de la visita (misma regla que «Editar visita»).
        await CrearTrabajadorAsync(nombreSegundo, apellidosSegundo, 88_100_972 + desplazamiento);
        await CrearTrabajadorAsync(nombreTrabajador, apellidosTrabajador, 88_100_971 + desplazamiento);

        var filaTrabajador = page.Locator(".marco-lista-trabajadores .tarjeta-fila-acordeon", new PageLocatorOptions { HasText = apellidosTrabajador });
        await Ayudas.AbrirAsignacionACentroAsync(page, filaTrabajador, nombreTrabajador, apellidosTrabajador);
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page,
            page.Locator(".modal-cuerpo").GetByLabel("Centro", new LocatorGetByLabelOptions { Exact = true }),
            $"{nombreCentro} ({razonSocialCliente})");
        // El aviso confirma que terminó la consulta de faltantes del Centro elegido.
        await Expect(page.Locator(".alerta-preflight-asignacion"))
            .ToContainTextAsync($"{nombreTrabajador} {apellidosTrabajador}", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
        await page.Locator(".modal-pie").GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Asignar") }).ClickAsync();
        await page.Locator(".modal-pie").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // --- Documento vigente con archivo, subido desde /centros ---
        // El Centro se filtra con «?q=» en la URL de la carga, no tecleando en el buscador: teclear escribe la URL y el
        // navegador vuelve a pedir /centros (navegación mejorada, un segundo GET en el log del servidor) y esa respuesta
        // reemplaza la página interactiva en un momento que ninguna espera del DOM distingue; si el clic de desplegar caía
        // antes, el Centro volvía plegado y «Gestionar» no aparecía en 15 s (cola de la #1715, dos ejecuciones seguidas).
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros?q={Uri.EscapeDataString(nombreCentro)}");
        // PR #1703: confirmar el circuito antes de desplegar el HTML del prerender.
        var agrupar = Ayudas.DesplegableAgrupar(page);
        await Ayudas.AbrirMenuAccionesAsync(agrupar);
        await agrupar.PressAsync("Escape");
        await Expect(agrupar).ToHaveAttributeAsync("aria-expanded", "false", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        var botonExpandir = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = $"Asignaciones de {nombreCentro}" });
        await botonExpandir.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        // aria-busy=false: terminó CargarAsync (Centros y visitas), no solo el primer render de la página.
        await Expect(page.Locator(".lista-filas-acordeon")).ToHaveAttributeAsync("aria-busy", "false", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        await Expect(page.Locator(".tarjeta-fila-acordeon-cabecera.fila-pulsable")).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        await botonExpandir.ClickAsync();
        await Expect(botonExpandir).ToHaveAttributeAsync("aria-expanded", "true", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        // En el listado el chevron se oculta para quien gestiona: «Gestionar» abre el mismo desglose.
        var botonExpandirTrabajador = page.Locator(".fila-relacion",
                new PageLocatorOptions
                {
                    Has = page.GetByRole(AriaRole.Button,
                    new PageGetByRoleOptions { Name = $"{nombreTrabajador} {apellidosTrabajador}", Exact = true })
                })
            .Locator(".fila-trabajador-gestionar");
        await botonExpandirTrabajador.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(botonExpandirTrabajador).ToHaveAttributeAsync("aria-expanded", "false", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        await botonExpandirTrabajador.ClickAsync();
        await Expect(botonExpandirTrabajador).ToHaveAttributeAsync("aria-expanded", "true", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15_000 });
        var filaDocumento = page.GetByRole(AriaRole.Table,
                new PageGetByRoleOptions { Name = $"Documentación exigida a {nombreTrabajador} {apellidosTrabajador}" })
            .Locator(".fila-documento-requerido", new LocatorLocatorOptions { HasText = nombreTipoDocumento });
        // Desde un Centro no se sube nada (regla del 2026-10-19): el documento falta en TALVEG, así que la acción
        // de la fila es el enlace a Trabajador 360 y no «Gestionar» (ese solo cambia el estado en la plataforma).
        var enlaceFicha = filaDocumento.Locator("[data-accion=actualizar-en-ficha]");
        await Expect(enlaceFicha).ToHaveTextAsync("Actualizar en Trabajador 360", new LocatorAssertionsToHaveTextOptions { Timeout = 15_000 });
        // PR #1703: el registro tras OnAfterRenderAsync confirma que terminó el prerender.
        var atajosContexto = await page.EvaluateHandleAsync("import('/js/atajos-contexto.js')");
        await page.WaitForFunctionAsync("modulo => modulo.atajosDeLista.activos > 0", atajosContexto);
        await enlaceFicha.ClickAsync();
        // Aserción de URL, no WaitForURLAsync: aquel mira la URL y se suscribe después, y la navegación mejorada (sin documento nuevo) que cae entre ambos no la ve.
        await Assertions.Expect(page).ToHaveURLAsync(
            new System.Text.RegularExpressions.Regex(@"/trabajadores/[0-9a-fA-F-]{36}(\?.*)?$"),
            new PageAssertionsToHaveURLOptions { Timeout = 15_000 });

        // El catálogo de la siembra tiene un único certificado de aptitud. La fila faltante debe
        // abrirlo ya seleccionado y permitir cancelar sin pedir que se descarten cambios.
        await page.GetByRole(AriaRole.Tab, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Operación") }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Gestionar el documento «Aptitud médica»", Exact = true }).ClickAsync();
        await Expect(drawer.GetByLabel("Tipo de documento")).ToContainTextAsync("Certificado de aptitud médica");
        await Expect(drawer.Locator(".aviso-certificado-aptitud")).ToBeVisibleAsync();
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Cancelar", Exact = true }).ClickAsync();
        await Expect(drawer).ToBeHiddenAsync();

        // En la ficha, pestaña Centros: el Centro llega plegado; se despliega y se pulsa el «Gestionar» del
        // documento que falta, que abre «Nuevo documento» con el Trabajador y el tipo ya elegidos.
        await page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { NameRegex = new System.Text.RegularExpressions.Regex("^Centros") }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = nombreCentro, Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = $"Gestionar el documento «{nombreTipoDocumento}»", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        var hoy = Ayudas.HoyDeNegocio();
        await Ayudas.RellenarFechaAsync(drawer.GetByLabel("Fecha de emisión", new LocatorGetByLabelOptions { Exact = true }), hoy);
        await Ayudas.RellenarFechaAsync(drawer.GetByRole(AriaRole.Textbox, new() { Name = "Fecha de vencimiento" }), hoy.AddDays(diasHastaVencer));
        var rutaPdf = Ayudas.GenerarPdfDePruebaEnDisco($"porcorreo-{sufijo}.pdf");
        try
        {
            await drawer.Locator("input[type=\"file\"]").SetInputFilesAsync(rutaPdf);
            await drawer.GetByText("Archivo adjuntado correctamente.").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            // La ficha ofrece «Guardar y siguiente» como primario mientras queden otros documentos con problema, y
            // «Guardar» a secas (guarda y cierra) como secundario; el rol exacto sirve a las dos formas.
            await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Guardar", Exact = true }).ClickAsync();
            await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });
        }
        finally
        {
            File.Delete(rutaPdf);
        }

        // --- Canal de correo del Centro y Visita con el Trabajador ---
        // Tipo 1 = TipoCanalGestion.Email; Origen 0 y Atribucion 0 son los
        // primeros valores de sus enumerados, como los deja el constructor.
        var canales = await fixture.EjecutarSqlAsync("""
            INSERT INTO "CanalesGestionDocumental"
                ("Id", "CentroId", "TenantId", "Tipo", "EsPrincipal", "EstaEliminado", "EtiquetaProposito",
                 "EmailsDestinatarios", "NombreContacto", "CreadoEnUtc", "Version")
            SELECT gen_random_uuid(), c."Id", c."TenantId", 1, true, false, 'Gestión general',
                   @correo, 'Marta', now(), gen_random_uuid()
            FROM "Centros" c WHERE c."Nombre" = @centro
            """, ("correo", correoCentro), ("centro", nombreCentro));
        Assert.Equal(1, canales);

        var visitaId = Guid.NewGuid();
        var visitas = await fixture.EjecutarSqlAsync("""
            WITH v AS (
                INSERT INTO "Visitas"
                    ("Id", "CentroId", "TenantId", "FechaInicio", "FechaFin", "Origen", "Atribucion",
                     "NotificadoCliente", "EstaEliminado", "CreadoEnUtc", "Version")
                SELECT @visita::uuid, c."Id", c."TenantId", @fecha::date, @fecha::date,
                       0, 0, false, false, now(), gen_random_uuid()
                FROM "Centros" c WHERE c."Nombre" = @centro
                RETURNING "Id", "TenantId")
            INSERT INTO "VisitasTrabajadores" ("Id", "TenantId", "TrabajadorId", "VisitaId")
            SELECT gen_random_uuid(), v."TenantId", t."Id", v."Id"
            FROM v JOIN "Trabajadores" t ON t."TenantId" = v."TenantId" AND t."Apellidos" = @apellidos
            """, ("fecha", hoy.AddDays(3).ToString("yyyy-MM-dd")), ("visita", visitaId.ToString()), ("centro", nombreCentro), ("apellidos", apellidosTrabajador));
        Assert.Equal(1, visitas);

        // --- /visitas: abrir la Visita, copiar la solicitud y descargar el zip ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas");
        await page.GetByPlaceholder("Buscar por centro, titular o empresa…").FillAsync(nombreCentro);
        var filaVisita = page.Locator("tr", new PageLocatorOptions { HasText = nombreCentro });
        await filaVisita.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await filaVisita.Locator("button.nombre-abre-vista-rapida").ClickAsync();
        // El panel se abre en «Información»; la solicitud y el zip viven en «Documentación».
        await drawer.GetByRole(AriaRole.Tab, new LocatorGetByRoleOptions { Name = "Documentación", Exact = true }).ClickAsync();

        var solicitud = drawer.GetByTestId("solicitud-correo");
        await Expect(solicitud.GetByTestId("solicitud-destinatarios")).ToContainTextAsync(correoCentro, new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
        await Expect(solicitud).ToContainTextAsync("Buenos días, Marta:");
        await Expect(solicitud).ToContainTextAsync($"{nombreTrabajador} {apellidosTrabajador} ({razonSocialEmpresa})");
        const string aviso = "No consta que estas copias cubran hasta el último día de la visita";
        var avisoExclusion = solicitud.GetByRole(AriaRole.Status);
        if (esperaAviso)
        {
            await Expect(avisoExclusion).ToContainTextAsync(aviso);
            await Expect(avisoExclusion).ToContainTextAsync(nombreTipoDocumento);
        }
        else
        {
            Assert.DoesNotContain(await avisoExclusion.AllTextContentsAsync(),
                texto => texto.Contains(nombreTipoDocumento, StringComparison.OrdinalIgnoreCase));
            await Expect(solicitud).Not.ToContainTextAsync(aviso);
        }

        await drawer.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Copiar solicitud" }).ClickAsync();
        // La escritura por JSInterop es asíncrona: se espera, sin sondeo fijo, a que el portapapeles tenga la de este Centro;
        // el otro caso de la prueba deja la suya en el mismo portapapeles.
        var copiado = await Ayudas.EsperarPortapapelesAsync(page, $"Solicitud de acceso — {nombreCentro} — ", alPrincipio: true);
        // El portapapeles de Windows devuelve los saltos como \r\n; que el texto sale
        // sin \r lo fija SolicitudAccesoCorreoComposicionTests, no este instrumento.
        copiado = copiado.Replace("\r\n", "\n");
        Assert.StartsWith($"Solicitud de acceso — {nombreCentro} — ", copiado);
        Assert.Contains("\n\nBuenos días, Marta:\n", copiado);
        Assert.Contains($"- {nombreTrabajador} {apellidosTrabajador} ({razonSocialEmpresa})", copiado);

        var descarga = await page.RunAndWaitForDownloadAsync(() =>
            drawer.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Descargar ZIP de documentación" }).ClickAsync());
        Assert.EndsWith(".zip", descarga.SuggestedFilename);
        var rutaZip = await descarga.PathAsync();
        using (var zip = ZipFile.OpenRead(rutaZip))
        {
            const string nota = "LEEME - vigencia de la visita.txt";
            var entrada = esperaAviso
                ? Assert.Single(zip.Entries, e => e.FullName != nota)
                : Assert.Single(zip.Entries);
            Assert.Contains(nombreTipoDocumento, entrada.FullName);
            Assert.True(entrada.Length > 0, "el zip lleva el archivo subido, no una entrada vacía");
            if (esperaAviso)
            {
                var avisoEnZip = Assert.Single(zip.Entries, e => e.FullName == nota);
                using var lector = new StreamReader(avisoEnZip.Open());
                Assert.Contains(entrada.FullName, await lector.ReadToEndAsync());
            }
        }

        // --- Documentación gestionada: estado guardado, no cálculo sobre los documentos ---
        // El documento exigido está vigente y el ZIP ya se descargó: aun así la Visita sigue
        // «Por gestionar» hasta que se envía el paquete o se marca a mano.
        await Expect(filaVisita).ToContainTextAsync("Por gestionar");
        // La marca manual vive junto al dato «Documentación», en la pestaña «Información».
        await drawer.GetByRole(AriaRole.Tab, new LocatorGetByRoleOptions { Name = "Información", Exact = true }).ClickAsync();
        var marcarGestionada = drawer.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Marcar documentación gestionada", Exact = true });
        await marcarGestionada.ClickAsync();
        await Expect(filaVisita).ToContainTextAsync("Gestionada", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
        await Expect(filaVisita).Not.ToContainTextAsync("Por gestionar");
        await Expect(marcarGestionada).ToHaveCountAsync(0);

        // Deshacer: la marca puesta por error se quita y la Visita vuelve a «Por gestionar»;
        // se marca otra vez para seguir con el borrado al cambiar los Trabajadores.
        await drawer.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Quitar la marca de gestionada", Exact = true }).ClickAsync();
        await Expect(filaVisita).ToContainTextAsync("Por gestionar", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
        await marcarGestionada.ClickAsync();
        await Expect(filaVisita).ToContainTextAsync("Gestionada", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });
        await Expect(filaVisita).Not.ToContainTextAsync("Por gestionar");

        // En una lectura nueva, la única copia del mismo documento ya vencida debe quedar fuera.
        var vencidos = await fixture.EjecutarSqlAsync("""
            UPDATE "Documentos" d SET "FechaEmision" = @ayer::date - 30, "FechaVencimiento" = @ayer::date
              FROM "Trabajadores" t, "TiposDocumento" tipo
             WHERE d."TrabajadorId" = t."Id" AND d."TenantId" = t."TenantId" AND t."Apellidos" = @apellidos
               AND d."TipoDocumentoId" = tipo."Id" AND tipo."Nombre" = @tipo
            """, ("ayer", hoy.AddDays(-1).ToString("yyyy-MM-dd")), ("apellidos", apellidosTrabajador), ("tipo", nombreTipoDocumento));
        Assert.Equal(1, vencidos);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas?q={Uri.EscapeDataString(nombreCentro)}");
        await filaVisita.Locator("button.nombre-abre-vista-rapida").ClickAsync();
        await drawer.GetByRole(AriaRole.Tab, new() { Name = "Documentación", Exact = true }).ClickAsync();
        await Expect(avisoExclusion).ToContainTextAsync("No van en el paquete por estar vencidos");
        await Expect(avisoExclusion).ToContainTextAsync(nombreTipoDocumento);

        // --- Pestaña «Trabajadores»: quién entra, añadir desde la lista y quitar con el «menos» ---
        await drawer.GetByRole(AriaRole.Tab, new LocatorGetByRoleOptions { Name = "Trabajadores", Exact = true }).ClickAsync();
        var filasTrabajador = drawer.Locator(".visitas-trabajador-fila");
        var listaTrabajadores = drawer.Locator(".visitas-trabajadores-lista");
        await Expect(filasTrabajador).ToHaveCountAsync(1);
        await Expect(listaTrabajadores).ToContainTextAsync($"{nombreTrabajador} {apellidosTrabajador}");
        var quitarAlPrimero = drawer.GetByRole(AriaRole.Button,
            new LocatorGetByRoleOptions { Name = $"Quitar a {nombreTrabajador} {apellidosTrabajador} de la visita", Exact = true });
        await Expect(quitarAlPrimero).ToBeDisabledAsync();

        await drawer.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Añadir trabajador", Exact = true }).ClickAsync();
        var candidatos = drawer.Locator(".visitas-candidatos");
        // Con un único candidato en el Tenant se añade sin lista; con varios hay que elegirlo.
        await Expect(drawer.Locator(".visitas-candidatos, .visitas-trabajador-fila + .visitas-trabajador-fila")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        if (await candidatos.IsVisibleAsync())
        {
            var buscador = candidatos.GetByPlaceholder("Buscar trabajador");
            await buscador.FillAsync("zzzz-nadie-se-llama-asi");
            await Expect(candidatos).ToContainTextAsync("Ningún trabajador coincide.");
            // Sin mayúsculas: el buscador deja un único candidato, el que este test acaba de crear.
            await buscador.FillAsync(apellidosSegundo.ToLowerInvariant());
            await Expect(candidatos.Locator(".visitas-candidato")).ToHaveCountAsync(1);
            await candidatos.Locator(".visitas-candidato").ClickAsync();
        }

        await Expect(filasTrabajador).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        await Expect(listaTrabajadores).ToContainTextAsync($"{nombreSegundo} {apellidosSegundo}");
        // Cambió quién entra: lo gestionado era para los de antes, la Visita vuelve a «Por gestionar».
        await Expect(filaVisita).ToContainTextAsync("Por gestionar", new LocatorAssertionsToContainTextOptions { Timeout = 15_000 });

        // Con dos, el primero ya se puede quitar: pregunta antes y, al confirmar, sale de la visita.
        await quitarAlPrimero.ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Quitar de la visita", Exact = true }).ClickAsync();
        await Expect(filasTrabajador).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        await Expect(listaTrabajadores).Not.ToContainTextAsync(apellidosTrabajador);

        // Lo guardado, no lo pintado: tras recargar la página la visita sigue con un solo trabajador y no es el primero.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas");
        await page.GetByPlaceholder("Buscar por centro, titular o empresa…").FillAsync(nombreCentro);
        await filaVisita.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Expect(filaVisita).ToContainTextAsync("Por gestionar");
        await filaVisita.Locator("button.nombre-abre-vista-rapida").ClickAsync();
        await drawer.GetByRole(AriaRole.Tab, new LocatorGetByRoleOptions { Name = "Trabajadores", Exact = true }).ClickAsync();
        await Expect(filasTrabajador).ToHaveCountAsync(1);
        await Expect(listaTrabajadores).Not.ToContainTextAsync(apellidosTrabajador);
        traza.Superada();
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
