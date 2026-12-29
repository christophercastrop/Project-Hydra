using CaeManager.Domain.Plantillas;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La base decide, por las fuentes de su plantilla, qué Tenants TCE reciben un PDF generado para un Centro. Una fuente nueva se
/// clasifica aquí; hasta entonces, la base la trata como si llevara datos del Centro.
/// </summary>
public class FuentesDePlantillaConDatosDelCentroTests
{
    private static readonly FuenteDatoPlantilla[] ConDatosDelCentro =
    [
        FuenteDatoPlantilla.CentroNombre,
        FuenteDatoPlantilla.CentroDireccion,
        FuenteDatoPlantilla.ClienteRazonSocial,
        FuenteDatoPlantilla.ClienteCif,
        FuenteDatoPlantilla.Manual,
        FuenteDatoPlantilla.Constante,
    ];

    [Fact]
    public void Toda_fuente_esta_clasificada_y_la_base_usa_la_misma_lista()
    {
        var todas = Enum.GetValues<FuenteDatoPlantilla>().Except(ConDatosDelCentro).Select(f => f.ToString()).ToList();

        GeneradosConDatosDeClienteInbound.FuentesPropias.Concat(GeneradosConDatosDeClienteInbound.FuentesDeEmpresa)
            .Should().BeEquivalentTo(todas);
        GeneradosConDatosDeClienteInbound.FuentesDeEmpresa
            .Should().BeEquivalentTo(todas.Where(f => f.StartsWith("Empresa", StringComparison.Ordinal)));
    }
}
