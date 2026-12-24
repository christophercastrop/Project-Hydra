using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

public partial class ContratosAccesoPantallasTests
{
    private const string Informe = "[data-pieza=informe-cumplimiento]";

    // El informe se abre y se cierra desde «Más acciones» de la cabecera.
    private static async Task AlternarInformeAsync(IRenderedComponent<ContratosAccesoLista> cut, string opcion)
    {
        await cut.Find(".menu-acciones button").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").Single(b => b.TextContent.Trim() == opcion).ClickAsync(new MouseEventArgs());
        cut.WaitForState(() => cut.FindComponent<InformeCumplimientoContrato>().FindComponents<EstadoCargando>().Count == 0, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task El_informe_conserva_las_dos_Empresas_contratistas_y_distingue_los_totales_de_Centro_y_general()
    {
        var mediador = Preparar(Contrato());
        var primera = new RecuentoCumplimientoInbound(1, 2, 3, 4);
        var segunda = new RecuentoCumplimientoInbound(5, 6, 7, 8);
        var total = primera.Sumar(segunda);
        mediador.LeerInforme = () => new InformeCumplimientoInboundDto([
            new(CentroId, "Nave", [new(EmpresaId, "Montajes", primera), new(Guid.NewGuid(), null, segunda)], total),
            new(Guid.NewGuid(), "Taller", [new(EmpresaId, "Montajes", primera)], primera)
        ], total.Sumar(primera));

        var cut = Cargada(Render<ContratosAccesoLista>());
        mediador.Enviadas.OfType<ObtenerInformeCumplimientoInboundQuery>().Should().BeEmpty();
        await AlternarInformeAsync(cut, "Ver informe de cumplimiento");

        cut.Find(Informe).TextContent.Should().Contain("confirmada y vigente").And.Contain("no se recalculan")
            .And.Contain("requisitos obligatorios").And.Contain("por contrato")
            .And.Contain("dos contratos en el mismo Centro").And.Contain("cuentan en ambos")
            .And.Contain("cierra el informe y vuelve a abrirlo");
        cut.FindAll($"{Informe} tbody").Should().HaveCount(2);
        var filas = cut.FindAll($"{Informe} tbody:first-of-type tr");
        filas[0].TextContent.Should().Contain("Nave");
        filas[1].TextContent.Should().Contain("Montajes");
        filas[1].QuerySelectorAll("td").Select(c => c.TextContent).Should().Equal("1", "2", "3", "4", "4", "6");
        filas[2].TextContent.Should().Contain("Empresa no disponible");
        filas[2].QuerySelectorAll("td").Select(c => c.TextContent).Should().Equal("5", "6", "7", "8", "12", "14");
        filas[3].QuerySelectorAll("td").Select(c => c.TextContent).Should().Equal("6", "8", "10", "12", "16", "20");
        cut.Find($"{Informe} tfoot th").TextContent.Should().Be("Total del informe");
        cut.FindAll($"{Informe} tfoot td").Select(c => c.TextContent).Should().Equal("7", "10", "13", "16", "20", "26");
    }

    [Fact]
    public async Task El_fallo_permite_reintentar_y_el_informe_nulo_no_es_un_informe_vacio_ni_un_cero()
    {
        var mediador = Preparar(Contrato());
        mediador.LeerInforme = () => throw new InvalidOperationException("detalle interno");
        var cut = Cargada(Render<ContratosAccesoLista>());
        await AlternarInformeAsync(cut, "Ver informe de cumplimiento");
        cut.Find(Informe).TextContent.Should().Contain("No se ha podido leer").And.NotContain("detalle interno");
        mediador.LeerInforme = () => null;
        await cut.FindAll($"{Informe} button").Single(b => b.TextContent.Contains("Reintentar")).ClickAsync(new MouseEventArgs());
        cut.Find(Informe).TextContent.Should().Contain("no disponible").And.Contain("Valida vigente").And.NotContain("No hay datos que mostrar");
        cut.FindAll($"{Informe} table").Should().BeEmpty();

        mediador.LeerInforme = () => InformeCumplimientoInboundDto.Vacio;
        await AlternarInformeAsync(cut, "Ocultar informe de cumplimiento");
        cut.FindAll(Informe).Should().BeEmpty();
        await AlternarInformeAsync(cut, "Ver informe de cumplimiento");
        cut.Find(Informe).TextContent.Should().Contain("No hay datos que mostrar").And.NotContain("no disponible");
    }

    [Fact]
    public async Task El_informe_vacio_no_niega_que_haya_contratos_ni_revela_el_motivo()
    {
        var mediador = Preparar(Contrato());
        mediador.LeerInforme = () => InformeCumplimientoInboundDto.Vacio;
        var cut = Cargada(Render<ContratosAccesoLista>());
        await AlternarInformeAsync(cut, "Ver informe de cumplimiento");

        cut.Find(Informe).TextContent.Should().Contain("Los totales solo incluyen los datos que puedes consultar")
            .And.Contain("No hay datos que mostrar en el informe de hoy.")
            .And.NotContain("No hay Centros").And.NotContain("ValidarInbound").And.NotContain("Valida vigente");
        cut.FindAll($"{Informe} table").Should().BeEmpty();
    }
}
