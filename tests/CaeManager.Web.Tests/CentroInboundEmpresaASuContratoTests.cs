using Bunit;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.CentroInbound.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>De la Empresa contratista de un Trabajador, en «Aptos hoy», a su contrato de acceso.</summary>
public partial class CentroInboundPantallasTests
{
    private static TrabajadorAptoHoy ConContratoDeAcceso() =>
        Apto("Iván Bescós Lacasa", EstadoAptitudHoy.NoApto, "Seguro de responsabilidad civil") with
        {
            ContratoAccesoId = ContratoId,
            EmpresasContratistaIds = [EmpresaId],
        };

    [Fact]
    public async Task La_Empresa_contratista_de_un_Trabajador_lleva_a_su_contrato_de_acceso()
    {
        Preparar(aptos: [ConContratoDeAcceso(), Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.Apto)], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-pieza=aptos-hoy]").QuerySelectorAll("tbody a").Where(a => a.TextContent.Trim() == "Montajes Moncayo S.L.")
            .Should().ContainSingle().Which.GetAttribute("href").Should().Be($"/inbound/contratos/{ContratoId}");
    }

    [Fact]
    public async Task Sin_el_contrato_de_acceso_a_la_vista_la_Empresa_no_se_enlaza()
    {
        Preparar(aptos: [ConContratoDeAcceso()]);

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.FindAll("[data-pieza=aptos-hoy] tbody a[href^='/inbound/contratos/']").Should().BeEmpty();
    }
}
