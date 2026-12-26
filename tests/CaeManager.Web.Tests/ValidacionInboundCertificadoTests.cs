using Bunit;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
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
        cut.Find(".vd-acciones .vd-destino input").Change(false);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));

        await Pulsar(cut, "Validar documento");
        await cut.Find("[role=dialog] [data-confirma]").ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(l => l.StartsWith("validar"));
        cut.FindAll("#vd-conclusion").Should().BeEmpty();
        var acciones = cut.Find(".vd-acciones");
        acciones.QuerySelector("p.vd-ayuda")!.TextContent.Trim().Should().Be("Conclusión registrada.");
        // El certificado se descargó sin abrirlo en el visor: tampoco ahí se vuelve a pedir nada.
        cut.Find(".vdv-aviso p").TextContent.Trim().Should().Be("El certificado no se muestra hasta que lo abras.");
        cut.Markup.Should().NotContain("elige después").And.NotContain("elige la conclusión").And.NotContain("No apto");

        // La ayuda de atajos, abierta, tampoco.
        cut.Find(".vd-pie button").Click();
        cut.Markup.Should().NotContain("elige después").And.NotContain("elige la conclusión");
    }

    [Fact]
    public async Task Un_certificado_se_devuelve_por_sus_fechas_con_un_motivo_de_la_lista_y_sin_texto_libre()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { SoloConclusionAptitud = true, Propio = true, Paginas = [] });
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(
            new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Rechazado, Deshacible: false));
        var cut = RenderDetalle(IdA);
        cut.Find(".vd-acciones .vd-destino input").Change(false);
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Rechazar documento");

        await Pulsar(cut, "Devolver por las fechas");
        cut.FindAll("textarea").Should().BeEmpty();
        cut.FindAll("[data-devolucion] [data-motivo]").Select(b => b.GetAttribute("data-motivo")).Should().Equal(
            nameof(MotivoDevolucionCertificado.FechaEmision), nameof(MotivoDevolucionCertificado.FechaVencimiento),
            nameof(MotivoDevolucionCertificado.AmbasFechas));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Devolver por las fechas").HasAttribute("disabled").Should().BeTrue("falta el motivo");
        cut.Find("[data-motivo=FechaVencimiento]").Click();
        await Pulsar(cut, "Devolver por las fechas");

        var enviada = _servicio.Devoluciones.Should().ContainSingle().Subject;
        (enviada.Motivo, enviada.HuellaVista).Should().Be((MotivoDevolucionCertificado.FechaVencimiento, "huella"));
        cut.FindAll("[data-devolucion]").Should().BeEmpty();
        cut.FindAll("#vd-conclusion").Should().BeEmpty();
        cut.Find(".vd-acciones p.vd-ayuda").TextContent.Trim().Should().Be("Certificado devuelto a la Empresa contratista por sus fechas.");
        cut.Markup.Should().NotContain("Conclusión registrada");
    }

    [Fact]
    public async Task Devolver_y_validar_un_certificado_son_excluyentes()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { SoloConclusionAptitud = true, Paginas = [] });
        var cut = RenderDetalle(IdA);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));

        await Pulsar(cut, "Devolver por las fechas");
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty("devolver olvida la conclusión elegida");
        cut.Find("[data-motivo=AmbasFechas]").Click();
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));

        cut.FindAll("[data-motivo][aria-pressed=true]").Should().BeEmpty("elegir la conclusión olvida el motivo");
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_teclado_R_y_el_numero_devuelven_el_certificado()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { SoloConclusionAptitud = true, Paginas = [] });
        var cut = RenderDetalle(IdA);
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;

        foreach (var tecla in new[] { "r", "r", "3", "4", "r" })
            await cut.InvokeAsync(() => atajos.RecibirAtajo(tecla));

        _servicio.Devoluciones.Should().ContainSingle().Which.Motivo.Should().Be(MotivoDevolucionCertificado.AmbasFechas);
    }
}
