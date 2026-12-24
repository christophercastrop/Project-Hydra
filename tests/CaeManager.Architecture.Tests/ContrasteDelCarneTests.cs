using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>El texto del carné se lee con cualquiera de los seis colores: 7:1 como mínimo, el nivel AAA de WCAG.</summary>
public class ContrasteDelCarneTests
{
    private const double Minimo = 7;

    public static TheoryData<ColorCarne> Colores => new(Enum.GetValues<ColorCarne>());

    [Theory]
    [MemberData(nameof(Colores))]
    public void El_blanco_sobre_la_franja_y_el_tono_fuerte_sobre_el_papel_y_el_claro_pasan_de_siete_a_uno(ColorCarne color)
    {
        var tonos = TonosCarne.De(color);

        ContrasteCss.Contraste("#FFFFFF", tonos.Fuerte).Should().BeGreaterThanOrEqualTo(Minimo);
        ContrasteCss.Contraste(tonos.Fuerte, tonos.Claro).Should().BeGreaterThanOrEqualTo(Minimo);
    }

    [Fact]
    public void Hay_seis_colores_y_ninguno_repite_tono()
    {
        var tonos = Enum.GetValues<ColorCarne>().Select(TonosCarne.De).ToArray();

        tonos.Should().HaveCount(6);
        tonos.Select(t => t.Fuerte).Should().OnlyHaveUniqueItems();
        tonos.Select(t => t.Claro).Should().OnlyHaveUniqueItems();
    }
}