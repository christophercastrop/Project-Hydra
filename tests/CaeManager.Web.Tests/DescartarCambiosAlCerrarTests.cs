using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// P1-E2b (decisión del propietario, 2026-09-26): cerrar un Drawer o un Modal con la X,
/// Escape o un clic en el fondo mientras su formulario tiene cambios sin guardar pregunta
/// «¿Descartar cambios?»; sin cambios, cierra directamente. Vive una sola vez en Drawer y
/// Modal: cada formulario solo les pasa su HayCambios.
/// </summary>
public class DescartarCambiosAlCerrarTests : BunitContext
{
    public enum Contenedor { Drawer, Modal }

    private const string Pregunta = "¿Descartar cambios?";

    public DescartarCambiosAlCerrarTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<TimeProvider>(_reloj);
    }

    private readonly RelojManual _reloj = new();

    private bool _visible = true;
    private bool _hayCambios;
    private bool _enCurso;
    private bool _laPantallaRechazaCerrar;

    private IRenderedComponent<IComponent> Renderizar(Contenedor contenedor) => contenedor switch
    {
        Contenedor.Drawer => Render<Drawer>(p => p
            .Add(x => x.Visible, _visible)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Nueva empresa")
            .Add(x => x.OperacionEnCurso, _enCurso)
            .Add(x => x.HayCambios, () => _hayCambios)
            .AddChildContent("<p>Formulario</p>")),
        _ => Render<Modal>(p => p
            .Add(x => x.Visible, _visible)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Guardar filtro")
            .Add(x => x.OperacionEnCurso, _enCurso)
            .Add(x => x.HayCambios, () => _hayCambios)
            .AddChildContent("<p>Formulario</p>")),
    };

    private static string Clase(Contenedor contenedor) => contenedor == Contenedor.Drawer ? "drawer" : "modal";

    /// <summary>Los tres gestos de cierre que no son una decisión explícita del formulario.</summary>
    public static TheoryData<Contenedor, string> Gestos() => new()
    {
        { Contenedor.Drawer, "x" }, { Contenedor.Drawer, "escape" }, { Contenedor.Drawer, "fondo" },
        { Contenedor.Modal, "x" }, { Contenedor.Modal, "escape" }, { Contenedor.Modal, "fondo" },
    };

    private static async Task CerrarConAsync(IRenderedComponent<IComponent> cut, Contenedor contenedor, string gesto)
    {
        var clase = Clase(contenedor);
        var panel = contenedor == Contenedor.Drawer ? ".drawer-panel" : ".modal-contenido";
        switch (gesto)
        {
            case "x":
                await cut.Find($".{clase}-cerrar").ClickAsync(new MouseEventArgs());
                break;
            case "escape":
                await cut.Find(panel).KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
                break;
            default:
                // El Drawer exige que el mousedown también empiece en el fondo (seleccionar texto no cierra).
                if (contenedor == Contenedor.Drawer)
                    await cut.Find($".{clase}-superposicion").MouseDownAsync(new MouseEventArgs());
                await cut.Find($".{clase}-superposicion").ClickAsync(new MouseEventArgs());
                break;
        }
    }

    private static bool Preguntando(IRenderedComponent<IComponent> cut) =>
        cut.FindAll("h2").Any(h => h.TextContent.Trim() == Pregunta);

    [Theory]
    [InlineData(Contenedor.Drawer, true)]
    [InlineData(Contenedor.Drawer, false)]
    [InlineData(Contenedor.Modal, true)]
    [InlineData(Contenedor.Modal, false)]
    public async Task Con_una_orden_en_curso_ningun_gesto_cierra_ni_pregunta(Contenedor contenedor, bool hayCambios)
    {
        _hayCambios = hayCambios;
        _enCurso = true;
        var cut = Renderizar(contenedor);

        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto - TimeSpan.FromMilliseconds(1));

        var x = cut.Find($".{Clase(contenedor)}-cerrar");
        x.GetAttribute("aria-disabled").Should().Be("true");
        x.HasAttribute("disabled").Should().BeFalse("deshabilitado perdería el foco");
        await CerrarConAsync(cut, contenedor, "x");
        await CerrarConAsync(cut, contenedor, "escape");
        await CerrarConAsync(cut, contenedor, "fondo");
        await cut.InvokeAsync(() => cut.Instance is Drawer drawer ? drawer.SolicitarCierreAsync() : ((Modal)cut.Instance).SolicitarCierreAsync());

        _visible.Should().BeTrue();
        cut.FindAll("h2").Should().ContainSingle("no pregunta nada");
    }

    [Theory]
    [InlineData(Contenedor.Drawer, true)]
    [InlineData(Contenedor.Drawer, false)]
    [InlineData(Contenedor.Modal, true)]
    [InlineData(Contenedor.Modal, false)]
    public async Task Si_la_orden_tarda_la_X_vuelve_y_avisa_de_que_puede_completarse(Contenedor contenedor, bool hayCambios)
    {
        _hayCambios = hayCambios;
        _enCurso = true;
        var cut = Renderizar(contenedor);

        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto);

        cut.Find($".{Clase(contenedor)}-cerrar").HasAttribute("aria-disabled").Should().BeFalse();
        await CerrarConAsync(cut, contenedor, "x");
        _visible.Should().BeTrue("antes se avisa");
        Preguntando(cut).Should().BeFalse("cerrar no descarta una orden ya enviada");
        cut.FindAll("h2").Should().Contain(h => h.TextContent.Trim() == "¿Cerrar sin esperar?");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cerrar sin esperar").ClickAsync(new MouseEventArgs());
        _visible.Should().BeFalse();
    }

    [Theory]
    [InlineData(Contenedor.Drawer)]
    [InlineData(Contenedor.Modal)]
    public async Task Al_terminar_la_orden_se_retira_el_aviso_y_la_siguiente_vuelve_a_esperar(Contenedor contenedor)
    {
        _enCurso = true;
        var cut = Renderizar(contenedor);
        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto);
        await CerrarConAsync(cut, contenedor, "x");
        cut.FindAll("h2").Should().HaveCount(2);

        PonerEnCurso(cut, false);
        cut.FindAll("h2").Should().ContainSingle("la orden terminó: el aviso ya no es cierto");
        _reloj.TemporizadoresVivos.Should().Be(0);

        PonerEnCurso(cut, true);
        cut.Find($".{Clase(contenedor)}-cerrar").GetAttribute("aria-disabled").Should().Be("true");
    }

    [Theory]
    [InlineData(Contenedor.Drawer)]
    [InlineData(Contenedor.Modal)]
    public async Task Si_la_pantalla_rechaza_cerrar_el_panel_se_oculta_y_vuelve_al_terminar_la_orden(Contenedor contenedor)
    {
        _enCurso = true;
        _laPantallaRechazaCerrar = true;
        var cut = Renderizar(contenedor);
        bool Oculto() => cut.Find($".{Clase(contenedor)}-superposicion").HasAttribute("hidden");
        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto);
        await CerrarConAsync(cut, contenedor, "x");
        Oculto().Should().BeFalse("todavía está preguntando");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cerrar sin esperar").ClickAsync(new MouseEventArgs());
        _visible.Should().BeTrue("la pantalla no deja cerrar mientras dura la orden");
        Oculto().Should().BeTrue("la salida ofrecida tiene que serlo");

        PonerEnCurso(cut, false);
        Oculto().Should().BeFalse("la orden terminó sin cerrar: hay algo que ver, por ejemplo un error");
    }

    [Fact]
    public void El_aviso_tardio_de_una_orden_anterior_no_abre_la_salida_de_la_siguiente()
    {
        var enCola = new List<Action>();
        using var espera = new EsperaDeCierre(Services, accion => { enCola.Add(accion); return Task.CompletedTask; });

        espera.Actualizar(true);
        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto);
        espera.Actualizar(false);
        espera.Actualizar(true);
        enCola.Should().ContainSingle().Which.Invoke();
        espera.Bloquea.Should().BeTrue("el aviso era de la orden anterior");

        _reloj.Avanzar(BotonConEspera.UmbralLentaPorDefecto);
        enCola[1].Invoke();
        espera.Bloquea.Should().BeFalse();
    }

    private static void PonerEnCurso(IRenderedComponent<IComponent> cut, bool enCurso)
    {
        if (cut is IRenderedComponent<Drawer> drawer)
            drawer.Render(p => p.Add(x => x.OperacionEnCurso, enCurso));
        else
            ((IRenderedComponent<Modal>)cut).Render(p => p.Add(x => x.OperacionEnCurso, enCurso));
    }

    [Theory]
    [InlineData(Contenedor.Drawer)]
    [InlineData(Contenedor.Modal)]
    public async Task Si_la_orden_empieza_con_la_pregunta_abierta_la_pregunta_se_retira(Contenedor contenedor)
    {
        _hayCambios = true;
        var cut = Renderizar(contenedor);
        await CerrarConAsync(cut, contenedor, "x");
        Preguntando(cut).Should().BeTrue();

        PonerEnCurso(cut, true);

        Preguntando(cut).Should().BeFalse();
        _visible.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Gestos))]
    public async Task Sin_cambios_cierra_directamente(Contenedor contenedor, string gesto)
    {
        var cut = Renderizar(contenedor);

        await CerrarConAsync(cut, contenedor, gesto);

        _visible.Should().BeFalse();
        Preguntando(cut).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Gestos))]
    public async Task Con_cambios_pregunta_y_seguir_editando_no_cierra(Contenedor contenedor, string gesto)
    {
        _hayCambios = true;
        var cut = Renderizar(contenedor);

        await CerrarConAsync(cut, contenedor, gesto);

        _visible.Should().BeTrue("con cambios sin guardar se pregunta antes de cerrar");
        Preguntando(cut).Should().BeTrue();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando").ClickAsync(new MouseEventArgs());

        _visible.Should().BeTrue();
        Preguntando(cut).Should().BeFalse();
    }

    [Theory]
    [InlineData(Contenedor.Drawer)]
    [InlineData(Contenedor.Modal)]
    public async Task Con_cambios_descartar_cierra(Contenedor contenedor)
    {
        _hayCambios = true;
        var cut = Renderizar(contenedor);

        await CerrarConAsync(cut, contenedor, "x");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());

        _visible.Should().BeFalse();
    }

    /// <summary>Escape sobre la propia pregunta es «seguir editando», no un segundo cierre.</summary>
    [Theory]
    [InlineData(Contenedor.Drawer)]
    [InlineData(Contenedor.Modal)]
    public async Task Escape_en_la_pregunta_sigue_editando(Contenedor contenedor)
    {
        _hayCambios = true;
        var cut = Renderizar(contenedor);
        await CerrarConAsync(cut, contenedor, "x");

        await cut.FindAll(".modal-contenido").Last().KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        _visible.Should().BeTrue();
        Preguntando(cut).Should().BeFalse();
    }

    /// <summary>Sin HayCambios (quien aún no lo pasa) el cierre es el de siempre.</summary>
    [Fact]
    public async Task Sin_HayCambios_la_X_cierra_como_siempre()
    {
        var cut = Render<Drawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Nueva empresa"));

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());

        _visible.Should().BeFalse();
    }

    /// <summary>Cerrado desde fuera mientras preguntaba: al reabrirlo no vuelve a aparecer la pregunta.</summary>
    [Fact]
    public async Task Cerrado_desde_fuera_mientras_pregunta_no_la_arrastra_al_reabrir()
    {
        _hayCambios = true;
        var cut = Render<Drawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Nueva empresa")
            .Add(x => x.HayCambios, () => _hayCambios));
        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());

        cut.Render(p => p.Add(x => x.Visible, false));
        cut.Render(p => p.Add(x => x.Visible, true));

        Preguntando(cut).Should().BeFalse();
    }

    /// <summary>Un Modal Bloqueante sigue sin cerrarse con Escape ni el fondo aunque haya cambios: tampoco pregunta.</summary>
    [Fact]
    public async Task Bloqueante_con_cambios_ni_cierra_ni_pregunta()
    {
        _hayCambios = true;
        var cut = Render<Modal>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Paso obligatorio")
            .Add(x => x.Bloqueante, true)
            .Add(x => x.HayCambios, () => _hayCambios));

        await cut.Find(".modal-contenido").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        await cut.Find(".modal-superposicion").ClickAsync(new MouseEventArgs());

        _visible.Should().BeTrue();
        Preguntando(cut).Should().BeFalse();
    }

    /// <summary>
    /// Con CerrarAlHacerClicFuera=false (p. ej. un guardado en curso) Escape y el fondo no
    /// cierran; la X sí se ofrece, y con cambios pregunta en vez de tirarlos.
    /// </summary>
    [Fact]
    public async Task Sin_cierre_por_fuera_Escape_no_hace_nada_y_la_X_pregunta()
    {
        _hayCambios = true;
        var cut = Render<Drawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => _visible = v || _laPantallaRechazaCerrar)
            .Add(x => x.Titulo, "Nueva empresa")
            .Add(x => x.CerrarAlHacerClicFuera, false)
            .Add(x => x.HayCambios, () => _hayCambios));

        await cut.Find(".drawer-panel").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Preguntando(cut).Should().BeFalse();

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        Preguntando(cut).Should().BeTrue();
        _visible.Should().BeTrue();
    }
}
