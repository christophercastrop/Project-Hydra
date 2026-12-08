using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.PerfilesTrabajador;

public class PerfilTrabajadorTests
{
    [Theory]
    [InlineData("0123456789012")]
    [InlineData("012345678901234")]
    [InlineData("0123456789012A")]
    [InlineData("")]
    [InlineData("01234567890123\n")]
    [InlineData("٠١٢٣٤٥٦٧٨٩٠١٢٣")]
    public void El_convenio_invalido_no_se_declara_ni_reemplaza_el_guardado(string codigo)
    {
        var trabajador = Guid.NewGuid();
        var perfil = PerfilTrabajador.Declarar(trabajador, "montador", [], [], "01234567890123");

        FluentActions.Invoking(() => PerfilTrabajador.Declarar(trabajador, "montador", [], [], codigo))
            .Should().Throw<ArgumentException>().WithParameterName("codigoConvenio");
        FluentActions.Invoking(() => perfil.Actualizar("soldador", [], [], codigo))
            .Should().Throw<ArgumentException>().WithParameterName("codigoConvenio");

        perfil.CodigoConvenio.Should().Be("01234567890123");
        perfil.CodigoPuesto.Should().Be("montador");
    }

    [Theory]
    [InlineData("puesto libre", "soldadura", "polvo", "codigoPuesto")]
    [InlineData("montador", "actividad libre", "polvo", "codigosActividades")]
    [InlineData("montador", "soldadura", "riesgo libre", "codigosRiesgos")]
    public void Puesto_actividades_y_riesgos_solo_admiten_codigos(
        string puesto, string actividad, string riesgo, string parametro)
    {
        FluentActions.Invoking(() => PerfilTrabajador.Declarar(Guid.NewGuid(), puesto, [actividad], [riesgo], "01234567890123"))
            .Should().Throw<ArgumentException>().WithParameterName(parametro);
    }

    [Fact]
    public void La_declaracion_conserva_el_cero_inicial_y_solo_expone_campos_del_perfil_laboral()
    {
        var perfil = PerfilTrabajador.Declarar(Guid.NewGuid(), "montador", ["soldadura", "montaje", "montaje"],
            ["polvo"], "01234567890123");

        perfil.Should().BeAssignableTo<EntidadConTenant>();
        perfil.CodigoConvenio.Should().Be("01234567890123");
        perfil.CodigosActividades[0] = "otra-actividad";
        perfil.CodigosActividades.Should().Equal("montaje", "soldadura");
        perfil.CodigosRiesgos.Should().Equal("polvo");
        typeof(PerfilTrabajador).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "TrabajadorId", "CodigoPuesto", "CodigosActividades", "CodigosRiesgos", "CodigoConvenio", "Version"]);
    }
}
