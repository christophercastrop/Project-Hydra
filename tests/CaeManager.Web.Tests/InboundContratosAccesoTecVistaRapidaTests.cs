using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Cumplimiento;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Contratos de acceso» de la Empresa contratista: el estado de cada contrato en EstadoFila (tono neutro y motivo), la fila
/// pulsable y la Vista rápida del contrato recibido en el Context Workspace.
/// </summary>
public sealed class InboundContratosAccesoTecVistaRapidaTests : BunitContext
{
    private static readonly Guid ClienteId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid ContratoId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid OtroContratoId = Guid.Parse("dddddddd-0000-0000-0000-000000000002");
    private static readonly DateOnly Inicio = new(2020, 1, 1);
    private static readonly DateOnly FinLejano = DiaDeNegocio.Hoy(TimeProvider.System).AddYears(1);

    private readonly ContratosDoble _doble = new();
    private readonly SeleccionRetirable _seleccion = new();
    private readonly RolCambiante _identidad = new();
    /// <summary>Lo que hace el puerto del aviso de Inicio al confirmar.</summary>
    private Func<ResultadoAccionTec> _alConfirmarDesdeInicio = () => ResultadoAccionTec.Hecho;

    public InboundContratosAccesoTecVistaRapidaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton(new ToastService());
        Services.AddScoped<AvisoAutorizacionUnica>();
        Services.AddScoped<ContextWorkspaceService>();
        // El registro real de los paneles: sin él el marco no sabría pintar la Vista rápida.
        foreach (var panel in InboundServicios.Registrar(new ServiceCollection()).Where(d => d.ServiceType == typeof(PanelDeWorkspace)))
            Services.Add(panel);
        Services.AddScoped<IContratosAccesoTenantTec>(_ => _doble);
        Services.AddSingleton<ITenantActual>(_seleccion);
        Services.AddSingleton<IMediator>(new MediadorSinRespuesta());
        // Todo se registra aquí: SetRendererInfo ya resuelve el proveedor y después no admite más.
        Services.AddCascadingAuthenticationState();
        Services.AddScoped<AuthenticationStateProvider>(_ => _identidad);
        Services.AddScoped(_ => new VentanasObligatorias(null!));
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisoDoble(() => _alConfirmarDesdeInicio()));
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    private ContextWorkspaceService Workspace => Services.GetRequiredService<ContextWorkspaceService>();

    private static ContratoAccesoTec Contrato(EstadoContratoTec estado, DateOnly? fin = null, Guid? id = null, string centro = "Fábrica Vigo Bouzas") =>
        new(id ?? ContratoId, centro, estado, Inicio, fin ?? FinLejano);

    private static PanoramaContratosTec Panorama(ContratoAccesoTec contrato, ConfirmacionClienteTec confirmacion = ConfirmacionClienteTec.Confirmado,
        bool puedeDecidir = true) =>
        new([new ClienteContratosTec(ClienteId, "Conservas Rías Altas S.A.", confirmacion, [contrato])], puedeDecidir);

    private IRenderedComponent<MisContratosAcceso> Lista(ContratoAccesoTec contrato,
        ConfirmacionClienteTec confirmacion = ConfirmacionClienteTec.Confirmado, bool puedeDecidir = true)
    {
        _doble.Panorama = Panorama(contrato, confirmacion, puedeDecidir);
        return Render<MisContratosAcceso>();
    }

    private IRenderedComponent<ContratoRecibidoWorkspacePanel> Panel(PanoramaContratosTec? panorama)
    {
        _doble.Panorama = panorama;
        return Render<ContratoRecibidoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));
    }

    private static IElement Fila(IRenderedComponent<MisContratosAcceso> cut) => cut.Find("tr[data-contrato]");

    private static string? Motivo(IElement donde) => donde.QuerySelector(".estado-fila-motivo")?.TextContent.Trim();

    private static Task PulsarAsync(IElement elemento) => elemento.ClickAsync(new MouseEventArgs());

    private static IElement Boton(IElement donde, string texto) => donde.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == texto);

    // ------------------------------------------------------------ Estado de la fila

    public static TheoryData<EstadoContratoTec, ConfirmacionClienteTec, bool, bool, string?> Motivos() => new()
    {
        { EstadoContratoTec.Activo, ConfirmacionClienteTec.Confirmado, true, false, null },
        { EstadoContratoTec.Activo, ConfirmacionClienteTec.Confirmado, true, true, "La fecha de fin ya ha pasado" },
        { EstadoContratoTec.Suspendido, ConfirmacionClienteTec.Confirmado, true, false, null },
        { EstadoContratoTec.Suspendido, ConfirmacionClienteTec.Confirmado, true, true, "La fecha de fin ya ha pasado" },
        { EstadoContratoTec.Finalizado, ConfirmacionClienteTec.Confirmado, true, true, null },
        { EstadoContratoTec.Cancelado, ConfirmacionClienteTec.Confirmado, true, true, null },
        { EstadoContratoTec.Rechazado, ConfirmacionClienteTec.Declinado, true, true, null },
        { EstadoContratoTec.PendienteDeAceptar, ConfirmacionClienteTec.SinConfirmar, true, false, null },
        { EstadoContratoTec.PendienteDeAceptar, ConfirmacionClienteTec.Declinado, true, false, "Confirma antes al Cliente" },
        { EstadoContratoTec.PendienteDeAceptar, ConfirmacionClienteTec.Declinado, false, false, null },
    };

    [Theory]
    [MemberData(nameof(Motivos))]
    public void La_fila_y_la_Vista_rapida_dicen_el_mismo_motivo_en_tono_neutro_y_sin_punto(
        EstadoContratoTec estado, ConfirmacionClienteTec confirmacion, bool puedeDecidir, bool finPasado, string? motivo)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var contrato = Contrato(estado, finPasado ? DiaDeNegocio.Hoy().AddDays(-1) : DiaDeNegocio.Hoy());
        var lista = Lista(contrato, confirmacion, puedeDecidir);
        var panel = Render<ContratoRecibidoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));

        foreach (var (estadoFila, donde) in new[]
                 {
                     (lista.FindComponent<EstadoFila>().Instance, Fila(lista).QuerySelector("td.col-estado")!),
                     (panel.FindComponent<EstadoFila>().Instance, panel.Find("[data-pieza=vista-datos]")),
                 })
        {
            estadoFila.Tono.Should().Be(TonoBadge.Neutro);
            estadoFila.Correcto.Should().BeFalse();
            donde.QuerySelector(".badge")!.ClassList.Should().Contain("badge-neutro");
            Motivo(donde).Should().Be(motivo);
        }

        // La columna de la lista puede cortar el motivo: se lee entero al pasar el cursor por la pastilla.
        Fila(lista).QuerySelector("td.col-estado .badge")!.GetAttribute("title").Should().Be(motivo);
    }

    [Fact]
    public void Con_el_Cliente_declinado_el_motivo_sale_una_sola_vez_y_no_se_repite_en_Acciones()
    {
        var cut = Lista(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.Declinado);

        Fila(cut).TextContent.Split("Confirma antes al Cliente").Should().HaveCount(2);
        Fila(cut).QuerySelector("td.mc-acciones")!.TextContent.Should().NotContain("Confirma antes al Cliente");
    }

    // ------------------------------------------------------------ Apertura desde la lista

    [Fact]
    public async Task El_boton_que_pulsa_la_fila_abre_la_Vista_rapida_tambien_en_solo_lectura()
    {
        var cut = Lista(Contrato(EstadoContratoTec.Activo), puedeDecidir: false);

        // La fila no lleva manejador de Blazor: su clic lo pone atajos-lista.js, pulsando este botón.
        var boton = cut.Find("button[aria-label='Vista rápida del contrato de Fábrica Vigo Bouzas']");
        boton.ClassList.Should().Contain("nombre-abre-vista-rapida");
        Fila(cut).Attributes.Should().NotContain(a => a.Name.StartsWith("blazor:onclick"));

        await PulsarAsync(boton);

        Workspace.Pila.Should().ContainSingle().Which.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.ContratoAccesoRecibido, ContratoId, "Contrato de acceso", "informacion"));
        cut.WaitForAssertion(() => Fila(cut).ClassList.Should().Contain("fila-enfocada"));
    }

    [Fact]
    public async Task Cerrar_la_Vista_rapida_quita_la_marca_de_la_fila()
    {
        var cut = Lista(Contrato(EstadoContratoTec.Activo));
        Fila(cut).ClassList.Should().Contain("fila-pulsable").And.NotContain("fila-enfocada");
        await PulsarAsync(Fila(cut).QuerySelector("button.nombre-abre-vista-rapida")!);
        cut.WaitForAssertion(() => Fila(cut).ClassList.Should().Contain("fila-enfocada"));

        await cut.InvokeAsync(Workspace.CerrarAsync);

        cut.WaitForAssertion(() => Fila(cut).ClassList.Should().NotContain("fila-enfocada"));
    }

    // El reparto del clic de fila lo hace atajos-lista.js en el navegador; aquí se fija el marcado que necesita.
    [Fact]
    public async Task La_fila_expone_un_solo_abridor_y_Aceptar_no_abre_la_Vista_rapida()
    {
        var cut = Lista(Contrato(EstadoContratoTec.PendienteDeAceptar));
        var fila = Fila(cut);

        cut.FindComponents<AtajosListaTeclado>().Should().ContainSingle();
        fila.ClassList.Should().Contain("fila-pulsable");
        fila.QuerySelectorAll(".nombre-abre-vista-rapida").Should().ContainSingle()
            .Which.GetAttribute("aria-label").Should().Be("Vista rápida del contrato de Fábrica Vigo Bouzas");
        fila.QuerySelector("a[data-enlace-contrato]")!.GetAttribute("href")
            .Should().Be($"/inbound/mis-contratos-acceso/{ContratoId}");

        await PulsarAsync(Boton(fila, "Aceptar contrato"));

        cut.Find("[role=dialog], [role=alertdialog]").TextContent.Should().Contain("Fábrica Vigo Bouzas");
        Workspace.Pila.Should().BeEmpty();
    }

    [Fact]
    public void La_fila_del_Cliente_no_es_pulsable()
    {
        var grupo = Lista(Contrato(EstadoContratoTec.Activo)).Find($"tr[data-cliente='{ClienteId}']");

        (grupo.GetAttribute("class") ?? string.Empty).Should().NotContain("fila-pulsable");
        grupo.Attributes.Select(a => a.Name).Should().NotContain("blazor:onclick");
        grupo.QuerySelector("td")!.GetAttribute("colspan").Should().Be("4");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Las_columnas_y_el_enlace_son_los_mismos_se_pueda_o_no_decidir(bool puedeDecidir)
    {
        var cut = Lista(Contrato(EstadoContratoTec.PendienteDeAceptar), puedeDecidir: puedeDecidir);

        cut.FindAll("thead th").Select(t => t.TextContent.Trim()).Should().Equal("Centro", "Vigencia", "Estado", "Acciones");
        Fila(cut).QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal(
            puedeDecidir ? ["Aceptar contrato", "Vista rápida"] : ["Vista rápida"]);
        Fila(cut).QuerySelector("td.col-estado")!.TextContent.Should().Contain("Pendiente de aceptar");
        cut.FindAll("a[data-enlace-contrato]").Should().ContainSingle();
    }

    // ------------------------------------------------------------ El panel

    [Fact]
    public void El_panel_dice_lo_que_el_puerto_sabe_del_contrato_y_enlaza_a_su_ficha_sin_mas_acciones()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var panel = Panel(Panorama(Contrato(EstadoContratoTec.Activo, new DateOnly(2035, 6, 30)), ConfirmacionClienteTec.SinConfirmar));

        panel.Find("h2").TextContent.Should().Be("Fábrica Vigo Bouzas");
        panel.FindAll(".campo-info-etiqueta").Select(e => e.TextContent.Trim()).Should().Equal(
            "Cliente", "Confirmación por la Empresa contratista", "Vigencia", "Estado");
        panel.Find("[data-pieza=vista-datos]").TextContent.Should()
            .Contain("Conservas Rías Altas S.A.").And.Contain("Cliente nuevo: sin confirmar").And.Contain("2035").And.Contain("Activo");
        panel.Find("a.boton-360").GetAttribute("href").Should().Be($"/inbound/mis-contratos-acceso/{ContratoId}");
        panel.FindAll("button, form, input, [role=tab]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_el_contrato_el_panel_da_el_aviso_de_no_disponible(bool sinPermiso)
    {
        var panel = Panel(sinPermiso ? null : Panorama(Contrato(EstadoContratoTec.Activo, id: OtroContratoId)));

        panel.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("Conservas");
    }

    [Fact]
    public async Task Un_error_al_leer_se_dice_y_Reintentar_vuelve_a_leer()
    {
        _doble.FallaAlCargar = true;
        var panel = Panel(Panorama(Contrato(EstadoContratoTec.Activo)));
        panel.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
        panel.FindComponents<PanelNoEncontrado>().Should().BeEmpty("un fallo no es un contrato que no existe");
        panel.FindAll("[data-pieza=vista-datos]").Should().BeEmpty();

        _doble.FallaAlCargar = false;
        await PulsarAsync(Boton(panel.Find(".estado-vacio"), "Reintentar"));

        panel.Find("h2").TextContent.Should().Be("Fábrica Vigo Bouzas");
    }

    [Fact]
    public void Mientras_lee_enseña_la_carga_y_al_pasar_a_otro_contrato_no_deja_el_anterior()
    {
        var panel = Panel(Panorama(Contrato(EstadoContratoTec.Activo)));
        var pendiente = new TaskCompletionSource<PanoramaContratosTec?>();
        _doble.Retenida = pendiente.Task;

        panel.Render(p => p.Add(c => c.EntidadId, OtroContratoId));

        panel.FindComponents<EstadoCargando>().Should().ContainSingle();
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas");

        pendiente.SetResult(Panorama(Contrato(EstadoContratoTec.Activo, id: OtroContratoId, centro: "Almacén Marín")));
        panel.WaitForAssertion(() => panel.Find("h2").TextContent.Should().Be("Almacén Marín"));
    }

    [Fact]
    public async Task Al_retirarse_la_seleccion_se_retiran_la_confirmacion_conjunta_y_su_lista()
    {
        var lista = Lista(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.SinConfirmar);
        await PulsarAsync(lista.Find($"tr[data-cliente='{ClienteId}'] button"));
        lista.Find("[data-confirma]");

        await lista.InvokeAsync(_seleccion.Retirar);

        lista.WaitForAssertion(() => lista.FindAll("[data-confirma], tr[data-cliente]").Should().BeEmpty());
        _doble.Lecturas.Should().Be(1);
    }

    [Fact]
    public void Al_retirarse_la_seleccion_el_panel_retira_los_datos()
    {
        var panel = Panel(Panorama(Contrato(EstadoContratoTec.Activo)));

        _seleccion.Retirar();

        panel.WaitForAssertion(() => panel.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
        panel.Markup.Should().NotContain("Conservas");
    }

    // ------------------------------------------------------------ La lista y el marco juntos

    private async Task<(IRenderedComponent<MisContratosAcceso> Lista, IRenderedComponent<ContextWorkspace> Marco)> AbiertaAsync(ContratoAccesoTec contrato,
        ConfirmacionClienteTec confirmacion)
    {
        var lista = Lista(contrato, confirmacion);
        var marco = Render<ContextWorkspace>();
        await PulsarAsync(Fila(lista).QuerySelector("button.nombre-abre-vista-rapida")!);
        marco.WaitForAssertion(() => marco.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());
        return (lista, marco);
    }

    private static string EstadoDe(IRenderedComponent<ContextWorkspace> marco) =>
        marco.Find("[data-pieza=vista-datos] .badge").TextContent.Trim();

    [Fact]
    public async Task Tras_aceptar_el_contrato_la_Vista_rapida_abierta_ensena_el_estado_nuevo()
    {
        var (lista, marco) = await AbiertaAsync(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.Confirmado);
        EstadoDe(marco).Should().Be("Pendiente de aceptar");
        _doble.AlDecidir = () => Panorama(Contrato(EstadoContratoTec.Activo));

        await PulsarAsync(Boton(Fila(lista), "Aceptar contrato"));
        await PulsarAsync(Boton(lista.Find("[role=dialog], [role=alertdialog]"), "Aceptar contrato"));

        marco.WaitForAssertion(() => EstadoDe(marco).Should().Be("Activo"));
    }

    [Fact]
    public async Task Tras_una_aceptacion_incierta_la_Vista_rapida_tambien_vuelve_a_leer()
    {
        var (lista, marco) = await AbiertaAsync(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.Confirmado);
        _doble.AlDecidir = () => Panorama(Contrato(EstadoContratoTec.Activo));
        _doble.Incierta = true;

        await PulsarAsync(Boton(Fila(lista), "Aceptar contrato"));
        await PulsarAsync(Boton(lista.Find("[role=dialog], [role=alertdialog]"), "Aceptar contrato"));

        marco.WaitForAssertion(() => EstadoDe(marco).Should().Be("Activo"));
    }

    [Fact]
    public async Task Tras_confirmar_al_Cliente_la_Vista_rapida_abierta_ensena_la_confirmacion_nueva()
    {
        var (lista, marco) = await AbiertaAsync(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.SinConfirmar);
        _doble.AlDecidir = () => Panorama(Contrato(EstadoContratoTec.Activo));

        await PulsarAsync(lista.Find($"tr[data-cliente='{ClienteId}'] button"));
        await PulsarAsync(lista.Find("[data-confirma]"));

        marco.WaitForAssertion(() => marco.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("Confirmado").And.Contain("Activo"));
    }

    [Theory]
    [InlineData(ResultadoAccionTec.Hecho, false)]
    [InlineData(ResultadoAccionTec.Error, false)]
    [InlineData(ResultadoAccionTec.Hecho, true)]
    public async Task Confirmar_al_Cliente_desde_el_aviso_de_Inicio_tambien_refresca_la_Vista_rapida_abierta(ResultadoAccionTec resultado, bool incierta)
    {
        _alConfirmarDesdeInicio = () =>
        {
            _doble.Panorama = Panorama(Contrato(EstadoContratoTec.Activo));
            return incierta ? throw new ConfirmacionDeComandoInciertaException(new TimeoutException()) : resultado;
        };
        _doble.Panorama = Panorama(Contrato(EstadoContratoTec.PendienteDeAceptar), ConfirmacionClienteTec.SinConfirmar);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/?ctx=ContratoAccesoRecibido:{ContratoId}:informacion");
        var marco = Render<ContextWorkspace>();
        marco.WaitForAssertion(() => EstadoDe(marco).Should().Be("Pendiente de aceptar"));
        var aviso = Render<AvisoContratoNuevoAlInicio>();

        await PulsarAsync(Boton(aviso.Find("[role=dialog]"), "Confirmar"));

        marco.WaitForAssertion(() => EstadoDe(marco).Should().Be("Activo"));
    }

    [Theory]
    [InlineData("es-ES", "Contrato de acceso")]
    [InlineData("ca-ES", "Contracte d'accés")]
    public void Restaurada_de_la_URL_la_Vista_rapida_lleva_un_rotulo_generico(string cultura, string rotulo)
    {
        using var _ = new CulturaTemporal(cultura);
        _doble.Panorama = Panorama(Contrato(EstadoContratoTec.Activo));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/mis-contratos-acceso?ctx=ContratoAccesoRecibido:{ContratoId}:informacion");

        var marco = Render<ContextWorkspace>();

        marco.WaitForAssertion(() => marco.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());
        Workspace.Pila.Should().ContainSingle().Which.TituloVisible.Should().Be(rotulo);
    }

    // ------------------------------------------------------------ Lecturas que llegan tarde o no llegan

    /// <summary>Sin continuaciones asíncronas: al entregarla desde el turno del componente, el panel la procesa antes de seguir.</summary>
    private static TaskCompletionSource<PanoramaContratosTec?> Retenida() => new();

    private static TaskCompletionSource Senal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task EntregarAsync(IRenderedComponent<ContratoRecibidoWorkspacePanel> panel, Action entrega)
    {
        await panel.InvokeAsync(entrega);
        await panel.InvokeAsync(() => { });
    }

    /// <summary>La primera y la segunda lectura quedan retenidas; la señal avisa de que la segunda ya se ha pedido.</summary>
    private (TaskCompletionSource<PanoramaContratosTec?> Primera, TaskCompletionSource<PanoramaContratosTec?> Segunda, Task SegundaPedida) DosLecturasRetenidas()
    {
        var primera = Retenida();
        var segunda = Retenida();
        var pedida = Senal();
        _doble.Leer = numero =>
        {
            if (numero == 1) return primera.Task;
            pedida.TrySetResult();
            return segunda.Task;
        };
        return (primera, segunda, pedida.Task);
    }

    [Fact]
    public async Task Retirada_la_seleccion_con_la_lectura_en_vuelo_la_respuesta_tardia_no_se_ensena()
    {
        var pendiente = Retenida();
        _doble.Leer = _ => pendiente.Task;
        var panel = Panel(null);
        panel.FindComponents<EstadoCargando>().Should().ContainSingle();

        // Como en producción, el aviso llega fuera del turno del componente.
        await Task.Run(_seleccion.Retirar);
        panel.WaitForAssertion(() => panel.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
        await EntregarAsync(panel, () => pendiente.SetResult(Panorama(Contrato(EstadoContratoTec.Activo))));

        panel.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("Conservas");
        _doble.Lecturas.Should().Be(1, "no se vuelve a pedir con otro Tenant");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_lectura_anterior_que_llega_despues_no_toca_el_contrato_que_se_abrio_despues(bool falla)
    {
        var (primera, segunda, segundaPedida) = DosLecturasRetenidas();
        var panel = Panel(null);
        panel.Render(p => p.Add(c => c.EntidadId, OtroContratoId));

        await EntregarAsync(panel, () =>
        {
            if (falla) primera.SetException(new InvalidOperationException("caída"));
            else primera.SetResult(Panorama(Contrato(EstadoContratoTec.Activo)));
        });
        await segundaPedida.WaitAsync(TimeSpan.FromSeconds(10));

        panel.FindComponents<EstadoCargando>().Should().ContainSingle();
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("No se ha podido cargar");

        segunda.SetResult(Panorama(Contrato(EstadoContratoTec.Activo, id: OtroContratoId, centro: "Almacén Marín")));
        panel.WaitForAssertion(() => panel.Find("h2").TextContent.Should().Be("Almacén Marín"));
    }

    [Fact]
    public async Task Una_lectura_superada_mientras_espera_turno_no_llega_a_pedirse()
    {
        var primera = Retenida();
        _doble.Leer = numero => numero == 1
            ? primera.Task
            : Task.FromResult<PanoramaContratosTec?>(Panorama(Contrato(EstadoContratoTec.Activo, centro: "Almacén Marín")));
        var panel = Panel(null);
        panel.Render(p => p.Add(c => c.EntidadId, OtroContratoId));
        panel.Render(p => p.Add(c => c.EntidadId, ContratoId));

        await EntregarAsync(panel, () => primera.SetResult(null));

        panel.WaitForAssertion(() => panel.Find("h2").TextContent.Should().Be("Almacén Marín"));
        _doble.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Un_cambio_de_identidad_durante_la_lectura_descarta_la_respuesta_pedida_con_la_anterior()
    {
        var (primera, segunda, segundaPedida) = DosLecturasRetenidas();
        var panel = Panel(null);

        await panel.InvokeAsync(() => _identidad.Cambiar(Roles.Consulta));
        await EntregarAsync(panel, () => primera.SetResult(Panorama(Contrato(EstadoContratoTec.Activo))));
        await segundaPedida.WaitAsync(TimeSpan.FromSeconds(10));

        panel.FindComponents<EstadoCargando>().Should().ContainSingle();
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("Conservas");

        segunda.SetResult(Panorama(Contrato(EstadoContratoTec.Activo, centro: "Almacén Marín")));
        panel.WaitForAssertion(() => panel.Find("h2").TextContent.Should().Be("Almacén Marín"));
        _doble.Lecturas.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_otra_identidad_los_datos_leidos_no_reaparecen_si_la_nueva_lectura_falla_o_no_trae_el_contrato(bool falla)
    {
        var (primera, segunda, segundaPedida) = DosLecturasRetenidas();
        primera.SetResult(Panorama(Contrato(EstadoContratoTec.Activo)));
        var panel = Panel(null);
        panel.Markup.Should().Contain("Fábrica Vigo Bouzas");

        await panel.InvokeAsync(() => _identidad.Cambiar(Roles.Consulta));
        await segundaPedida.WaitAsync(TimeSpan.FromSeconds(10));
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("Conservas");
        if (falla) segunda.SetException(new InvalidOperationException("caída"));
        else segunda.SetResult(null);

        panel.WaitForAssertion(() =>
        {
            if (falla) panel.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
            else panel.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
        });
        panel.Markup.Should().NotContain("Fábrica Vigo Bouzas").And.NotContain("Conservas");
    }

    [Fact]
    public async Task Una_lectura_vigente_cancelada_se_dice_como_error_y_Reintentar_vuelve_a_leer()
    {
        var pendiente = Retenida();
        _doble.Leer = numero => numero == 1 ? pendiente.Task : Task.FromResult<PanoramaContratosTec?>(Panorama(Contrato(EstadoContratoTec.Activo)));
        var panel = Panel(null);

        await EntregarAsync(panel, () => pendiente.SetCanceled());

        panel.FindComponents<EstadoCargando>().Should().BeEmpty();
        panel.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
        await PulsarAsync(Boton(panel.Find(".estado-vacio"), "Reintentar"));
        panel.Find("h2").TextContent.Should().Be("Fábrica Vigo Bouzas");
    }

    // ------------------------------------------------------------ Textos

    [Theory]
    [InlineData("es-ES", "Vista rápida", "Confirmación por la Empresa contratista", "La fecha de fin ya ha pasado")]
    [InlineData("ca-ES", "Vista ràpida", "Confirmació per l'Empresa contractista", "La data de finalització ja ha passat")]
    public void La_lista_y_el_panel_hablan_los_dos_idiomas(string cultura, string boton, string confirmacion, string motivo)
    {
        using var _ = new CulturaTemporal(cultura);
        var lista = Lista(Contrato(EstadoContratoTec.Activo, DiaDeNegocio.Hoy().AddDays(-1)));
        var panel = Render<ContratoRecibidoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));

        Fila(lista).QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Equal(boton);
        Motivo(Fila(lista)).Should().Be(motivo);
        panel.Find("[data-pieza=vista-datos]").TextContent.Should().Contain(confirmacion).And.Contain(motivo);

        // Sin recurso de reserva: una clave que falte en catalán no se da por buena con el texto castellano.
        var propios = new System.Resources.ResourceManager(typeof(TextosVistaContratoRecibido)).GetResourceSet(
            cultura == "es-ES" ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.GetCultureInfo(cultura),
            createIfNotExists: true, tryParents: false)!;
        var textos = Services.GetRequiredService<IStringLocalizer<TextosVistaContratoRecibido>>();
        foreach (var clave in (string[])["Rotulo", "VistaRapida", "VistaRapidaAria", "Confirmacion", "MotivoFinPasado"])
        {
            propios.GetString(clave).Should().NotBeNullOrWhiteSpace(clave);
            textos[clave].Value.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
        }
    }

    // ------------------------------------------------------------ Dobles

    private sealed class ContratosDoble : IContratosAccesoTenantTec
    {
        public PanoramaContratosTec? Panorama { get; set; }
        public bool FallaAlCargar { get; set; }
        public Task<PanoramaContratosTec?>? Retenida { get; set; }
        /// <summary>Lo que se leerá después de decidir.</summary>
        public Func<PanoramaContratosTec>? AlDecidir { get; set; }
        public bool Incierta { get; set; }
        /// <summary>Responde cada lectura según su número, desde 1.</summary>
        public Func<int, Task<PanoramaContratosTec?>>? Leer { get; set; }
        public int Lecturas { get; private set; }

        public Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default)
        {
            Lecturas++;
            if (Leer is { } leer) return leer(Lecturas);
            return Retenida ?? (FallaAlCargar ? throw new InvalidOperationException("caída") : Task.FromResult(Panorama));
        }

        public Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default) => Decidir();

        public Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default) => Decidir();

        private Task<RespuestaDecisionTec> Decidir()
        {
            if (AlDecidir is { } siguiente) Panorama = siguiente();
            if (Incierta) throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
            return Task.FromResult(new RespuestaDecisionTec(ResultadoAccionTec.Hecho, ContratosAceptados: 1));
        }
    }

    private sealed class AvisoDoble(Func<ResultadoAccionTec> confirmar) : IAvisoContratoTenantTec
    {
        public bool Disponible => true;

        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AvisoContratoTec>>(
            [new(ClienteId, "Conservas Rías Altas S.A.", "CR", null, null, 1, null, null, null, null, [], null, null, TienePendientes: true)]);

        public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default) => Task.FromResult(confirmar());
    }

    private sealed class RolCambiante : AuthenticationStateProvider
    {
        private string _rol = Roles.GestorCae;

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

    /// <summary>El aviso de «no disponible» consulta los Clientes autorizados y tolera que la consulta falle.</summary>
    private sealed class MediadorSinRespuesta : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
