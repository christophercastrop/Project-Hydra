using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// El recorrido del piloto Outbound entrando COMO Gestor CAE de un Operador CAE
/// externo —no como Administrador— con una Asignación de Cartera vigente en dos
/// Tenants beneficiarios (ver GestorCaeCarteraMultiTenantSeeder): Mi trabajo con
/// filas de los dos, abrir una fila del Tenant beneficiario que no está activo (el
/// formulario real de la fila hace el POST a /cuenta/cliente-activo), corregir la
/// acreditación Rechazada, crear y cancelar una Visita, anotar a mano la vigencia en
/// plataforma y comprobar al volver que esas filas ya no están. Y los negativos: el
/// Tenant beneficiario que el mismo Operador CAE externo opera pero que queda fuera de
/// la cartera no aparece en ningún sitio ni se abre por enlace directo. Ese Tenant no
/// lleva tampoco AsignacionOperadorDelegado del Gestor CAE: con ella, la vía heredada de
/// /cuenta/cliente-activo lo autorizaría sin cartera (alcance cero), y esa regla la fija
/// el selector de Tenant, no este recorrido. La cartera es siempre el Tenant entero (D-7,
/// 2026-10-02): no hay frontera de cartera dentro de un Tenant operado, solo entre Tenants.
///
/// <para>
/// Los nombres de abajo duplican los de la siembra a propósito: este proyecto no
/// referencia Infrastructure (arranca el binario real), igual que <see cref="Ayudas"/>.
/// </para>
/// </summary>
[Collection("AppCollectionGestorCaeCarteraMultiTenant")]
public class GestorCaeCarteraMultiTenantTests(WebAppFixtureGestorCaeCarteraMultiTenant fixture)
{
    private const string EmailGestorCae = "gestor.cartera.e2e@caemanager.local";

    private const string TenantBeneficiarioA = "Conservas Albatros S.L. (Tenant beneficiario E2E)";
    private const string TenantBeneficiarioB = "Talleres Boreal S.A. (Tenant beneficiario E2E)";
    private const string TenantFueraDeCartera = "Minería Cierzo S.L. (fuera de cartera E2E)";

    private const string TrabajadorA = "Castany Olmo";
    private const string TrabajadorB = "Ledesma Pardo";
    private const string NombreCompletoTrabajadorB = "Bruno Ledesma Pardo";

    private const string CentroA = "Nave Albatros Gijón";
    private const string CentroB = "Planta Boreal Burgos";
    private const string CentroFueraDeCartera = "Mina Cierzo Teruel";

    private const string BadgeRechazada = "Rechazada por plataforma";
    private const string BadgePendienteDeEnvio = "Pendiente de envío";
    private const string BadgeVencidaEnPlataforma = "Vencida en plataforma";
    private const string BadgeProximo = "Por vencer";

    /// <summary>
    /// Primera espera de cada test: puede caer sobre la fixture recién arrancada
    /// (primer circuito, primera consulta agregada de Mi trabajo), donde los 5 s por
    /// defecto no bastan — la firma de un fallo así es un [1 ms] engañoso en el .trx.
    /// </summary>
    private static readonly LocatorAssertionsToBeVisibleOptions EsperaEnFrio = new() { Timeout = 30_000 };

    /// <summary>
    /// Lote 2 del selector de empresa gestionada: seleccionar → Trabajadores. La lista es la de la
    /// empresa elegida —desde el rediseño de listados (fase 1) la cabecera de la lista ya no repite
    /// cuál es: lo dice el selector de la barra lateral, que es lo que se comprueba—, el cambio
    /// vuelve a la misma ruta SIN query (los filtros del Tenant anterior se descartan, I14) y la
    /// selección persiste al navegar (cookie, no estado de pantalla). El nombre del test conserva
    /// «cabecera» por su historia.
    /// </summary>
    [Fact]
    public async Task El_Gestor_CAE_cambia_de_empresa_gestionada_y_Trabajadores_lleva_la_cabecera_de_la_elegida_sin_filtros_del_anterior()
    {
        var tenantA = await IdTenantAsync(TenantBeneficiarioA);
        var tenantB = await IdTenantAsync(TenantBeneficiarioB);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);

        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioA);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorA}");
        await Expect(ListaDeTrabajadoresMontada(page)).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(Ayudas.DisparadorSelectorTenant(page).Locator(".selector-tenant-nombre")).ToContainTextAsync(TenantBeneficiarioA);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantA);
        // La lista es la de la empresa elegida, no solo el selector: el Trabajador de A está en sus filas.
        await Expect(FilaDeTrabajador(page, TrabajadorA)).ToHaveCountAsync(1, new() { Timeout = 30_000 });

        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioB);
        await Ayudas.EsperarUrlAsync(page, new Regex("^https?://[^/]+/trabajadores$"));
        await Expect(ListaDeTrabajadoresMontada(page)).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(Ayudas.DisparadorSelectorTenant(page).Locator(".selector-tenant-nombre")).ToContainTextAsync(TenantBeneficiarioB);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);

        // La selección sobrevive a navegar a otra pantalla y volver a Trabajadores.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores");
        await Expect(ListaDeTrabajadoresMontada(page)).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(Ayudas.DisparadorSelectorTenant(page).Locator(".selector-tenant-nombre")).ToContainTextAsync(TenantBeneficiarioB);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);

        // Y las filas son las de B: su Trabajador aparece (control positivo) y el de A no.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorB}");
        await Expect(FilaDeTrabajador(page, TrabajadorB)).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/trabajadores?q={TrabajadorA}");
        await Expect(page.Locator(".estado-vacio")).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(FilaDeTrabajador(page, TrabajadorA)).ToHaveCountAsync(0);
    }

    /// <summary>La fila de la lista de Trabajadores que nombra a ese Trabajador (por rol, no por texto libre).</summary>
    private static ILocator FilaDeTrabajador(IPage page, string apellidos) =>
        page.Locator(".marco-lista-trabajadores").GetByRole(AriaRole.Button,
            new() { NameRegex = new System.Text.RegularExpressions.Regex("^Abrir la vista rápida de .*" + System.Text.RegularExpressions.Regex.Escape(apellidos)) });

    /// <summary>
    /// El buscador de la lista de Trabajadores: solo se pinta con la lista montada, no en el estado
    /// «elige una empresa de tu cartera» (4a) ni mientras se resuelve la empresa activa.
    /// </summary>
    private static ILocator ListaDeTrabajadoresMontada(IPage page) =>
        page.GetByPlaceholder("Filtrar esta pantalla: nombre, DNI o alias");

    /// <summary>
    /// ACC-1 / M-40 de punta a punta: el Gestor CAE con cartera en dos Tenants beneficiarios recorre Mi trabajo
    /// solo con teclado (usa la Rechazada de A, que el recorrido destructivo no consume: no depende del orden de ejecución). Foco en el control de la fila de un Tenant que no está activo, Enter abre el detalle y
    /// Enter sobre la acción del detalle hace el POST real a /cuenta/cliente-activo y aterriza en la acreditación
    /// con ese Tenant ya activo. Las filas nombran a los dos Tenants: la cola es la de toda la cartera.
    /// </summary>
    [Fact]
    public async Task El_Gestor_CAE_abre_con_teclado_una_fila_de_otro_Tenant_beneficiario_y_actua_desde_el_detalle()
    {
        var tenantA = await IdTenantAsync(TenantBeneficiarioA);
        var rechazadaA = await IdAcreditacionAsync(TrabajadorA, estado: 3);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioB);
        Assert.NotEqual(tenantA, await Ayudas.TenantActivoIdAsync(page));

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/mi-trabajo");
        await FiltrarColaAsync(page, TrabajadorB, esperaEnFrio: true);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeProximo)).ToBeVisibleAsync();
        await FiltrarColaAsync(page, TrabajadorA);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioA, BadgeRechazada)).ToBeVisibleAsync();

        // La fila no es un control: el único enfocable para abrirla es su botón, y no contiene a las acciones.
        var abrir = AbrirDeFila(page, TenantBeneficiarioA, BadgeRechazada);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioA, BadgeRechazada).Locator("button[data-fila-abrir] button, button[data-fila-abrir] form")).ToHaveCountAsync(0);
        Assert.True(await abrir.EvaluateAsync<int>("e => e.tabIndex") >= 0, "el botón de la fila debe estar en el orden de tabulación");
        await abrir.FocusAsync();
        await Expect(abrir).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        var detalle = page.Locator(".mi-trabajo-detalle");
        await Expect(detalle).ToBeVisibleAsync();
        await Expect(detalle.Locator(".mi-trabajo-detalle-sujeto")).ToContainTextAsync("Castany");

        // Actuar desde el detalle, también con teclado.
        var vueltaEsperada = Uri.EscapeDataString($"/mi-trabajo?q={Uri.EscapeDataString(TrabajadorA)}");
        var destinoEsperado = $"/documentos?pestana=plataforma&acreditacionId={rechazadaA}&volver={vueltaEsperada}";
        var accion = detalle.Locator("form[data-accion-cross-tenant] button[type=submit]");
        var cambio = await Ayudas.EnviarCambioDeTenantYEsperarRecargaAsync(page, async () =>
        {
            await accion.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
        });
        Assert.InRange(cambio.Status, 300, 399);
        Assert.Equal(destinoEsperado, cambio.Headers.GetValueOrDefault("location"));
        await Ayudas.EsperarUrlAsync(page, new Regex(Regex.Escape(destinoEsperado) + "$"));
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantA);
    }

    [Fact]
    public async Task El_Gestor_CAE_recorre_su_cartera_en_dos_Tenants_beneficiarios_y_resuelve_la_cola()
    {
        // Día de negocio (Madrid), como la siembra (el seeder GestorCaeCarteraMultiTenantSeeder usa
        // DiaDeNegocio.Hoy()): con el día UTC, entre las 22:00 y las 24:00 UTC los días relativos
        // de la siembra y los de este recorrido no serían los mismos en los dos lados.
        var hoy = Ayudas.HoyDeNegocio();
        // La siembra fijó su día al arrancar la fixture, que puede ser el de ayer si la medianoche de
        // Madrid cayó entre medias (#2146): la fecha de la Visita sembrada se lee de la base, no se
        // recalcula con el «hoy» de ahora. Por empezar es lo que la lleva a la cola como «Visita próxima».
        var (fechaVisitaSembrada, diaDeLaSiembra) = await VisitaActivaMasProximaAsync(CentroB);
        // Margen de dos días desde el día en que se sembró: es lo que aguanta esa medianoche, y lo
        // comprueba cada ejecución, no solo las que la cruzan.
        Assert.True(fechaVisitaSembrada.DayNumber - diaDeLaSiembra.DayNumber >= 2,
            $"La Visita sembrada en {CentroB} ({fechaVisitaSembrada:yyyy-MM-dd}) está a menos de dos días del día de la siembra ({diaDeLaSiembra:yyyy-MM-dd}): una medianoche de Madrid durante la suite la saca de la cola.");
        Assert.True(fechaVisitaSembrada > hoy,
            $"La Visita sembrada en {CentroB} ({fechaVisitaSembrada:yyyy-MM-dd}) ya no está por empezar con el día de negocio {hoy:yyyy-MM-dd}: no puede salir como «Visita próxima».");
        var tenantB = await IdTenantAsync(TenantBeneficiarioB);
        var rechazadaB = await IdAcreditacionAsync(TrabajadorB, estado: 3);
        var vencidaEnPlataformaB = await IdAcreditacionAsync(TrabajadorB, estado: 2);

        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);

        // Con más de una organización autorizada, el menú lleva a la cola de toda la cartera.
        await Expect(page.Locator("nav").GetByRole(AriaRole.Link, new() { Name = "Mi trabajo", Exact = true })).ToHaveAttributeAsync("href", "mi-trabajo");

        // El Tenant beneficiario A queda activo con el selector real; B es el no activo.
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioA);
        Assert.NotEqual(tenantB, await Ayudas.TenantActivoIdAsync(page));

        // Mi trabajo: filas de los dos Tenants beneficiarios en la misma cola.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/mi-trabajo");
        await FiltrarColaAsync(page, TrabajadorA, esperaEnFrio: true);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioA, BadgeRechazada)).ToBeVisibleAsync();
        await FiltrarColaAsync(page, TrabajadorB);
        var filaRechazadaB = FilaMiTrabajo(page, TenantBeneficiarioB, BadgeRechazada);
        await Expect(filaRechazadaB).ToBeVisibleAsync();
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeVencidaEnPlataforma)).ToBeVisibleAsync();
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeProximo)).ToBeVisibleAsync();
        await FiltrarColaAsync(page, CentroB);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, "Visita próxima")).ToBeVisibleAsync();

        // Abrir la fila Rechazada de B, que no es el Tenant activo: el formulario de la
        // propia fila (AccionCrossTenant) hace el POST real y aterriza en la acreditación.
        await FiltrarColaAsync(page, TrabajadorB);
        // La acción lleva además la vuelta a Mi trabajo con la búsqueda vigente (RetornoMiTrabajo).
        var vueltaEsperada = Uri.EscapeDataString($"/mi-trabajo?q={Uri.EscapeDataString(TrabajadorB)}");
        var destinoEsperado = $"/documentos?pestana=plataforma&acreditacionId={rechazadaB}&volver={vueltaEsperada}";
        var cambio = await Ayudas.EnviarCambioDeTenantYEsperarRecargaAsync(page,
            () => filaRechazadaB.Locator("form[data-accion-cross-tenant] button[type=submit]").ClickAsync());
        Assert.InRange(cambio.Status, 300, 399);
        Assert.Equal(destinoEsperado, cambio.Headers.GetValueOrDefault("location"));
        await Ayudas.EsperarUrlAsync(page, new Regex(Regex.Escape(destinoEsperado) + "$"));
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);

        // Corregir la Rechazada: versión corregida, que la devuelve a pendiente de envío.
        var filaAcreditacion = page.Locator($".plataforma-fila-documento[data-acreditacion-id='{rechazadaB}']");
        var propietarioDocumento = (await filaAcreditacion.Locator(".plataforma-documento-propietario").InnerTextAsync()).Trim();
        var tipoDocumento = (await filaAcreditacion.Locator(".plataforma-documento-tipo").InnerTextAsync()).Trim();
        await filaAcreditacion.GetByRole(AriaRole.Button, new() { Name = "Subir versión corregida", Exact = true }).ClickAsync();
        var drawer = page.Locator(".drawer-panel");
        await Expect(drawer.GetByRole(AriaRole.Heading, new() { Name = "Renovar documento", Exact = true })).ToBeVisibleAsync();
        await drawer.Locator("input[type=\"file\"]").SetInputFilesAsync(Ayudas.GenerarPdfDePruebaEnDisco("formacion-corregida.pdf"));
        await drawer.GetByText("Archivo adjuntado correctamente.").WaitForAsync();
        // Subir un archivo nuevo reinicia las fechas (renovar es emitir otro documento): la emisión se escribe después.
        await Ayudas.RellenarFechaAsync(drawer.GetByLabel("Fecha de emisión", new() { Exact = true }), hoy.AddDays(-1));
        await drawer.Locator(".drawer-pie").GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await drawer.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        // Renovar con archivo crea un Documento nuevo (D8): la acreditación Rechazada es del anterior, que pasa al
        // historial y sale de la cola; el nuevo nace con su acreditación pendiente de subir.
        await Expect(filaAcreditacion).ToHaveCountAsync(0);
        var filaNueva = page.Locator(".plataforma-fila-documento")
            .Filter(new() { Has = page.Locator(".plataforma-documento-propietario", new() { HasTextString = propietarioDocumento }) })
            .Filter(new() { Has = page.Locator(".plataforma-documento-tipo", new() { HasTextString = tipoDocumento }) });
        await Expect(filaNueva.GetByRole(AriaRole.Button, new() { Name = "Marcar subido", Exact = true })).ToBeVisibleAsync();
        await Expect(filaNueva.GetByRole(AriaRole.Button, new() { Name = "Subir versión corregida", Exact = true })).ToHaveCountAsync(0);

        // Visita: crearla en el Centro de B y cancelarla.
        var fechaVisita = hoy.AddDays(10);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas");
        await page.GetByRole(AriaRole.Button, new() { Name = "+ Nueva visita", Exact = true }).ClickAsync();
        var drawerVisita = page.GetByRole(AriaRole.Dialog, new() { Name = "Nueva visita", Exact = true });
        await Expect(drawerVisita).ToBeVisibleAsync();
        var selectCentro = drawerVisita.GetByLabel("Centro", new() { Exact = true });
        var valorCentro = await selectCentro.GetByRole(AriaRole.Option, new() { Name = CentroB }).GetAttributeAsync("value");
        await selectCentro.SelectOptionAsync(new SelectOptionValue { Value = valorCentro! });
        await Ayudas.RellenarFechaAsync(drawerVisita.GetByLabel("Fecha de inicio", new() { Exact = true }), fechaVisita);
        await Ayudas.RellenarFechaAsync(drawerVisita.GetByLabel("Fecha de fin", new() { Exact = true }), fechaVisita);
        // CrearVisitaCommandValidator exige al menos un Trabajador que entre.
        await drawerVisita.GetByLabel(NombreCompletoTrabajadorB, new() { Exact = true }).CheckAsync();
        // «Guardar» solo vale cuando el servidor ha calculado la vista previa (el navegador lo ve habilitado antes de que llegue el repintado).
        await Ayudas.EsperarVistaPreviaDeVisitaCalculadaAsync(drawerVisita);
        await drawerVisita.GetByRole(AriaRole.Button, new() { Name = "Guardar", Exact = true }).ClickAsync();
        await Expect(page.GetByText("Visita creada correctamente.")).ToBeVisibleAsync();

        var filaVisita = page.Locator("tr", new() { HasText = CentroB }).Filter(new() { HasText = fechaVisita.ToString("dd/MM/yyyy") });
        await Expect(filaVisita).ToHaveCountAsync(1);
        // La fila no lleva menú «⋯»: cancelar una sola Visita se hace desde el pie de su panel.
        await filaVisita.Locator("button.nombre-abre-vista-rapida").ClickAsync();
        var panel = page.Locator(".drawer-panel");
        await panel.GetByRole(AriaRole.Button, new() { Name = "Cancelar visita", Exact = true }).ClickAsync();
        var confirmacion = page.GetByRole(AriaRole.Dialog, new() { Name = "¿Cancelar 1 visita(s)?", Exact = true });
        // El motivo es obligatorio (maqueta «Flujos 06 Visitas»): sin él el botón está desactivado.
        await confirmacion.GetByRole(AriaRole.Textbox).FillAsync("El Cliente aplaza la parada");
        await confirmacion.GetByRole(AriaRole.Button, new() { Name = "Cancelar visita", Exact = true }).ClickAsync();
        await Expect(page.GetByText("Visita cancelada.", new() { Exact = true })).ToBeVisibleAsync();
        // Con «Solo activas» (marcado por defecto) la cancelada sale del listado. Barrera
        // antes de la ausencia: la Visita sembrada, en el mismo Centro, sigue.
        await Expect(page.Locator("tr", new() { HasText = CentroB }).Filter(new() { HasText = fechaVisitaSembrada.ToString("dd/MM/yyyy") }))
            .ToBeVisibleAsync();
        await Expect(filaVisita).ToHaveCountAsync(0);

        // Vigencia en plataforma anotada a mano: la acreditación aceptada deja de estar vencida allí.
        await Ayudas.NavegarYEsperarAsync(
            page, $"{fixture.BaseUrl}/documentos?pestana=plataforma&acreditacionId={vencidaEnPlataformaB}");
        var filaVencida = page.Locator($".plataforma-fila-documento[data-acreditacion-id='{vencidaEnPlataformaB}']");
        await filaVencida.GetByRole(AriaRole.Button, new() { Name = "Anotar vigencia…", Exact = true }).ClickAsync();
        var dialogoVigencia = page.GetByRole(AriaRole.Dialog, new() { Name = "Anotar vigencia", Exact = true });
        await dialogoVigencia.GetByLabel("¿Hasta cuándo vale en esta plataforma?", new() { Exact = true })
            .SelectOptionAsync(new SelectOptionValue { Value = "VenceEnFecha" });
        await Ayudas.RellenarFechaAsync(dialogoVigencia.GetByLabel("Fecha de vencimiento", new() { Exact = true }), hoy.AddMonths(6));
        await dialogoVigencia.GetByRole(AriaRole.Button, new() { Name = "Guardar vigencia", Exact = true }).ClickAsync();
        await Expect(dialogoVigencia).ToBeHiddenAsync();

        // De vuelta en Mi trabajo: las dos filas resueltas ya no están. Barrera antes de
        // la ausencia: las filas que siguen vivas del mismo Trabajador —la corregida, ahora
        // pendiente de envío, y el documento a punto de vencer— ya están pintadas.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/mi-trabajo");
        await FiltrarColaAsync(page, TrabajadorB, esperaEnFrio: true);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgePendienteDeEnvio)).ToBeVisibleAsync();
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeProximo)).ToBeVisibleAsync();
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeRechazada)).ToHaveCountAsync(0);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioB, BadgeVencidaEnPlataforma)).ToHaveCountAsync(0);

        // La cola sigue siendo de toda la cartera: la Rechazada de A no se ha tocado.
        await FiltrarColaAsync(page, TrabajadorA);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioA, BadgeRechazada)).ToBeVisibleAsync();
        traza.Superada();
    }

    [Fact]
    public async Task Lo_que_queda_fuera_de_la_cartera_no_aparece_ni_se_abre_por_enlace_directo()
    {
        var tenantA = await IdTenantAsync(TenantBeneficiarioA);
        var tenantFuera = await IdTenantAsync(TenantFueraDeCartera);
        var centroA = await IdCentroAsync(CentroA);
        var centroFuera = await IdCentroAsync(CentroFueraDeCartera);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);

        // Selector de organización: los dos Tenants beneficiarios de la cartera, no el tercero.
        await Ayudas.AbrirSelectorTenantAsync(page);
        var opciones = Ayudas.OpcionesSelectorTenant(page);
        await Expect(opciones.Filter(new() { HasText = TenantBeneficiarioA })).ToHaveCountAsync(1);
        await Expect(opciones.Filter(new() { HasText = TenantBeneficiarioB })).ToHaveCountAsync(1);
        await Expect(opciones.Filter(new() { HasText = TenantFueraDeCartera })).ToHaveCountAsync(0);
        await Ayudas.CerrarSelectorTenantAsync(page);

        // Mi trabajo: el panel de cartera lista A y B (barrera) y no el Tenant de fuera.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/mi-trabajo");
        // El ámbito de cartera vive tras «Vista y filtros» (la maqueta no lo dibuja): se abre el panel y se despliega el control para leerlo.
        await AbrirVistaAsync(page);
        await page.Locator(".mi-trabajo-cartera-resumen").ClickAsync();
        var cartera = page.Locator(".mi-trabajo-cartera .mi-trabajo-cartera-nombre");
        await Expect(cartera.Filter(new() { HasText = TenantBeneficiarioA })).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(cartera.Filter(new() { HasText = TenantBeneficiarioB })).ToBeVisibleAsync();
        await Expect(cartera.Filter(new() { HasText = TenantFueraDeCartera })).ToHaveCountAsync(0);
        // La lista es un popover sobre la cola: se cierra para poder pulsar los controles de debajo.
        await page.Locator(".mi-trabajo-cartera-resumen").ClickAsync();
        await Expect(page.Locator(".mi-trabajo-cartera-lista")).ToBeHiddenAsync();
        // Mi trabajo carga con solo el primer grupo desplegado: se despliega la cola entera (barrera: la de A ya se ve) para que
        // la ausencia del Tenant de fuera diga algo.
        await Expect(page.Locator(".mi-trabajo-progreso")).ToHaveCountAsync(0);
        var plegarTodas = page.Locator(".mi-trabajo-plegar-todas");
        // El primer grupo carga desplegado y el botón dice «Plegar todas»: primero se pliega todo y después se despliega entero.
        if ((await plegarTodas.InnerTextAsync()).Trim() == "Plegar todas")
        {
            await plegarTodas.ClickAsync();
            await Expect(plegarTodas).ToHaveTextAsync("Expandir todas");
        }
        await plegarTodas.ClickAsync();
        await Expect(page.Locator("button[data-fila-abrir][aria-label$='· " + TenantBeneficiarioA + "']")).Not.ToHaveCountAsync(0);
        await Expect(page.Locator("button[data-fila-abrir][aria-label$='· " + TenantFueraDeCartera + "']")).ToHaveCountAsync(0);

        // La cola filtrada por un Trabajador de la cartera encuentra filas: control positivo del filtro.
        await FiltrarColaAsync(page, TrabajadorA);
        await Expect(FilaMiTrabajo(page, TenantBeneficiarioA, BadgeRechazada)).ToBeVisibleAsync();

        // Enlace directo con A activo: su Centro de cartera se abre (control positivo del
        // instrumento); el del Tenant de fuera vuelve a la lista con el toast de la empresa
        // activa (§ 4.5, FichaNoEncontrada), sin su nombre en pantalla.
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioA);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros/{centroA}");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = CentroA })).ToBeVisibleAsync();

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros/{centroFuera}");
        await Expect(page).ToHaveURLAsync($"{fixture.BaseUrl}/centros", new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        await Expect(page.Locator(".toast").Filter(new() { HasText = $"Esa ficha no está en {TenantBeneficiarioA}" })).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(page.GetByText(CentroFueraDeCartera)).ToHaveCountAsync(0);

        // Activar el Tenant de fuera por el mismo endpoint que usa la cola: el servidor
        // no lo aplica y la organización activa sigue siendo A.
        var token = await Ayudas.TokenAntiforgeryAsync(page);
        var respuesta = await page.RunAndWaitForResponseAsync(
            () => page.EvaluateAsync(
                """
                ([tenant, token]) => {
                    const form = document.createElement("form");
                    form.method = "post";
                    form.action = "/cuenta/cliente-activo";
                    for (const [nombre, valor] of [["__RequestVerificationToken", token], ["tenantId", tenant], ["returnUrl", "/centros"]]) {
                        const campo = document.createElement("input");
                        campo.type = "hidden";
                        campo.name = nombre;
                        campo.value = valor;
                        form.appendChild(campo);
                    }
                    document.body.appendChild(form);
                    form.submit();
                }
                """, new[] { tenantFuera, token! }),
            r => r.Url.Contains("/cuenta/cliente-activo") && r.Request.Method == "POST");
        Assert.NotEqual("/centros", respuesta.Headers.GetValueOrDefault("location"));
        // El servidor deniega (Forbid) y el navegador sigue esa redirección a /acceso-denegado.
        // Esperar a que aterrice antes de navegar: un GotoAsync lanzado con la redirección en
        // vuelo se cruza con ella («Navigation ... is interrupted by another navigation»).
        await Ayudas.EsperarUrlAsync(page, new Regex("/acceso-denegado"));
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/mi-trabajo");
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantA);
    }

    /// <summary>
    /// Hallazgo del recorrido en staging del 2026-09-24: al cargar <c>/centros</c> por
    /// URL, el contexto volvía al Tenant de origen y el cambio de Tenant no sobrevivía a
    /// una recarga. La selección vive en una cookie que el POST emite y que
    /// <c>RevalidacionClienteActivoMiddleware</c> revalida en cada petición completa;
    /// cuando los dos usaban predicados distintos para la vía de Operación, la primera
    /// carga completa la revocaba (#961 los unificó). Aquí: B, que no es el Tenant por
    /// defecto (hay dos en cartera), sigue activo tras abrir <c>/centros</c> por URL y
    /// tras recargarla, y la lista enseña su Centro, no el de A.
    /// </summary>
    [Fact]
    public async Task El_Tenant_beneficiario_elegido_sobrevive_a_abrir_centros_por_URL_y_a_recargar()
    {
        var tenantB = await IdTenantAsync(TenantBeneficiarioB);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioB);

        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);
        // Los grupos por Cliente empresarial arrancan contraídos: sin esto, la ausencia de CentroA
        // daría verde aunque estuviera en la lista.
        await Ayudas.MostrarCentrosSinAgruparAsync(page);
        await Expect(page.GetByText(CentroB, new() { Exact = true })).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(page.GetByText(CentroA, new() { Exact = true })).ToHaveCountAsync(0);

        await page.ReloadAsync();
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);
        await Ayudas.MostrarCentrosSinAgruparAsync(page);
        await Expect(page.GetByText(CentroB, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText(CentroA, new() { Exact = true })).ToHaveCountAsync(0);
    }

    /// <summary>
    /// P0 del piloto Outbound (2026-09-28): con B activo, abrir Trabajador 360 desde la
    /// lista devolvía el contexto al Tenant de origen con el aviso de acceso no vigente.
    /// </summary>
    [Fact]
    public async Task El_Tenant_beneficiario_elegido_sobrevive_a_abrir_las_fichas_360_desde_sus_listas()
    {
        var tenantB = await IdTenantAsync(TenantBeneficiarioB);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioB);

        await RecorridoFichas360.RecorrerTodasAsync(page, fixture.BaseUrl, tenantB);
    }

    /// <summary>
    /// Lote 3 del selector, § 4.5 e I15. Con A activo, el enlace profundo a un Centro da la MISMA
    /// respuesta si el Centro no existe, si existe en otra empresa de la cartera (B) o si existe en
    /// un Tenant fuera de la cartera: vuelve a la lista de Centros con el toast que nombra la empresa
    /// activa (FichaNoEncontrada, 2026-10-20), sin revelar existencia. La pista <c>?tenant</c> de una
    /// empresa de la cartera no redirige: deja el EstadoVacio con un botón «Abrir en…» (POST) y no
    /// cambia la empresa activa por GET; una pista de fuera de la cartera se ignora y redirige igual.
    /// Pulsar el botón cambia de empresa y vuelve al mismo enlace, sin la pista, donde ya carga la ficha.
    /// </summary>
    [Fact]
    public async Task Un_enlace_profundo_a_un_Centro_de_otra_empresa_vuelve_a_la_lista_exista_o_no_y_la_pista_solo_ofrece_un_POST()
    {
        var tenantA = await IdTenantAsync(TenantBeneficiarioA);
        var tenantB = await IdTenantAsync(TenantBeneficiarioB);
        var tenantFuera = await IdTenantAsync(TenantFueraDeCartera);
        var centroB = await IdCentroAsync(CentroB);
        var centroFuera = await IdCentroAsync(CentroFueraDeCartera);

        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, EmailGestorCae, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.CambiarClienteActivoAsync(page, fixture.BaseUrl, TenantBeneficiarioA);

        async Task<string> EstadoVacioDeAsync(string ruta)
        {
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}{ruta}");
            await Expect(page.Locator(".estado-vacio")).ToBeVisibleAsync(EsperaEnFrio);
            return await page.Locator(".estado-vacio").InnerTextAsync();
        }

        // Misma respuesta en los cinco casos: la lista, con el toast de la empresa ACTIVA y sin el nombre
        // de la entidad pedida. «Atrás» no vuelve a la ficha: la vuelta es con replace.
        async Task VuelveALaListaAsync(string ruta)
        {
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/centros");
            await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}{ruta}");
            await Expect(page).ToHaveURLAsync($"{fixture.BaseUrl}/centros", new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
            await Expect(page.Locator(".toast").Filter(new() { HasText = $"Esa ficha no está en {TenantBeneficiarioA}; te llevamos a la lista." }))
                .ToBeVisibleAsync(EsperaEnFrio);
            await Expect(page.GetByText(CentroFueraDeCartera)).ToHaveCountAsync(0);
            Assert.Equal(tenantA, await Ayudas.TenantActivoIdAsync(page));
        }

        await VuelveALaListaAsync($"/centros/{Guid.NewGuid()}");
        await VuelveALaListaAsync($"/centros/{centroB}");
        await VuelveALaListaAsync($"/centros/{centroFuera}");
        await VuelveALaListaAsync($"/centros/{centroFuera}?tenant={tenantFuera}");
        await VuelveALaListaAsync($"/centros/{centroB}?tenant={Guid.NewGuid()}");

        // Control positivo del instrumento: una pista de la cartera sí cambia la salida (el botón), y
        // solo con el GET la empresa activa sigue siendo A.
        var conPista = await EstadoVacioDeAsync($"/centros/{centroB}?tenant={tenantB}");
        Assert.Contains($"Abrir en {TenantBeneficiarioB}", conPista);
        Assert.Contains("Ir a la lista", conPista);
        Assert.DoesNotContain("Reintentar", conPista);
        Assert.Equal(tenantA, await Ayudas.TenantActivoIdAsync(page));
        await page.ReloadAsync();
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = $"Abrir en {TenantBeneficiarioB}" })).ToBeVisibleAsync(EsperaEnFrio);
        Assert.Equal(tenantA, await Ayudas.TenantActivoIdAsync(page));

        // El botón es un POST: cambia de empresa y vuelve al mismo enlace, sin la pista.
        await page.GetByRole(AriaRole.Button, new() { Name = $"Abrir en {TenantBeneficiarioB}" }).ClickAsync();
        await Ayudas.EsperarUrlAsync(page, new Regex($"^https?://[^/]+/centros/{centroB}$"));
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = CentroB })).ToBeVisibleAsync(EsperaEnFrio);
        await Expect(Ayudas.DisparadorSelectorTenant(page)).ToHaveAttributeAsync("data-tenant-id", tenantB);
    }

    /// <summary>Fila de Mi trabajo de un Tenant beneficiario con ese badge (aria-label = «{Título} · {Tenant}»).</summary>
    private static ILocator FilaMiTrabajo(IPage page, string tenant, string badge) =>
        page.Locator(".mi-trabajo-fila")
            .Filter(new() { Has = page.Locator($"button[data-fila-abrir][aria-label$='· {tenant}']") })
            .Filter(new() { HasText = badge });

    /// <summary>El control de teclado de esa fila: un botón real hermano de las acciones (ACC-1), no un contenedor role=button.</summary>
    private static ILocator AbrirDeFila(IPage page, string tenant, string badge) =>
        FilaMiTrabajo(page, tenant, badge).Locator("button[data-fila-abrir]");

    /// <summary>
    /// Filtra la cola por texto. Una búsqueda activa anula los pliegues por Tenant
    /// (contrato § 5 de Mi trabajo), así que las filas buscadas se pintan aunque su
    /// grupo esté plegado. El valor escrito se comprueba: sin circuito interactivo el
    /// @oninput no llega y el filtro no se aplicaría.
    /// </summary>
    private static async Task FiltrarColaAsync(IPage page, string texto, bool esperaEnFrio = false)
    {
        await AbrirVistaAsync(page);
        var filtro = page.GetByLabel("Filtrar esta cola por trabajador, documento o centro", new() { Exact = true });
        if (esperaEnFrio)
            await Expect(filtro).ToBeVisibleAsync(EsperaEnFrio);
        await filtro.FillAsync(texto);
        await Expect(filtro).ToHaveValueAsync(texto);
        // El valor del input cambia antes de que @oninput escriba la URL. Esa navegación
        // puede sustituir el DOM: no pulsar el formulario de una fila de la página anterior.
        // Un texto vacío quita q= de la URL: este ayudante es para filtrar, no para limpiar.
        Assert.False(string.IsNullOrWhiteSpace(texto), "FiltrarColaAsync espera un texto de búsqueda no vacío.");
        await Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(
            @"[?&]q=" + System.Text.RegularExpressions.Regex.Escape(Uri.EscapeDataString(texto)) + @"(&|$)"),
            new() { Timeout = 30_000 });
        await Ayudas.EsperarCargaAsync(page, LoadState.NetworkIdle);
        // Con búsqueda activa la página no pinta «Plegar/Expandir todas» (MiTrabajo.razor): desaparece en el mismo
        // lote de render que las filas filtradas, así que es la barrera de «el DOM ya es el filtrado».
        await Expect(page.Locator(".mi-trabajo-plegar-todas")).ToHaveCountAsync(0, new() { Timeout = 30_000 });
        // Una cola que aún consulta otra Empresa de la cartera (arranque en frío) no ha terminado de pintar.
        await Expect(page.Locator(".mi-trabajo-progreso")).ToHaveCountAsync(0, new() { Timeout = 30_000 });
        await Expect(filtro).ToHaveValueAsync(texto);
    }

    /// <summary>«Vista y filtros» (Empresa, Agrupar por, filtro de la cola y Expandir todas) carga plegada salvo que la URL traiga un filtro.</summary>
    private static async Task AbrirVistaAsync(IPage page)
    {
        var alternar = page.Locator(".mi-trabajo-vista-alternar");
        await Expect(alternar).ToBeVisibleAsync(EsperaEnFrio);
        if (await alternar.GetAttributeAsync("aria-expanded") != "true")
            await alternar.ClickAsync();
        await Expect(alternar).ToHaveAttributeAsync("aria-expanded", "true");
    }

    private Task<string> IdTenantAsync(string nombre) =>
        fixture.LeerValorSqlAsync("""SELECT "Id"::text FROM "Tenants" WHERE "Nombre" = @n""", ("n", nombre));

    private Task<string> IdCentroAsync(string nombre) =>
        fixture.LeerValorSqlAsync("""SELECT "Id"::text FROM "Centros" WHERE "Nombre" = @n""", ("n", nombre));

    /// <summary>
    /// La Visita activa más cercana del Centro (antes de crear otra en el recorrido, la sembrada): su
    /// fecha de inicio y el día de negocio (Madrid) en que se creó.
    /// </summary>
    private async Task<(DateOnly FechaInicio, DateOnly DiaDeCreacion)> VisitaActivaMasProximaAsync(string nombreCentro)
    {
        var fila = await fixture.LeerValorSqlAsync(
            """
            SELECT to_char(v."FechaInicio", 'YYYY-MM-DD') || ' '
                   || to_char((v."CreadoEnUtc" AT TIME ZONE 'Europe/Madrid')::date, 'YYYY-MM-DD')
            FROM "Visitas" v
            JOIN "Centros" c ON c."Id" = v."CentroId"
            WHERE c."Nombre" = @n AND NOT v."EstaCancelada" AND NOT v."EstaEliminado"
            ORDER BY v."FechaInicio"
            LIMIT 1
            """,
            ("n", nombreCentro));
        var partes = fila.Split(' ');
        return (Dia(partes[0]), Dia(partes[1]));

        static DateOnly Dia(string iso) =>
            DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <param name="estado">EstadoAcreditacion: 2 = Aceptada, 3 = Rechazada.</param>
    private Task<string> IdAcreditacionAsync(string apellidosTrabajador, int estado) =>
        fixture.LeerValorSqlAsync(
            $"""
             SELECT a."Id"::text
             FROM "AcreditacionesDocumentoPlataforma" a
             JOIN "Documentos" d ON d."Id" = a."DocumentoId"
             JOIN "Trabajadores" t ON t."Id" = d."TrabajadorId"
             WHERE t."Apellidos" = @apellidos AND a."Estado" = {estado}
             """,
            ("apellidos", apellidosTrabajador));
}
