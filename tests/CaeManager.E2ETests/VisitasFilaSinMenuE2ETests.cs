using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>
/// Patrón de listados sin menú «⋯» (decisión 2026-10-08), en Visitas. La lista es un QuickGrid,
/// que no ofrece clic de fila: la fila lleva «fila-pulsable» y es <c>atajos-lista.js</c> quien,
/// ante un clic en cualquier punto que no sea un control, pulsa el botón de la vista rápida de la
/// fila (sus fechas). Esa mitad no existe para bUnit: solo se prueba aquí, en un navegador real,
/// junto con que los controles de dentro (recuento de trabajadores con su ventana de contexto,
/// icono 360) no abren la vista rápida. El resto lo prueba <c>VisitasGen2Tests</c> (bUnit).
/// </summary>
[Collection("AppCollectionListados")]
public partial class VisitasFilaSinMenuE2ETests(WebAppFixtureListados fixture)
{
    private static readonly Regex PaginaVisita = new(@"/visitas/[0-9a-f-]{36}$");

    private static ILocator PanelVisita(IPage page) =>
        page.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Detalle de la visita", Exact = true });

    private static ILocator FormularioEdicion(IPage page) =>
        page.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Editar visita", Exact = true });

    /// <summary>
    /// Abre /visitas y da de alta una Visita propia del test, por la interfaz, en el primer Centro
    /// que ofrece el formulario y con el primer Trabajador asignado a ese Centro. La fecha, lejana y al azar,
    /// es lo que distingue su fila: ningún localizador depende de la siembra ni de las Visitas que
    /// dejen otros tests en ese Centro.
    /// </summary>
    private async Task<(IPage Page, ILocator Fila)> AbrirConUnaVisitaAsync(IBrowserContext contexto)
    {
        var page = await contexto.NewPageAsync();
        await page.SetViewportSizeAsync(1280, 800);
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Ayudas.EmailPrueba("gestorcae", 1), Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas");

        // Rango amplio (unos 270 años): con solo 3000 días, dos Visitas de prueba coincidían en fecha
        // en cuanto la base acumulaba unas decenas de ejecuciones, y la fila dejaba de ser única.
        var fecha = Ayudas.HoyDeNegocio().AddDays(400 + Random.Shared.Next(100_000));
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "+ Nueva visita", Exact = true }).ClickAsync();
        var alta = page.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "Nueva visita", Exact = true });
        await Expect(alta).ToBeVisibleAsync();
        await alta.GetByLabel("Centro", new LocatorGetByLabelOptions { Exact = true }).SelectOptionAsync(new SelectOptionValue { Index = 1 });
        // La opción se pinta «Nombre (Cliente — Empresa)»: el nombre del Centro es lo que se usa para acotar la lista.
        var textoOpcion = (await alta.GetByLabel("Centro", new LocatorGetByLabelOptions { Exact = true }).Locator("option:checked").InnerTextAsync()).Trim();
        var nombreCentro = textoOpcion.Contains(" (") ? textoOpcion[..textoOpcion.IndexOf(" (", StringComparison.Ordinal)] : textoOpcion;
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fecha de inicio", new LocatorGetByLabelOptions { Exact = true }), fecha);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fecha de fin", new LocatorGetByLabelOptions { Exact = true }), fecha);
        // CrearVisitaCommandValidator exige al menos un Trabajador que entre, y no vale cualquiera: solo
        // entran los de la Empresa del Centro o de sus Subcontratas (TrabajadoresAdmisiblesEnVisita). El
        // selector ofrece toda la cartera hasta que, ya elegido el Centro, llega la consulta de sus
        // asignados y marca «Solo mostrar relacionados». Marcar el primero antes de eso podía coger un
        // Trabajador de otra Empresa, que el servidor rechaza y deja el diálogo abierto (#2076).
        await Expect(alta.GetByRole(AriaRole.Checkbox, new LocatorGetByRoleOptions { Name = "Solo mostrar relacionados", Exact = true }))
            .ToBeCheckedAsync();
        await alta.Locator(".lista-seleccion-multiple input[type=checkbox]").First.CheckAsync();
        // «Guardar» solo vale cuando el servidor ha calculado la vista previa (el navegador lo ve habilitado antes de que llegue el repintado).
        await Ayudas.EsperarVistaPreviaDeVisitaCalculadaAsync(alta);
        await alta.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Guardar", Exact = true }).ClickAsync();
        await Expect(alta).ToBeHiddenAsync();

        // La lista nace ordenada por fecha de inicio y pagina de 20 en 20, y la fecha de esta Visita es lejana: detrás
        // de las Visitas activas de la siembra y de las que dejan otros tests, que cuántas son depende de la siembra
        // (el reparto de las fechas sembradas cambió con D-P11), puede quedar en la página 2. Acotar la lista al Centro
        // (la búsqueda ya mira su nombre) deja unas pocas filas, así que la fila de esta Visita sale siempre en la primera.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas?q={Uri.EscapeDataString(nombreCentro)}");

        // La fila se localiza por el nombre accesible de su botón de vista rápida (que acaba en la
        // fecha), no por «fila-pulsable»: si la marca faltara, lo que debe fallar es el clic en la
        // fila, no la preparación.
        // Las barras de la fecha van como \x2F: Playwright serializa la expresión entre barras y una
        // barra literal le corta el selector (InvalidSelectorError).
        var fechaEnPatron = fecha.ToString("dd/MM/yyyy").Replace("/", @"\x2F");
        var fila = page.Locator("tbody tr").Filter(new LocatorFilterOptions
        {
            Has = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions
            {
                NameRegex = new Regex("^Abrir la vista rápida de la visita a .*, " + fechaEnPatron + "$")
            })
        });
        await Expect(fila).ToHaveCountAsync(1);
        return (page, fila);
    }

    /// <summary>
    /// «j» hasta que la fila del test es la enfocada y tiene el foco real del DOM. Antes se espera a que
    /// la tabla termine de cargar (sin <c>aria-busy</c>) con la fila ya pintada; cada «j» se da por buena
    /// cuando el foco ha pasado a otra fila, y si una carga tardía la pierde se vuelve a pulsar.
    /// </summary>
    private static async Task EnfocarLaFilaConJAsync(IPage page, ILocator fila)
    {
        // La tabla pinta «aria-busy» desde un bool: con la carga terminada el atributo no existe (no vale
        // EsperarListaListaAsync, que exige aria-busy="false").
        await Expect(page.Locator("table.visitas-lista:not([aria-busy])")).ToHaveCountAsync(1);
        await Expect(fila).ToHaveCountAsync(1);
        for (var intento = 0; intento < 80; intento++)
        {
            if (await fila.EvaluateAsync<bool>("f => f.classList.contains('fila-enfocada')"))
            {
                await fila.FocusAsync();
                await Ayudas.EsperarFocoRealEnFilaAsync(fila);
                return;
            }

            var anterior = await page.EvaluateAsync<int>("() => [...document.querySelectorAll('tbody tr')].findIndex(f => f.classList.contains('fila-enfocada'))");
            await page.Keyboard.PressAsync("j");
            try
            {
                await page.WaitForFunctionAsync(
                    "anterior => { const filas = [...document.querySelectorAll('tbody tr')]; const indice = filas.findIndex(f => f.classList.contains('fila-enfocada')); return indice >= 0 && indice !== anterior && document.activeElement === filas[indice]; }",
                    anterior,
                    new PageWaitForFunctionOptions { Timeout = 5_000 });
            }
            catch (TimeoutException)
            {
                // La «j» se perdió (una recarga limpió la fila enfocada): se recalcula desde el DOM y se repite.
            }
        }

        await Expect(fila).ToHaveClassAsync(new Regex("fila-enfocada"));
        await Expect(fila).ToBeFocusedAsync(new LocatorAssertionsToBeFocusedOptions { Timeout = 15_000 });
        await Ayudas.EsperarFocoRealEnFilaAsync(fila);
    }

    [Fact]
    public async Task El_clic_en_la_fila_abre_la_vista_rapida_los_controles_no_y_el_lapiz_edita()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var (page, fila) = await AbrirConUnaVisitaAsync(contexto);
        var panel = PanelVisita(page);

        await Expect(page.Locator("tbody .menu-acciones-disparador")).ToHaveCountAsync(0);

        // El recuento de trabajadores es un control de dentro: enseña quién entra y NO abre la vista
        // rápida. Tampoco el título ni el pie de su ventana, que no son botones: quien pulsa ahí está
        // usando la ventana, no la fila.
        // La fila del test está entre las últimas de la lista (su fecha es lejana): se centra antes de
        // abrir la ventana, que se sostiene por :hover y :focus-within. Si su pie quedara fuera de la
        // vista, el desplazamiento del propio clic la sacaría de debajo del puntero y se cerraría.
        await fila.EvaluateAsync("f => f.scrollIntoView({ block: 'center' })");
        var ventana = fila.Locator(".ventana-contexto.visitas-recuento-trabajadores");
        await ventana.Locator(".ventana-contexto-disparador").ClickAsync();
        var lista = ventana.GetByRole(AriaRole.Group, new LocatorGetByRoleOptions { Name = "Trabajadores asignados", Exact = true });
        await Expect(lista).ToBeVisibleAsync();
        // Cuenta, en el propio navegador y sin viaje al servidor, las pulsaciones que recibe el
        // botón de vista rápida de una fila: es lo que hace el oyente cuando decide que el clic era
        // de la fila. El oyente es síncrono: al volver de cada clic, o lo pulsó o no.
        await page.EvaluateAsync(@"() => {
            window.__pulsacionesDelNombre = 0;
            document.addEventListener('click', e => {
                if (e.target.closest?.('.nombre-abre-vista-rapida')) window.__pulsacionesDelNombre++;
            }, true);
        }");

        // Los dos clics se despachan en vez de darse con el ratón: lo que aquí se mide es que el
        // oyente de la fila descarta lo que nace dentro de la ventana, no que la ventana siga a la
        // vista (se sostiene por :hover y :focus-within, y con el ratón real se cerraba entre un clic
        // y el siguiente una vez de cada dos, sin relación con el oyente).
        await lista.Locator(".ventana-contexto-titulo").DispatchEventAsync("click");
        await lista.Locator(".ventana-contexto-pie").DispatchEventAsync("click");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__pulsacionesDelNombre"));
        await Expect(panel).ToHaveCountAsync(0);

        // Un punto de la fila que no es ningún control: su margen interior (esquina superior izquierda). En la
        // lista de la maqueta la fila es una rejilla y la ventana de trabajadores, abierta, tapa la celda de
        // estado (Playwright lo detecta como «intercepts pointer events»), así que ya no se pulsa esa celda.
        // La ventana se sostiene por :hover y :focus-within: se suelta el foco y el puntero y se espera a que se
        // cierre, para que el cierre no ocurra entre el pulsar y el soltar del clic de la fila (y lo descarte).
        await page.EvaluateAsync("() => document.activeElement?.blur()");
        await page.Mouse.MoveAsync(1, 1);
        await Expect(lista).ToBeHiddenAsync();
        await fila.ClickAsync(new LocatorClickOptions { Position = new Position { X = 6, Y = 6 } });
        Assert.Equal(1, await page.EvaluateAsync<int>("() => window.__pulsacionesDelNombre"));
        await Expect(panel).ToBeVisibleAsync();
        await Expect(panel.Locator(".visitas-detalle-fechas")).ToHaveTextAsync(await fila.Locator("button.nombre-abre-vista-rapida").InnerTextAsync());

        // El lápiz de la cabecera del panel abre el formulario de edición de esa Visita.
        await panel.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Editar la visita", Exact = true }).ClickAsync();
        await Expect(FormularioEdicion(page)).ToBeVisibleAsync();
        await Expect(panel).ToHaveCountAsync(0);
        traza.Superada();
    }

    /// <summary>
    /// El icono 360 de la fila lleva a la página de la Visita sin abrir la vista rápida por el
    /// camino. Con el panel cerrado (excepción 12 de #1163): abierto, tapa la lista.
    /// </summary>
    [Fact]
    public async Task El_icono_360_de_la_fila_lleva_a_la_pagina_sin_abrir_la_vista_rapida()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var (page, fila) = await AbrirConUnaVisitaAsync(contexto);
        await Expect(PanelVisita(page)).ToHaveCountAsync(0);

        await fila.Locator("a.boton-360-pagina").ClickAsync();

        // Con la aserción de URL, no con WaitForURLAsync: aquel mira la URL y se suscribe después, y la navegación
        // mejorada (sin documento nuevo) que cae entre ambos no la ve: caducaba a los 30 s con la página ya cambiada
        // (mismo arreglo que ClientesFilaSinMenuE2ETests, #1525).
        await Expect(page).ToHaveURLAsync(PaginaVisita, new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
        await Expect(page.Locator("[data-pieza=cabecera-identidad]")).ToBeVisibleAsync();
        await Expect(PanelVisita(page)).ToHaveCountAsync(0);
        traza.Superada();
    }

    [Fact]
    public async Task Enter_abre_la_vista_rapida_de_la_fila_enfocada_y_la_tecla_e_abre_su_edicion()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var (page, fila) = await AbrirConUnaVisitaAsync(contexto);
        var panel = PanelVisita(page);
        var fechas = await fila.Locator("button.nombre-abre-vista-rapida").InnerTextAsync();

        await EnfocarLaFilaConJAsync(page, fila);
        await page.Keyboard.PressAsync("Enter");
        await Expect(panel.Locator(".visitas-detalle-fechas")).ToHaveTextAsync(fechas);

        // Con el panel abierto (un diálogo modal) la tecla «e» no llega a la lista: se cierra y, de
        // vuelta en la lista, «e» sobre la fila enfocada abre el formulario de edición.
        await page.Keyboard.PressAsync("Escape");
        await Expect(panel).ToHaveCountAsync(0);
        await EnfocarLaFilaConJAsync(page, fila);
        await page.Keyboard.PressAsync("e");

        var formulario = FormularioEdicion(page);
        await Expect(formulario).ToBeVisibleAsync();
        // El campo de fecha (CampoFecha) enseña dd/mm/aaaa, no el ISO del antiguo input type="date".
        await Expect(formulario.GetByLabel("Fecha de inicio", new LocatorGetByLabelOptions { Exact = true }))
            .ToHaveValueAsync(DateOnly.ParseExact(fechas.Trim(), "dd/MM/yyyy").ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture));
        traza.Superada();
    }

    [Fact]
    public async Task El_estado_cancelado_con_motivo_largo_no_ensancha_la_celda_ni_la_fila_a_1280_px()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        await using var traza = TrazaAlFallar.Armar(contexto);
        var (page, fila) = await AbrirConUnaVisitaAsync(contexto);
        // La fila recién creada está en la lista por defecto («Solo activas»); se cancela desde su panel.
        await Expect(fila).ToHaveCountAsync(1);
        await page.EvaluateAsync("() => document.fonts.ready");
        var motivo = new string('W', 500);

        await fila.Locator("button.nombre-abre-vista-rapida").ClickAsync();
        await PanelVisita(page).GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancelar visita", Exact = true }).ClickAsync();
        var confirmacion = page.GetByRole(AriaRole.Dialog, new PageGetByRoleOptions { Name = "¿Cancelar 1 visita(s)?", Exact = true });
        await Expect(confirmacion).ToBeVisibleAsync();
        await confirmacion.GetByRole(AriaRole.Textbox, new LocatorGetByRoleOptions { Name = "Motivo (obligatorio)", Exact = true }).FillAsync(motivo);
        await confirmacion.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancelar visita", Exact = true }).ClickAsync();
        await Expect(confirmacion).ToBeHiddenAsync();

        // Con «Solo activas» la cancelada sale de la lista: se busca en el historial, filtrado por el estado
        // «Cancelada». Sin ese filtro el historial pagina de 20 en 20 y la fecha de esta Visita (a cientos de
        // años) quedaría al final de muchas páginas; así solo salen las canceladas, que son pocas.
        await Ayudas.NavegarYEsperarAsync(page, $"{fixture.BaseUrl}/visitas?activas=false&estado=Cancelada");
        await Expect(fila).ToHaveCountAsync(1);
        var motivoVisible = fila.Locator("[data-pieza=motivo-cancelacion]");
        await Expect(motivoVisible).ToHaveAttributeAsync("title", motivo);
        await Expect(motivoVisible).ToHaveTextAsync(motivo);

        var anchoEstado = await fila.Locator("td.col-estado-visitas").EvaluateAsync<double>("c => c.getBoundingClientRect().width");
        Assert.InRange(anchoEstado, 1, 128.5); // 128 px de celda, más el redondeo de subpíxel
        // La fila cancelada lleva el motivo bajo la pastilla, así que no se compara su alto con el de la activa:
        // lo que se afirma es que el motivo largo ocupa una sola línea (500 caracteres sin acotar serían varias).
        Assert.True(await motivoVisible.EvaluateAsync<bool>(
            "e => e.getBoundingClientRect().height <= 2 * parseFloat(getComputedStyle(e).fontSize)"));
        var medidas = await motivoVisible.EvaluateAsync<double[]>("e => [e.getBoundingClientRect().width, e.scrollWidth, e.clientWidth]");
        Assert.True(medidas[0] <= 96 && medidas[1] > medidas[2],
            $"ancho {medidas[0]}, scrollWidth {medidas[1]}, clientWidth {medidas[2]}: el motivo debe medir <= 96 y quedar recortado");
        traza.Superada();
    }
}
