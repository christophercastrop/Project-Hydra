using Bunit;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Features.Inbound.Validacion;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Lo que dice la pantalla de un certificado de aptitud después de validarlo.</summary>
public partial class ValidacionInboundTests
{
    [Fact]
    public async Task El_certificado_validado_sin_pasar_al_siguiente_no_vuelve_a_pedir_la_conclusion_ni_la_ensena()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { SoloConclusionAptitud = true, Paginas = [] });
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(
            new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Validado, Deshacible: false));
        var cut = RenderDetalle(IdA);
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));

        await Pulsar(cut, "Validar documento");
        await cut.Find("[role=dialog] [data-confirma]").ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(l => l.StartsWith("validar"));
        cut.FindAll("#vd-conclusion").Should().BeEmpty();
        cut.Find("#vd-ayuda-fechas").TextContent.Should().Be("Son las fechas que constan en TALVEG.");
        var acciones = cut.Find(".vd-acciones");
        acciones.QuerySelector("p.vd-ayuda")!.TextContent.Trim().Should().Be("Conclusión registrada.");
        // El certificado se descargó sin abrirlo en el visor: tampoco ahí se vuelve a pedir nada.
        cut.Find(".vdv-aviso p").TextContent.Trim().Should().Be("El certificado no se muestra hasta que lo abras.");
        cut.Markup.Should().NotContain("elige después").And.NotContain("elige la conclusión").And.NotContain("No apto");

        // La ayuda de atajos, abierta, tampoco.
        cut.Find(".vd-pie button").Click();
        cut.Markup.Should().NotContain("elige después").And.NotContain("elige la conclusión");
    }
}
