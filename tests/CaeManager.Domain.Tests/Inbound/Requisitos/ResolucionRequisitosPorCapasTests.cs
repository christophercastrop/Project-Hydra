using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>
/// B-15a: resolución por capas de lo que se pide a un sujeto de un contrato de acceso. Las capas solo suman, un tipo pedido por
/// varias capas sale una vez con todos sus niveles («Cubre N niveles»), el «No aplica» vigente quita su nivel salvo en N1, las
/// equivalencias cubren solo su nivel y en el Trabajador decide el modelo de contratación. Datos inventados.
/// </summary>
public class ResolucionRequisitosPorCapasTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 2);
    private static readonly Guid Contrato = Guid.NewGuid();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: false, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly PlantillaRequisitos _centro = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
    private readonly PlantillaRequisitos _cliente = PlantillaRequisitos.ParaExigenciasDe(Guid.NewGuid());

    private static TipoDocumento Tipo(AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador) =>
        new("Tipo de prueba", null, false, 0, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales);

    private static RequisitoBase Base(NivelExigencia nivel) => new($"base-{nivel}".ToLowerInvariant(), "Requisito de base", "Fundamento", nivel);

    private static RequisitoEnCapa EnCapa(PlantillaRequisitos plantilla, RequisitoPlantilla requisito) => new(requisito, plantilla.Tipo);

    private static ExcepcionRequisito NoAplica(RequisitoPlantilla requisito, Guid? sujeto = null, Guid? contrato = null, DateOnly? desde = null) =>
        ExcepcionRequisito.Marcar(contrato ?? Contrato, requisito, sujeto, "Trabajo puntual sin exposición", "Ana Ruiz",
            "Directora de PRL", Guid.NewGuid(), Guid.NewGuid(), desde ?? Hoy, null, Hoy);

    private static IReadOnlyList<RequisitoEfectivo> Resolver(
        IEnumerable<RequisitoEnCapa> capas, IEnumerable<ExcepcionRequisito>? excepciones = null,
        IEnumerable<EquivalenciaDocumental>? equivalencias = null, EntidadRequisito entidad = EntidadRequisito.Trabajador,
        Guid? sujeto = null, TipoContratacion? tipoContratacion = null) =>
        ResolucionRequisitosPorCapas.Resolver(
            capas, Contrato, excepciones ?? [], equivalencias ?? [], entidad, sujeto, tipoContratacion, Hoy);

    [Fact]
    public void Un_tipo_que_piden_el_Centro_y_el_Cliente_sale_una_vez_con_sus_dos_niveles_y_bloquea_si_alguno_bloquea()
    {
        var tipo = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 24 });
        var delCliente = _cliente.AnadirRequisito(tipo, null,
            Basicos with { Origen = OrigenRequisito.ExigenciaN3, ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12, BloqueaAcceso = true });

        var efectivo = Resolver([EnCapa(_cliente, delCliente), EnCapa(_centro, delCentro)]).Should().ContainSingle().Subject;

        efectivo.CubreNiveles.Should().Be(2);
        efectivo.Niveles.Select(n => n.Requisito).Should().Equal(delCentro, delCliente);
        efectivo.Niveles.Select(n => n.Requisito.VigenciaMeses).Should().Equal(24, 12);
        efectivo.BloqueaAcceso.Should().BeTrue("basta con que un nivel bloquee (Q13)");
        efectivo.BloqueaPago.Should().BeFalse();
    }

    [Fact]
    public void El_nivel_de_origen_del_requisito_efectivo_es_el_mas_exigente_de_sus_niveles()
    {
        var tipo = Tipo();
        var n3 = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var n1 = _centro.AnadirRequisito(tipo, Base(NivelExigencia.N1), Basicos with { Origen = OrigenRequisito.LegalN1 });

        Resolver([EnCapa(_cliente, n3), EnCapa(_centro, n1)]).Single().NivelOrigen.Should().Be(NivelExigencia.N1);
    }

    [Fact]
    public void Solo_cuentan_los_requisitos_activos_de_la_entidad_pedida()
    {
        var trabajador = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var empresa = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), null, Basicos);
        var retirado = _centro.AnadirRequisito(Tipo(), null, Basicos);
        _centro.RetirarRequisito(retirado.Id);
        var capas = new[] { trabajador, empresa, retirado }.Select(r => EnCapa(_centro, r)).ToList();

        Resolver(capas).Select(r => r.TipoDocumentoId).Should().Equal(trabajador.TipoDocumentoId);
        Resolver(capas, entidad: EntidadRequisito.Empresa).Select(r => r.TipoDocumentoId).Should().Equal(empresa.TipoDocumentoId);
    }

    [Fact]
    public void En_el_Trabajador_decide_el_modelo_de_contratacion_y_sin_modelo_se_pide_todo()
    {
        var soloExtranjero = _centro.AnadirRequisito(Tipo(), null,
            Basicos with { TiposContratacion = TiposContratacion.Extranjero });
        var todos = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var capas = new[] { soloExtranjero, todos }.Select(r => EnCapa(_centro, r)).ToList();

        Resolver(capas, tipoContratacion: TipoContratacion.CuentaAjena).Select(r => r.TipoDocumentoId)
            .Should().Equal(todos.TipoDocumentoId);
        Resolver(capas, tipoContratacion: TipoContratacion.Extranjero).Should().HaveCount(2);
        Resolver(capas, tipoContratacion: null).Should().HaveCount(2, "sin saber el modelo, falla cerrado");
    }

    [Fact]
    public void Un_No_aplica_vigente_quita_solo_su_nivel_y_si_los_quita_todos_el_requisito_no_se_pide()
    {
        var tipo = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos);
        var delCliente = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var capas = new[] { EnCapa(_centro, delCentro), EnCapa(_cliente, delCliente) };

        var conUno = Resolver(capas, [NoAplica(delCentro)]).Single();
        conUno.Niveles.Select(n => n.Requisito).Should().Equal(delCliente);
        conUno.NivelesNoAplica.Select(n => n.Requisito).Should().Equal(delCentro);

        Resolver(capas, [NoAplica(delCentro), NoAplica(delCliente)]).Should().BeEmpty();
    }

    [Fact]
    public void Con_No_aplica_en_todos_sus_niveles_ResolverConNoAplica_devuelve_el_requisito_sin_niveles()
    {
        // Lo usa el informe de cumplimiento, que cuenta al día un requisito con «No aplica» (DECISION_LOG 2026-11-26).
        var tipo = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos);
        var delCliente = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var otro = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var capas = new[] { EnCapa(_centro, delCentro), EnCapa(_cliente, delCliente), EnCapa(_centro, otro) };

        var todos = ResolucionRequisitosPorCapas.ResolverConNoAplica(
            capas, Contrato, [NoAplica(delCentro), NoAplica(delCliente)], [], EntidadRequisito.Trabajador, null, null, Hoy);

        todos.Should().HaveCount(2);
        var sinNiveles = todos.Single(r => r.TipoDocumentoId == tipo.Id);
        sinNiveles.Niveles.Should().BeEmpty();
        sinNiveles.NivelesNoAplica.Select(n => n.Requisito).Should().BeEquivalentTo([delCentro, delCliente]);
        sinNiveles.BloqueaAcceso.Should().BeFalse("sin niveles exigidos no bloquea");
        sinNiveles.NivelOrigen.Should().Be(delCentro.NivelOrigen < delCliente.NivelOrigen ? delCentro.NivelOrigen : delCliente.NivelOrigen);
        todos.Single(r => r.TipoDocumentoId == otro.TipoDocumentoId).Niveles.Should().ContainSingle();
    }

    [Fact]
    public void Un_No_aplica_de_otro_contrato_de_otro_sujeto_o_que_aun_no_ha_empezado_no_quita_nada()
    {
        var requisito = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var pilar = Guid.NewGuid();
        var capas = new[] { EnCapa(_centro, requisito) };

        Resolver(capas, [NoAplica(requisito, contrato: Guid.NewGuid())], sujeto: pilar).Should().ContainSingle();
        Resolver(capas, [NoAplica(requisito, sujeto: Guid.NewGuid())], sujeto: pilar).Should().ContainSingle();
        Resolver(capas, [NoAplica(requisito, desde: Hoy.AddDays(1))], sujeto: pilar).Should().ContainSingle();
        Resolver(capas, [NoAplica(requisito, sujeto: pilar)], sujeto: pilar).Should().BeEmpty();
        Resolver(capas, [NoAplica(requisito)], sujeto: pilar).Should().BeEmpty("sin sujeto alcanza a todos los del contrato");
    }

    [Fact]
    public void Un_No_aplica_vencido_no_quita_nada()
    {
        var requisito = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var vencido = ExcepcionRequisito.Marcar(Contrato, requisito, null, "Trabajo puntual sin exposición", "Ana Ruiz",
            "Directora de PRL", Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(-30), Hoy.AddDays(-1), Hoy.AddDays(-30));

        Resolver([EnCapa(_centro, requisito)], [vencido]).Should().ContainSingle();
    }

    [Fact]
    public void Un_No_aplica_nunca_quita_un_requisito_N1_aunque_la_fila_exista()
    {
        // Ni el dominio ni la base (CHECK y FK compuesta de la ola 1) dejan un «No aplica» sobre un N1: el estado se fuerza
        // por reflexión para probar que la resolución tampoco lo aplicaría (Q-9, defensa en profundidad).
        var requisito = _centro.AnadirRequisito(Tipo(), null, Basicos);
        var noAplica = NoAplica(requisito);
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(requisito, NivelExigencia.N1);

        var efectivo = Resolver([EnCapa(_centro, requisito)], [noAplica]).Should().ContainSingle().Subject;

        efectivo.NivelesNoAplica.Should().BeEmpty("un N1 nunca admite «No aplica» (Q-9), aunque la fila exista");
    }

    [Fact]
    public void Las_equivalencias_activas_cubren_solo_el_nivel_al_que_apuntan()
    {
        var tipo = Tipo();
        var equivalente = Tipo();
        var retirado = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos);
        var delCliente = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var equivalencia = EquivalenciaDocumental.Crear(equivalente, delCentro);
        var retirada = EquivalenciaDocumental.Crear(retirado, delCentro);
        retirada.Retirar();

        var efectivo = Resolver([EnCapa(_centro, delCentro), EnCapa(_cliente, delCliente)], equivalencias: [equivalencia, retirada]).Single();

        efectivo.Niveles[0].TiposQueLoCubren.Should().BeEquivalentTo([tipo.Id, equivalente.Id]);
        efectivo.Niveles[1].TiposQueLoCubren.Should().BeEquivalentTo([tipo.Id]);
    }
}
