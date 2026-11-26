using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>IN-50: descripción obligatoria, solo desde hoy, uno activo por requisito y sujeto, nunca en N1 (Q10, Q11, Q12).</summary>
public class ReglaNoAplicaRequisitoTests
{
    private static readonly DateOnly Hoy = new(2026, 11, 26);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void La_descripcion_vacia_no_vale(string? descripcion) =>
        FluentActions.Invoking(() => ReglaNoAplicaRequisito.ValidarDescripcion(descripcion)).Should().Throw<ArgumentException>();

    [Fact]
    public void La_descripcion_se_recorta_y_tiene_tope()
    {
        ReglaNoAplicaRequisito.ValidarDescripcion("  No hará trabajos en altura  ").Should().Be("No hará trabajos en altura");
        ReglaNoAplicaRequisito.ValidarDescripcion(new string('a', ReglaNoAplicaRequisito.LongitudMaximaDescripcion))
            .Should().HaveLength(ReglaNoAplicaRequisito.LongitudMaximaDescripcion);
        FluentActions.Invoking(() => ReglaNoAplicaRequisito.ValidarDescripcion(new string('a', ReglaNoAplicaRequisito.LongitudMaximaDescripcion + 1)))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Solo_vale_desde_hoy_ni_pasado_ni_futuro()
    {
        ReglaNoAplicaRequisito.ValidarDesde(Hoy, Hoy).Should().Be(Hoy);
        FluentActions.Invoking(() => ReglaNoAplicaRequisito.ValidarDesde(Hoy.AddDays(-1), Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ReglaNoAplicaRequisito.ValidarDesde(Hoy.AddDays(1), Hoy)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Dos_activos_sobre_el_mismo_requisito_y_sujeto_chocan_y_el_resto_no()
    {
        var requisito = Guid.NewGuid();
        var trabajador = Guid.NewGuid();
        var activos = new List<(Guid, Guid?)> { (requisito, trabajador), (Guid.NewGuid(), null) };

        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, trabajador).Should().BeTrue();
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, Guid.NewGuid()).Should().BeFalse("otro sujeto");
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, null).Should().BeFalse("la Empresa no es el Trabajador");
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, Guid.NewGuid(), trabajador).Should().BeFalse("otro requisito");
        ReglaNoAplicaRequisito.HayDuplicadoActivo([], requisito, trabajador).Should().BeFalse();

        var delaEmpresa = new List<(Guid, Guid?)> { (requisito, null) };
        ReglaNoAplicaRequisito.HayDuplicadoActivo(delaEmpresa, requisito, null).Should().BeTrue("dos de la Empresa sobre el mismo requisito");
    }

    [Theory]
    [InlineData(OrigenRequisito.LegalN1, false)]
    [InlineData(OrigenRequisito.Convenio, true)]
    [InlineData(OrigenRequisito.Actividad, true)]
    [InlineData(OrigenRequisito.ExigenciaN3, true)]
    [InlineData(OrigenRequisito.PropioTenant, true)]
    public void Un_requisito_de_nivel_N1_nunca_admite_no_aplica(OrigenRequisito origen, bool admite) =>
        ReglaNoAplicaRequisito.AdmiteNoAplica(origen).Should().Be(admite);
}
