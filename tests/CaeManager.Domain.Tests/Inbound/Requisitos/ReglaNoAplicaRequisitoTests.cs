using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>IN-50: descripción obligatoria, solo desde hoy, uno activo por requisito y sujeto, nunca en N1 (Q10, Q11, Q12).</summary>
public class ReglaNoAplicaRequisitoTests
{
    private static readonly DateOnly Hoy = new(2026, 11, 26);

    [Theory]
    [InlineData(EntidadRequisito.Trabajador, true, true)]
    [InlineData(EntidadRequisito.Trabajador, false, false)]
    [InlineData(EntidadRequisito.Empresa, false, false)]
    [InlineData(EntidadRequisito.VehiculoOMaquina, true, false)]
    public void Solo_exige_asignacion_al_marcar_para_un_Trabajador_concreto(EntidadRequisito entidad, bool individual, bool exige) =>
        ReglaNoAplicaRequisito.ExigeAsignacionAlMarcar(entidad, individual ? Guid.NewGuid() : null).Should().Be(exige);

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
        var trabajador = SujetoNoAplica.DeTrabajador(Guid.NewGuid());
        var activos = new List<(Guid, SujetoNoAplica)> { (requisito, trabajador) };

        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, trabajador).Should().BeTrue();
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeTrabajador(Guid.NewGuid())).Should().BeFalse("otro Trabajador");
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, Guid.NewGuid(), trabajador).Should().BeFalse("otro requisito");
        ReglaNoAplicaRequisito.HayDuplicadoActivo([], requisito, trabajador).Should().BeFalse();
    }

    [Fact]
    public void El_de_una_Empresa_contratista_no_bloquea_el_de_otra_ni_el_de_un_contrato_de_acceso()
    {
        var requisito = Guid.NewGuid();
        var empresaA = SujetoNoAplica.DeEmpresaContratista(Guid.NewGuid());
        var activos = new List<(Guid, SujetoNoAplica)> { (requisito, empresaA) };

        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, empresaA).Should().BeTrue("dos de la misma Empresa contratista");
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeEmpresaContratista(Guid.NewGuid()))
            .Should().BeFalse("la Empresa contratista A no bloquea a la B");
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeContratoAcceso(Guid.NewGuid()))
            .Should().BeFalse("todo un contrato de acceso no es una Empresa contratista");
    }

    [Fact]
    public void Dos_sujetos_de_tipo_distinto_con_el_mismo_id_no_chocan()
    {
        var requisito = Guid.NewGuid();
        var id = Guid.NewGuid();
        var activos = new List<(Guid, SujetoNoAplica)> { (requisito, SujetoNoAplica.DeContratoAcceso(id)) };

        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeContratoAcceso(id)).Should().BeTrue();
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeEmpresaContratista(id)).Should().BeFalse();
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeTrabajador(id)).Should().BeFalse();
        ReglaNoAplicaRequisito.HayDuplicadoActivo(activos, requisito, SujetoNoAplica.DeVehiculoOMaquina(id)).Should().BeFalse();
    }

    [Fact]
    public void Un_sujeto_sin_id_o_sin_tipo_no_vale()
    {
        FluentActions.Invoking(() => SujetoNoAplica.DeEmpresaContratista(Guid.Empty)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new SujetoNoAplica((TipoSujetoNoAplica)0, Guid.NewGuid())).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => ReglaNoAplicaRequisito.HayDuplicadoActivo([], Guid.NewGuid(), default))
            .Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(OrigenRequisito.LegalN1, NivelExigencia.N1, false)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N1, false)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N1, false)]
    [InlineData(OrigenRequisito.ExigenciaN3, NivelExigencia.N1, false)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N2, true)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N3, true)]
    [InlineData(OrigenRequisito.ExigenciaN3, null, true)]
    [InlineData(OrigenRequisito.PropioTenant, null, true)]
    public void El_No_aplica_depende_del_nivel_efectivo_incluida_la_base_adoptada(
        OrigenRequisito origen, NivelExigencia? nivelBase, bool admite)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var tipo = new TipoDocumento("Tipo de prueba", null, false, 0, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        var requisitoBase = nivelBase is { } nivel ? new RequisitoBase("base", "Requisito de base", "Fundamento", nivel) : null;
        var requisito = plantilla.AnadirRequisito(tipo, requisitoBase, new AtributosRequisito(
            origen, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));

        ReglaNoAplicaRequisito.AdmiteNoAplica(requisito).Should().Be(admite);
        var marcar = FluentActions.Invoking(() => ExcepcionRequisito.Marcar(Guid.NewGuid(), requisito, null,
            "Trabajo puntual sin exposición", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), Guid.NewGuid(), Hoy, null, Hoy));
        if (admite)
            marcar.Should().NotThrow();
        else
            marcar.Should().Throw<InvalidOperationException>().WithMessage("*N1*");
    }
}
