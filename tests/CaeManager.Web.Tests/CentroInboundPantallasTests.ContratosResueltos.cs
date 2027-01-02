using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.CentroInbound;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public partial class CentroInboundPantallasTests
{
    [Fact]
    public async Task Aptos_hoy_no_toma_el_nombre_de_la_Empresa_de_un_contrato_de_otro_Centro()
    {
        Preparar(aptosDelBackend:
        [
            new AptoHoyDto(Guid.NewGuid(), "Ana", "****678Z", ContratoId, EmpresaId, TipoContratoAcceso.Recurrente,
                EstadoAptitudInbound.Apto, null, null, null, null)
        ]);
        var servicio = Services.GetRequiredService<IAptosHoyDelCentro>();
        var otro = Contrato() with { Id = Guid.NewGuid(), CentroId = Guid.NewGuid() };

        // La misma Empresa participa en ambos Centros. Su nombre del otro Centro llega primero.
        var filas = await servicio.ObtenerAsync(CentroId, contratosResueltos:
        [
            new(otro, "Nombre ajeno", null, null, null),
            new(Contrato(), "Nombre local", null, null, null)
        ]);

        var fila = filas!.Should().ContainSingle().Which;
        fila.EmpresaContratista.Should().Be("Nombre local");
        fila.EmpresasParaFiltrar.Should().Equal("Nombre local");
        _mediador.PeticionesContratos.Should().BeEmpty();
    }
}
