using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>«Documentos por validar»: la lectura con IA en la fila, la fila pulsable y la Vista rápida del documento.</summary>
public class DocumentosPorValidarVistaRapidaTests : BunitContext
{
    private static readonly Guid IdA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid IdB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly ServicioDeCola _servicio = new();
    private readonly SeleccionRetirable _seleccion = new();

    public DocumentosPorValidarVistaRapidaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IServicioValidacionInbound>(_ => _servicio);
        Services.AddScoped<ColaEnCursoValidacion>();
        Services.AddScoped<FilasPorValidarEnPantalla>();
        Services.AddScoped<IPersonaEnCentroPorValidar, PersonaEnCentroFalsa>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddSingleton<ITenantActual>(_seleccion);
        Services.AddSingleton<TimeProvider>(new RelojConPlazos());
    }

    private void Navegar(string ruta) => Services.GetRequiredService<NavigationManager>().NavigateTo(ruta);

    private ContextWorkspaceService Workspace => Services.GetRequiredService<ContextWorkspaceService>();

    private static DocumentoPorValidar Fila(Guid id, string titular = "Ana Pérez", ResultadoLectura lectura = ResultadoLectura.Correcto, int afectados = 0,
        bool nuevaVersion = false, bool propio = false) =>
        new(id, "Aptitud médica", EntidadValidable.Trabajador, titular, "12345678Z", "Montajes Ebro", "Contratista", ["Planta Norte", "Planta Sur"],
            new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 1, 10), new DateOnly(2027, 2, 11), lectura, afectados, Propio: propio)
        {
            EsNuevaVersion = nuevaVersion
        };

    private void ConCola(params DocumentoPorValidar[] documentos) =>
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(new(documentos, HechosHoy: 0, TopeLote: 25, MuestraUnoDeCada: 5));

    private IRenderedComponent<DocumentosPorValidar> Lista()
    {
        Navegar("inbound/validacion");
        return Render<DocumentosPorValidar>();
    }

    // En un hilo propio: un Task.Run esperado puede ejecutarse en el mismo hilo y entonces no encola nada.
    private static void DesdeOtroHilo(Action accion)
    {
        var hilo = new Thread(() => accion());
        hilo.Start();
        hilo.Join();
    }

    private IRenderedComponent<DocumentoPorValidarWorkspacePanel> Panel(Guid id) =>
        Render<DocumentoPorValidarWorkspacePanel>(p => p.Add(c => c.EntidadId, id).Add(c => c.PestanaActiva, "informacion"));

    // Cambiar el tamaño de página vuelve a leer la cola, como paginar o reintentar.
    private static Task RecargarAsync(IRenderedComponent<DocumentosPorValidar> lista) =>
        lista.InvokeAsync(() => lista.FindComponent<PaginadorSimple>().Instance.TamanoPaginaChanged.InvokeAsync(50));

    private static void SinDocumento(IRenderedComponent<DocumentoPorValidarWorkspacePanel> panel, string motivo = "fuera-de-la-lista")
    {
        panel.Find("[data-vista-sin-documento]").GetAttribute("data-vista-sin-documento").Should().Be(motivo);
        panel.FindAll("[data-pieza=vista-datos]").Should().BeEmpty();
        panel.FindAll("button").Should().BeEmpty();
        panel.FindComponents<EstadoCargando>().Should().BeEmpty();
    }

    private static void Cargando(IRenderedComponent<DocumentoPorValidarWorkspacePanel> panel)
    {
        panel.FindComponents<EstadoCargando>().Should().ContainSingle();
        panel.FindAll("[data-vista-sin-documento]").Should().BeEmpty();
        panel.FindAll("[data-pieza=vista-datos]").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- La fila

    [Theory]
    [InlineData(ResultadoLectura.Correcto, 0, TonoBadge.Exito, "Todo correcto")]
    [InlineData(ResultadoLectura.ConError, 1, TonoBadge.Peligro, "1 dato con error")]
    [InlineData(ResultadoLectura.ConError, 3, TonoBadge.Peligro, "3 datos con error")]
    [InlineData(ResultadoLectura.SinDetectar, 1, TonoBadge.Advertencia, "1 sin detectar")]
    [InlineData(ResultadoLectura.SinDetectar, 2, TonoBadge.Advertencia, "2 sin detectar")]
    [InlineData(ResultadoLectura.SinDetectar, 0, TonoBadge.Neutro, "Sin lectura con IA")]
    public void La_lectura_se_pinta_como_estado_de_fila_en_la_cola_y_en_la_vista_rapida(ResultadoLectura lectura, int afectados, TonoBadge tono, string texto)
    {
        ConCola(Fila(IdA, lectura: lectura, afectados: afectados));

        var lista = Lista();
        var panel = Panel(IdA);

        foreach (var estado in new[] { lista.FindComponent<EstadoFila>().Instance, panel.FindComponent<EstadoFila>().Instance })
        {
            estado.Tono.Should().Be(tono);
            estado.Correcto.Should().Be(lectura == ResultadoLectura.Correcto);
            estado.Texto.Should().Be(texto, "la pastilla ya dice el tono: el texto no repite un signo");
            estado.Motivo.Should().BeNull("sin dato que el rótulo no diga, no hay motivo");
        }

        lista.Find("tr[data-documento] td.col-estado .estado-fila").TextContent.Trim().Should().Be(texto);
        lista.Find("th.col-estado").TextContent.Trim().Should().Be("Lectura con IA");
    }

    [Fact]
    public void La_nueva_version_es_el_motivo_del_estado_y_no_se_repite_en_la_fila()
    {
        ConCola(Fila(IdA, nuevaVersion: true));

        var fila = Render<DocumentosPorValidar>().Find("tr[data-documento]");

        fila.QuerySelector("td.col-estado .estado-fila-motivo")!.TextContent.Trim().Should().Be("Nueva versión");
        fila.TextContent.Split("Nueva versión").Should().HaveCount(2, "se dice una sola vez");
    }

    [Fact]
    public void Lo_que_subio_quien_mira_se_dice_una_vez_en_la_fila_y_en_la_vista_rapida()
    {
        ConCola(Fila(IdA, propio: true));

        var fila = Render<DocumentosPorValidar>().Find("tr[data-documento]");
        var panel = Panel(IdA);

        fila.TextContent.Split("Lo subiste tú: lo valida otra persona.").Should().HaveCount(2);
        panel.Markup.Split("Lo subiste tú: lo valida otra persona.").Should().HaveCount(2);
    }

    [Fact]
    public async Task Pulsar_la_fila_abre_la_vista_rapida_con_rotulo_generico_y_fija_la_cola_en_curso()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        var cut = Render<DocumentosPorValidar>();

        await cut.Find($"tr[data-documento='{IdB}']").ClickAsync(new MouseEventArgs());

        Workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.DocumentoPorValidar, IdB, "Documento por validar", "informacion"));
        cut.Find($"tr[data-documento='{IdB}']").ClassList.Should().Contain(["fila-pulsable", "fila-enfocada", "dpv-fila"]);
        cut.Find($"tr[data-documento='{IdA}']").ClassList.Should().Contain("fila-pulsable").And.NotContain("fila-enfocada");
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().BeEmpty("la cola se fija al pulsar «Revisar documento», no al abrir");
    }

    [Fact]
    public async Task El_boton_Vista_rapida_tiene_nombre_accesible_y_abre_el_mismo_panel()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();
        var boton = cut.Find("button[aria-label='Vista rápida: Aptitud médica, Ana Pérez']");

        boton.TextContent.Trim().Should().Be("Vista rápida");
        await boton.ClickAsync(new MouseEventArgs());

        Workspace.FrameActual!.EntidadId.Should().Be(IdA);
        cut.Find("tr[data-documento]").ClassList.Should().Contain("fila-enfocada");
    }

    [Fact]
    public async Task La_casilla_no_abre_la_vista_rapida()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();
        var casilla = cut.Find("tr[data-documento] input[type=checkbox]");

        // Su celda corta la propagación y la casilla no tiene clic propio: el clic no llega a la fila.
        await FluentActions.Awaiting(() => casilla.ClickAsync(new MouseEventArgs())).Should().ThrowAsync<MissingEventHandlerException>();
        await cut.Find("tr[data-documento] input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });

        Workspace.EstaAbierto.Should().BeFalse();
        cut.Find("tr[data-documento]").ClassList.Should().Contain("dpv-fila-marcada");
    }

    [Fact]
    public async Task El_enlace_del_titular_va_a_la_pantalla_de_validacion_sin_abrir_la_vista_rapida()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();

        await cut.Find("a.dpv-titular").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdA}");
        Workspace.EstaAbierto.Should().BeFalse();
    }

    [Fact]
    public void La_fila_de_grupo_ocupa_todas_las_columnas()
    {
        ConCola(Fila(IdA));

        var cut = Render<DocumentosPorValidar>();

        cut.Find(".dpv-grupo td").GetAttribute("colspan").Should().Be(cut.FindAll(".dpv-tabla thead th").Count.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void La_fila_conserva_el_identificador_completo_y_las_fechas_siguen_en_orden_en_la_vista_rapida()
    {
        var documento = Fila(IdA, "Ana Pérez de la Fuente Fernández", propio: true);
        ConCola(documento);
        var cut = Lista();
        var fila = cut.Find("tr[data-documento]");
        fila.QuerySelector(".dpv-identidad a.dpv-titular")!.GetAttribute("title").Should().Be(documento.Titular);
        fila.QuerySelector(".dpv-identidad a + .dpv-identificador")!.TextContent.Should().Be("12345678Z");
        fila.QuerySelector(".dpv-empresa")!.GetAttribute("title").Should().Be("Montajes Ebro");
        fila.QuerySelector(".dpv-centro")!.GetAttribute("title").Should().Be("Planta Norte, Planta Sur");
        fila.QuerySelectorAll("td[data-etiqueta]").Select(c => c.GetAttribute("data-etiqueta"))
            .Should().Equal("Empresa contratista", "Centro", "Subido");
        fila.TextContent.Should().Contain("Lo subiste tú").And.NotContainAny("Emisión", "Vencimiento", "10/01/2026", "11/02/2027");

        var campos = Panel(IdA).FindAll(".campo-info").Select(c => c.TextContent).ToList();
        campos.FindIndex(c => c.Contains(documento.Titular)).Should().BeGreaterThanOrEqualTo(0)
            .And.BeLessThan(campos.FindIndex(c => c.Contains("Emisión")));
        campos.FindIndex(c => c.Contains("Emisión")).Should().BeLessThan(campos.FindIndex(c => c.Contains("Vencimiento")));
    }

    // El rótulo de la columna ya dice «Empresa contratista»: debajo del nombre solo va un rol que diga otra cosa.
    [Theory]
    [InlineData("Empresa contratista", new[] { "Montajes Ebro" })]
    [InlineData("Subcontrata", new[] { "Montajes Ebro", "Subcontrata" })]
    public void El_rol_bajo_el_nombre_de_la_empresa_solo_sale_si_dice_algo_distinto_de_la_columna(string rol, string[] lineas)
    {
        ConCola(Fila(IdA) with { RolEmpresaContratista = rol });
        var cut = Lista();
        var panel = Panel(IdA);

        var indice = cut.FindAll(".dpv-tabla thead th").Select(th => th.TextContent.Trim()).ToList().IndexOf("Empresa contratista");
        cut.FindAll("tr[data-documento] > td")[indice].QuerySelectorAll("div").Select(d => d.TextContent.Trim()).Should().Equal(lineas);
        LineasDeEmpresa(panel).Should().Equal(lineas);
    }

    private static IEnumerable<string> LineasDeEmpresa(IRenderedComponent<DocumentoPorValidarWorkspacePanel> panel) =>
        panel.FindAll(".campo-info")
            .Single(c => c.QuerySelector(".campo-info-etiqueta")!.TextContent.Trim() == "Empresa contratista")
            .QuerySelectorAll(".campo-info-valor div").Select(d => d.TextContent.Trim());

    // ---------------------------------------------------------------- La Vista rápida

    [Fact]
    public async Task La_vista_rapida_ensena_lo_de_la_fila_con_todos_los_Centros_y_un_solo_boton()
    {
        ConCola(Fila(IdA, nuevaVersion: true));
        Lista();

        var panel = Panel(IdA);

        panel.Find("h2.workspace-titulo-entidad").TextContent.Trim().Should().Be("Aptitud médica");
        var campos = panel.FindAll(".campo-info").ToDictionary(
            c => c.QuerySelector(".campo-info-etiqueta")!.TextContent.Trim(),
            c => string.Join(" ", c.QuerySelector(".campo-info-valor")!.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        campos.Keys.Should().Equal("Titular", "Entidad", "Empresa contratista", "Centro", "Emisión", "Vencimiento", "Subido", "Lectura con IA");
        campos["Titular"].Should().Be("Ana Pérez 12345678Z");
        campos["Entidad"].Should().Be("Trabajador");
        LineasDeEmpresa(panel).Should().Equal("Montajes Ebro", "Contratista");
        campos["Centro"].Should().Be("Planta Norte, Planta Sur", "los Centros van por su nombre, no contados");
        campos["Emisión"].Should().Be(LogicaValidacionInbound.TextoFecha(new DateOnly(2026, 1, 10)));
        campos["Vencimiento"].Should().Be(LogicaValidacionInbound.TextoFecha(new DateOnly(2027, 2, 11)));
        campos["Subido"].Should().Be(LogicaValidacionInbound.TextoSubido(new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc)));
        campos["Lectura con IA"].Should().Contain("Todo correcto").And.Contain("Nueva versión");

        var boton = panel.FindAll("button").Should().ContainSingle("la Vista rápida solo consulta").Subject;
        boton.ClassList.Should().Contain("boton-primario");
        boton.TextContent.Trim().Should().Be("Revisar documento");
        await boton.ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdA}");
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().Equal(IdA);
    }

    [Fact]
    public void La_vista_rapida_no_llama_al_servicio_de_validacion()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        Lista();
        _servicio.Llamadas.Should().Equal("cola");

        var panel = Panel(IdA);
        panel.Render(p => p.Add(c => c.PestanaActiva, "otra"));
        panel.Render(p => p.Add(c => c.EntidadId, IdB));

        panel.Markup.Should().Contain("Luis Gil").And.NotContain("Ana Pérez");
        _servicio.Llamadas.Should().Equal(["cola"], "solo la lista lee: listar y abrir dejan traza en la Empresa contratista");
    }

    [Fact]
    public async Task Con_un_enlace_a_la_lista_el_panel_sigue_abierto_y_carga_hasta_que_la_lista_publica()
    {
        Navegar($"inbound/validacion?ctx=DocumentoPorValidar:{IdA}:informacion");
        ConCola(Fila(IdA));
        await Workspace.AbrirAsync(EntidadWorkspace.DocumentoPorValidar, IdA, "Documento por validar", "informacion");

        var panel = Panel(IdA);

        Cargando(panel);
        Workspace.EstaAbierto.Should().BeTrue("que la lista no haya publicado todavía no es que el documento no esté");
        _servicio.Llamadas.Should().BeEmpty("el panel no pide nada");

        Lista();

        panel.WaitForAssertion(() => panel.Markup.Should().Contain("Ana Pérez"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("inbound/contratos")]
    [InlineData("inbound/validacion/00000000-0000-0000-0000-00000000000b")]
    public void En_una_pantalla_sin_la_lista_no_se_queda_cargando(string ruta)
    {
        Navegar(ruta);

        var panel = Panel(IdA);

        SinDocumento(panel, "sin-lista");
        panel.Markup.Should().Contain("Abre «Documentos por validar» para ver este documento.");
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lista_publico_y_no_lo_tiene_lo_dice_sin_cerrar_el_panel()
    {
        ConCola(Fila(IdB, "Luis Gil"));
        await Workspace.AbrirAsync(EntidadWorkspace.DocumentoPorValidar, IdA, "Documento por validar", "informacion");
        Lista();

        var panel = Panel(IdA);

        SinDocumento(panel);
        panel.Markup.Should().Contain("Este documento ya no está en la lista que ves.").And.NotContain("empresa");
        Workspace.EstaAbierto.Should().BeTrue();
    }

    [Fact]
    public async Task Un_documento_que_sale_de_la_cola_deja_de_verse_en_la_vista_rapida()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        var lista = Lista();
        var panel = Panel(IdA);

        ConCola(Fila(IdB, "Luis Gil"));
        await RecargarAsync(lista);

        panel.WaitForAssertion(() => SinDocumento(panel));
    }

    [Theory]
    [InlineData("excepcion")]
    [InlineData("rechazada")]
    [InlineData("no disponible")]
    public async Task Una_recarga_que_no_trae_la_cola_vacia_la_vista_rapida(string fallo)
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);

        _servicio.Lanza = fallo == "excepcion";
        _servicio.Cola = fallo == "rechazada"
            ? RespuestaValidacion<ColaValidacion>.Rechazada("No")
            : RespuestaValidacion<ColaValidacion>.NoDisponible;
        await RecargarAsync(lista);

        panel.WaitForAssertion(() => SinDocumento(panel));
    }

    [Fact]
    public async Task Al_retirarse_la_seleccion_de_Tenant_no_queda_nada_a_la_vista()
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);

        await lista.InvokeAsync(_seleccion.Retirar);

        panel.WaitForAssertion(() => SinDocumento(panel));
        lista.WaitForAssertion(() => lista.Markup.Should().NotContain("Ana Pérez"));
    }

    [Fact]
    public async Task Al_cambiar_de_rol_no_queda_nada_a_la_vista()
    {
        var rol = new RolCambiante();
        Services.AddScoped<AuthenticationStateProvider>(_ => rol);
        Services.AddCascadingAuthenticationState();
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);
        panel.Markup.Should().Contain("Ana Pérez");

        await lista.InvokeAsync(() => rol.Cambiar("Consulta"));

        panel.WaitForAssertion(() => SinDocumento(panel));
        lista.WaitForAssertion(() => lista.Markup.Should().NotContain("Ana Pérez"));
    }

    [Fact]
    public async Task Al_desecharse_la_lista_la_vista_rapida_se_queda_sin_filas()
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);

        await lista.InvokeAsync(lista.Instance.Dispose);

        // La lista que se monte después aún no ha publicado: no se da el documento por ausente.
        panel.WaitForAssertion(() => Cargando(panel));
        Services.GetRequiredService<FilasPorValidarEnPantalla>().Cola.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Lecturas en vuelo

    [Fact]
    public async Task Una_lectura_que_llega_tras_cambiar_de_rol_no_publica_nada()
    {
        var rol = new RolCambiante();
        Services.AddScoped<AuthenticationStateProvider>(_ => rol);
        Services.AddCascadingAuthenticationState();
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);
        var retenida = _servicio.Retener();
        var recarga = RecargarAsync(lista);

        await lista.InvokeAsync(() => rol.Cambiar("Consulta"));
        retenida.SetResult();
        await recarga;

        NadaALaVista(lista, panel);
    }

    [Fact]
    public async Task Una_lectura_que_llega_tras_retirarse_la_seleccion_de_Tenant_no_publica_nada()
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var panel = Panel(IdA);
        var retenida = _servicio.Retener();
        var recarga = RecargarAsync(lista);

        await lista.InvokeAsync(_seleccion.Retirar);
        retenida.SetResult();
        await recarga;

        NadaALaVista(lista, panel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_continuacion_ya_encolada_al_retirarse_la_seleccion_no_publica_las_filas_anteriores(bool recargando)
    {
        ConCola(Fila(IdA));
        var retenida = recargando ? null : _servicio.Retener();
        var lista = Lista();
        var panel = Panel(IdA);
        var recarga = Task.CompletedTask;
        if (recargando)
        {
            retenida = _servicio.Retener();
            recarga = RecargarAsync(lista);
        }

        var filas = Services.GetRequiredService<FilasPorValidarEnPantalla>();
        var publicoFilas = false;
        filas.Cambiaron += () => publicoFilas |= filas.Fila(IdA) is not null;

        // Con el turno de la lista ocupado, la respuesta se encola por delante de lo que encole la retirada, que llega de otro hilo.
        await lista.InvokeAsync(() => DesdeOtroHilo(() =>
        {
            retenida!.SetResult();
            _seleccion.Retirar();
        }));
        await recarga;

        NadaALaVista(lista, panel);
        publicoFilas.Should().BeFalse("la lectura se invalida en el hilo que retira la selección");
    }

    [Fact]
    public async Task Una_retirada_encolada_no_vuelve_a_publicar_por_una_lista_ya_desechada()
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var filas = Services.GetRequiredService<FilasPorValidarEnPantalla>();

        await lista.InvokeAsync(() =>
        {
            DesdeOtroHilo(_seleccion.Retirar);
            lista.Instance.Dispose();
        });
        await lista.InvokeAsync(() => { });

        filas.Publicada.Should().BeFalse();
    }

    [Fact]
    public async Task Una_lectura_retirada_que_llega_tarde_no_cancela_el_Reintentar_posterior()
    {
        ConCola(Fila(IdA));
        var lista = Lista();
        var antigua = _servicio.Retener();
        var recarga = RecargarAsync(lista);
        await lista.InvokeAsync(_seleccion.Retirar);

        var nueva = _servicio.Retener();
        var reintento = lista.InvokeAsync(() => lista.Find("button.boton-secundario").ClickAsync(new MouseEventArgs()));
        antigua.SetResult();
        await recarga;
        nueva.SetResult();
        await reintento;

        lista.WaitForAssertion(() => lista.Markup.Should().Contain("Ana Pérez"));
    }

    private void NadaALaVista(IRenderedComponent<DocumentosPorValidar> lista, IRenderedComponent<DocumentoPorValidarWorkspacePanel> panel)
    {
        lista.WaitForAssertion(() =>
        {
            lista.Markup.Should().NotContain("Ana Pérez").And.Contain("Reintentar");
            lista.FindAll("tr[data-documento]").Should().BeEmpty();
        });
        panel.WaitForAssertion(() => SinDocumento(panel));
        Services.GetRequiredService<FilasPorValidarEnPantalla>().Cola.Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_filtrar_con_el_panel_abierto_el_boton_recorre_la_cola_filtrada()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        var lista = Lista();
        await lista.Find($"tr[data-documento='{IdB}']").ClickAsync(new MouseEventArgs());
        var panel = Panel(IdB);

        await lista.InvokeAsync(() => lista.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("Luis"));
        await panel.Find("button").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().Equal(IdB);
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdB}");
    }

    [Fact]
    public async Task Un_documento_que_el_filtro_deja_fuera_deja_de_verse_en_la_vista_rapida()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        var lista = Lista();
        var panel = Panel(IdB);

        await lista.InvokeAsync(() => lista.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("Ana"));

        panel.WaitForAssertion(() => SinDocumento(panel));
    }

    [Fact]
    public void La_Vista_rapida_se_registra_para_el_Context_Workspace_con_un_rotulo_sin_datos()
    {
        var servicios = new ServiceCollection();
        servicios.AddLocalization();
        servicios.AddLogging();
        servicios.AddValidacionInbound(new ConfigurationBuilder().Build());

        using var proveedor = servicios.BuildServiceProvider();
        var panel = proveedor.GetServices<PanelDeWorkspace>().Should().ContainSingle().Subject;

        panel.Tipo.Should().Be(EntidadWorkspace.DocumentoPorValidar);
        panel.Componente.Should().Be(typeof(DocumentoPorValidarWorkspacePanel));
        panel.Rotulo().Should().Be("Documento por validar");
    }

    [Fact]
    public async Task En_catalan_la_fila_y_la_vista_rapida_salen_en_catalan()
    {
        using var _ = new CulturaTemporal("ca-ES");
        ConCola(Fila(IdA, lectura: ResultadoLectura.SinDetectar, nuevaVersion: true));

        var lista = Render<DocumentosPorValidar>();
        await lista.Find("tr[data-documento]").ClickAsync(new MouseEventArgs());
        var panel = Panel(IdA);

        Workspace.FrameActual!.TituloVisible.Should().Be("Document per validar");
        lista.Markup.Should().Contain("Vista ràpida").And.Contain("Sense lectura amb IA").And.Contain("Nova versió");
        panel.Markup.Should().Contain("Sense lectura amb IA").And.Contain("Nova versió").And.Contain("Revisar document");
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void Los_textos_nuevos_existen_en_el_recurso_propio_de_cada_idioma(string cultura)
    {
        // Sin recurso de reserva: una clave que falte en catalán no se da por buena con el texto castellano.
        var propios = new System.Resources.ResourceManager(typeof(TextosValidacionInbound)).GetResourceSet(
            cultura == "es-ES" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(cultura), createIfNotExists: true, tryParents: false)!;

        foreach (var clave in (string[])["VistaRapida", "VistaRapidaAria", "VistaRapidaDocumento", "VistaRapidaRevisar",
            "VistaRapidaFueraDeLaLista", "VistaRapidaSinLista"])
            propios.GetString(clave).Should().NotBeNullOrWhiteSpace($"falta {clave} en {cultura}");
    }

    private sealed class ServicioDeCola : IServicioValidacionInbound
    {
        public RespuestaValidacion<ColaValidacion> Cola { get; set; } = RespuestaValidacion<ColaValidacion>.NoDisponible;
        public bool Lanza { get; set; }
        public List<string> Llamadas { get; } = [];
        private TaskCompletionSource? _retenida;

        /// <summary>La siguiente lectura no responde hasta completar lo devuelto, y responde aunque la hayan cancelado.</summary>
        public TaskCompletionSource Retener() => _retenida = new TaskCompletionSource();

        public async Task<RespuestaValidacion<ColaValidacion>> ObtenerColaAsync(ConsultaCola? consulta = null, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("cola");
            if (_retenida is { } retenida)
            {
                _retenida = null;
                await retenida.Task;
            }

            if (Lanza) throw new InvalidOperationException();
            return Cola.Valor is { } cola
                ? RespuestaValidacion<ColaValidacion>.Correcta(LogicaValidacionInbound.Paginar(cola, consulta ?? new(), DateTimeOffset.UtcNow))
                : Cola;
        }

        private T Ajena<T>(string nombre, T respuesta)
        {
            Llamadas.Add(nombre);
            return respuesta;
        }

        public Task<RespuestaValidacion<DocumentoAValidar>> ObtenerDocumentoAsync(Guid id, CancellationToken cancellationToken = default) =>
            Ajena("documento", Task.FromResult(RespuestaValidacion<DocumentoAValidar>.NoDisponible));
        public Task<string?> ObtenerHuellaDescargadaAsync(Guid id) => Ajena("huella", Task.FromResult<string?>(null));
        public Task<string?> ObtenerHuellaPedidaAsync(Guid id) => Ajena("huella", Task.FromResult<string?>(null));
        public Task<string?> ObtenerHuellaEntregadaAsync(Guid id) => Ajena("huella", Task.FromResult<string?>(null));

        public Task<bool> LecturaConfirmadaAsync(Guid id, string huella) => Ajena("lectura", Task.FromResult(false));
        public IDisposable AlCambiarDescarga(Action aviso) => new CancellationTokenSource();

        public Task<RespuestaValidacion<VeredictosSinAplicarInboundDto>> ObtenerSinAplicarAsync(int tramos = 1, CancellationToken cancellationToken = default) =>
            Task.FromResult(RespuestaValidacion<VeredictosSinAplicarInboundDto>.NoDisponible);

        public Task<RespuestaValidacion<CierreVeredictoInbound?>> CerrarSinAplicarAsync(Guid veredictoId) =>
            Task.FromResult(RespuestaValidacion<CierreVeredictoInbound?>.NoDisponible);
        public Task<RespuestaValidacion<VeredictoRegistrado>> ValidarAsync(SolicitudValidar solicitud, CancellationToken cancellationToken = default) =>
            Ajena("validar", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> RechazarAsync(SolicitudRechazar solicitud, CancellationToken cancellationToken = default) =>
            Ajena("rechazar", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> DevolverCertificadoAsync(SolicitudDevolverCertificado solicitud, CancellationToken cancellationToken = default) =>
            Ajena("devolver", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> MarcarIncompletoAsync(SolicitudMarcarIncompleto solicitud, CancellationToken cancellationToken = default) =>
            Ajena("incompleto", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> DeshacerAsync(Guid veredictoId, CancellationToken cancellationToken = default) =>
            Ajena("deshacer", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<AplicacionVeredicto> AplicarVencidoAsync(Guid veredictoId) => Ajena("aplicar", Task.FromResult(AplicacionVeredicto.Aplicado));
        public Task<RespuestaValidacion<LoteRegistrado>> ValidarLoteAsync(IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken = default) =>
            Ajena("lote", Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<LoteRegistrado>> DeshacerLoteAsync(Guid loteId, CancellationToken cancellationToken = default) =>
            Ajena("deshacer lote", Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible));
    }

    private sealed class RolCambiante : AuthenticationStateProvider
    {
        private string _rol = "GestorCae";

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, _rol)], "test"))));

        public void Cambiar(string rol)
        {
            _rol = rol;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }

    private sealed class SeleccionRetirable : ITenantActual, IAvisoSeleccionRetirada
    {
        private static readonly Guid Seleccionado = Guid.NewGuid();

        public Guid? TenantId { get; private set; } = Seleccionado;
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(Seleccionado);
        }
    }
}
