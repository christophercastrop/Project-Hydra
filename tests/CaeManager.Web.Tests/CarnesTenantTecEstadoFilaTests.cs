using Bunit;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>La columna de estado de los carnés del Tenant TEC: <see cref="EstadoFila"/>, sin motivo.</summary>
public sealed class CarnesTenantTecEstadoFilaTests : BunitContext
{
    private static readonly DateOnly Fin = new(2026, 11, 24);

    public CarnesTenantTecEstadoFilaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
    }

    private static CarneTecDto Carne(bool disponible, DateOnly? primero, DateOnly? segundo) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Cliente Uno", Guid.NewGuid(), "Ana Pérez", "Soldadora", "Contratista Uno",
            [new("Centro Norte", null, primero), new("Centro Sur", null, segundo)], disponible,
            new DateTime(2026, 11, 23, 8, 30, 0, DateTimeKind.Utc), []);

    private IRenderedComponent<Credenciales> Abrir(CarneTecDto carne)
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new Doble([carne]));
        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        return cut;
    }

    private static AngleSharp.Dom.IElement CeldaEstado(IRenderedComponent<Credenciales> cut) => cut.Find("tbody td.col-estado");

    [Fact]
    public void El_filtro_de_Cliente_separa_dos_Clientes_con_el_mismo_nombre()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new Doble([Carne(true, Fin, Fin), Carne(true, Fin, Fin)]));
        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var pastilla = cut.FindComponent<PastillaFiltro>().Instance;
        pastilla.Opciones.Should().HaveCount(2);

        cut.InvokeAsync(() => pastilla.ValorChanged.InvokeAsync(pastilla.Opciones[0].Valor));

        cut.FindAll("tbody tr").Should().ContainSingle();
        cut.Find(".chip-filtro").TextContent.Trim().Should().Be("Cliente: Cliente Uno");
    }

    [Fact]
    public void El_carne_que_no_se_puede_usar_dice_que_hacer_sin_decir_por_que()
    {
        var cut = Abrir(Carne(false, Fin, Fin));

        cut.Find("tbody a[data-siguiente-paso]").GetAttribute("href").Should().Be("/inbound/requerimientos");
        cut.Find("[data-aviso-no-disponible]").TextContent.Should().Contain("revisa los requerimientos");
        cut.Find("tbody td.col-estado").TextContent.Trim().Should().Be("No disponible");
    }

    // En móvil la fila se recoloca como ficha (ListasInboundEnMovilCssTests): el CSS se apoya en estas clases y en el rótulo.
    [Theory]
    [InlineData(true, "button")]
    [InlineData(false, "a[data-siguiente-paso]")]
    public void La_fila_marca_la_celda_de_la_accion_para_recolocarla_en_movil(bool disponible, string accion)
    {
        var cut = Abrir(Carne(disponible, Fin, Fin));

        cut.Find("table").ClassList.Should().Contain("cr-tabla");
        cut.Find("tbody td.req-accion").QuerySelectorAll(accion).Should().ContainSingle();
        cut.FindAll("tbody td[data-rotulo]").Select(td => td.GetAttribute("data-rotulo"))
            .Should().Equal("Cliente", "Fecha de los datos");
    }

    [Fact]
    public void El_carne_disponible_no_enseña_siguiente_paso_y_el_filtro_sin_resultados_se_dice_y_se_quita()
    {
        var cut = Abrir(Carne(true, Fin, Fin));
        cut.FindAll("[data-siguiente-paso], [data-aviso-no-disponible]").Should().BeEmpty();

        cut.Find("input[type=search]").Input("nadie");
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().BeEmpty(), TimeSpan.FromSeconds(3));
        cut.Markup.Should().Contain("Nada coincide con los filtros.");

        cut.Find(".limpiar-filtros-barra").Click();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle(), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void La_columna_de_estado_lleva_col_estado_en_la_cabecera_y_en_la_celda()
    {
        var cut = Abrir(Carne(true, Fin, Fin));

        cut.Find("thead th.col-estado").TextContent.Should().Be("Estado");
        cut.FindAll("thead th").ToList().FindIndex(th => th.ClassList.Contains("col-estado")).Should().Be(
            cut.FindAll("tbody td").ToList().FindIndex(td => td.ClassList.Contains("col-estado")));
    }

    [Fact]
    public void El_carne_disponible_dice_la_validez_del_QR_como_estado_correcto_y_sin_pastilla()
    {
        var cut = Abrir(Carne(true, Fin, Fin));

        var estado = cut.FindComponent<EstadoFila>().Instance;
        estado.Correcto.Should().BeTrue();
        estado.Motivo.Should().BeNull();
        CeldaEstado(cut).QuerySelector("[data-pieza=estado-correcto]")!.TextContent.Trim().Should().Be("Si lo descargas hoy, vale hasta el 24/11/2026");
        CeldaEstado(cut).QuerySelectorAll(".badge, .estado-fila-motivo").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void El_carne_que_no_se_puede_usar_es_una_pastilla_neutra_sin_motivo(bool disponible, bool conFecha)
    {
        var fecha = conFecha ? Fin : (DateOnly?)null;
        var cut = Abrir(Carne(disponible, fecha, fecha));

        var estado = cut.FindComponent<EstadoFila>().Instance;
        estado.Correcto.Should().BeFalse();
        estado.Tono.Should().Be(TonoBadge.Neutro);
        estado.Motivo.Should().BeNull("un carné no disponible no dice por qué");
        CeldaEstado(cut).TextContent.Trim().Should().Be("No disponible");
        CeldaEstado(cut).QuerySelector(".badge").Should().NotBeNull();
        CeldaEstado(cut).QuerySelectorAll(".estado-fila-motivo, [data-pieza=estado-correcto]").Should().BeEmpty();
    }

    [Fact]
    public void Con_la_validez_por_Centro_la_celda_de_estado_queda_vacia_y_el_dato_va_en_la_columna_de_Centros()
    {
        var cut = Abrir(Carne(true, Fin, Fin.AddDays(1)));

        CeldaEstado(cut).TextContent.Trim().Should().BeEmpty();
        cut.FindComponents<EstadoFila>().Should().BeEmpty();
        cut.FindAll("tbody td")[2].TextContent.Should().Contain("24/11/2026").And.Contain("25/11/2026");
    }

    private sealed class Doble(IReadOnlyList<CarneTecDto> carnes) : ICarnesTenantTec
    {
        public Task<IReadOnlyList<CarneTecDto>> ListarAsync(bool firmarQr = true, CancellationToken ct = default) =>
            Task.FromResult(carnes);
    }
}
