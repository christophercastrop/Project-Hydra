using CaeManager.Domain.Dashboard;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Dashboard;

public class LiquidacionMensualOperadorCaeTests
{
    private static readonly DateTime CierreDeNoviembre = new(2026, 11, 30, 23, 5, 0, DateTimeKind.Utc); // 00:05 del 1 de diciembre en Madrid
    private static readonly ConceptoLiquidadoOperadorCae Sin = ConceptoLiquidadoOperadorCae.SinTarifa(0);

    private static LiquidacionMensualOperadorCae Registrar(DateTime valorada, DateTime ahora, int numero = 1) =>
        LiquidacionMensualOperadorCae.Registrar(Guid.NewGuid(), "Empresa", 2026, 11, numero, Sin, Sin, Sin, null, true, false, valorada, ahora);

    [Fact]
    public void El_importe_sale_de_unidades_y_precio_y_un_dato_que_falta_no_es_un_cero()
    {
        ConceptoLiquidadoOperadorCae.ConTarifa(3, 12.5m, "EUR", cobroActivo: true).Importe.Should().Be(37.5m);
        ConceptoLiquidadoOperadorCae.ConTarifa(3, 12.5m, "EUR", cobroActivo: false).Importe.Should().Be(0m, "sin cobro las unidades se guardan y no se cobran");
        ConceptoLiquidadoOperadorCae.SinTarifa(3).Importe.Should().BeNull();
        ConceptoLiquidadoOperadorCae.ConTarifa(null, 12.5m, "EUR", cobroActivo: true).Importe.Should().BeNull();
    }

    [Fact]
    public void No_admite_cifras_negativas_ni_un_mes_sin_cerrar()
    {
        FluentActions.Invoking(() => ConceptoLiquidadoOperadorCae.SinTarifa(-1)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ConceptoLiquidadoOperadorCae.ConTarifa(1, -1m, "EUR", true)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Registrar(CierreDeNoviembre.AddHours(-1), CierreDeNoviembre)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Registrar(CierreDeNoviembre, CierreDeNoviembre.AddMinutes(-1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Registrar(CierreDeNoviembre, CierreDeNoviembre, numero: 0)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("2026-12-31T22:59:00Z", false)] // 23:59 del 31 de diciembre en Madrid
    [InlineData("2026-12-31T23:00:00Z", true)]  // 00:00 del 1 de enero en Madrid
    public void Es_reconstruida_si_se_guarda_pasado_el_mes_siguiente(string ahora, bool esperado) =>
        Registrar(CierreDeNoviembre, DateTime.Parse(ahora, null, System.Globalization.DateTimeStyles.AdjustToUniversal))
            .Reconstruida.Should().Be(esperado);
}
