using CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;
using FluentAssertions;

namespace CaeManager.Application.Tests.Configuracion;

public class ActualizarPresupuestoIaValidatorTests
{
    [Theory]
    [InlineData("100", true)]
    [InlineData("100.50", true)]
    [InlineData("100.500", true)]
    [InlineData("100.505", false)]
    [InlineData("0.001", false)]
    public void Solo_admite_importes_de_hasta_dos_decimales(string importe, bool valido)
    {
        var comando = new ActualizarPresupuestoIaCommand(decimal.Parse(importe, System.Globalization.CultureInfo.InvariantCulture));

        new ActualizarPresupuestoIaCommandValidator().Validate(comando).IsValid.Should().Be(valido);
    }

    [Fact]
    public void Sin_presupuesto_es_valido() =>
        new ActualizarPresupuestoIaCommandValidator().Validate(new ActualizarPresupuestoIaCommand(null)).IsValid.Should().BeTrue();
}
