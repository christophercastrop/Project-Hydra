using CaeManager.Application.Subcontratas;
using CaeManager.Domain.Subcontratas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Subcontratas;

public class ConversionNivelServicioSubcontrataTests
{
    [Theory]
    [InlineData(nameof(NivelServicioSubcontrata.Gestionada), NivelServicioSubcontrata.Gestionada)]
    [InlineData(nameof(NivelServicioSubcontrata.Supervisada), NivelServicioSubcontrata.Supervisada)]
    [InlineData("Estandar", NivelServicioSubcontrata.Gestionada)]
    [InlineData("1", NivelServicioSubcontrata.Gestionada)]
    [InlineData("99", NivelServicioSubcontrata.Gestionada)]
    [InlineData("supervisada", NivelServicioSubcontrata.Gestionada)]
    [InlineData("", NivelServicioSubcontrata.Gestionada)]
    [InlineData("Gestionada, Supervisada", NivelServicioSubcontrata.Gestionada)]
    public void Solo_reconoce_nombres_exactos_de_miembros_definidos(
        string textoPersistido, NivelServicioSubcontrata esperado)
    {
        ConversionNivelServicioSubcontrata.DesdeTextoPersistido(textoPersistido).Should().Be(esperado);
    }
}
