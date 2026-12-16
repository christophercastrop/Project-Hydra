using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

public class ObservacionSombraInboundTests
{
    private static readonly VeredictoInbound.Objeto Original = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new string('b', 64), Guid.NewGuid(), new DateOnly(2026, 9, 1), null);

    [Theory]
    [InlineData(null, "prompt-v1")]
    [InlineData("modelo", null)]
    [InlineData("", "prompt-v1")]
    [InlineData("modelo", "texto del prompt")]
    [InlineData("modelo", "v1\n")]
    public void No_admite_versiones_incompletas_o_texto_libre(string? modelo, string? prompt)
    {
        var registrar = () => ObservacionSombraInbound.Crear(Original, new("v1", modelo, prompt),
            PropuestaValidacionInbound.Validar, MotivoCotejoSombra.PropuestaModelo, true);
        registrar.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(PropuestaValidacionInbound.Validar, MotivoCotejoSombra.CriteriosPendientes)]
    [InlineData(PropuestaValidacionInbound.Abstenerse, MotivoCotejoSombra.Coincidencia)]
    [InlineData(PropuestaValidacionInbound.Rechazar, MotivoCotejoSombra.FirmaInsuficiente)]
    [InlineData(PropuestaValidacionInbound.Incompleto, MotivoCotejoSombra.SinLectura)]
    public void Las_reglas_deterministas_no_rechazan_ni_validan_sin_coincidencia(
        PropuestaValidacionInbound propuesta, MotivoCotejoSombra motivo)
    {
        var registrar = () => ObservacionSombraInbound.Crear(Original, new("v1"), propuesta, motivo, true);
        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void El_instante_no_lo_fija_quien_construye_la_observacion()
    {
        var fila = ObservacionSombraInbound.Crear(Original, new("v1", "modelo-1", "r3"),
            PropuestaValidacionInbound.Incompleto, MotivoCotejoSombra.PropuestaModelo, true);
        fila.PropuestaEnUtc.Should().Be(default(DateTime));
        fila.VersionReglas.Should().Be("v1");
        fila.Modelo.Should().Be("modelo-1");
        fila.VersionPrompt.Should().Be("r3");
        fila.OcultaAlGestorCae.Should().BeTrue();
    }
}
