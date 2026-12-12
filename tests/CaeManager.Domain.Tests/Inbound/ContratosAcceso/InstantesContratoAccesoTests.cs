using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

public class InstantesContratoAccesoTests
{
    private static readonly DateTime Ahora = new(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Usuario = Guid.NewGuid();

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void La_renovacion_sin_UTC_no_cambia_el_fin_ni_anade_historial(DateTimeKind tipo)
    {
        var fin = new DateOnly(2026, 3, 31);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), fin.AddDays(-30), fin, null);
        var renovar = () => contrato.Renovar(fin.AddDays(1), Usuario, DateTime.SpecifyKind(Ahora, tipo));

        renovar.Should().Throw<ArgumentException>().WithParameterName("registradoEnUtc");
        contrato.FechaFin.Should().Be(fin);
        contrato.HistorialVigencia.Should().BeEmpty();

        contrato.Renovar(fin.AddDays(1), Usuario, Ahora);
        contrato.HistorialVigencia.Should().ContainSingle().Which.RegistradoEnUtc.Should().Be(Ahora);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Una_decision_sin_UTC_deja_el_riesgo_sin_validar_ni_descartar(DateTimeKind tipo)
    {
        var riesgo = RiesgoContrato.Proponer(Guid.NewGuid(), RiesgoCatalogo.Nuevo("ruido", "Ruido"), Usuario);
        var instante = DateTime.SpecifyKind(Ahora, tipo);

        var validar = () => riesgo.Validar(Usuario, instante);
        validar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        riesgo.Validado.Should().BeFalse();
        riesgo.ValidadoPorUsuarioId.Should().BeNull();
        riesgo.ValidadoEnUtc.Should().BeNull();

        var descartar = () => riesgo.Descartar(Usuario, instante);
        descartar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        riesgo.Descartado.Should().BeFalse();
        riesgo.DescartadoPorUsuarioId.Should().BeNull();
        riesgo.DescartadoEnUtc.Should().BeNull();

        riesgo.Validar(Usuario, Ahora).Should().BeTrue();
        riesgo.ValidadoEnUtc.Should().Be(Ahora);
    }
}
