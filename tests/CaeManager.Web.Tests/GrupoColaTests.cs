using Bunit;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaAgrupada;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Bandeja.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// GrupoColaDto agrupa por Cliente/Empresa, nunca por Centro (ver
/// ObtenerBandejaAgrupadaQueryHandler.ClaveGrupo) — un grupo real con
/// muchos trabajadores puede pertenecer a Centros distintos. El truncado
/// (decisión de producto 2026-08-17) corta por TRABAJADOR y solo enlaza a
/// un Centro concreto cuando todos los ocultos comparten el mismo; si no,
/// cae a un enlace genérico a Mi trabajo.
/// </summary>
public class GrupoColaTests : BunitContext
{
    public GrupoColaTests()
    {
        Services.AddSingleton<ContextWorkspaceService>();
        Services.AddSingleton<ToastService>();
        Services.AddLocalization();
        // TextoFechaCopiable (dentro de PanelResolverItem) importa clipboard.js
        // en OnAfterRenderAsync — no hay nada que copiar en este test, así que
        // basta con dejar pasar la importación en vez de mockear el módulo entero.
        JSInterop.SetupModule("./js/clipboard.js");
    }

    private static ItemBandejaDto Item(int n, Guid centroId) => new(
        Id: $"item-{n}", Tipo: TipoItemBandeja.RequisitoPendiente, Titulo: $"PSS firmado — Trabajador {n}",
        Subtitulo: "Centro X", Fecha: null, TrabajadorId: Guid.NewGuid(), CentroId: centroId,
        DocumentoId: null, TipoDocumentoId: Guid.NewGuid(), RequisitoId: null,
        TrabajadorNombre: $"Trabajador {n}");

    /// <summary>La cola de Inicio (compacta) y la de Alertas usan la misma tarjeta: las dos dicen el Centro que adelanta la fecha.</summary>
    [Theory]
    [InlineData(true, ".grupo-cola-fila-compacta-fecha")]
    [InlineData(false, ".panel-resolver-item-fecha")]
    public void La_fecha_dice_el_Centro_que_la_adelanta(bool compacto, string selector)
    {
        var fecha = new DateOnly(2027, 1, 15);
        var item = Item(1, Guid.NewGuid()) with
        {
            Tipo = TipoItemBandeja.Vencido,
            Fecha = fecha,
            DocumentoId = Guid.NewGuid(),
            Adelanto = new(null, [new(Guid.NewGuid(), "Planta Norte", fecha, Guid.NewGuid()), new(Guid.NewGuid(), "Planta Sur", fecha, Guid.NewGuid())])
        };

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, new GrupoColaDto("cliente-1", "Cliente X", true, [item]))
            .Add(c => c.ExpandidaPorDefecto, true).Add(c => c.Compacto, compacto));

        cut.Find(selector).TextContent.Should().Contain("15/01");
        cut.FindAll($"{selector} .vencimiento-centros-linea").Select(e => e.TextContent)
            .Should().Equal("en Planta Norte y 1 Centro más", "Vencimiento del documento sin confirmar");
    }

    [Fact]
    public void Trunca_a_partir_del_sexto_trabajador_con_enlace_al_centro_unico()
    {
        var centroId = Guid.NewGuid();
        var items = Enumerable.Range(1, 7).Select(n => Item(n, centroId)).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo).Add(c => c.ExpandidaPorDefecto, true));

        cut.FindAll(".grupo-cola-subcabecera-trabajador").Should().HaveCount(5);
        var enlace = cut.Find(".grupo-cola-truncado a");
        enlace.TextContent.Should().Contain("Ver 2 trabajadores más en este Centro");
        enlace.GetAttribute("href").Should().Be($"/centros/{centroId}");
    }

    /// <summary>
    /// «vencidos» solo cuenta lo que venció en TALVEG: un documento que nunca se aportó es «faltante», un Trabajador sin acceso
    /// es un «bloqueo de acceso» y lo que venció en la plataforma CAE se rotula aparte, aunque los cuatro sean rojos. Antes
    /// salían juntos como «N vencidos», con otra cifra que Inicio y Alertas.
    /// </summary>
    [Fact]
    public void Los_faltantes_y_los_bloqueos_no_se_cuentan_como_vencidos()
    {
        var centroId = Guid.NewGuid();
        ItemBandejaDto De(TipoItemBandeja tipo, int n) => Item(n, centroId) with { Id = $"{tipo}-{n}", Tipo = tipo };
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true,
            [De(TipoItemBandeja.Vencido, 1), De(TipoItemBandeja.Faltante, 2), De(TipoItemBandeja.Faltante, 3),
             De(TipoItemBandeja.RequisitoPendiente, 4), De(TipoItemBandeja.PlataformaVencida, 5)]);

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo));

        var cabecera = System.Text.RegularExpressions.Regex.Replace(cut.Find(".grupo-cola-cabecera").TextContent, @"\s+", " ");
        cabecera.Should().Contain("1 vencido").And.Contain("2 faltantes").And.Contain("1 bloqueo de acceso")
            .And.Contain("1 vencido en la plataforma");
        cabecera.Should().NotContain("vencidos");
    }

    /// <summary>La Bandeja carga con los grupos plegados: un j/k que enfoca una tarjeta de un grupo plegado lo abre, no deja el foco escondido.</summary>
    [Fact]
    public void IdEnfocado_dentro_de_un_grupo_plegado_lo_despliega()
    {
        var centroId = Guid.NewGuid();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, [Item(1, centroId), Item(2, centroId)]);
        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo));
        cut.Find(".grupo-cola-cabecera").GetAttribute("aria-expanded").Should().Be("false");

        cut.Render(p => p.Add(c => c.IdEnfocado, "item-2"));

        cut.Find(".grupo-cola-cabecera").GetAttribute("aria-expanded").Should().Be("true");
    }

    /// <summary>Revisión 1:1 del 2026-10-21: el grupo de un Cliente empresarial y el de la propia Empresa no se confunden en «Requiere atención».</summary>
    [Theory]
    [InlineData("cliente-1", "Cliente · 1 pendiente · 1 trabajador")]
    [InlineData("empresa-1", "Empresa · 1 pendiente · 1 trabajador")]
    public void El_resumen_del_grupo_dice_si_es_un_Cliente_empresarial_o_la_propia_Empresa(string grupoId, string esperado)
    {
        var grupo = new GrupoColaDto(grupoId, "Servicios Técnicos Orvelta", false, [Item(1, Guid.NewGuid())]);

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo));

        cut.Find(".grupo-cola-resumen").TextContent.Should().Be(esperado);
    }

    [Fact]
    public void Sin_centro_comun_entre_los_ocultos_enlaza_a_mi_trabajo()
    {
        // Cada Item recibe su propio Guid.NewGuid() — los dos ocultos (6º y 7º)
        // acaban con Centros distintos entre sí, sin necesidad de forzarlo.
        var items = Enumerable.Range(1, 7).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo).Add(c => c.ExpandidaPorDefecto, true));

        var enlace = cut.Find(".grupo-cola-truncado a");
        enlace.TextContent.Should().Contain("Ver 2 trabajadores más en Mi trabajo");
        enlace.GetAttribute("href").Should().Be("/bandeja");
    }

    [Fact]
    public void No_trunca_con_cinco_trabajadores_o_menos()
    {
        var items = Enumerable.Range(1, 5).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p.Add(c => c.Grupo, grupo).Add(c => c.ExpandidaPorDefecto, true));

        cut.FindAll(".grupo-cola-subcabecera-trabajador").Should().HaveCount(5);
        cut.FindAll(".grupo-cola-truncado").Should().BeEmpty();
    }

    /// <summary>
    /// U-1 (plan nocturno 2026-09-02): PaginarPorGrupo (opt-in, /bandeja lo
    /// activa) sustituye el truncado + "ver más" por un PaginadorSimple in
    /// situ — sin este parámetro (el caso de Inicio, no probado aquí de
    /// nuevo) el comportamiento de arriba no cambia.
    /// </summary>
    [Fact]
    public async Task PaginarPorGrupo_sustituye_el_truncado_por_un_paginador_y_avanza_la_pagina()
    {
        var items = Enumerable.Range(1, 7).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p
            .Add(c => c.Grupo, grupo)
            .Add(c => c.ExpandidaPorDefecto, true)
            .Add(c => c.PaginarPorGrupo, true));

        cut.FindAll(".grupo-cola-truncado").Should().BeEmpty("con PaginarPorGrupo no se usa el enlace \"ver más\"");
        cut.FindAll(".grupo-cola-subcabecera-trabajador").Should().HaveCount(5, "MaximoTrabajadoresVisibles sigue siendo el tamaño de página");
        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 1 de 2");

        var siguiente = cut.FindAll("button").Single(b => b.TextContent.Contains("Siguiente"));
        await siguiente.ClickAsync();

        cut.FindAll(".grupo-cola-subcabecera-trabajador").Should().HaveCount(2, "la segunda página solo tiene los 2 trabajadores restantes");
    }

    /// <summary>
    /// Defecto real (leyendo código, 2026-09-12): j/k en Bandeja.razor.cs
    /// recorren TODOS los ItemsFiltrados, ajenos a que PaginarPorGrupo solo
    /// pinta los 5 primeros trabajadores de cada Empresa — sin el salto de
    /// página, IdEnfocado puede apuntar a una fila que esta tarjeta no ha
    /// pintado nunca, y el gestor CAE no ve dónde está el foco.
    /// </summary>
    [Fact]
    public void IdEnfocado_fuera_de_la_pagina_visible_hace_saltar_a_la_pagina_que_lo_contiene()
    {
        var items = Enumerable.Range(1, 7).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p
            .Add(c => c.Grupo, grupo)
            .Add(c => c.ExpandidaPorDefecto, true)
            .Add(c => c.PaginarPorGrupo, true));

        cut.FindAll(".panel-resolver-item-enfocado").Should().BeEmpty("todavía no hay foco");

        // item-7 es el 7º trabajador (uno por item, ver Item()) — en la
        // página 2, fuera de los 5 que la página 1 pinta.
        cut.Render(p => p.Add(c => c.IdEnfocado, "item-7"));

        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 2 de 2",
            "sin el salto, item-7 se queda en una página que PaginarPorGrupo nunca pinta");
        cut.FindAll(".panel-resolver-item-enfocado").Should().HaveCount(1);
        cut.FindAll(".grupo-cola-subcabecera-trabajador").Should().Contain(e => e.TextContent == "Trabajador 7");
    }

    /// <summary>
    /// El salto solo ocurre cuando IdEnfocado CAMBIA — si el gestor CAE pagina
    /// a mano después (sin volver a tocar j/k), ese clic no se revierte solo
    /// en el siguiente render porque IdEnfocado sigue siendo el mismo.
    /// </summary>
    [Fact]
    public async Task Paginar_a_mano_tras_el_salto_no_se_revierte_sin_un_nuevo_cambio_de_foco()
    {
        var items = Enumerable.Range(1, 7).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p
            .Add(c => c.Grupo, grupo)
            .Add(c => c.ExpandidaPorDefecto, true)
            .Add(c => c.PaginarPorGrupo, true)
            .Add(c => c.IdEnfocado, "item-7"));

        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 2 de 2");

        var anterior = cut.FindAll("button").Single(b => b.TextContent.Contains("Anterior"));
        await anterior.ClickAsync();
        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 1 de 2");

        cut.Render();

        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 1 de 2",
            "IdEnfocado no cambió desde el salto — un render de más no debe deshacer el clic manual");
    }

    /// <summary>
    /// Con AgruparPorEmpresa cada Empresa pagina por su cuenta
    /// (_paginaPorEmpresa está indexado por ClaveEmpresa) — el salto de
    /// página tiene que tocar solo el paginador de la Empresa propietaria
    /// del foco, no el de las demás.
    /// </summary>
    [Fact]
    public void AgruparPorEmpresa_solo_salta_la_pagina_de_la_empresa_propietaria_del_foco()
    {
        var empresaAId = Guid.NewGuid();
        var empresaBId = Guid.NewGuid();
        var itemsA = Enumerable.Range(1, 7)
            .Select(n => Item(n, Guid.NewGuid()) with { EmpresaId = empresaAId, EmpresaNombre = "Empresa A" })
            .ToList();
        var itemsB = Enumerable.Range(1, 7)
            .Select(n => Item(n + 100, Guid.NewGuid()) with { EmpresaId = empresaBId, EmpresaNombre = "Empresa B" })
            .ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, [.. itemsA, .. itemsB]);

        var cut = Render<GrupoCola>(p => p
            .Add(c => c.Grupo, grupo)
            .Add(c => c.ExpandidaPorDefecto, true)
            .Add(c => c.AgruparPorEmpresa, true)
            .Add(c => c.PaginarPorGrupo, true));

        // GruposAnidados ordena por EmpresaNombre — "Empresa A" antes que
        // "Empresa B", así que el orden de los paginadores en el DOM coincide.
        cut.FindAll(".paginador-simple").Should().AllSatisfy(p => p.TextContent.Should().Contain("Página 1 de 2"));

        // item-107 es el 7º trabajador de Empresa B (n=7, id = n+100=107).
        cut.Render(p => p.Add(c => c.IdEnfocado, "item-107"));

        var paginadores = cut.FindAll(".paginador-simple");
        paginadores.Should().HaveCount(2);
        paginadores[0].TextContent.Should().Contain("Página 1 de 2", "Empresa A no tiene el foco");
        paginadores[1].TextContent.Should().Contain("Página 2 de 2", "Empresa B sí lo tiene y salta a la página de item-107");
    }

    /// <summary>
    /// Un IdEnfocado que pertenece a OTRO GrupoCola (otro Cliente/Empresa en
    /// Bandeja.razor) no debe tocar la paginación de este — el bucle de
    /// OnParametersSet recorre GruposAnidados sin encontrar coincidencia y
    /// tiene que salir sin modificar _paginaPorEmpresa.
    /// </summary>
    [Fact]
    public async Task IdEnfocado_de_otro_grupo_no_toca_la_paginacion_de_este()
    {
        var items = Enumerable.Range(1, 7).Select(n => Item(n, Guid.NewGuid())).ToList();
        var grupo = new GrupoColaDto("cliente-1", "Cliente X", true, items);

        var cut = Render<GrupoCola>(p => p
            .Add(c => c.Grupo, grupo)
            .Add(c => c.ExpandidaPorDefecto, true)
            .Add(c => c.PaginarPorGrupo, true));

        var siguiente = cut.FindAll("button").Single(b => b.TextContent.Contains("Siguiente"));
        await siguiente.ClickAsync();
        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 2 de 2");

        cut.Render(p => p.Add(c => c.IdEnfocado, "item-de-otro-grupo"));

        cut.Find(".paginador-simple").TextContent.Should().Contain("Página 2 de 2",
            "el foco es de otro GrupoCola — este no debe alterar su paginación manual");
    }
}
