using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El esqueleto de carga no debe verse en cargas rápidas: una carga que termina
/// en unos milisegundos, con un esqueleto que aparece y desaparece en un
/// fotograma, se lee como un fallo. El retardo es CSS puro (una animación de
/// opacidad con <c>animation-delay</c> sobre <c>.esqueleto-lista</c>), sin
/// temporizadores en C#.
/// <para>
/// Lo que estos tests observan: el contrato del marcado (la clase que lleva el
/// retardo, <c>aria-busy</c>, las filas) y que la hoja de estilos del componente
/// declara el retardo y apaga el brillo con <c>prefers-reduced-motion</c>.
/// Lo que NO observan: que el destello desaparezca. bUnit no aplica CSS; eso
/// se mide en el navegador (tiempo visible del esqueleto antes y después).
/// </para>
/// </summary>
public class EstadoCargandoTests : BunitContext
{
    public EstadoCargandoTests() => Services.AddLocalization();

    [Fact]
    public void El_esqueleto_sale_como_region_ocupada_con_su_clase_de_retardo()
    {
        var cut = Render<EstadoCargando>();

        var lista = cut.Find(".esqueleto-lista");
        lista.GetAttribute("aria-busy").Should().Be("true");
        lista.GetAttribute("aria-hidden").Should().Be("true", "son barras de dibujo: lo que se lee es el estado de al lado");
        lista.HasAttribute("aria-label").Should().BeFalse("un rótulo en un div sin papel no se anuncia");
    }

    /// <summary>Dentro de una región <c>aria-busy</c> el lector de pantalla puede callarse el anuncio hasta que la carga termine.</summary>
    [Fact]
    public void El_texto_de_estado_va_fuera_de_la_region_ocupada()
    {
        var lista = Render<EstadoCargando>().Find("[role=status]");
        var bloque = Render<Esqueleto>().Find("[role=status]");

        lista.TextContent.Should().Be("Cargando…");
        lista.Closest("[aria-busy]").Should().BeNull();
        bloque.TextContent.Should().Be("Cargando…");
        bloque.Closest("[aria-busy]").Should().BeNull();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(3)]
    public void Pinta_tantas_filas_como_se_piden(int filas)
    {
        var cut = Render<EstadoCargando>(p => p.Add(c => c.Filas, filas));

        cut.FindAll(".esqueleto-fila").Should().HaveCount(filas);
    }

    /// <summary>
    /// Hay pantallas que ya ponen su propio <c>role="status"</c> justo detrás del esqueleto. bUnit no aplica CSS: aquí se fija la
    /// regla y el orden de los elementos del que depende.
    /// </summary>
    [Fact]
    public void Con_un_texto_de_estado_propio_detras_el_del_kit_se_oculta()
    {
        File.ReadAllText(RutaDelComponente("EstadoCargando.razor.css"))
            .Should().MatchRegex(@"\.esqueleto-anuncio:has\(\+ \.esqueleto-lista \+ \[role=""status""\]\)\s*\{\s*display:\s*none");

        var anuncio = Render<EstadoCargando>().Find(".esqueleto-anuncio");
        anuncio.NextElementSibling!.ClassList.Should().Contain("esqueleto-lista");
        anuncio.NextElementSibling.NextElementSibling.Should().BeNull("lo siguiente tiene que ser lo que ponga la pantalla");
    }

    [Fact]
    public void La_hoja_del_componente_retrasa_la_aparicion_y_apaga_el_brillo_sin_movimiento()
    {
        var css = File.ReadAllText(RutaDelComponente("EstadoCargando.razor.css"));

        // El retardo vive en la propia lista, con relleno "both": transparente
        // antes de que venza, opaca después.
        css.Should().MatchRegex(@"\.esqueleto-lista\s*\{[^}]*animation:\s*esqueleto-aparece\s+0s\s+linear\s+200ms\s+both");
        css.Should().MatchRegex(@"@keyframes\s+esqueleto-aparece\s*\{\s*from\s*\{\s*opacity:\s*0");
        // Con movimiento reducido se apaga el brillo (no el retardo).
        css.Should().MatchRegex(@"@media\s*\(prefers-reduced-motion:\s*reduce\)\s*\{\s*\.esqueleto-fila\s*\{\s*animation:\s*none");
    }

    private static string RutaDelComponente(string fichero)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio para leer la hoja de estilos del componente");
        return Path.Combine(dir!, "src", "CaeManager.Web", "Components", "DesignSystem", fichero);
    }
}
