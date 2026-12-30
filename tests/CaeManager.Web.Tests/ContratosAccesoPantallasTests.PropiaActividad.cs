using Bunit;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public partial class ContratosAccesoPantallasTests
{
    [Fact]
    public void La_ficha_explica_como_resolver_la_propia_actividad_pendiente()
    {
        Preparar(Contrato(EstadoContratoAcceso.PendienteDeConfirmar) with { PropiaActividad = PropiaActividadContrato.NoLoSe });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        cut.FindAll(".inbound-aviso").Should().Contain(e => e.TextContent.Contains("Antes de activar el contrato"));
    }
}
