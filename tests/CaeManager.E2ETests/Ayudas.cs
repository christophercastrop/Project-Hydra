using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.Playwright;
using PdfSharp.Pdf;

namespace CaeManager.E2ETests;

/// <summary>
/// Datos y utilidades compartidas por los tests E2E — credenciales de los
/// usuarios sembrados por IdentitySeeder/DatosPruebaSeeder (ver esas clases
/// en CaeManager.Infrastructure.Identity / Persistence.Seed) y helpers de
/// Playwright para los patrones repetidos de login/drawer que ya se
/// verificaban a mano con verificar_roles.js.
/// </summary>
public static class Ayudas
{
    public const string EmailAdministrador = "admin@caemanager.local";

    /// <summary>Razón social que la configuración E2E (<c>WebAppFixture</c>) da a la hoja «Empleados» de la plantilla CAE completa.</summary>
    public const string EmpresaDeHojaEmpleadosImportacion = "Empresa Matriz E2E S.A.";

    /// <summary>Razón social que la configuración E2E da a la hoja «Trabajadores de la filial» de la plantilla CAE completa.</summary>
    public const string EmpresaDeHojaFilialImportacion = "Empresa Filial E2E GmbH";
    public const string ContrasenaAdministrador = "CaeManager#2026";

    /// <summary>
    /// Misma clave que IdentitySeeder.ClaveTotpAdministradorInicial (ver esa
    /// clase en CaeManager.Infrastructure.Identity) — duplicada aquí en vez
    /// de referenciada porque este proyecto de test no referencia
    /// Infrastructure (mismo criterio que NombreClienteDelegadoDemo); si
    /// cambia allí, este test debe actualizarse también. En Development —el
    /// entorno con el que arranca WebAppFixture— el Administrador inicial nace
    /// con 2FA activo y esta clave, así que IniciarSesionAsync tiene que poder
    /// calcular el código TOTP. Fuera de Development nace sin segundo factor
    /// (P0-1): esta clave no vale contra staging ni producción.
    /// </summary>
    public const string ClaveTotpAdministrador = "JBSWY3DPEHPK3PXP";

    public const string ContrasenaUsuariosPrueba = "Prueba#2026Segura";

    /// <summary>
    /// El «hoy» del producto: día de negocio en Europe/Madrid (DiaDeNegocio.Hoy() en
    /// CaeManager.Domain, decisión de producto 2026-09-28) — duplicado aquí en vez de
    /// referenciado porque este proyecto de test no referencia Domain. Entre las 22:00 y las
    /// 24:00 UTC en verano difiere del día UTC, así que un test que rellene o busque una fecha
    /// «de hoy» o «de mañana» sembrada por el producto no debe usar <c>DateTime.UtcNow</c>.
    /// </summary>
    public static DateOnly HoyDeNegocio() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid")).DateTime);

    /// <summary>
    /// Espera a que la vista previa del alta de Visita ya esté calculada por el servidor (<c>data-estado</c> de su región viva,
    /// distinto de «sin-datos» y de «calculando»). Con Blazor Server el navegador ve «Guardar» habilitado hasta que llega el
    /// repintado del servidor, y Playwright solo comprueba «habilitado» contra ese DOM: un «Guardar» pulsado en ese intervalo
    /// llega al servidor ya deshabilitado y se descarta (el cajón no se cierra). Esperar a este estado, que solo cambia cuando
    /// el servidor lo ha calculado y repintado, es la señal real de que «Guardar» ya vale.
    /// </summary>
    public static Task EsperarVistaPreviaDeVisitaCalculadaAsync(ILocator cajonDeAlta) =>
        Assertions.Expect(cajonDeAlta.Locator(".vista-previa-alta"))
            .ToHaveAttributeAsync("data-estado", new Regex("^(lista|no-calculada|fallida|supera-tope)$"));

    /// <summary>
    /// Rellena un CampoFecha (texto dd/mm/aaaa con máscara, #2185) con la fecha en ISO, como hacían los tests con el
    /// antiguo <c>input type="date"</c>, y comprueba que el campo muestra la fecha ya enmascarada. Con un campo de texto
    /// Playwright rellena en dos pasos (enfocar y luego insertar); si algo mueve el foco entre ambos (la trampa de foco de
    /// un Drawer o un Modal que se activa tarde, #2194) el texto se pierde, y esta comprobación lo dice en el paso en que
    /// ocurre en vez de dejarlo para un «Las fechas no son válidas» al guardar.
    /// <para>
    /// Si la comprobación falla, el mensaje dice dónde está el foco, qué valor tiene el campo y qué «hoy» ven el test
    /// (Europe/Madrid y UTC) y el navegador (su huso y su fecha local): separa en el primer fallo un foco robado (#2194,
    /// #2296) de un desfase de fecha entre el test, el producto y el navegador cerca de medianoche.
    /// </para>
    /// </summary>
    public static async Task RellenarFechaAsync(ILocator campo, DateOnly fecha)
    {
        await campo.FillAsync(fecha.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            await Assertions.Expect(campo).ToHaveValueAsync(fecha.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (PlaywrightException ex)
        {
            throw new InvalidOperationException(
                $"El campo de fecha no muestra {fecha.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)} tras rellenarlo. {await DiagnosticoFechaAsync(campo)}", ex);
        }
    }

    /// <summary>
    /// Foco, valor del campo y relojes del test y del navegador en el instante del fallo de <see cref="RellenarFechaAsync"/>.
    /// De mejor esfuerzo: si el navegador ya no responde, lo dice en vez de tapar el fallo original.
    /// </summary>
    private static async Task<string> DiagnosticoFechaAsync(ILocator campo)
    {
        var test = $"Test: hoy de negocio {HoyDeNegocio():yyyy-MM-dd}, UTC {DateTimeOffset.UtcNow:O}.";
        try
        {
            var navegador = await campo.EvaluateAsync<string>(
                """
                el => {
                    const activo = document.activeElement;
                    const foco = !activo ? 'ninguno'
                        : activo === el ? 'en el propio campo'
                        : `${activo.tagName.toLowerCase()}#${activo.id || '-'}.${(activo.getAttribute('class') || '').trim().replace(/\s+/g, '.')}`
                          + ` [role=${activo.getAttribute('role') || '-'}, aria-label=${activo.getAttribute('aria-label') || '-'}]`;
                    const ahora = new Date();
                    const local = `${ahora.getFullYear()}-${String(ahora.getMonth() + 1).padStart(2, '0')}-${String(ahora.getDate()).padStart(2, '0')}`;
                    return `Campo: valor «${el.value}». Foco: ${foco}. Navegador: huso ${Intl.DateTimeFormat().resolvedOptions().timeZone}, `
                        + `fecha local ${local}, UTC ${ahora.toISOString()}.`;
                }
                """,
                null,
                // Corto: si el campo ya no está (drawer cerrado, campo recreado), el fallo original no espera 30 s más.
                new LocatorEvaluateOptions { Timeout = 2_000 });
            return $"{navegador} {test}";
        }
        catch (PlaywrightException diagnostico)
        {
            return $"Sin diagnóstico del navegador ({diagnostico.Message}). {test}";
        }
    }

    /// <summary>
    /// Nombre del tenant Cliente Delegante que DelegacionDemoSeeder siembra
    /// para el Administrador inicial (ver esa clase en
    /// CaeManager.Infrastructure.Persistence.Seed) — duplicado aquí en vez de
    /// referenciado porque este proyecto de test no referencia Infrastructure
    /// (mismo criterio que EmailAdministradorSegundoTenant); si cambia allí,
    /// este test debe actualizarse también.
    /// </summary>
    public const string NombreClienteDelegadoDemo = "Laboratorios Dexter S.L. (Cliente Delegante demo)";

    /// <summary>Segundo Cliente Delegante de demo, sin datos de usuario propios — ver DelegacionDemoSeeder.NombreTenantClienteDemo2.</summary>
    public const string NombreClienteDelegadoDemo2 = "Transportes Planet Express S.A. (Cliente Delegante demo 2)";

    /// <summary>
    /// Nombre del tenant de origen del Administrador inicial (la Consultora,
    /// ADR-004 § 5.1) — mismo criterio de duplicación que
    /// NombreClienteDelegadoDemo: TenantSeedData vive en Infrastructure, que
    /// este proyecto de test no referencia.
    /// </summary>
    public const string NombreTenantOrigenPorDefecto = "Organización principal";

    /// <summary>
    /// La Consultora de la demo (ArcoSPA, no TALVEG — decisión del
    /// propietario del 2026-08-14: la cuenta de plataforma no debe operar
    /// ningún Delegated Workspace) y su Administrador propio, con el mismo
    /// 2FA fijo que el resto de la siembra (ver DelegacionDemoSeeder).
    /// </summary>
    public const string NombreTenantConsultora = "ArcoSPA Prevención S.L. (Consultora demo)";
    public const string EmailAdministradorConsultora = "admin.arcospa@caemanager.local";

    /// <summary>
    /// Operador Delegado de ArcoSPA con rol Consulta (ver
    /// DelegacionDemoSeeder.SembrarOperadoresConsultoraAsync), delegado sobre
    /// <see cref="NombreClienteDelegadoDemo"/> (Dexter) — el mismo workspace que
    /// el Administrador inicial, pero con otro rol. Desde la regla del
    /// 2026-10-20 ese Administrador también ve el Tenant entero (ver
    /// AlcanceRolesTests); este usuario sigue sirviendo porque Consulta tiene <c>TieneAccesoTotalAsync</c> sin depender de cartera
    /// (AlcanceDatosService), así que SÍ ve las Empresas sembradas al entrar a
    /// ese workspace. Usarlo cuando el test necesite comprobar contenido
    /// visible tras un cambio de workspace sin que el resultado dependa de si
    /// alguien le asignó cartera.
    /// </summary>
    public const string EmailOperadorConsultaConsultora = "prueba.operador.consulta1@caemanager.local";

    /// <summary>Primer Cliente Delegante de la demo — la referencia de "empresa final" (ver DelegacionDemoSeeder.NombreTenantRefrielectric).</summary>
    public const string NombreTenantRefrielectric = "Refrielectric S.L. (Cliente Delegante demo)";

    /// <summary>
    /// GestorCae NATIVO del tenant Refrielectric (sembrado aparte de
    /// DelegacionDemoSeeder — no es un Operador Delegado, ver el comentario de
    /// <see cref="EmailOperadorConsultaConsultora"/> sobre la diferencia), con
    /// cartera real (AsignacionCartera) y acreditaciones de plataforma de
    /// demo ya sembradas. Mismo criterio de duplicación que el resto de
    /// constantes de esta clase: el nombre exacto vive en el seeder de
    /// Infrastructure, que este proyecto no referencia.
    /// </summary>
    public const string EmailGestorRefrielectric = "refri.gestorcae1@caemanager.local";

    public static string EmailPrueba(string rolEnMinusculas, int numero) =>
        $"prueba.{rolEnMinusculas}{numero}@caemanager.local";

    /// <summary>
    /// Cambia el contexto operativo actual (rótulo accesible «Contexto operativo actual», ver SelectorClienteActivo.razor) al
    /// Cliente Delegante indicado por nombre, usando el &lt;select&gt; real de
    /// la interfaz.
    ///
    /// Antes esto navegaba a mano al endpoint, saltándose el selector: el
    /// cambio lo disparaba un @onchange de Blazor que exigía tener el circuito
    /// ya interactivo (ida y vuelta por SignalR) y resultó intermitente — a
    /// veces el evento no llegaba a dispararse desde Playwright y el cliente
    /// activo no cambiaba sin dar ningún error visible. Desde el arreglo de
    /// M-8 el selector es un &lt;form&gt; HTML que hace POST, así que el envío
    /// lo hace el navegador sin depender de SignalR y se puede ejercitar la
    /// interfaz de verdad — que además es lo que hace el usuario.
    ///
    /// HO-136-05: <c>SelectOptionAsync</c> marca el &lt;option&gt; como
    /// seleccionado en el DOM del cliente antes de que el formulario llegue a
    /// enviarse — eso es obra de Playwright, no del servidor. Un caller que
    /// comprobara solo <c>option:checked</c> justo después daría por hecho el
    /// cambio de workspace aunque el POST nunca hubiera llegado a
    /// <c>/cuenta/cliente-activo</c> (o el servidor lo hubiera rechazado con
    /// 401/403): esa comprobación no distingue "el cliente marcó la opción"
    /// de "el servidor aplicó el cambio". La única prueba de que el servidor
    /// autorizó y escribió/borró la cookie es su propia respuesta HTTP.
    ///
    /// Medido por mutación (HO-136-05): un 3xx por sí solo NO basta. Bajo
    /// cookie authentication (<c>ConfigureApplicationCookie</c> en Program.cs)
    /// <c>Results.Forbid()</c>/<c>Results.Unauthorized()</c> no llegan al
    /// navegador como 401/403 — el middleware los convierte en un 302 hacia
    /// <c>LoginPath</c>/<c>AccessDeniedPath</c>, que sigue siendo un 3xx.
    /// Forzar el endpoint a denegar siempre (mutación de prueba) lo confirmó:
    /// el status seguía en rango 3xx y este assert no lo detectaba — el fallo
    /// solo aparecía dos pasos más tarde, en el <c>&lt;select&gt;</c>, con un
    /// mensaje que no apuntaba a la causa real. Por eso además de un 3xx se
    /// exige que el redirect NO aterrice en ninguna de esas dos rutas de
    /// autenticación/autorización.
    /// </summary>
    public static async Task CambiarClienteActivoAsync(IPage page, string baseUrl, string nombreCliente)
    {
        await AbrirSelectorTenantAsync(page);
        var opcion = page.Locator(".selector-tenant-panel [role=option]", new PageLocatorOptions { HasText = nombreCliente }).First;

        var respuestaCambio = await EnviarCambioDeTenantYEsperarRecargaAsync(page, () => opcion.ClickAsync());

        Assert.True(
            respuestaCambio.Status is >= 300 and < 400,
            $"POST a /cuenta/cliente-activo devolvió {respuestaCambio.Status} (se esperaba una redirección 3xx) " +
            $"al intentar cambiar a «{nombreCliente}» — el servidor no aplicó el cambio de workspace, así que " +
            "cualquier comprobación posterior sobre el <select> del cliente estaría midiendo una marca sin efecto.");

        var destinoRedirect = respuestaCambio.Headers.GetValueOrDefault("location") ?? string.Empty;
        Assert.False(
            destinoRedirect.Contains("acceso-denegado") || destinoRedirect.Contains("iniciar-sesion"),
            $"POST a /cuenta/cliente-activo redirigió a «{destinoRedirect}» al intentar cambiar a «{nombreCliente}» " +
            "— eso es LoginPath/AccessDeniedPath (ConfigureApplicationCookie en Program.cs), no un cambio de " +
            "workspace aplicado: Results.Forbid()/Unauthorized() llegan al navegador como un 3xx hacia esa ruta, " +
            "no como 401/403, así que el status por sí solo no bastaba para confirmar que el servidor autorizó el " +
            "cambio.");

        await EsperarCargaAsync(page, LoadState.Load);
        await EsperarCargaAsync(page, LoadState.NetworkIdle);
    }

    /// <summary>
    /// Envía el POST a <c>/cuenta/cliente-activo</c> y, si responde con la redirección, espera a que el documento de
    /// destino sustituya al actual (recarga completa) antes de devolver la respuesta.
    ///
    /// <para><b>Por qué.</b> La respuesta 3xx llega antes de que el navegador confirme la navegación a su destino. Si
    /// el helper esperaba solo <c>WaitForLoadStateAsync</c>, esa espera se hacía sobre el documento VIEJO, que ya
    /// estaba cargado, y volvía en el acto; el <c>GotoAsync</c> siguiente del test chocaba entonces con la redirección
    /// aún en vuelo: «Navigation to …/empresas/… is interrupted by another navigation to …/» (Fidelidad360FichasTests
    /// en la cola de fusión). La señal de que el destino ya es el documento de la página es <c>FrameNavigated</c> del
    /// marco principal, el mismo patrón que <c>CuentaAMedioActivarTests</c>, pero solo después de que el navegador haya
    /// pedido el documento de destino (el GET de la redirección): <c>FrameNavigated</c> también salta con un
    /// <c>replaceState</c> de la pantalla vieja, que no pide documento y no debe contar como recarga.</para>
    /// </summary>
    internal static async Task<IResponse> EnviarCambioDeTenantYEsperarRecargaAsync(IPage page, Func<Task> enviar)
    {
        var recargada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var destinoPedido = false;
        void AlPedir(object? _, IRequest peticion)
        {
            if (peticion.IsNavigationRequest && peticion.Method == "GET" && peticion.Frame == page.MainFrame)
                destinoPedido = true;
        }

        void AlNavegar(object? _, IFrame marco)
        {
            if (destinoPedido && marco == page.MainFrame && !marco.Url.Contains("/cuenta/cliente-activo"))
                recargada.TrySetResult();
        }

        page.Request += AlPedir;
        page.FrameNavigated += AlNavegar;
        try
        {
            var respuesta = await page.RunAndWaitForResponseAsync(
                enviar,
                r => r.Url.Contains("/cuenta/cliente-activo") && r.Request.Method == "POST");
            // Sin redirección no hay recarga que esperar: el assert del llamador dirá qué devolvió el servidor.
            if (respuesta.Status is >= 300 and < 400)
                await recargada.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return respuesta;
        }
        finally
        {
            page.FrameNavigated -= AlNavegar;
            page.Request -= AlPedir;
        }
    }

    /// <summary>
    /// Disparador del selector de empresa gestionada de la barra lateral
    /// (SelectorClienteActivo.razor). El Id del Tenant activo viaja en
    /// <c>data-tenant-id</c> y su nombre está en <c>.selector-tenant-nombre</c>.
    /// </summary>
    /// <summary>
    /// El interruptor de tema (<c>SelectorTema</c>) tiene dos estados: apagado = claro
    /// (ausencia de preferencia, sin data-theme) y encendido = oscuro. Lo deja en el
    /// pedido pulsándolo solo si hace falta; no espera al efecto: cada test espera el
    /// suyo (data-theme).
    /// </summary>
    public static async Task ElegirTemaOscuroAsync(ILocator interruptor, bool oscuro)
    {
        var activo = await interruptor.GetAttributeAsync("aria-checked") == "true";
        if (activo != oscuro)
            await interruptor.ClickAsync();
    }

    /// <summary>
    /// Elige una opción de un <c>CampoSelectAvanzado</c> como lo hace una persona: abre el combobox y pulsa la
    /// opción por su valor (<c>data-valor</c>). Sustituye a <c>SelectOptionAsync</c>, que solo entiende el
    /// <c>&lt;select&gt;</c> nativo. <paramref name="combobox"/> es el disparador (<c>GetByRole(Combobox)</c> o <c>#id</c>);
    /// la lista sale del <c>aria-controls</c> del propio disparador, no de un selector de la pantalla.
    /// </summary>
    public static async Task ElegirOpcionEnSelectorAvanzadoAsync(IPage page, ILocator combobox, string valor)
    {
        var idLista = await combobox.GetAttributeAsync("aria-controls");
        await combobox.ClickAsync();
        await page.Locator($"[id='{idLista}'] [role=option][data-valor='{valor}']").ClickAsync();
    }

    /// <summary>
    /// Igual que <see cref="ElegirOpcionEnSelectorAvanzadoAsync"/>, pero por el texto visible: abre el combobox, escribe el
    /// texto en su buscador (si lo tiene) para filtrar la lista y pulsa la opción cuyo texto es exactamente ese.
    /// </summary>
    public static async Task ElegirOpcionEnSelectorAvanzadoPorTextoAsync(IPage page, ILocator combobox, string texto)
    {
        var idLista = await combobox.GetAttributeAsync("aria-controls");
        await combobox.ClickAsync();
        // Se espera a que el panel esté pintado antes de mirar si tiene buscador: contar en seco tras el clic
        // saltaría el filtrado si el circuito aún no ha respondido.
        await page.Locator($"[id='{idLista}']").WaitForAsync();
        var buscador = page.Locator($"input.csa-buscador[aria-controls='{idLista}']");
        if (await buscador.CountAsync() > 0) await buscador.FillAsync(texto);
        await page.Locator($"[id='{idLista}']").GetByRole(AriaRole.Option, new() { Name = texto, Exact = true }).ClickAsync();
    }

    public static ILocator DisparadorSelectorTenant(IPage page) => page.Locator(".selector-tenant-disparador");

    public static async Task<string> TenantActivoIdAsync(IPage page) =>
        await DisparadorSelectorTenant(page).GetAttributeAsync("data-tenant-id") ?? string.Empty;

    /// <summary>Opciones de la lista desplegada (cartera y «Tu organización»).</summary>
    public static ILocator OpcionesSelectorTenant(IPage page) => page.Locator(".selector-tenant-panel [role=option]");

    /// <summary>
    /// Despliega la lista. El disparador es un botón de un islote interactivo: un clic antes de que
    /// el circuito conecte no hace nada, así que se repite hasta que el panel aparece. Deja la lista
    /// abierta: su velo tapa el resto de la página, hay que cerrarla con
    /// <see cref="CerrarSelectorTenantAsync"/> antes de seguir con otra cosa.
    /// </summary>
    public static async Task AbrirSelectorTenantAsync(IPage page)
    {
        var panel = page.Locator(".selector-tenant-panel");
        for (var intento = 0; intento < 20 && !await panel.IsVisibleAsync(); intento++)
        {
            await DisparadorSelectorTenant(page).ClickAsync();
            try
            {
                await panel.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 1_500 });
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                // El circuito aún no había conectado: se vuelve a pulsar.
            }
        }

        await panel.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 5_000 });
    }

    public static async Task CerrarSelectorTenantAsync(IPage page)
    {
        var panel = page.Locator(".selector-tenant-panel");
        if (!await panel.IsVisibleAsync()) return;

        await page.Keyboard.PressAsync("Escape");
        await panel.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 5_000 });
    }

    /// <summary>Id del Tenant de la opción cuyo texto contiene <paramref name="nombre"/> (abre y cierra la lista).</summary>
    public static async Task<string?> IdDeOpcionSelectorTenantAsync(IPage page, string nombre)
    {
        await AbrirSelectorTenantAsync(page);
        var id = await OpcionesSelectorTenant(page).Filter(new LocatorFilterOptions { HasText = nombre }).First
            .GetAttributeAsync("value");
        await CerrarSelectorTenantAsync(page);
        return id;
    }

    /// <summary>
    /// Cambia de empresa gestionada con el selector si está a la vista y, si no, con el mismo POST
    /// que enviaría el selector. El selector se oculta a quien alcanza un único Tenant beneficiario
    /// (decisión 1 del contrato del selector) y ese Tenant es entonces el activo por defecto
    /// (decisión 5) cuando su cartera es de rol Gestor CAE (decisión 7 quater): un Gestor CAE con una
    /// sola cartera no tiene control que pulsar, pero el endpoint revalida la misma autorización, y
    /// eso es lo que estos tests necesitan ejercitar (workspace activo, rol efectivo, circuito). Un
    /// Operador Delegado con cartera de otro rol (Consulta) sí ve el selector y va por él. Igual que en la vía del selector, se exige un 3xx
    /// real que no aterrice en acceso denegado ni en inicio de sesión.
    /// </summary>
    public static async Task CambiarClienteActivoAsync(IPage page, WebAppFixture fixture, string nombreTenant)
    {
        if (await DisparadorSelectorTenant(page).CountAsync() > 0)
        {
            await CambiarClienteActivoAsync(page, fixture.BaseUrl, nombreTenant);
            return;
        }

        var tenantId = await fixture.LeerValorSqlAsync(
            """SELECT "Id"::text FROM "Tenants" WHERE "Nombre" = @n""", ("n", nombreTenant));
        var token = await TokenAntiforgeryAsync(page);

        var respuesta = await EnviarCambioDeTenantYEsperarRecargaAsync(
            page,
            () => page.EvaluateAsync(
                """
                ([tenant, token]) => {
                    const form = document.createElement("form");
                    form.method = "post";
                    form.action = "/cuenta/cliente-activo";
                    for (const [nombre, valor] of [["__RequestVerificationToken", token], ["tenantId", tenant], ["returnUrl", "/"]]) {
                        const campo = document.createElement("input");
                        campo.type = "hidden";
                        campo.name = nombre;
                        campo.value = valor;
                        form.appendChild(campo);
                    }
                    document.body.appendChild(form);
                    form.submit();
                }
                """, new[] { tenantId, token! }));

        Assert.True(respuesta.Status is >= 300 and < 400,
            $"POST a /cuenta/cliente-activo devolvió {respuesta.Status} al cambiar a «{nombreTenant}».");
        var destino = respuesta.Headers.GetValueOrDefault("location") ?? string.Empty;
        Assert.False(destino.Contains("acceso-denegado") || destino.Contains("iniciar-sesion"),
            $"El POST a /cuenta/cliente-activo redirigió a «{destino}»: el servidor no aplicó el cambio a «{nombreTenant}».");
        await EsperarCargaAsync(page, LoadState.Load);
        await EsperarCargaAsync(page, LoadState.NetworkIdle);
    }

    /// <summary>Token antiforgery de la página, leído del formulario de cerrar sesión (siempre presente al autenticarse).</summary>
    public static Task<string?> TokenAntiforgeryAsync(IPage page) =>
        page.Locator("form[action='/cuenta/cerrar-sesion'] input[name=__RequestVerificationToken]").GetAttributeAsync("value");

    /// <summary>
    /// Abre el desplegable "⋯" de <c>MenuAcciones.razor</c> a partir de su
    /// botón disparador y devuelve el panel ya abierto, listo para localizar
    /// dentro de él la acción que toque.
    ///
    /// El flake crónico del job E2E (siempre "Timeout 30000ms exceeded"
    /// esperando algo dentro de <c>.menu-acciones-panel</c>, cambiando de test
    /// entre ejecuciones del mismo commit) sale de que abrir el menú depende
    /// de un <c>@onclick</c> server-side: MenuAcciones vive en páginas
    /// <c>@rendermode InteractiveServer</c>, que se prerenderizan estáticas
    /// primero. El botón está en el DOM —visible, habilitado y perfectamente
    /// clicable— desde ese prerenderizado, pero su controlador no existe hasta
    /// que el componente se vuelve interactivo por el circuito; y un re-render
    /// simultáneo (QuickGrid reconstruyendo la fila tras refiltrar) puede
    /// invalidar el id del controlador de un clic ya en vuelo. En ambos casos
    /// el clic se pierde EN SILENCIO: Playwright lo da por entregado, el panel
    /// nunca llega a abrirse, y el fallo aparece 30s después en la espera
    /// siguiente. Por eso el arreglo no es subir el timeout — el clic no llega
    /// tarde, no llega.
    ///
    /// La única señal fiable de que el clic sí llegó al circuito es el
    /// <c>aria-expanded</c> del propio disparador, que Blazor renderiza desde
    /// <c>_abierto</c>. Y como <c>Alternar()</c> es un interruptor, reintentar
    /// a ciegas es peor que no reintentar: un segundo clic sobre un menú que
    /// SÍ había abierto lo vuelve a cerrar, y la espera posterior se come los
    /// 30s enteros contra un panel cerrado. De ahí las dos reglas de este
    /// helper: solo se clica tras confirmar que el menú sigue cerrado, y el
    /// método es idempotente (si ya está abierto, no lo toca).
    ///
    /// <paramref name="disparador"/> debe resolver a un único botón
    /// <c>.menu-acciones-disparador</c>; el panel se busca dentro del mismo
    /// <c>.menu-acciones</c> que ese botón, no en toda la página, así que
    /// nunca se confunde con el de otra fila.
    /// </summary>
    public static async Task<ILocator> AbrirMenuAccionesAsync(ILocator disparador)
    {
        var panel = disparador.Locator("xpath=..").Locator(".menu-acciones-panel");

        // El disparador tiene que existir y ser clicable antes de contar
        // intentos: si todavía no está en pantalla, el problema es otro y
        // debe reportarse como tal, no gastarse los reintentos.
        await disparador.WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        for (var intento = 1; intento <= IntentosAbrirMenuAcciones; intento++)
        {
            if (await MenuAccionesSigueCerradoAsync(disparador))
                await disparador.ClickAsync(new LocatorClickOptions { Timeout = 15_000 });

            // 5s es enorme para una ida y vuelta de SignalR contra la app en
            // el mismo runner — si aria-expanded no ha cambiado en ese
            // tiempo, el clic no llegó al circuito y hay que repetirlo.
            if (!await EsperarMenuAccionesAbiertoAsync(disparador, TimeSpan.FromSeconds(5)))
                continue;

            // A partir de aquí el servidor ya sabe que el menú está abierto,
            // así que el panel es cuestión de que Blazor termine de parchear
            // el DOM — esperarlo (y no volver a clicar) es lo correcto.
            await panel.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
            return panel;
        }

        throw new TimeoutException(
            $"El menú \"⋯\" (MenuAcciones.razor) no llegó a abrirse tras {IntentosAbrirMenuAcciones} clics: " +
            "aria-expanded se quedó en \"false\" cada vez, así que ningún clic llegó al circuito de Blazor " +
            "(componente aún no interactivo tras el prerenderizado, o controlador @onclick invalidado por un " +
            "re-render simultáneo).");
    }

    private const int IntentosAbrirMenuAcciones = 4;

    private const int IntentosPulsarAccionDeMenu = 3;

    /// <summary>
    /// Espera a que el portapapeles de <paramref name="pagina"/> contenga <paramref name="esperado"/> (o empiece por él, con
    /// <paramref name="alPrincipio"/>) y devuelve el texto leído; si no llega a tiempo, lanza la <c>TimeoutException</c> de Playwright.
    /// <para>
    /// <c>WaitForFunctionAsync</c> no espera una Promise: un predicado <c>async</c> devuelve una, que es verdadera, y la espera
    /// termina al primer intento aunque vaya a resolverse a <c>false</c> (medido con Playwright 1.63: unos 50 ms; issue #724).
    /// Por eso el predicado es síncrono: cada sondeo lanza una lectura y compara la última que terminó. La lectura anterior
    /// se borra antes de empezar, para que un valor copiado antes no cuente. Lo fija <c>WaitForFunctionSinPromesaE2ETests</c>.
    /// </para>
    /// </summary>
    public static async Task<string> EsperarPortapapelesAsync(IPage pagina, string esperado, bool alPrincipio = false, float? timeoutMs = null)
    {
        // Con un texto vacío el predicado devolvería '', que no cuenta como cumplido, y la espera agotaría el plazo sin decir por qué.
        ArgumentException.ThrowIfNullOrEmpty(esperado);
        await pagina.EvaluateAsync("() => { delete window.__portapapelesE2E; }");
        var cumplido = await pagina.WaitForFunctionAsync(
            """
            ([esperado, alPrincipio]) => {
                navigator.clipboard.readText().then(t => { window.__portapapelesE2E = t; }, () => {});
                const t = window.__portapapelesE2E;
                return typeof t === 'string' && (alPrincipio ? t.startsWith(esperado) : t === esperado) ? t : false;
            }
            """,
            new object[] { esperado, alPrincipio },
            new() { PollingInterval = 100, Timeout = timeoutMs });
        return await cumplido.JsonValueAsync<string>();
    }

    /// <summary>
    /// Abre el menú "⋯" de <see cref="AbrirMenuAccionesAsync"/> y pulsa uno de
    /// sus ítems por su texto, reabriendo el menú desde cero y reintentando si
    /// el clic llega a un elemento que se desprende (o nunca se estabiliza) a
    /// mitad de la acción.
    ///
    /// <para><b>El fallo que motiva este helper</b> (PR #574, run 34624659728,
    /// job "Tests E2E (Playwright)", <c>FlujoCicloDocumentalTests…Renovar</c>):
    /// "Timeout 30000ms exceeded […] waiting for element to be visible, enabled
    /// and stable" sobre el <c>&lt;button role="menuitem"&gt;</c> de "Renovar",
    /// con <see cref="AbrirMenuAccionesAsync"/> ya habiendo confirmado
    /// <c>aria-expanded="true"</c> justo antes. O sea: el menú SÍ se abrió,
    /// pero el ítem se desprendió entre que Playwright lo resolvió y el clic
    /// llegó a ejecutarse — un re-render reconstruyó la fila (y con ella la
    /// instancia de <c>MenuAcciones</c>/<c>ItemMenuAccion</c>, ver esos
    /// archivos en Components/DesignSystem) con el panel todavía abierto.
    /// </para>
    ///
    /// <para><b>Investigado el lado de producto antes de asumir que es solo
    /// arnés</b> (regla de Diagnóstico de fallos): ni <c>MenuAcciones.razor</c>
    /// ni <c>ItemMenuAccion.razor</c> traen temporizador ni suscripción propia
    /// que provoque ese re-render — el candidato estaba en el consumidor. En
    /// <c>Documentos.razor.cs</c>, <c>BuscarAsync</c> → <c>RecargarAsync</c> →
    /// <c>_grid.RefreshDataAsync()</c> reconstruye la QuickGrid entera cada vez
    /// que <c>CampoTexto</c> notifica <c>ValorChanged</c> — y
    /// <c>CampoTexto.ManejarBlurAsync</c> (ver ese archivo) reinvoca
    /// <c>ValorChanged</c> en CADA blur sin comprobar si el valor ya se había
    /// notificado por el debounce (a diferencia de <c>ManejarCambioAsync</c>,
    /// que sí evita notificar dos veces lo mismo): un defecto de producto real
    /// y de alcance amplio (~45 pantallas usan <c>CampoTexto</c> como filtro de
    /// lista), que se reporta por separado — no se parchea aquí.
    /// </para>
    ///
    /// <para><b>Esa hipótesis concreta quedó refutada por mutación</b> (regla
    /// de Validación del instrumento: "una mutación que pasa cuando predijiste
    /// rojo es un hallazgo, no un contratiempo"): forzar exactamente ese
    /// mecanismo —blur del buscador tras clicar "Más acciones", recarga
    /// redundante de la rejilla a mitad del clic sobre "Renovar"— NO reprodujo
    /// ningún fallo. QuickGrid renderiza sin <c>@key</c> por fila, y para el
    /// MISMO conjunto de resultados (misma búsqueda) el árbol de render tiene
    /// la misma forma en la misma posición, así que Blazor parchea la fila en
    /// sitio en vez de destruir y recrear la instancia de <c>MenuAcciones</c>
    /// — <c>_abierto</c> sobrevive intacto a la recarga redundante. Lo que SÍ
    /// reproduce el fallo, medido por mutación: quitar el panel del DOM justo
    /// cuando aparece (vía <c>MutationObserver</c> en el propio test, sin
    /// tocar código de producto) — simula que un
    /// re-render genuino se lleva por delante el panel recién abierto antes de
    /// que el clic llegue, dejando <c>_abierto</c> desincronizado del cliente
    /// (Menu?.Cerrar() del lado servidor, o cualquier mecanismo que fuerce una
    /// instancia nueva del componente). Con <c>IntentosPulsarAccionDeMenu</c> a
    /// 1 esto da rojo por "Timeout … waiting for … .menu-acciones-panel to be
    /// visible" — mismo tipo de fallo por actionability que el de CI, aunque no
    /// idéntico en el punto exacto—; con los 3 intentos de vuelta, verde. Esa
    /// misma mutación destapó además un bug real en este propio helper (ver el
    /// comentario en el cuerpo del método, más abajo) que ya está corregido.
    /// </para>
    ///
    /// <para>Reabrir y reintentar es seguro: si el re-render cerró el panel,
    /// <see cref="AbrirMenuAccionesAsync"/> lo reabre (y es idempotente si
    /// seguía abierto); y el efecto que se comprueba al final no es "el clic
    /// se entregó" sino que <c>ItemMenuAccion.EjecutarAsync</c> invocó
    /// <c>OnClick</c> con éxito y cerró el menú — <c>Menu?.Cerrar()</c> corre
    /// SOLO después de que el callback del servidor termine, así que el panel
    /// desaparecido del DOM es la señal de que la acción se ejecutó de
    /// verdad, no un simulacro de Playwright.</para>
    /// </summary>
    public static async Task PulsarAccionDeMenuAsync(ILocator disparador, string textoAccion)
    {
        for (var intento = 1; intento <= IntentosPulsarAccionDeMenu; intento++)
        {
            try
            {
                // AbrirMenuAccionesAsync va DENTRO del mismo try que el clic
                // — no solo este último. Medido por mutación: con solo el
                // clic protegido, un re-render que se lleva el panel justo
                // tras confirmarse aria-expanded (antes de que el propio
                // AbrirMenuAccionesAsync termine de esperarlo) lanza su
                // TimeoutException sin pasar por ningún catch de este bucle, y
                // ese fallo escapa de PulsarAccionDeMenuAsync entero sin
                // agotar IntentosPulsarAccionDeMenu — el reintento de más
                // arriba nunca llegaba a ejecutarse.
                var panel = await AbrirMenuAccionesAsync(disparador);
                var item = panel.GetByRole(AriaRole.Menuitem, new LocatorGetByRoleOptions { Name = textoAccion, Exact = true })
                    .Or(panel.GetByRole(AriaRole.Menuitemradio, new LocatorGetByRoleOptions { Name = textoAccion, Exact = true }));
                await item.ClickAsync(new LocatorClickOptions { Timeout = 10_000 });

                // Menu?.Cerrar() en ItemMenuAccion.EjecutarAsync solo corre
                // tras invocar OnClick con éxito — que el panel desaparezca
                // del DOM es la única señal de que la acción llegó a
                // ejecutarse de verdad, no solo que el clic se entregó.
                if (await EsperarMenuAccionesCerradoAsync(panel, TimeSpan.FromSeconds(5)))
                    return;
            }
            catch (TimeoutException)
            {
                // Microsoft.Playwright NO define su propio TimeoutException
                // (confirmado por reflexión sobre el ensamblado: solo existe
                // Microsoft.Playwright.PlaywrightException, que deriva de
                // System.Exception) — WaitForAsync/ClickAsync con Timeout
                // lanzan System.TimeoutException de verdad al agotar su
                // reintento interno de actionability, así que ese es el tipo
                // correcto a capturar aquí. Un catch(PlaywrightException) NUNCA lo atrapa —
                // medido en CI (PR #580, run 34640688258, cola de fusión):
                // ese catch dejó escapar la excepción cruda 3 veces seguidas
                // sin que el retry llegara a ejecutarse ni una vez, pese a
                // estar bien posicionado dentro del try.
                //
                // El menú no llegó a abrirse de forma estable, o el ítem se
                // desprendió (o nunca se estabilizó) a mitad del clic — un
                // re-render se llevó el panel por delante. Se reabre desde
                // cero en la siguiente vuelta en vez de reintentar sobre el
                // mismo locator: tras un re-render el elemento ya resuelto no
                // es fiable.
            }
        }

        throw new TimeoutException(
            $"La acción \"{textoAccion}\" del menú \"⋯\" no llegó a ejecutarse tras {IntentosPulsarAccionDeMenu} " +
            "intentos: o el clic nunca llegó a entregarse de forma estable, o el panel nunca se cerró después " +
            "(Menu?.Cerrar() no corrió, así que OnClick tampoco terminó con éxito).");
    }

    private static async Task<bool> EsperarMenuAccionesCerradoAsync(ILocator panel, TimeSpan limite)
    {
        var vencimiento = DateTime.UtcNow + limite;
        while (DateTime.UtcNow < vencimiento)
        {
            if (await panel.CountAsync() == 0) return true;
            await Task.Delay(100);
        }

        return false;
    }

    private const int IntentosSeleccionarPestana = 4;

    /// <summary>
    /// Selecciona una pestaña de <c>Pestanas.razor</c> confirmando que el clic
    /// llegó de verdad al circuito, y devuelve su locator ya activo.
    ///
    /// Mismo modo de fallo que <see cref="AbrirMenuAccionesAsync"/>, y por la
    /// misma razón: el botón <c>role="tab"</c> lleva un <c>@onclick</c>
    /// server-side (<c>ActivarAsync</c>), y las páginas que montan este
    /// componente son <c>@rendermode InteractiveServer</c>, o sea que se
    /// prerenderizan estáticas primero. Desde ese prerenderizado el botón está
    /// en el DOM —visible, habilitado y clicable— pero su controlador no existe
    /// hasta que el componente se vuelve interactivo por el circuito. Un clic
    /// que cae en esa ventana se pierde EN SILENCIO: Playwright lo da por
    /// entregado, la pestaña nunca se activa, y el fallo aparece 30 s después
    /// en la espera siguiente.
    ///
    /// Medido en CI (run 33649091982, intento 1, sobre 01aa56ba):
    /// <c>PestanaUrlDurableTests…carga_en_frio</c> falló con
    /// "Timeout 30000ms exceeded" y el registro de Playwright
    /// "waiting for navigation to …/documentos?Pestana=revision-ia until Load"
    /// en el <c>WaitForURLAsync</c> posterior al clic — es decir, el clic no
    /// llegó tarde: no llegó. El mismo test pasó en 2 s en el intento 2. Por
    /// eso el arreglo no es subir el timeout ni esperar más tiempo: es esperar
    /// una <b>señal</b> de que el clic sí llegó, y repetirlo si no llegó.
    ///
    /// La señal es <c>aria-selected</c>, que <c>Pestanas.razor</c> renderiza
    /// desde <c>PestanaActiva</c> — estado del servidor, no del navegador. Y al
    /// contrario que el menú "⋯", aquí reintentar a ciegas es seguro:
    /// <c>ActivarAsync</c> es idempotente (<c>id == PestanaActiva</c> no hace
    /// nada), no un interruptor, así que un segundo clic sobre una pestaña ya
    /// activa no la desactiva. De ahí que este helper no necesite la
    /// comprobación previa de "sigue cerrado" que sí necesita aquel.
    ///
    /// <b>Cómo reproducir el fallo a voluntad</b> (la carrera no se manifiesta
    /// en una máquina de desarrollo, que arranca el circuito antes de que dé
    /// tiempo a clicar — "pasa en local" no refuta un rojo de CI): retrasar el
    /// script que arranca el circuito y navegar sin esperarlo,
    /// <c>page.RouteAsync("**/blazor.web*.js", …Task.Delay(6000)…)</c> más
    /// <c>GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Commit })</c>.
    /// Con este helper el test pasa (reintenta hasta que el circuito responde);
    /// sustituyéndolo por un solo <c>ClickAsync</c> falla con exactamente el
    /// mismo texto que en CI — "waiting for navigation to … until Load" en
    /// <c>TaskHelper.WithTimeout</c>.
    /// </summary>
    public static async Task<ILocator> SeleccionarPestanaAsync(IPage page, ILocator pestana, string nombreParaElError)
    {
        await pestana.WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        for (var intento = 1; intento <= IntentosSeleccionarPestana; intento++)
        {
            if (await pestana.GetAttributeAsync("aria-selected") == "true")
                return pestana;

            await pestana.ClickAsync(new LocatorClickOptions { Timeout = 15_000 });

            // 5 s es enorme para una ida y vuelta de SignalR contra la app en el
            // mismo runner — si aria-selected no ha cambiado en ese tiempo, el
            // clic no llegó al circuito y hay que repetirlo.
            if (await EsperarPestanaActivaAsync(pestana, TimeSpan.FromSeconds(5)))
                return pestana;
        }

        throw new TimeoutException(
            $"La pestaña \"{nombreParaElError}\" (Pestanas.razor) no llegó a activarse tras " +
            $"{IntentosSeleccionarPestana} clics: aria-selected se quedó en \"false\" cada vez, así que ningún " +
            "clic llegó al circuito de Blazor (componente aún no interactivo tras el prerenderizado). " +
            $"URL en ese momento: {page.Url}");
    }

    private static async Task<bool> EsperarPestanaActivaAsync(ILocator pestana, TimeSpan limite)
    {
        var vencimiento = DateTime.UtcNow + limite;
        while (DateTime.UtcNow < vencimiento)
        {
            if (await pestana.GetAttributeAsync("aria-selected") == "true")
                return true;

            await Task.Delay(100);
        }

        return false;
    }


    /// <summary>
    /// Confirma que el menú sigue cerrado antes de (re)clicar. Lee
    /// <c>aria-expanded</c> dos veces separadas por un margen holgado frente a
    /// una ida y vuelta de SignalR: así un clic anterior que estuviera llegando
    /// justo en ese instante se ve aquí, en vez de que el clic nuevo lo anule
    /// cerrando un menú recién abierto.
    /// </summary>
    private static async Task<bool> MenuAccionesSigueCerradoAsync(ILocator disparador)
    {
        if (await disparador.GetAttributeAsync("aria-expanded") == "true")
            return false;

        await Task.Delay(250);
        return await disparador.GetAttributeAsync("aria-expanded") != "true";
    }

    private static async Task<bool> EsperarMenuAccionesAbiertoAsync(ILocator disparador, TimeSpan limite)
    {
        var vencimiento = DateTime.UtcNow + limite;
        while (DateTime.UtcNow < vencimiento)
        {
            if (await disparador.GetAttributeAsync("aria-expanded") == "true")
                return true;

            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>
    /// <c>/bandeja</c> carga con todos los grupos plegados (decisión de producto 2026-10-16): despliega los que sigan
    /// plegados para que sus tarjetas existan en el DOM. Espera a que haya grupos y los abre con un clic de JS, sin
    /// localizadores por posición.
    /// </summary>
    public static async Task DesplegarGruposDeBandejaAsync(IPage page)
    {
        var cabeceras = page.Locator(".grupo-cola-cabecera");
        await Assertions.Expect(cabeceras).Not.ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        await cabeceras.EvaluateAllAsync<bool>("els => { els.filter(e => e.getAttribute('aria-expanded') === 'false').forEach(e => e.click()); return true; }");
    }

    /// <summary>
    /// Abre un grupo plegable del menú lateral (<c>details.nav-grupo-detalle[data-grupo]</c>) si sigue plegado. Como en
    /// el marco de Design (<c>marco-talveg.js</c>), «Plataforma» y «Administración» nacen cerrados: sus enlaces existen
    /// en el DOM pero no son visibles hasta que se abre el grupo, y Playwright no hace clic en lo oculto. No toca
    /// nada de producto: solo hace lo que haría la persona, pulsar la cabecera del grupo. Espera a que quede abierto.
    /// </summary>
    public static async Task AbrirGrupoDelMenuAsync(IPage page, string idGrupo)
    {
        var grupo = page.Locator($".nav-principal details.nav-grupo-detalle[data-grupo='{idGrupo}']");
        var abierto = page.Locator($".nav-principal details.nav-grupo-detalle[data-grupo='{idGrupo}'][open]");
        await grupo.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 15_000 });
        if (await abierto.CountAsync() == 0)
        {
            await grupo.Locator("> summary").ClickAsync();
        }

        await Assertions.Expect(abierto).ToBeAttachedAsync(new LocatorAssertionsToBeAttachedOptions { Timeout = 15_000 });
    }

    /// <summary>
    /// Pulsa un enlace del menú lateral que vive dentro de un grupo plegable, abriendo antes el grupo
    /// (<see cref="AbrirGrupoDelMenuAsync"/>) y comprobando que el enlace ya es visible. «Administración» y «Plataforma»
    /// nacen cerrados (<c>CatalogoMenuLateral</c>): un <c>ClickAsync</c> directo sobre un enlace suyo espera 30 s a un
    /// elemento oculto y expulsa la PR de la cola (#1413, <c>FlujoSoporteTests</c>). Usa este ayudante para todo enlace de
    /// un grupo de <c>AbiertoPorDefecto: false</c>; <c>PatronesFragilesDeE2ECongeladosTests</c> (símbolo <c>ClicEnGrupoPlegado</c>) congela
    /// los que no lo hacen.
    /// </summary>
    public static async Task AbrirGrupoYClickAsync(IPage page, string idGrupo, ILocator enlace)
    {
        await AbrirGrupoDelMenuAsync(page, idGrupo);
        await Assertions.Expect(enlace).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        await enlace.ClickAsync();
    }

    public static async Task AbrirAsignacionACentroAsync(IPage page, ILocator fila, string nombre, string apellidos)
    {
        await page.GetByPlaceholder("Filtrar esta pantalla: Nombre, DNI o alias").FillAsync(apellidos);
        // La lista sin filtrar ya puede tener una sola fila. El chip acredita que se aplicó
        // esta búsqueda y aria-busy que terminó la consulta correspondiente.
        var chip = page.Locator(".chip-filtro").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = "Quitar filtro de búsqueda", Exact = true })
        });
        await Assertions.Expect(chip).ToContainTextAsync($"Búsqueda: \"{apellidos}\"", new() { Timeout = 15_000 });
        var lista = page.Locator(".marco-lista-trabajadores .lista-filas-acordeon");
        await EsperarListaListaAsync(lista);
        await Assertions.Expect(lista.Locator(".fila-pulsable")).ToHaveCountAsync(1, new() { Timeout = 15_000 });
        await Assertions.Expect(fila).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "Selección múltiple", Exact = true }).ClickAsync();
        await fila.GetByRole(AriaRole.Checkbox, new() { Name = $"Seleccionar a {nombre} {apellidos}", Exact = true }).CheckAsync();
        await page.Locator(".barra-acciones-lote").GetByRole(AriaRole.Button, new() { Name = "Asignar a un centro", Exact = true }).ClickAsync();
    }

    /// <summary>
    /// Espera a que un listado esté de verdad listo: la rejilla ha terminado la carga observada (<c>aria-busy="false"</c>,
    /// que el producto renderiza desde su estado de carga) y, si se pasan <paramref name="filas"/>, hay al menos una. Un
    /// <c>aria-busy</c> sin filas deja pasar la carga que acaba vacía y una fila sin <c>aria-busy</c> deja pasar la
    /// anterior a una recarga: los dos fallos son carreras que solo aparecen en un runner lento.
    /// <paramref name="lista"/> es el contenedor que lleva <c>aria-busy</c> (p. ej. <c>table.vehiculos-rejilla-propia</c>).
    /// </summary>
    public static async Task EsperarListaListaAsync(ILocator lista, ILocator? filas = null, float timeoutMs = 15_000)
    {
        await Assertions.Expect(lista).ToHaveAttributeAsync("aria-busy", "false", new LocatorAssertionsToHaveAttributeOptions { Timeout = timeoutMs });
        if (filas is not null)
            await Assertions.Expect(filas).Not.ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = timeoutMs });
    }

    /// <summary>
    /// Espera a que la fila enfocada con «j»/«k» tenga el <b>foco real del DOM</b> (<c>document.activeElement</c>), no solo
    /// la clase <c>fila-enfocada</c>. La clase llega con el parche del servidor y el foco pasa a la fila un fotograma después
    /// (<c>enfocarFilaActiva</c> de <c>atajos-lista.js</c>); mientras el foco siga en el control de origen, una tecla como Enter
    /// se descarta por ser la de un elemento interactivo (#1340 y #1345, mismo fallo dos veces). <paramref name="filaEnfocada"/>
    /// debe resolver a una única fila (<c>.fila-enfocada</c> dentro del marco de la lista).
    /// </summary>
    public static async Task EsperarFocoRealEnFilaAsync(ILocator filaEnfocada)
    {
        await Assertions.Expect(filaEnfocada).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        await Assertions.Expect(filaEnfocada).ToBeFocusedAsync(new LocatorAssertionsToBeFocusedOptions { Timeout = 15_000 });
    }

    /// <summary>
    /// Enfoca una fila con «j» como lo hace una persona: saca el foco a <paramref name="origenDelFoco"/> (un control que no
    /// sea un campo de texto, donde «j» sería texto), pulsa «j» y espera el foco real de la fila
    /// (<see cref="EsperarFocoRealEnFilaAsync"/>). Antes de llamarlo, espera la carga con
    /// <see cref="EsperarListaListaAsync"/>: una «j» que llega antes de que la carga termine pierde el foco en silencio.
    /// </summary>
    public static async Task EnfocarFilaAsync(IPage page, ILocator origenDelFoco, ILocator filaEnfocada)
    {
        await origenDelFoco.FocusAsync();
        await page.Keyboard.PressAsync("j");
        await EsperarFocoRealEnFilaAsync(filaEnfocada);
    }

    /// <summary>
    /// Selecciona una fila de la bandeja unificada de <c>/comunicaciones</c>
    /// (<c>FilaConversacion.razor</c>) confirmando que el clic llegó de verdad
    /// al circuito de Blazor antes de devolver el control.
    ///
    /// Mismo modo de fallo que <see cref="AbrirMenuAccionesAsync"/> y por el
    /// mismo motivo: la fila es un <c>&lt;li&gt;</c> con <c>@onclick</c> dentro
    /// de una página <c>@rendermode InteractiveServer</c>, así que está en el
    /// DOM —visible, clicable— desde el prerenderizado estático, antes de que
    /// su controlador exista del lado servidor; y un re-render simultáneo (la
    /// carga del detalle del hilo anterior, o el refresco en tiempo real de
    /// <c>AlRecibirMensajeAsync</c>) puede invalidar el id del controlador de
    /// un clic ya en vuelo. En los dos casos el clic se pierde EN SILENCIO:
    /// Playwright lo da por entregado, la selección nunca ocurre, y el fallo
    /// aparece 30 s después en la espera siguiente — que en
    /// <c>DeepLinksTests</c> era un <c>WaitForURLAsync</c> y se comía el
    /// timeout entero sin decir por qué (job 99116263442, "Tests E2E
    /// (Playwright)" de main <c>eed3a648</c>: 33 s de test para 3 s de
    /// trabajo real). Por eso el arreglo no es subir el timeout — el clic no
    /// llega tarde, no llega.
    ///
    /// La señal fiable de que sí llegó es la clase <c>bandeja-fila-activa</c>,
    /// que Blazor renderiza desde <c>_conversacionSeleccionadaId</c> (ver
    /// Bandeja.razor): estado del servidor, no del navegador. A diferencia del
    /// menú "⋯", seleccionar no es un interruptor sino una asignación, así que
    /// reintentar es idempotente y no puede deshacer un clic que sí había
    /// llegado; aun así solo se reclica si la fila sigue sin estar activa.
    ///
    /// <paramref name="fila"/> debe resolver a un único <c>.bandeja-fila</c>.
    /// </summary>
    public static async Task SeleccionarFilaBandejaAsync(ILocator fila)
    {
        await fila.WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        for (var intento = 1; intento <= IntentosSeleccionarFilaBandeja; intento++)
        {
            if (!await FilaBandejaActivaAsync(fila))
                await fila.ClickAsync(new LocatorClickOptions { Timeout = 15_000 });

            // Mismo margen que AbrirMenuAccionesAsync: 5 s es enorme para una
            // ida y vuelta de SignalR contra la app en el mismo runner, así
            // que si la clase no ha aparecido el clic no llegó al circuito.
            if (await EsperarFilaBandejaActivaAsync(fila, TimeSpan.FromSeconds(5)))
                return;
        }

        throw new TimeoutException(
            $"La fila de la bandeja no llegó a seleccionarse tras {IntentosSeleccionarFilaBandeja} clics: " +
            "nunca apareció la clase \"bandeja-fila-activa\" que Blazor renderiza desde " +
            "_conversacionSeleccionadaId (ver Bandeja.razor), así que ningún clic llegó al circuito " +
            "(componente aún no interactivo tras el prerenderizado, o controlador @onclick invalidado por " +
            "un re-render simultáneo).");
    }

    private const int IntentosSeleccionarFilaBandeja = 4;

    /// <summary>
    /// Abre una conversación desde la tabla de la bandeja plana de
    /// <c>/comunicaciones</c> (<c>TablaConversaciones.razor</c>), que es el modo
    /// secundario del centro: solo se ve tras pulsar «Tabla» en la lista (por
    /// defecto la bandeja muestra la lista de filas). Mismo modo de
    /// fallo que <see cref="SeleccionarFilaBandejaAsync"/>: el botón tiene un
    /// <c>@onclick</c> server-side en una página <c>InteractiveServer</c>, así
    /// que un clic en la ventana del prerenderizado se pierde en silencio. La
    /// señal fiable de que llegó es que el servidor pase a modo hilo: la tabla
    /// desaparece y aparece la cabecera del detalle. Reclicar solo si el botón
    /// sigue ahí es idempotente (abrir el mismo hilo dos veces no hace nada).
    /// </summary>
    public static async Task AbrirConversacionDeTablaAsync(IPage page, ILocator boton)
    {
        await boton.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        var cabeceraDetalle = page.Locator(".bandeja-centro-titulo-fila");
        for (var intento = 1; intento <= IntentosSeleccionarFilaBandeja; intento++)
        {
            if (await boton.CountAsync() > 0)
                await boton.ClickAsync(new LocatorClickOptions { Timeout = 15_000 });

            try
            {
                await cabeceraDetalle.WaitForAsync(
                    new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 5_000 });
                return;
            }
            catch (TimeoutException)
            {
                // El clic no llegó al circuito: se reintenta.
            }
        }

        throw new TimeoutException(
            $"La conversación no se abrió tras {IntentosSeleccionarFilaBandeja} clics en la tabla: nunca apareció " +
            "la cabecera del detalle (\".bandeja-centro-titulo-fila\"), así que ningún clic llegó al circuito " +
            "(componente aún no interactivo tras el prerenderizado, o controlador @onclick invalidado por un " +
            "re-render simultáneo).");
    }

    /// <summary>
    /// <c>bandeja-fila-activa</c> no es prefijo ni sufijo de ninguna otra clase
    /// de la fila (<c>bandeja-fila</c>, <c>bandeja-fila-esperando</c>), así que
    /// buscarla como subcadena del atributo no puede dar un falso positivo.
    /// </summary>
    private static async Task<bool> FilaBandejaActivaAsync(ILocator fila) =>
        (await fila.GetAttributeAsync("class"))?.Contains("bandeja-fila-activa") == true;

    private static async Task<bool> EsperarFilaBandejaActivaAsync(ILocator fila, TimeSpan limite)
    {
        var vencimiento = DateTime.UtcNow + limite;
        while (DateTime.UtcNow < vencimiento)
        {
            if (await FilaBandejaActivaAsync(fila))
                return true;

            await Task.Delay(100);
        }

        return false;
    }

    public static async Task IniciarSesionAsync(IPage page, string baseUrl, string email, string password)
    {
        // Cada recorrido empieza con la vista de fábrica en todos los listados, la dejara como la dejara
        // el anterior que entró con esta cuenta (ver WebAppFixture.OlvidarVistasRecordadasAsync).
        // Sin fixture para esa URL no hay limpieza, y sin limpieza el recorrido hereda la vista del anterior:
        // se falla aquí, en voz alta, en vez de dejar de aislar en silencio (p. ej. una URL con barra final).
        var fixture = WebAppFixture.DeLaUrl(baseUrl)
            ?? throw new InvalidOperationException(
                $"Ninguna fixture sirve la URL base «{baseUrl}»: no se puede olvidar la vista recordada de la cuenta antes de entrar.");
        await fixture.OlvidarVistasRecordadasAsync(email);

        // La traza de un test fallido no graba el formulario de acceso ni lo que se teclea en él (ver TrazaAlFallar):
        // todo lo que toca el formulario va dentro del delegado (lo comprueba GrabacionDeTrazaTests en CaeManager.Web.Tests).
        await TrazaAlFallar.IniciarSesionSinGrabarAsync(page.Context, async () =>
        {
            await page.GotoAsync($"{baseUrl}/cuenta/iniciar-sesion");
            await page.FillAsync("#email", email);
            await page.FillAsync("#password", password);
            await page.ClickAsync("button[type=\"submit\"]");

            // El formulario intermedio de 2FA es HTML estático. Cuando ya ha llegado basta esperar al
            // campo antes de pedir el código. Si el destino aún no se conoce, se conserva la espera
            // completa y se vuelve a consultar la URL tras la redirección.
            const string segundoFactor = "/cuenta/verificar-2fa";
            if (!page.Url.Contains(segundoFactor))
                await EsperarCargaAsync(page, LoadState.NetworkIdle);

            // Solo el Administrador inicial tiene 2FA activo hoy (P1-13 de
            // Project-Hydra-Negocio/MATURITY_REVIEW.md) — el resto de cuentas de prueba
            // pasan de largo por esta rama y siguen directas al dashboard.
            if (page.Url.Contains(segundoFactor))
            {
                await page.Locator("#codigo").WaitForAsync();
                await page.FillAsync("#codigo", await SiguienteCodigoTotpAsync(baseUrl, email));
                await page.ClickAsync("button[type=\"submit\"]");
            }

            await page.Locator(".nav-principal").WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        });
    }

    /// <summary>
    /// Último paso TOTP (30 s) que cada cuenta usó en este proceso de test, por servidor: cada
    /// WebAppFixture tiene su propia base de datos, y con ella su propio registro de pasos aceptados.
    /// </summary>
    private static readonly Dictionary<string, long> UltimoPasoTotpPorCuenta = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Código TOTP del segundo paso de <paramref name="email"/> en <paramref name="baseUrl"/> que el
    /// servidor todavía no aceptó: un código aceptado no vuelve a valer (ASVS V2.8.4,
    /// ProveedorTotpDeUnSoloUso), y varios recorridos entran con la misma cuenta dentro del mismo paso de
    /// 30 s. Toma el primer paso posterior al último usado con esa cuenta, como mucho uno por delante del
    /// actual (el servidor tolera dos), y si no cabe espera a que el reloj avance.
    /// </summary>
    public static async Task<string> SiguienteCodigoTotpAsync(
        string baseUrl, string email, string claveBase32 = ClaveTotpAdministrador)
    {
        var cuenta = $"{baseUrl}|{email}";
        while (true)
        {
            TimeSpan espera;
            lock (UltimoPasoTotpPorCuenta)
            {
                var ahora = DateTimeOffset.UtcNow;
                var pasoActual = ahora.ToUnixTimeSeconds() / 30;
                var paso = UltimoPasoTotpPorCuenta.TryGetValue(cuenta, out var ultimo)
                    ? Math.Max(pasoActual, ultimo + 1)
                    : pasoActual;
                if (paso <= pasoActual + 1)
                {
                    UltimoPasoTotpPorCuenta[cuenta] = paso;
                    return GenerarCodigoTotp(claveBase32, DateTimeOffset.FromUnixTimeSeconds(paso * 30));
                }

                espera = DateTimeOffset.FromUnixTimeSeconds((paso - 1) * 30) - ahora + TimeSpan.FromMilliseconds(200);
            }

            await Task.Delay(espera);
        }
    }

    /// <summary>
    /// TOTP de 6 dígitos (RFC 6238, HMAC-SHA1, paso de 30s) — el mismo
    /// algoritmo que <c>UserManager.VerifyTwoFactorTokenAsync</c> valida del
    /// lado servidor vía <c>ProveedorTotpDeUnSoloUso</c>. Sin paquete
    /// nuevo: es la única forma de que este proyecto de test calcule el
    /// código del Administrador inicial (ver ClaveTotpAdministrador) sin
    /// acceso a base de datos ni a Infrastructure.
    /// </summary>
    public static string GenerarCodigoTotp(string claveBase32, DateTimeOffset? momento = null)
    {
        var clave = DescodificarBase32(claveBase32);
        var contador = (long)(momento ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;

        var contadorBytes = BitConverter.GetBytes(contador);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(contadorBytes);

        using var hmac = new HMACSHA1(clave);
        var hash = hmac.ComputeHash(contadorBytes);

        var desplazamiento = hash[^1] & 0x0F;
        var codigoBinario =
            ((hash[desplazamiento] & 0x7F) << 24) |
            ((hash[desplazamiento + 1] & 0xFF) << 16) |
            ((hash[desplazamiento + 2] & 0xFF) << 8) |
            (hash[desplazamiento + 3] & 0xFF);

        return (codigoBinario % 1_000_000).ToString("D6");
    }

    private static byte[] DescodificarBase32(string base32)
    {
        const string alfabeto = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bitsEnBuffer = 0;

        foreach (var caracter in base32.TrimEnd('=').ToUpperInvariant())
        {
            buffer = (buffer << 5) | alfabeto.IndexOf(caracter);
            bitsEnBuffer += 5;
            if (bitsEnBuffer < 8) continue;

            bitsEnBuffer -= 8;
            bytes.Add((byte)((buffer >> bitsEnBuffer) & 0xFF));
        }

        return bytes.ToArray();
    }

    /// <summary>
    /// page.GotoAsync hace una navegación real de navegador (no un
    /// enrutado del lado cliente de Blazor) — cada llamada tira abajo el
    /// circuit de SignalR y lo reconecta desde cero. Si se interactúa
    /// (clic, fill…) justo después de GotoAsync sin esperar a que el
    /// circuit reconecte, el elemento ya está en el DOM (prerenderizado)
    /// pero su @onclick todavía no está cableado del lado servidor, así
    /// que el clic no hace nada — un timeout posterior en la siguiente
    /// espera, no un error inmediato. Esperar a "networkidle" (sin
    /// conexiones activas ~500ms, lo que cubre el handshake del
    /// WebSocket) es el mismo patrón ya usado con éxito en las
    /// verificaciones manuales previas de este proyecto.
    /// </summary>
    public static async Task NavegarYEsperarAsync(IPage page, string url)
    {
        await page.GotoAsync(url);
        await EsperarCargaAsync(page, LoadState.NetworkIdle);
    }

    /// <summary>
    /// En el listado de /delegaciones el detalle de cada Asignación de operación nace contraído: antes de buscar su
    /// tarjeta (<c>.delegaciones-tarjeta</c>) hay que desplegar la fila, como haría la persona. Si ya está desplegada
    /// no la pliega. La fila se reconoce por el nombre de la contraparte y, cuando hay dos con el mismo nombre
    /// (la comercial y la de Soporte TALVEG), por la celda de tipo «Soporte».
    /// </summary>
    public static async Task AbrirDetalleDeDelegacionAsync(IPage page, string nombre, bool soporte = false)
    {
        var celdaSoporte = page.GetByRole(AriaRole.Cell, new PageGetByRoleOptions { Name = "Soporte", Exact = true });
        var botonNombre = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = nombre });
        var fila = page.Locator("tr.delegaciones-fila").Filter(new LocatorFilterOptions { Has = botonNombre });
        fila = soporte
            ? fila.Filter(new LocatorFilterOptions { Has = celdaSoporte })
            : fila.Filter(new LocatorFilterOptions { HasNot = celdaSoporte });
        var abrir = fila.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = nombre });
        await abrir.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        if (await abrir.GetAttributeAsync("aria-expanded") != "true")
        {
            await abrir.ClickAsync();
        }
    }
    /// <summary>
    /// /centros nace sin agrupar (lista 1:1 con la maqueta; «Por Cliente» se elige en el desplegable
    /// «Agrupar» y los títulos de grupo no se contraen). Un recorrido que necesita una fila cualquiera
    /// asegura aquí el estado sin agrupar aunque la vista recordada o la URL traigan «Por Cliente»:
    /// elige «Sin agrupar» y espera a que la pastilla diga «Agrupar» y no quede ningún título de grupo.
    /// </summary>
    public static async Task MostrarCentrosSinAgruparAsync(IPage page)
    {
        await ElegirAgrupacionAsync(page, "Sin agrupar", new Regex("^Agrupar: no$"));
        await Assertions.Expect(page.Locator(".cabecera-grupo-centros")).ToHaveCountAsync(0);
    }

    /// <summary>
    /// El desplegable «Agrupar» de un listado: una pastilla de filtro cuya letra de KeyTips (la A) se deduce de su
    /// nombre en el navegador, no se declara en <c>data-keytip</c>; se localiza por el nombre que declara en
    /// <c>data-keytip-nombre</c>.
    /// </summary>
    public static ILocator DesplegableAgrupar(IPage page) => page.Locator(".barra-filtros-pastillas [data-keytip-nombre='Agrupar']");

    /// <summary>
    /// La celda cuyo texto es exactamente <paramref name="texto"/>. En las filas que pasan a tarjeta el nombre
    /// accesible lleva delante la etiqueta de la columna, así que buscar por nombre exacto depende del ancho.
    /// </summary>
    public static ILocator CeldaConTexto(IPage page, string texto) =>
        page.GetByRole(AriaRole.Cell).Filter(new() { HasTextRegex = new Regex($@"^\s*{Regex.Escape(texto)}\s*$") });

    /// <summary>Requerimientos abre en «Por gestionar»; lo que espera al Cliente o está al día se ve en «Todos».</summary>
    public static Task VerTodosLosRequerimientosAsync(IPage page) =>
        page.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^Todos") }).ClickAsync();

    /// <summary>
    /// Elige una opción del desplegable «Agrupar» por su texto («Sin agrupar», «Por Cliente») y espera a que
    /// su pastilla diga el rótulo esperado.
    ///
    /// El desplegable es un <c>MenuAcciones</c> y llega con el prerender antes que el circuito: lo abre y
    /// pulsa la opción <see cref="PulsarAccionDeMenuAsync"/>, que solo pulsa el disparador si el menú está
    /// cerrado, confirma <c>aria-expanded</c> antes de tocar la opción y da la acción por hecha cuando el
    /// panel se cierra.
    /// </summary>
    public static async Task ElegirAgrupacionAsync(IPage page, string opcion, Regex rotuloEsperado)
    {
        var agrupar = DesplegableAgrupar(page);
        await PulsarAccionDeMenuAsync(agrupar, opcion);
        await Assertions.Expect(agrupar).ToHaveTextAsync(rotuloEsperado, new LocatorAssertionsToHaveTextOptions { Timeout = 15_000 });
    }

    /// <summary>
    /// Resuelve el campo "Empresa" del drawer de alta de Trabajador
    /// (Trabajadores.razor), que renderiza de dos formas mutuamente
    /// excluyentes según el estado del tenant en ese instante: un
    /// combobox real cuando hay más de una Empresa, o un CampoInfo de
    /// solo lectura cuando DDL-076 (perfil Cliente Directo + una única
    /// Empresa) resuelve "en silencio" — ver _resolverEmpresaEnSilencio
    /// en Trabajadores.razor.cs. Cuál de los dos aparece depende del
    /// número de Empresas ya creadas por OTROS tests que comparten el
    /// mismo tenant en "AppCollection", así que no es fijo por test.
    ///
    /// Comprobar comboEmpresa.CountAsync() inmediatamente después de abrir
    /// el drawer es una carrera real (visto en CI): Blazor todavía no ha
    /// terminado de decidir/renderizar cuál de las dos ramas le toca, así
    /// que un CountAsync() prematuro puede leer "0" aunque el combobox
    /// esté a punto de aparecer, y el resto del test acaba esperando el
    /// campo equivocado. Se espera primero a que cualquiera de los dos
    /// esté realmente visible, y solo entonces se decide la rama.
    /// </summary>
    public static async Task SeleccionarEmpresaEnDrawerTrabajadorAsync(ILocator drawer, string razonSocialEmpresa)
    {
        var comboEmpresa = drawer.GetByRole(AriaRole.Combobox, new LocatorGetByRoleOptions { Name = "Empresa" });
        var infoEmpresa = drawer.Locator(".campo-info-valor", new LocatorLocatorOptions { HasText = razonSocialEmpresa });

        await comboEmpresa.Or(infoEmpresa).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        if (await comboEmpresa.CountAsync() > 0)
        {
            await comboEmpresa.SelectOptionAsync(new SelectOptionValue { Label = razonSocialEmpresa });
        }
        else
        {
            await infoEmpresa.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        }
    }

    /// <summary>
    /// Genera un PDF de una página válido con PDFsharp — la misma librería
    /// que usa ConversorArchivosPdf en producción para combinar/leer los
    /// archivos subidos — para que el flujo de subida real (import vía
    /// PdfReader.Open) tenga un archivo que de verdad pueda parsear, en vez
    /// de unos bytes con cabecera "%PDF" pero sin estructura real. Página en
    /// blanco a propósito, sin texto: dibujar texto requiere un
    /// IFontResolver (ver EmbeddedFontResolver de CaeManager.Web, registrado
    /// en su propio Program.cs) que este proceso de test, al no arrancar esa
    /// app in-process, nunca tiene configurado — una página vacía sigue
    /// siendo un PDF perfectamente válido y parseable, y es lo único que
    /// hace falta para probar el flujo de subida.
    /// </summary>
    public static string GenerarPdfDePruebaEnDisco(string nombreArchivo = "documento-prueba.pdf")
    {
        using var documento = new PdfDocument();
        documento.AddPage();

        var ruta = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}-{nombreArchivo}");
        documento.Save(ruta);
        return ruta;
    }

    public static async Task ConfirmarLecturaDelOriginalAsync(IPage pagina)
    {
        var visor = pagina.Locator(".vdv");
        var confirmar = visor.GetByRole(AriaRole.Button, new() { Name = "Confirmo que he visto el documento completo", Exact = true });
        await Assertions.Expect(confirmar).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Assertions.Expect(visor.Locator("iframe")).ToBeVisibleAsync();
        await Assertions.Expect(visor.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await confirmar.ClickAsync();
        await Assertions.Expect(visor.GetByRole(AriaRole.Status)).ToHaveTextAsync("Has confirmado que has visto el documento completo.");
    }

    public static async Task CompletarActividadYPrevencionAsync(IPage page)
    {
        await ElegirOpcionEnSelectorAvanzadoAsync(page, page.Locator("[data-pieza=alta-empresa-actividad] [role=combobox]"), "43.21");
        await ElegirOpcionEnSelectorAvanzadoAsync(page, page.Locator("[data-pieza=alta-empresa-spa] [role=combobox]"), "No tiene SPA");
    }

    /// <summary>Mismo algoritmo que DatosPruebaSeeder.GenerarCifValido (ver ese archivo) — CIF sintético válido, letra 'B'.</summary>
    public static string GenerarCifValido(int numero)
    {
        var digitos = numero.ToString("D7");
        var sumaPares = 0;
        var sumaImpares = 0;
        for (var i = 0; i < digitos.Length; i++)
        {
            var num = digitos[i] - '0';
            if (i % 2 == 1)
            {
                sumaPares += num;
            }
            else
            {
                var multiplicado = num * 2;
                sumaImpares += multiplicado > 9 ? multiplicado - 9 : multiplicado;
            }
        }

        var residuo = (sumaPares + sumaImpares) % 10;
        var digitoControl = residuo == 0 ? 0 : 10 - residuo;
        return $"B{digitos}{digitoControl}";
    }

    /// <summary>Mismo algoritmo que DatosPruebaSeeder.GenerarDniValido — DNI sintético con dígito de control válido.</summary>
    public static string GenerarDniValido(int numero)
    {
        const string letrasControl = "TRWAGMYFPDXBNJZSQVHLCKE";
        return $"{numero:D8}{letrasControl[numero % 23]}";
    }

    /// <summary>
    /// Vuelve inválido un CIF generado por <see cref="GenerarCifValido"/> sin
    /// tocar su formato (letra + 7 dígitos + dígito de control) — solo
    /// cambia el dígito de control por uno distinto, así que
    /// ValidadorIdentificacion.Analizar lo sigue reconociendo como
    /// TipoIdentificacion.NifEmpresa pero con EsValido=false. Para los tests
    /// de importación que deliberadamente prueban la fila "CIF no válido".
    /// </summary>
    public static string InvalidarCif(string cifValido)
    {
        var ultimoDigito = cifValido[^1];
        var sustituto = ultimoDigito == '0' ? '1' : '0';
        return cifValido[..^1] + sustituto;
    }

    /// <summary>
    /// Guarda un libro ClosedXML ya construido por el test en un archivo
    /// temporal — mismo patrón que GenerarPdfDePruebaEnDisco (SetInputFilesAsync
    /// necesita una ruta real en disco). ClosedXML es la misma librería que
    /// ya usan ClosedXmlPlantillaClientesService/ClosedXmlPlantillaCombinadaService/
    /// ClosedXmlPlantillaDocumentosService/ClosedXmlImportacionParser en
    /// producción para generar y leer estos mismos formatos — cada test
    /// construye el libro con las columnas exactas que ese parser espera
    /// (documentadas en cada uno de esos archivos), no una plantilla
    /// genérica de conveniencia.
    /// </summary>
    public static string GuardarLibroDePruebaEnDisco(XLWorkbook libro, string nombreArchivo)
    {
        var ruta = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}-{nombreArchivo}");
        libro.SaveAs(ruta);
        return ruta;
    }

    private const int IntentosSubirArchivoImportacion = 2;

    /// <summary>
    /// Sube el archivo al &lt;InputFile&gt; del asistente de importación
    /// (Importacion.razor, paso 2) y espera una <b>señal del servidor</b> de que
    /// el análisis arrancó, repitiendo la subida si no llega.
    ///
    /// <para><b>Por qué no vale esperar a que se habilite el botón.</b> "Ver
    /// plan de importación" se pinta con <c>Deshabilitado="!TienePlan"</c>, y
    /// <c>TienePlan</c> solo se pone a true en la rama de éxito de
    /// <c>ManejarArchivoSeleccionadoAsync</c>. En todas las demás ramas
    /// —excepción al leer el libro, archivo por encima del tamaño máximo, o un
    /// evento <c>change</c> que nunca llega al circuito— el botón se queda
    /// deshabilitado <b>para siempre</b>. Un <c>ToBeEnabledAsync</c> con timeout
    /// fijo no distingue "el análisis va lento" de "el análisis no va a terminar
    /// nunca"; como la mayoría de los estados alcanzables son permanentes,
    /// subir el timeout no arregla nada: tarda más en dar el mismo error ciego.
    /// </para>
    ///
    /// <para><b>Medido en CI</b> (cola de merge, run 34373414188, job
    /// 102540034790, sobre f6572fb4 — el mismo contenido pasó en la rama y dos
    /// veces en local). <c>ImportarClientesTests</c> falló con "Locator expected
    /// to be enabled … unexpected value disabled" tras 15 s, y
    /// "34 × locator resolved to &lt;button disabled&gt;". El sink de fichero de
    /// Serilog del propio job (artefacto <c>logs-caemanager-web-e2e</c>) sitúa
    /// ese circuito así: en <c>16:00:12.379</c> se pide
    /// <c>/js/zona-soltar-archivo.js</c> —o sea, el paso 2 SÍ renderizó y
    /// <c>ZonaSoltarArchivo.OnAfterRenderAsync</c> corrió— y desde ahí el
    /// circuito no vuelve a registrar <b>nada</b> hasta cerrarse en
    /// <c>16:00:27.391</c> ("/_blazor responded 101 in 15637 ms"). Quince
    /// segundos de silencio absoluto.</para>
    ///
    /// <para>Eso descarta por medición —no por argumento— la hipótesis por
    /// defecto de que "15 s no bastan con la máquina cargada":
    /// <c>LoggingBehavior</c> registra a Warning todo request que pase de
    /// <c>UmbralLentitudMs = 1000</c>, lecturas incluidas, y ese nivel sí sale
    /// en este fichero (lo demuestra el "CrearClienteCommand falló con
    /// Autorizacion.SoloLectura" del mismo log). En las 39 pruebas del run
    /// entero <b>no hay una sola línea de request lento</b>. Y los dos tests
    /// hermanos con esta misma forma corrieron segundos antes en la misma
    /// máquina: de renderizar la zona de soltar a tener la importación ya
    /// ejecutada tardaron 331 ms (combinada) y 1,30 s (documentos). El análisis
    /// no fue lento: no llegó a ocurrir.</para>
    ///
    /// <para><b>El arreglo</b> es el que ya usa
    /// <see cref="SeleccionarPestanaAsync"/> para el clic que se pierde en
    /// silencio: esperar una <b>señal</b> de que el evento llegó al servidor, y
    /// repetirlo si no llegó. La señal es que aparezca cualquiera de los tres
    /// observables del estado del servidor en el paso 2 —la barra de
    /// <c>ProgresoConMensajes</c> (<c>_analizando</c>), la alerta de error
    /// (<c>_mensajeError</c>) o el botón ya habilitado (<c>TienePlan</c>)—.
    /// Reintentar es seguro: <c>ManejarArchivoSeleccionadoAsync</c> es
    /// idempotente, empieza poniendo el plan a null y vuelve a analizar.</para>
    ///
    /// <para><b>Cómo reproducir el fallo a voluntad</b> (no se manifiesta en una
    /// máquina de desarrollo, igual que el de
    /// <see cref="SeleccionarPestanaAsync"/>): sustituir el
    /// &lt;input type=file&gt; por un clon justo antes de subir, con
    /// <c>page.EvalOnSelectorAsync("input[type=file]", "e =&gt; e.replaceWith(e.cloneNode(true))")</c>.
    /// El clon está en el DOM y acepta <c>SetInputFilesAsync</c>, pero perdió el
    /// cableado de Blazor, así que el <c>change</c> no llega al circuito —
    /// exactamente el estado observado en CI.</para>
    /// </summary>
    public static async Task SubirArchivoDeImportacionAsync(IPage page, string rutaArchivo)
    {
        var entrada = page.Locator("input[type=\"file\"]");

        for (var intento = 1; intento <= IntentosSubirArchivoImportacion; intento++)
        {
            await entrada.SetInputFilesAsync(rutaArchivo);

            // 5 s es enormísimo para que el servidor acuse recibo del change:
            // los dos tests hermanos hacen el ciclo entero (análisis, plan,
            // confirmación e importación escrita) en 331 ms y 1,30 s. Mismo
            // criterio y mismo número que SeleccionarPestanaAsync.
            if (await EsperarAcuseDeReciboDelAnalisisAsync(page, TimeSpan.FromSeconds(5)))
                return;
        }

        throw new TimeoutException(
            $"El análisis de la importación nunca arrancó tras {IntentosSubirArchivoImportacion} intentos de subir " +
            $"\"{Path.GetFileName(rutaArchivo)}\": ni barra de progreso (_analizando), ni alerta de error " +
            "(_mensajeError), ni plan (TienePlan). El evento 'change' del <InputFile> no llegó al circuito de " +
            $"Blazor. URL en ese momento: {page.Url}{await DescribirToastsAsync(page)}");
    }

    /// <summary>
    /// Espera al <b>desenlace</b> del análisis y lo nombra al fallar. Sustituye
    /// a un <c>Expect(boton).ToBeEnabledAsync(…)</c> a secas: si el análisis
    /// terminó en error, el mensaje del test es el del error y no un timeout
    /// ciego; y si no terminó, dice si seguía en curso o si la página estaba
    /// inerte. Ver <see cref="SubirArchivoDeImportacionAsync"/> para la medición
    /// que motiva las dos esperas.
    /// </summary>
    public static async Task EsperarPlanDeImportacionAsync(IPage page, int timeoutMs = 15_000)
    {
        try
        {
            await page.WaitForFunctionAsync(
                $"() => {{ const e = ({GuionEstadoDelAnalisis})(); return e === 'plan' || e === 'error'; }}",
                null,
                new PageWaitForFunctionOptions { Timeout = timeoutMs });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            var estado = await LeerEstadoDelAnalisisAsync(page);
            throw new TimeoutException(
                $"El análisis de la importación no llegó a ningún desenlace en {timeoutMs} ms. Estado observado en " +
                $"la página: \"{estado}\" — \"analizando\" = sigue en curso de verdad (ahí sí faltaría tiempo); " +
                "\"inerte\" = ni progreso, ni error, ni plan, o sea que el 'change' se perdió y esperar más no " +
                $"habría servido de nada. URL: {page.Url}{await DescribirToastsAsync(page)}");
        }

        var mensajeError = await LeerAlertaDeFormularioAsync(page);
        if (mensajeError is not null)
            throw new InvalidOperationException(
                $"El análisis de la importación terminó en error, no en plan: \"{mensajeError}\" " +
                "(Importacion.razor, _mensajeError). Esto NO es un timeout: el servidor respondió.");
    }

    /// <summary>
    /// Los tres observables del estado del servidor durante el paso 2 de
    /// Importacion.razor, leídos del DOM en una sola pasada. Guion compartido
    /// por la espera y por el diagnóstico, para que ambos midan exactamente lo
    /// mismo.
    /// </summary>
    private const string GuionEstadoDelAnalisis = """
        () => {
            const boton = [...document.querySelectorAll('button')]
                .find(b => b.textContent.includes('Ver plan de importación'));
            return boton && !boton.disabled ? 'plan'
                : document.querySelector('.alerta-formulario') ? 'error'
                : document.querySelector('.progreso-carga') ? 'analizando'
                : null;
        }
        """;

    private static async Task<bool> EsperarAcuseDeReciboDelAnalisisAsync(IPage page, TimeSpan limite)
    {
        var vencimiento = DateTime.UtcNow + limite;
        while (DateTime.UtcNow < vencimiento)
        {
            if (await page.EvaluateAsync<string?>(GuionEstadoDelAnalisis) is not null)
                return true;

            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>
    /// Lee el estado para el mensaje de error. Va en su propio try porque un
    /// diagnóstico no puede tapar el fallo que describe: si la página ya no
    /// responde, lo que hay que ver sigue siendo el timeout, no la excepción
    /// de haber intentado explicarlo.
    /// </summary>
    private static async Task<string> LeerEstadoDelAnalisisAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string?>(GuionEstadoDelAnalisis) ?? "inerte";
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return "no se pudo leer (la página ya no responde)";
        }
    }

    private static async Task<string?> LeerAlertaDeFormularioAsync(IPage page)
    {
        var alerta = page.Locator(".alerta-formulario");
        return await alerta.CountAsync() > 0 ? (await alerta.First.InnerTextAsync()).Trim() : null;
    }

    /// <summary>
    /// El archivo por encima del tamaño máximo no pinta .alerta-formulario:
    /// avisa por toast y sale sin tocar _analizando
    /// (ManejarArchivoSeleccionadoAsync), así que sin esto ese caso sería
    /// indistinguible de un 'change' perdido.
    /// </summary>
    private static async Task<string> DescribirToastsAsync(IPage page)
    {
        try
        {
            var toasts = await page.Locator(".toast").AllInnerTextsAsync();
            return toasts.Count == 0 ? string.Empty : $" Toasts visibles: {string.Join(" | ", toasts).Trim()}.";
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Lee el número mostrado por una TarjetaMetrica de las pantallas de
    /// importación ("Clientes nuevos", "Documentos creados"…) — cada
    /// etiqueta es única dentro de la pantalla, así que HasText sobre
    /// ".tarjeta-metrica" no ambigua entre tarjetas.
    /// </summary>
    public static async Task<string> LeerMetricaAsync(IPage page, string etiqueta)
    {
        var tarjeta = page.Locator(".tarjeta-metrica", new PageLocatorOptions { HasText = etiqueta });
        return (await tarjeta.Locator(".tarjeta-metrica-valor").InnerTextAsync()).Trim();
    }

    /// <summary>
    /// Sondea App_Data/logs (sink de fichero de Serilog de la app real que
    /// arrancó WebAppFixture — ver el comentario largo de esa clase) hasta
    /// encontrar una línea que contenga <paramref name="textoBuscado"/>, o
    /// agota el presupuesto. Existe para probar por sensibilidad que un
    /// <c>catch</c> registra de verdad la excepción y no solo cambia
    /// <c>_mensajeError</c> en la UI — ver Importacion_archivo_ilegible_deja_rastro
    /// en ImportacionTests. Se abre con FileShare.ReadWrite porque Serilog
    /// mantiene el fichero abierto para escritura mientras la app real sigue
    /// corriendo.
    /// </summary>
    public static async Task<string> EsperarLineaEnLogDeLaAppAsync(string textoBuscado, TimeSpan presupuesto)
    {
        var limite = DateTime.UtcNow + presupuesto;
        Exception? ultimoErrorDeLectura = null;

        while (DateTime.UtcNow < limite)
        {
            try
            {
                var directorioLogs = DirectorioLogsCaeManagerWeb();
                if (Directory.Exists(directorioLogs))
                {
                    foreach (var ruta in Directory.GetFiles(directorioLogs, "log-*.txt")
                                 .OrderByDescending(File.GetLastWriteTimeUtc))
                    {
                        using var flujo = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var lector = new StreamReader(flujo);
                        var contenido = await lector.ReadToEndAsync();
                        var linea = contenido
                            .Split('\n')
                            .LastOrDefault(l => l.Contains(textoBuscado, StringComparison.Ordinal));
                        if (linea is not null)
                            return linea.Trim();
                    }
                }
            }
            catch (IOException ex)
            {
                // El sink puede tener el fichero bloqueado un instante mientras rota o escribe — se reintenta.
                ultimoErrorDeLectura = ex;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException(
            $"No apareció ninguna línea con \"{textoBuscado}\" en App_Data/logs tras {presupuesto.TotalSeconds:F0}s."
            + (ultimoErrorDeLectura is null ? string.Empty : $" Último error de lectura: {ultimoErrorDeLectura.Message}"));
    }

    /// <summary>
    /// Mismo criterio de resolución de ruta que
    /// WebAppFixture.LocalizarCaeManagerWebDll (duplicado en vez de
    /// referenciado: es privado allí y este helper vive del lado del test,
    /// no de la fixture) — sube desde el binario de este proyecto de test
    /// hasta la raíz del repo (marcada por CaeManager.slnx) y baja al
    /// content root real de CaeManager.Web.
    /// </summary>
    private static string DirectorioLogsCaeManagerWeb()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        if (directorio is null)
            throw new InvalidOperationException($"No se encontró la raíz del repo (CaeManager.slnx) subiendo desde {AppContext.BaseDirectory}.");

#if DEBUG
        const string configuracion = "Debug";
#else
        const string configuracion = "Release";
#endif

        return Path.Combine(directorio.FullName, "src", "CaeManager.Web", "bin", configuracion, "net10.0", "App_Data", "logs");
    }

    /// <summary>
    /// Espera un estado de carga del marco principal. Toda la suite pasa por aquí y nadie llama directamente a
    /// <c>page.WaitForLoadStateAsync</c> (lo vigila <c>EsperasDeCargaPorElAyudanteTests</c>).
    ///
    /// <para><b>Por qué.</b> El cliente .NET de Playwright (<c>Frame.WaitForLoadStateAsync</c>, 1.63) mira su lista de
    /// estados y después se suscribe al evento, y los mensajes del navegador los despacha otro hilo. Si el estado llega
    /// entre esos dos pasos, el evento ya ha pasado y la llamada espera hasta agotar el plazo con la página entera
    /// cargada; una llamada posterior lo encontraría en la lista al instante. Es lo que daba #1713: 90 s en
    /// <c>DOMContentLoaded</c> con <c>readyState</c> en <c>complete</c>, ningún recurso pendiente y Blazor conectado desde
    /// el segundo 3. No es lentitud, así que ningún plazo lo arregla. La ventana es mucho más ancha en las primeras
    /// llamadas del proceso, con la suscripción aún sin compilar: por eso caía en el primer test de un bloque.</para>
    ///
    /// <para><b>Cómo.</b> Dos llamadas seguidas, ninguna de ellas un reintento: la primera vuelve con la suscripción ya
    /// puesta (el método no cede el hilo antes de suscribirse) y la segunda mira la lista cuando esa suscripción ya
    /// existe. Si el estado llegó antes de suscribirse, la segunda lo ve; si no, la primera recibe el evento. El plazo es
    /// el mismo de siempre. La llamada que pierde se queda esperando hasta su plazo sin efecto alguno, y su excepción se
    /// da por observada.</para>
    /// </summary>
    public static async Task EsperarCargaAsync(IPage page, LoadState estado)
    {
        var suscrita = page.WaitForLoadStateAsync(estado);
        var comprobada = page.WaitForLoadStateAsync(estado);

        var primera = await Task.WhenAny(suscrita, comprobada);
        var perdedora = primera == suscrita ? comprobada : suscrita;
        _ = perdedora.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        await primera;
    }

    /// <summary>
    /// Espera a que la página esté en una URL que cumpla <paramref name="url"/> y haya terminado de cargar.
    /// Se usa en lugar de <c>WaitForURLAsync</c>, que mira la URL y se suscribe después (la misma ventana que
    /// <see cref="EsperarCargaAsync"/>): si la navegación llega entre los dos pasos, espera hasta agotar el plazo con
    /// el navegador ya en su destino. La aserción vuelve a mirar la URL, así que no depende de ver pasar el evento.
    /// </summary>
    public static async Task EsperarUrlAsync(IPage page, Regex url)
    {
        await Assertions.Expect(page).ToHaveURLAsync(url, new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        await EsperarCargaAsync(page, LoadState.Load);
    }

    /// <summary>
    /// Abre el menú de usuario de la cabecera (avatar) si está cerrado: «Cerrar sesión» y el idioma
    /// viven en su panel, que cerrado es <c>visibility: hidden</c> y no admite clics. Lo abre
    /// <c>wwwroot/js/cabecera.js</c>, un script al final del <c>&lt;body&gt;</c>: se espera a
    /// DOMContentLoaded para no pulsar antes de que el listener exista (misma ventana que
    /// documenta <c>CambiarIdiomaAsync</c> de IdiomaPorCuentaTests).
    /// </summary>
    public static async Task AbrirMenuDeUsuarioAsync(IPage page)
    {
        await EsperarCargaAsync(page, LoadState.DOMContentLoaded);
        var boton = page.Locator("#menu-cuenta-boton");
        if (await boton.GetAttributeAsync("aria-expanded") == "true") return;

        await boton.ClickAsync();
        await Assertions.Expect(page.Locator("#menu-cuenta-panel.abierto")).ToBeVisibleAsync();
    }

    /// <summary>
    /// Pulsa la primaria de un formulario en Drawer. Si el botón no llega a existir, el fallo trae el estado del DOM
    /// en ese instante en vez del escueto «waiting for locator».
    ///
    /// <para><b>Lo que destapó.</b> <c>EncargoAdministracionE2ETests</c> (alta de Administrador) y
    /// <c>VinculacionUsuarioClienteRelacionEmpresarialE2ETests</c> fallaron decenas de veces en la cola de fusión
    /// esperando 30 s el «Guardar» del drawer «Nuevo usuario». El volcado lo explicó: el pie decía «Cancelar Crear y
    /// enviar enlace». No era intermitente: lo daba todo grupo de fusión que llevaba la #1579 (renombra la primaria
    /// del alta, maqueta Flujos 14) mientras sus E2E seguían buscando «Guardar», y ningún grupo sin ella. Si un
    /// fallo de aquí trae un pie con otro rótulo, la causa es esa y no el circuito.</para>
    /// </summary>
    public static async Task PulsarGuardarDelDrawerAsync(IPage page, ILocator guardar)
    {
        try
        {
            await guardar.ClickAsync();
        }
        catch (TimeoutException excepcion)
        {
            var estado = await DescribirEstadoDelDrawerAsync(page);
            throw new TimeoutException(
                "No se pudo pulsar la primaria del drawer (no existe, está tapada o no se habilita). Estado del DOM en ese instante: " + estado,
                excepcion);
        }
    }

    private static async Task<string> DescribirEstadoDelDrawerAsync(IPage page)
    {
        try
        {
            // Sin tope, una página con el hilo principal bloqueado dejaría colgado el diagnóstico en vez de fallar.
            return await page.EvaluateAsync<string>(@"() => JSON.stringify({
                url: location.href,
                drawers: document.querySelectorAll('.drawer-panel').length,
                titulosDeDialogo: [...document.querySelectorAll('[role=dialog]')].map(d => (d.querySelector('h2, h1')?.textContent || d.getAttribute('aria-label') || '').trim()),
                pies: [...document.querySelectorAll('.drawer-pie')].map(p => p.innerText.replace(/\s+/g, ' ').trim()),
                dialogosNativosAbiertos: document.querySelectorAll('dialog[open]').length,
                avisoDeErrorDeBlazor: document.getElementById('blazor-error-ui') ? getComputedStyle(document.getElementById('blazor-error-ui')).display : 'ausente',
                // Las clases components-reconnect-* de los hijos del modal están siempre en el marcado (ReconnectModal.razor):
                // lo que dice si el circuito se está reconectando es el <dialog> abierto y la clase de su raíz.
                reconexion: (() => { const m = document.getElementById('components-reconnect-modal'); return m ? { abierto: m.open, clase: m.className } : 'ausente'; })(),
                aviso: (document.querySelector('.drawer-aviso')?.innerText || '').trim().slice(0, 200),
                texto: document.body.innerText.replace(/\s+/g, ' ').trim().slice(0, 400)
            })").WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception excepcion) when (excepcion is PlaywrightException or TimeoutException)
        {
            return "no se pudo leer el DOM (" + excepcion.GetType().Name + ")";
        }
    }
}
