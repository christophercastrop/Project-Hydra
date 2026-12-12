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
        var perfil = PerfilTrabajador.Declarar(trabajador, "montador", [], [], "01234567890123", Hoy);
        var manana = perfil.Cambiar("montador", [], [], "01234567890123", Hoy)!;

        FluentActions.Invoking(() => PerfilTrabajador.Declarar(trabajador, "montador", [], [], codigo, Hoy))
            .Should().Throw<ArgumentException>().WithParameterName("codigoConvenio");
        FluentActions.Invoking(() => perfil.Cambiar("soldador", [], [], codigo, Hoy))
            .Should().Throw<ArgumentException>().WithParameterName("codigoConvenio");
        FluentActions.Invoking(() => manana.Cambiar("soldador", [], [], codigo, Hoy))
            .Should().Throw<ArgumentException>().WithParameterName("codigoConvenio");

        manana.CodigoConvenio.Should().Be("01234567890123");
        manana.CodigoPuesto.Should().Be("montador");
    }

    private static readonly DateOnly Hoy = new(2026, 12, 8);

    [Fact]
    public void La_declaracion_exige_el_identificador_del_trabajador()
    {
        var declarar = () => PerfilTrabajador.Declarar(Guid.Empty, "montador", [], [], "01234567890123", Hoy);

        declarar.Should().Throw<ArgumentException>().WithParameterName("trabajadorId");
    }

    [Fact]
    public void La_primera_declaracion_vale_desde_hoy()
    {
        // Mata: dar a la primera declaración el inicio de mañana (el Trabajador quedaría un día sin perfil) o uno ya vivido.
        PerfilTrabajador.Declarar(Guid.NewGuid(), "montador", [], [], "01234567890123", Hoy).VigenteDesde.Should().Be(Hoy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void Un_cambio_vale_desde_manana_y_la_version_ya_empezada_no_cambia(int diasDesdeElInicio)
    {
        // P-6 y D-1: el cambio de hoy no reescribe hoy, ni un día anterior, de la versión vigente.
        var trabajador = Guid.NewGuid();
        var vigente = PerfilTrabajador.Declarar(trabajador, "montador", ["montaje"], ["polvo"], "01234567890123", Hoy.AddDays(diasDesdeElInicio));
        var version = vigente.Version;

        var nueva = vigente.Cambiar("soldador", ["soldadura"], ["ruido"], "99999999999999", Hoy);

        nueva.Should().NotBeNull();
        nueva!.VigenteDesde.Should().Be(Hoy.AddDays(1));
        nueva.TrabajadorId.Should().Be(trabajador);
        nueva.Id.Should().NotBe(vigente.Id);
        (nueva.CodigoPuesto, nueva.CodigosActividades.Single(), nueva.CodigosRiesgos.Single(), nueva.CodigoConvenio)
            .Should().Be(("soldador", "soldadura", "ruido", "99999999999999"));
        (vigente.VigenteDesde, vigente.CodigoPuesto, vigente.CodigosActividades.Single(), vigente.CodigosRiesgos.Single(), vigente.CodigoConvenio, vigente.Version)
            .Should().Be((Hoy.AddDays(diasDesdeElInicio), "montador", "montaje", "polvo", "01234567890123", version));
    }

    [Fact]
    public void Dos_cambios_el_mismo_dia_sustituyen_la_version_de_manana_sin_tocar_la_de_hoy()
    {
        var vigente = PerfilTrabajador.Declarar(Guid.NewGuid(), "montador", [], [], "01234567890123", Hoy);
        var manana = vigente.Cambiar("soldador", [], [], "01234567890123", Hoy)!;

        // Mata: crear una segunda versión de mañana (la base la rechazaría por la clave única) o cambiar la de hoy.
        manana.Cambiar("electricista", [], [], "01234567890123", Hoy).Should().BeNull();

        manana.VigenteDesde.Should().Be(Hoy.AddDays(1));
        manana.CodigoPuesto.Should().Be("electricista");
        vigente.CodigoPuesto.Should().Be("montador");

        // Al día siguiente, la de mañana ya es la vigente: un cambio vuelve a ir al día siguiente y no la toca.
        var pasado = manana.Cambiar("gruista", [], [], "01234567890123", Hoy.AddDays(1));
        pasado!.VigenteDesde.Should().Be(Hoy.AddDays(2));
        manana.CodigoPuesto.Should().Be("electricista");
    }

    [Theory]
    [InlineData("puesto libre", "soldadura", "polvo", "codigoPuesto")]
    [InlineData("montador", "actividad libre", "polvo", "codigosActividades")]
    [InlineData("montador", "soldadura", "riesgo libre", "codigosRiesgos")]
    public void Puesto_actividades_y_riesgos_solo_admiten_codigos(
        string puesto, string actividad, string riesgo, string parametro)
    {
        FluentActions.Invoking(() => PerfilTrabajador.Declarar(Guid.NewGuid(), puesto, [actividad], [riesgo], "01234567890123", Hoy))
            .Should().Throw<ArgumentException>().WithParameterName(parametro);
    }

    [Fact]
    public void La_auditoria_protege_los_cuatro_codigos_del_perfil_del_Trabajador()
    {
        var perfil = PerfilTrabajador.Declarar(Guid.NewGuid(), "montador", ["soldadura"], ["polvo"], "01234567890123", Hoy);

        var auditoria = Assert.IsAssignableFrom<CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria>(perfil);
        auditoria.PropiedadesSensiblesAuditoria
            .Should().BeEquivalentTo(["CodigoPuesto", "CodigoConvenio", "CodigosActividades", "CodigosRiesgos"]);
    }

    [Fact]
    public void La_declaracion_conserva_el_cero_inicial_y_solo_expone_campos_del_perfil_laboral()
    {
        var perfil = PerfilTrabajador.Declarar(Guid.NewGuid(), "montador", ["soldadura", "montaje", "montaje"],
            ["polvo"], "01234567890123", Hoy);

        perfil.Should().BeAssignableTo<EntidadConTenant>();
        perfil.CodigoConvenio.Should().Be("01234567890123");
        perfil.CodigosActividades[0] = "otra-actividad";
        perfil.CodigosActividades.Should().Equal("montaje", "soldadura");
        perfil.CodigosRiesgos[0] = "ruido";
        perfil.CodigosRiesgos.Should().Equal("polvo");
        typeof(PerfilTrabajador).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "TrabajadorId", "CodigoPuesto", "CodigosActividades", "CodigosRiesgos", "CodigoConvenio", "Version", "VigenteDesde"]);
    }
}
