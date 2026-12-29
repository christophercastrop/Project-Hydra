using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

public partial class ContratosAccesoPantallasTests
{
    [Fact]
    public async Task Al_cambiar_el_dia_pide_confirmar_de_nuevo_la_fecha_visible()
    {
        var reloj = new RelojCierre();
        using var flujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var mediador = Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        Task Pulsar() => cut.FindAll("button").Last(b => b.TextContent.Trim() == "Finalizar").ClickAsync(new MouseEventArgs());

        await Pulsar();
        cut.Markup.Should().Contain(ContratoAccesoUi.Fecha(new DateOnly(2026, 12, 28)));
        reloj.Ahora = reloj.Ahora.AddMinutes(1);
        await Pulsar();
        mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().BeEmpty();
        cut.Find("[data-pieza=error-accion]").TextContent.Should().Contain("vuelve a confirmar");
        var fecha = new DateOnly(2026, 12, 29);
        cut.Markup.Should().Contain(ContratoAccesoUi.Fecha(fecha));
        await Pulsar();
        mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle()
            .Which.FechaCierre.Should().Be(fecha);
    }

    private sealed class RelojCierre : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 12, 28, 22, 59, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Ahora;
    }
}
