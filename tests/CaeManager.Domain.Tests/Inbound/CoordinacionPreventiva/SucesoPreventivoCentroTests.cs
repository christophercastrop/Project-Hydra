using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.CoordinacionPreventiva;

public class SucesoPreventivoCentroTests
{
    private static readonly DateTime Ahora = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
    private readonly Guid _actor = Guid.NewGuid();
    private readonly ZonaTrabajoCentro _zona = new(Guid.NewGuid(), "Cubierta", Guid.NewGuid(), Ahora.AddDays(-1));

    [Fact]
    public void La_paralizacion_solo_se_cierra_tras_resolver_todas_las_medidas_con_evidencia()
    {
        var suceso = new SucesoPreventivoCentro(_zona, TipoSucesoPreventivo.Paralizacion, Ahora.AddHours(-1),
            "Acceso al borde sin protección", [], _actor, Ahora);
        suceso.ParalizadaEnUtc.Should().Be(Ahora);
        FluentActions.Invoking(() => suceso.Cerrar(_actor, Ahora)).Should().Throw<InvalidOperationException>();
        var primera = suceso.AnadirMedida("Delimitar la zona", _actor, Ahora);
        var segunda = suceso.AnadirMedida("Reponer protección colectiva", _actor, Ahora);
        suceso.ResolverMedida(primera, "Cierre del paso verificado", _actor, Ahora);
        var version = suceso.Version;
        FluentActions.Invoking(() => suceso.ResolverMedida(segunda, " ", _actor, Ahora)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => suceso.Cerrar(_actor, Ahora)).Should().Throw<InvalidOperationException>();
        suceso.Version.Should().Be(version);
        suceso.ResolverMedida(segunda, "Protección verificada", _actor, Ahora.AddHours(1));
        FluentActions.Invoking(() => suceso.Cerrar(_actor, Ahora)).Should().Throw<InvalidOperationException>();
        suceso.Cerrar(_actor, Ahora.AddHours(1));
        suceso.CerradoEnUtc.Should().Be(Ahora.AddHours(1));
        FluentActions.Invoking(() => suceso.AnadirMedida("Otra", _actor, Ahora.AddHours(2))).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(TipoSucesoPreventivo.Accidente)]
    [InlineData(TipoSucesoPreventivo.Incidente)]
    public void Registrar_no_paraliza_por_si_solo_y_las_empresas_del_Centro_no_se_duplican(TipoSucesoPreventivo tipo)
    {
        var empresa = Guid.NewGuid();
        var suceso = new SucesoPreventivoCentro(_zona, tipo, Ahora, "Caída de material", [empresa, empresa], _actor, Ahora);
        suceso.EmpresasPresentesCentro[0] = Guid.Empty;
        suceso.EmpresasPresentesCentro.Should().Equal(empresa);
        suceso.ParalizadaEnUtc.Should().BeNull();
        var otra = Guid.NewGuid();
        suceso.Paralizar(_actor, Ahora.AddHours(1), [otra, otra]);
        suceso.EmpresasAlParalizar.Should().Equal(otra);
        suceso.EmpresasPresentesCentro.Should().Equal(empresa);
        FluentActions.Invoking(() => suceso.Paralizar(_actor, Ahora, [])).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_propuesta_se_determina_por_el_momento_del_aviso_y_se_descarta_tras_el_cierre()
    {
        var suceso = new SucesoPreventivoCentro(_zona, TipoSucesoPreventivo.Accidente, Ahora, "Derrame",
            [], _actor, Ahora);
        PropuestaAvisoSuceso.Corresponde(suceso, MotivoAvisoSuceso.Accidente).Should().BeFalse();
        var instante = Ahora.AddMinutes(10);
        suceso.Paralizar(_actor, instante, [Guid.NewGuid()]);
        PropuestaAvisoSuceso.Corresponde(suceso, MotivoAvisoSuceso.Accidente).Should().BeFalse();
        PropuestaAvisoSuceso.Corresponde(suceso, MotivoAvisoSuceso.Paralizacion).Should().BeTrue();
        FluentActions.Invoking(() => PropuestaAvisoSuceso.Preparar(suceso, MotivoAvisoSuceso.Paralizacion,
            Guid.NewGuid(), Guid.NewGuid(), Ahora)).Should().Throw<ArgumentException>();
        var id = suceso.AnadirMedida("Controlar el derrame", _actor, instante);
        suceso.ResolverMedida(id, "Paso despejado", _actor, instante);
        suceso.Cerrar(_actor, instante);
        PropuestaAvisoSuceso.Corresponde(suceso, MotivoAvisoSuceso.Paralizacion).Should().BeFalse();
    }

    [Fact]
    public void Solo_se_registran_sucesos_en_dias_que_pueden_consultarse_tras_el_cierre()
    {
        foreach (var dia in new[] { DateOnly.MinValue, DateOnly.MaxValue })
        {
            SucesoPreventivoCentro.DiaConsultable(dia).Should().BeFalse();
            var hora = dia.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
            FluentActions.Invoking(() => new SucesoPreventivoCentro(_zona, TipoSucesoPreventivo.Incidente,
                hora, "Derrame", [], _actor, hora)).Should().Throw<ArgumentException>();
        }
        SucesoPreventivoCentro.DiaConsultable(DateOnly.MinValue.AddDays(1)).Should().BeTrue();
        SucesoPreventivoCentro.DiaConsultable(DateOnly.MaxValue.AddDays(-1)).Should().BeTrue();
    }

    [Fact]
    public void Rechaza_un_hecho_futuro_o_una_zona_retirada()
    {
        SucesoPreventivoCentro Registrar(DateTime ocurrido) =>
            new(_zona, TipoSucesoPreventivo.Incidente, ocurrido, "Derrame", [], _actor, Ahora);
        FluentActions.Invoking(() => Registrar(Ahora.AddSeconds(1))).Should().Throw<ArgumentException>();
        _zona.Retirar(_actor, Ahora);
        FluentActions.Invoking(() => Registrar(Ahora)).Should().Throw<ArgumentException>();
    }
}
