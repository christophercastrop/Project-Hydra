using Microsoft.Playwright;

namespace CaeManager.E2ETests;

/// <summary>
/// Cubre la bandeja priorizada del gestor (/bandeja, "Mi trabajo" en el
/// menú — Horizonte 1.6 de Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md, "bandeja priorizada
/// de la mañana") — sin ningún E2E hasta ahora. Reutiliza el mismo patrón
/// de creación de Cliente→Empresa→Trabajador→Documento de
/// FlujoCriticoTests para producir un ítem real de tipo "Urgente"
/// (documento con vencimiento a 10 días, mismo umbral que ese test ya
/// verificó contra el semáforo), y confirma que la bandeja lo agrega,
/// que el filtro por tipo funciona, que los atajos j/k mueven el foco
/// (mismo AtajosListaTeclado que P3-31), y que la acción de la tarjeta
/// abre el Documento subyacente.
/// </summary>
[Collection("AppCollection")]
public class FlujoBandejaPriorizadaTests(WebAppFixture fixture)
{
    [Fact]
    public async Task Bandeja_agrega_un_documento_urgente_filtra_y_permite_resolverlo()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var razonSocialCliente = $"Bandeja Cliente {sufijo}";
        var razonSocialEmpresa = $"Bandeja Empresa {sufijo}";
        var nombreTrabajador = "Bandeja";
        var apellidosTrabajador = $"E2E {sufijo}";
        var dniTrabajador = Ayudas.GenerarDniValido(88_000_501);

        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();

        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailAdministrador, Ayudas.ContrasenaAdministrador);

        var drawer = page.Locator(".drawer-panel");

        // --- Preparación: Cliente → Empresa → Trabajador → Documento a 10 días (Urgente) ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/clientes");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo Cliente", Exact = true }).ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialCliente);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_996_601));
        await Ayudas.CompletarActividadYPrevencionAsync(page);
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        // D-P11: el Tenant admite una sola Empresa propia activa; la de un test anterior deja de ser propia antes de esta alta.
        await fixture.LiberarEmpresaPropiaDelTenantPrincipalAsync();
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/empresas");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nueva empresa", Exact = true }).ClickAsync();
        await drawer.GetByLabel("Razón social").FillAsync(razonSocialEmpresa);
        await drawer.GetByLabel("Identificación fiscal *", new LocatorGetByLabelOptions { Exact = true }).FillAsync(Ayudas.GenerarCifValido(9_996_602));
        await drawer.GetByPlaceholder("Buscar…").FillAsync(razonSocialCliente);
        await drawer.GetByLabel(razonSocialCliente).CheckAsync();
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo trabajador", Exact = true }).ClickAsync();
        // A diferencia de FlujoCriticoTests (tenant con una única Empresa en
        // ese momento), en esta colección compartida el tenant ya puede
        // tener varias Empresas de otros tests -- DDL-076 (resolución
        // silenciosa) solo aplica con una sola, así que hay que comprobar
        // visibilidad real, no solo si el <select> existe en el DOM (existe
        // oculto incluso cuando se resuelve en silencio) ni comprobarlo
        // antes de que Blazor termine de decidir qué rama pintar.
        await Ayudas.SeleccionarEmpresaEnDrawerTrabajadorAsync(drawer, razonSocialEmpresa);
        await drawer.GetByLabel("Documento de identidad (DNI, NIE, TIE o pasaporte)").FillAsync(dniTrabajador);
        await drawer.GetByLabel("Nombre", new LocatorGetByLabelOptions { Exact = true }).FillAsync(nombreTrabajador);
        await drawer.GetByLabel("Apellidos").FillAsync(apellidosTrabajador);
        // El alta de Trabajador es un panel de pasos: en el primero el primario es «Siguiente» y «Guardar y terminar» guarda ya.
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar y terminar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/documentos");
        await page.Locator("[data-keytip-contenedor=\"N\"]").GetByRole(AriaRole.Button, new() { Name = "+ Nuevo documento", Exact = true }).ClickAsync();
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page,
            drawer.GetByLabel("Trabajador", new LocatorGetByLabelOptions { Exact = true }),
            $"{nombreTrabajador} {apellidosTrabajador} ({razonSocialEmpresa})");
        await Ayudas.ElegirOpcionEnSelectorAvanzadoPorTextoAsync(page, drawer.GetByLabel("Tipo de documento"), "Formación PRL de convenio");

        var hoy = Ayudas.HoyDeNegocio();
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

        // --- Bandeja: el documento aparece como "Urgente" ---
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/bandeja");
        await Ayudas.DesplegarGruposDeBandejaAsync(page);

        var tarjeta = page.Locator(".panel-resolver-item", new PageLocatorOptions { HasText = apellidosTrabajador });
        await tarjeta.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        // Filtra por "Urgente" — la tarjeta debe seguir visible; filtrar por
        // otro tipo (Vencido) debe ocultarla, confirmando que el filtro de
        // verdad reduce la lista y no solo decora. Chips en vez de <select>
        // desde el rediseño (mockup "Mi trabajo TALVEG"): cada chip es un
        // <button> con su propio nombre accesible ("Por vencer N" — el recuento
        // perdió los paréntesis al pasar el chip a píldora, y su explicación
        // vive ahora en el title, que no entra en el nombre accesible), único
        // por la expresión anclada entre los chips del grupo «Filtrar por tipo» —
        // sustituye al SelectOptionAsync por Value que usaba el <select> anterior.
        // El tipo Urgente se rotula «Por vencer» desde el 2026-10-08 (el tipo de código no cambia).
        var chipUrgente = page.GetByRole(AriaRole.Group, new() { Name = "Filtrar por tipo", Exact = true }).GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(@"^Por vencer \d+$") });
        var chipVencido = page.GetByRole(AriaRole.Group, new() { Name = "Filtrar por tipo", Exact = true }).GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(@"^Vencido \d+$") });

        await chipUrgente.ClickAsync();
        await Expect(chipUrgente).ToHaveAttributeAsync("aria-pressed", "true");
        await Ayudas.DesplegarGruposDeBandejaAsync(page);
        await tarjeta.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        await chipVencido.ClickAsync();
        await tarjeta.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 10_000 });

        await chipUrgente.ClickAsync();
        await Expect(chipUrgente).ToHaveAttributeAsync("aria-pressed", "true");
        await Ayudas.DesplegarGruposDeBandejaAsync(page);
        await tarjeta.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        // --- Atajos de teclado ---
        // Nada de Tab: diagnóstico en CI confirmó que, con el <select> de
        // "Tipo" enfocado (tras SelectOptionAsync), un Tab sintético en el
        // Chromium headless de CI no mueve el foco -- se queda en el propio
        // <select> (quirk de Chromium headless con controles nativos).
        // Enfocar directamente el botón de la tarjeta evita depender de Tab.
        //
        // No se asume que sea el único ítem "Urgente": la colección
        // "AppCollection" comparte una única base de datos entre TODAS las
        // clases de test (ver WebAppFixture.cs), y FlujoCriticoTests crea un
        // documento con el mismo vencimiento a 10 días (mismo umbral de
        // "Urgente") -- con ambos tests en la misma suite, ItemsFiltrados
        // tiene 2 elementos, no 1. "j" SÍ enfoca algo desde la primera
        // pulsación (confirmado en CI con diagnóstico servidor: el interop
        // llega bien), pero el orden real de "j"/"k" (Bandeja.razor.cs,
        // Items = Grupos.SelectMany(g => g.Items) + SinGrupo) no tiene por
        // qué coincidir con el orden VISUAL de ".panel-resolver-item" en el
        // DOM (GruposOrdenados reagrupa ItemsFiltrados y puede reordenar los
        // ítems dentro de cada grupo) desde que /bandeja se agrupa por cola
        // (GrupoCola) en vez de ser una lista plana. En vez de calcular un
        // índice visual y asumir que "j" lo respeta, se pulsa "j" de forma
        // acotada hasta que la propia tarjeta reciba la clase — a prueba de
        // cuál sea el orden real de navegación.
        var totalVisibles = await page.Locator(".panel-resolver-item").CountAsync();

        // Name = "Gestionar", no GetByRole a secas: PanelResolverItem.razor
        // añadió un botón "Copiar fecha" junto al de acción — sin acotar por
        // nombre, la tarjeta tiene dos botones y GetByRole es ambiguo.
        await tarjeta.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Gestionar" }).FocusAsync();

        // Reintento con la espera propia de Playwright (ToHaveClassAsync) en
        // vez de un WaitForTimeoutAsync fijo, para no depender de adivinar
        // una duración — aun así, "j" puede agotar TODOS sus intentos sin
        // que "panel-resolver-item-enfocado" llegue a aparecer en ningún
        // ítem. Confirmado en vivo (fuera de este test, con un
        // KeyboardEvent despachado a mano sobre /bandeja filtrada a
        // Urgente): ManejarAtajoAsync sí calcula el _idEnfocado correcto en
        // el servidor, pero el cliente nunca refleja la clase.
        //
        // La hipótesis original de este comentario ("@foreach sin @key en
        // GruposOrdenados/GruposAnidados") se revisó leyendo código
        // (2026-09-12) y NO se sostiene: Bandeja.razor sí pone
        // @key="grupo.GrupoId" en cada <GrupoCola>, y GrupoCola.razor sí pone
        // @key="item.Id" en cada <PanelResolverItem> — la clave estable vive
        // justo en el componente que carga el estado (Enfocado es un
        // [Parameter] bool plano, sin caché local). Nada de eso debería
        // bloquear la actualización de la clase.
        //
        // Se encontró y arregló un defecto real y distinto en la misma zona
        // (GrupoCola.PaginarPorGrupo podía pintar una página que no incluye
        // al trabajador enfocado — ver GrupoCola.razor.OnParametersSet y
        // GrupoColaTests), pero NO explica el fallo de este test: aquí cada
        // Cliente/Empresa del E2E tiene un solo Trabajador (ObtenerBandeja
        // AgrupadaQueryHandler.ClaveGrupo agrupa por Cliente/Empresa, nunca
        // mezcla Clientes de otros tests), así que cabe entero en la
        // página 1 aunque la base compartida (AppCollection) acumule otros
        // Urgentes.
        //
        // El mecanismo real sigue sin verificarse en vivo — esta sesión no
        // tuvo Postgres/Playwright a mano para reproducirlo (UNKNOWN, no una
        // hipótesis nueva). El bucle de abajo se queda como red mientras
        // tanto: deja constancia del fallo real en vez de esconderlo tras
        // una espera insuficiente.
        var claseEnfocado = new System.Text.RegularExpressions.Regex("panel-resolver-item-enfocado");
        var enfocada = false;
        for (var i = 0; i < totalVisibles && !enfocada; i++)
        {
            await page.Keyboard.PressAsync("j");
            try
            {
                // Expect(...).ToHaveClassAsync() lanza PlaywrightException al
                // agotar su timeout, no System.TimeoutException (esa es la de
                // Locator.WaitForAsync) — capturar el tipo equivocado dejaba
                // pasar la excepción sin capturar en el primer intento fallido.
                await Expect(tarjeta).ToHaveClassAsync(claseEnfocado, new LocatorAssertionsToHaveClassOptions { Timeout = 3_000 });
                enfocada = true;
            }
            catch (PlaywrightException)
            {
            }
        }
        Assert.True(enfocada, "\"j\" nunca llegó a enfocar la tarjeta de este test tras recorrer todos los ítems visibles.");

        // --- Resolver: la acción de la tarjeta abre el Documento subyacente ---
        // No es un ".workspace-panel": para un ítem "Urgente" (el caso por
        // defecto de AccionesBandeja.AbrirAsync, ver ese archivo),
        // "Gestionar" navega a /documentos?documentoId=... y esa página abre
        // DrawerGestionDocumento -- el mismo ".drawer-panel" que el resto de
        // la app, no un workspace panel (ese es el destino de otros tipos de
        // ítem, como RequisitoPendiente). Al editar un documento existente,
        // el Drawer muestra el nombre del propietario en modo solo lectura
        // (_propietarioNombreSoloLectura, ver DrawerGestionDocumento.razor.cs),
        // que contiene los apellidos del trabajador.
        await tarjeta.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Gestionar" }).ClickAsync();
        var drawerDocumento = page.Locator(".drawer-panel");
        await drawerDocumento.GetByText(apellidosTrabajador).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        traza.Superada();
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
