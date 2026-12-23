using AngleSharp.Dom;
using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace CaeManager.Web.Tests;

/// <summary>
/// La parte de componente del fundido entre pestañas (DDL-084). El movimiento lo hace
/// <c>js/pestanas-fundido.js</c> sobre el DOM y se prueba en un navegador
/// (<c>FundidoPestanasE2ETests</c>); aquí se fija lo que ese guion necesita del marcado y lo que el
/// componente no puede hacer: pintar el contenido dos veces.
/// </summary>
public class PestanasFundidoTests : BunitContext
{
    private static readonly IReadOnlyList<PestanaDefinicion> Definiciones =
        [new("datos", "Datos"), new("historial", "Historial")];

    private int _instancias;

    /// <summary>Contenido de consumidor que cuenta cuántas veces lo monta el componente.</summary>
    private sealed class Sonda : ComponentBase
    {
        [Parameter] public Action AlMontar { get; set; } = () => { };

        protected override void OnInitialized() => AlMontar();

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddMarkupContent(0, "<input id=\"campo-unico\" name=\"campo\" />");
    }

    private RenderFragment Contenido() => builder =>
    {
        builder.OpenComponent<Sonda>(0);
        builder.AddComponentParameter(1, nameof(Sonda.AlMontar), (Action)(() => _instancias++));
        builder.CloseComponent();
    };

    // Sin JSInterop.Mode = Loose a propósito: el componente no llama a JavaScript para fundir, así que un fallo del
    // guion o del circuito no puede dejar el panel a medias.
    private IRenderedComponent<Pestanas> Renderizar() => Render<Pestanas>(p => p
        .Add(x => x.Definiciones, Definiciones)
        .Add(x => x.PestanaActiva, "datos")
        .Add(x => x.ChildContent, Contenido()));

    private static string Senal(IRenderedComponent<Pestanas> vista) =>
        vista.Find("[role=tabpanel]").GetAttribute("aria-labelledby")!;

    [Fact]
    public void Al_cambiar_de_pestana_el_contenido_del_consumidor_se_pinta_una_sola_vez()
    {
        var vista = Renderizar();

        vista.Render(p => p.Add(x => x.PestanaActiva, "historial"));

        _instancias.Should().Be(1);
        vista.FindAll("#campo-unico").Should().ContainSingle();
        vista.Find(".pestanas-eco").Children.Should().BeEmpty();
    }

    [Fact]
    public void La_senal_del_fundido_solo_cambia_cuando_cambia_la_pestana()
    {
        var vista = Renderizar();
        var inicial = Senal(vista);

        vista.Render(p => p.Add(x => x.EtiquetaGrupo, "Otra etiqueta"));
        Senal(vista).Should().Be(inicial, "repintar sin cambiar de pestaña no puede fundir nada");

        vista.Render(p => p.Add(x => x.PestanaActiva, "historial"));
        Senal(vista).Should().NotBe(inicial);
        // El guion exige el mismo prefijo de instancia antes y después.
        Senal(vista).Split("-tab-")[0].Should().Be(inicial.Split("-tab-")[0]);
    }

    [Fact]
    public void Hay_un_solo_tabpanel_y_el_hueco_del_fundido_esta_vacio_e_inerte_detras_de_el()
    {
        var vista = Renderizar();

        vista.FindAll("[role=tabpanel]").Should().ContainSingle().Which.GetAttribute("tabindex").Should().Be("0");
        var hueco = vista.Find(".pestanas > .pestanas-eco");
        hueco.GetAttribute("aria-hidden").Should().Be("true");
        hueco.HasAttribute("inert").Should().BeTrue();
        hueco.ChildNodes.OfType<IElement>().Should().BeEmpty();
        hueco.PreviousElementSibling!.GetAttribute("role").Should().Be("tabpanel");
    }

    [Fact]
    public void La_aplicacion_carga_el_guion_del_fundido()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx"))
                                && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.sln")))
            raiz = raiz.Parent;

        raiz.Should().NotBeNull("se necesita la raíz del repositorio para leer App.razor");
        File.ReadAllText(Path.Combine(raiz!.FullName, "src", "CaeManager.Web", "Components", "App.razor"))
            .Should().Contain("js/pestanas-fundido.js");
    }
}
