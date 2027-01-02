using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El SelectorMultiple es compartido (Empresas, Subcontratas, Asignación masiva...). Estos tests fijan
/// que, sin el concepto nuevo de «relacionados» (D-20), «Solo mostrar relacionados» sigue
/// significando «solo los ya marcados».
/// </summary>
public class SelectorMultipleSoloRelacionadosTests : BunitContext
{
    public SelectorMultipleSoloRelacionadosTests() => Services.AddLocalization();

    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    private IRenderedComponent<SelectorMultiple> Renderizar(IReadOnlySet<Guid>? relacionados = null) =>
        Render<SelectorMultiple>(p => p
            .Add(c => c.Elementos, [new ElementoSeleccionable(A, "Alfa"), new ElementoSeleccionable(B, "Beta"), new ElementoSeleccionable(C, "Gamma")])
            .Add(c => c.Seleccionados, new HashSet<Guid> { B })
            .Add(c => c.Relacionados, relacionados));

    private static string[] Listados(IRenderedComponent<SelectorMultiple> cut) =>
        cut.FindAll(".lista-seleccion-multiple label").Select(l => l.TextContent.Trim()).ToArray();

    [Fact]
    public void El_grupo_toma_su_nombre_del_rotulo_y_el_buscador_tiene_el_suyo()
    {
        var cut = Render<SelectorMultiple>(p => p
            .Add(c => c.Etiqueta, "Empresas")
            .Add(c => c.Elementos, [new ElementoSeleccionable(A, "Alfa")]));

        var idRotulo = cut.Find("[role=group]").GetAttribute("aria-labelledby");
        cut.Find($"#{idRotulo}").TextContent.Should().Be("Empresas");
        cut.Find("input[placeholder='Buscar…']").GetAttribute("aria-label").Should().Be("Buscar en la lista");
    }

    [Fact]
    public async Task Por_defecto_solo_relacionados_muestra_solo_los_marcados()
    {
        var cut = Renderizar();
        Listados(cut).Should().HaveCount(3, "barrera: sin marcar el filtro se ve todo");

        await cut.Find(".selector-multiple-controles input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });

        Listados(cut).Should().Equal("Beta");
    }

    [Fact]
    public async Task Con_conjunto_de_relacionados_muestra_relacionados_mas_marcados()
    {
        var cut = Renderizar(new HashSet<Guid> { A });

        await cut.Find(".selector-multiple-controles input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });

        Listados(cut).Should().BeEquivalentTo("Alfa", "Beta");
    }

    [Fact]
    public async Task Buscar_filtra_sin_mayusculas_ni_tildes_como_el_combobox_del_kit()
    {
        var cut = Render<SelectorMultiple>(p => p
            .Add(c => c.Elementos, [new ElementoSeleccionable(A, "Construcción Peñíscola"), new ElementoSeleccionable(B, "Beta")]));

        await cut.InvokeAsync(() => cut.FindComponent<CampoTexto>().Instance.ValorChanged.InvokeAsync("construccion peniscola"));

        Listados(cut).Should().Equal("Construcción Peñíscola");
    }

    // ---- Paginación: 20 por defecto, que es lo que dan por supuesto los demás consumidores -----------------------------------

    private static IReadOnlyList<ElementoSeleccionable> Elementos(int cuantos) =>
        Enumerable.Range(1, cuantos).Select(i => new ElementoSeleccionable(Guid.NewGuid(), $"Tipo {i:000}")).ToList();

    [Fact]
    public void Por_defecto_pagina_de_20_en_20_y_con_25_elementos_hay_paginador_y_20_casillas()
    {
        var cut = Render<SelectorMultiple>(p => p.Add(c => c.Elementos, Elementos(25)));

        Listados(cut).Should().HaveCount(20);
        cut.FindComponents<PaginadorSimple>().Should().ContainSingle();
        cut.FindAll("[data-marcar-pagina]").Should().BeEmpty();
    }

    [Fact]
    public async Task Marcar_pagina_emite_un_solo_lote_con_los_visibles_que_quedan_por_marcar()
    {
        var elementos = Elementos(25);
        var lotes = new List<IReadOnlyList<Guid>>();
        var cut = Render<SelectorMultiple>(p => p
            .Add(c => c.Elementos, elementos)
            .Add(c => c.Seleccionados, new HashSet<Guid> { elementos[20].Id })
            .Add(c => c.Bloqueados, new HashSet<Guid> { elementos[21].Id })
            .Add(c => c.OnMarcarPagina, (IReadOnlyList<Guid> ids) => lotes.Add(ids)));

        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));
        cut.Find("[data-marcar-pagina]").Click();
        lotes.Should().ContainSingle();
        lotes[0].Should().Equal(elementos.Skip(22).Select(e => e.Id));

        await cut.InvokeAsync(() => cut.FindComponent<CampoTexto>().Instance.ValorChanged.InvokeAsync("Tipo 003"));
        cut.Find("[data-marcar-pagina]").Click();
        lotes.Should().HaveCount(2);
        lotes[1].Should().Equal(elementos[2].Id);
    }

    [Fact]
    public void Con_ItemsPorPagina_enorme_no_pagina_y_lista_todo()
    {
        var cut = Render<SelectorMultiple>(p => p
            .Add(c => c.Elementos, Elementos(87))
            .Add(c => c.ItemsPorPagina, int.MaxValue));

        Listados(cut).Should().HaveCount(87);
        cut.FindComponents<PaginadorSimple>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Con_ItemsPorPagina_no_positivo_no_lanza_y_trata_la_pagina_como_de_un_elemento(int itemsPorPagina)
    {
        var cut = Render<SelectorMultiple>(p => p
            .Add(c => c.Elementos, Elementos(3))
            .Add(c => c.ItemsPorPagina, itemsPorPagina));

        Listados(cut).Should().HaveCount(1);
    }
}
