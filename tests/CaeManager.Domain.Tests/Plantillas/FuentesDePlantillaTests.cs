using CaeManager.Domain.Plantillas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Plantillas;

/// <summary>Una fuente nueva se clasifica aquí; hasta entonces cuenta como si llevara datos del Cliente empresarial.</summary>
public class FuentesDePlantillaTests
{
    private static readonly FuenteDatoPlantilla[] ConDatosDelCliente =
    [
        FuenteDatoPlantilla.CentroNombre, FuenteDatoPlantilla.CentroDireccion, FuenteDatoPlantilla.ClienteRazonSocial,
        FuenteDatoPlantilla.ClienteCif, FuenteDatoPlantilla.Manual, FuenteDatoPlantilla.Constante,
    ];

    [Fact]
    public void Toda_fuente_esta_clasificada() =>
        FuentesDePlantilla.FuentesSinDatosDelCliente.Should().BeEquivalentTo(
            Enum.GetValues<FuenteDatoPlantilla>().Except(ConDatosDelCliente));
}
