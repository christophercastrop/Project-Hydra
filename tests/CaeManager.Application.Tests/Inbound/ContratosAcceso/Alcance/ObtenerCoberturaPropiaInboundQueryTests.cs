using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Alcance;
using CaeManager.Application.Tests.Clientes;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso.Alcance;

public class ObtenerCoberturaPropiaInboundQueryTests
{
    [Theory]
    [InlineData(CapacidadInbound.LeerInbound, true)]
    [InlineData(null, false)]
    public async Task Sin_la_capacidad_de_leer_Inbound_no_alcanza_nada(CapacidadInbound? concedida, bool alcanza)
    {
        var handler = new ObtenerCoberturaPropiaInboundQueryHandler(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), new SoloCon(concedida));

        var cobertura = await handler.Handle(new ObtenerCoberturaPropiaInboundQuery(), CancellationToken.None);

        cobertura.Should().Be(alcanza ? cobertura with { SinRecorte = true, TenantEntero = true } : CoberturaDeAlcance.Ninguna);
    }

    private sealed class SoloCon(CapacidadInbound? concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }
}