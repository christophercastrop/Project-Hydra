using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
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
            "Directora de PRL", Guid.NewGuid(), Guid.NewGuid(), desde ?? Hoy, null, desde ?? Hoy);

    private static IReadOnlyList<RequisitoEfectivo> Resolver(
        IEnumerable<RequisitoEnCapa> capas, IEnumerable<ExcepcionRequisito>? excepciones = null,
        IEnumerable<EquivalenciaDocumental>? equivalencias = null, EntidadRequisito entidad = EntidadRequisito.Trabajador,
        Guid? sujeto = null, TipoContratacion? tipoContratacion = null, IEnumerable<AjusteRequisitoContrato>? ajustes = null,
        string? pais = null) =>
        ResolucionRequisitosPorCapas.Resolver(
            capas, Contrato, pais, excepciones ?? [], equivalencias ?? [], ajustes ?? [], entidad, sujeto, tipoContratacion, Hoy);

    [Fact]
    public void La_previa_suma_puesto_actividad_y_riesgo_sin_repetir_documento_ni_nivel_compartido()
    {
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var riesgo = RiesgoCatalogo.Nuevo("altura", "Altura");
        var puesto = PuestoCatalogo.Nuevo("electricidad", "Electricidad");
        var tce = Guid.NewGuid();
        var lectura = new PerfilLeidoParaSimulacion(tce, Contrato, Guid.NewGuid(), Guid.NewGuid(),
            puesto.Id, [actividad.Id], [riesgo.Id]);
        var tipo = Tipo();
        var oficio = Sellar(PlantillaRequisitos.ParaPuesto(puesto), tce);
        var porActividad = Sellar(PlantillaRequisitos.ParaActividad(actividad), tce);
        var porRiesgo = Sellar(PlantillaRequisitos.ParaRiesgo(riesgo), tce);
        var otro = Sellar(PlantillaRequisitos.ParaPuesto(puesto), Guid.NewGuid());
        var comun = Sellar(porActividad.AnadirRequisito(tipo, null, Basicos), tce);
        var individual = Sellar(oficio.AnadirRequisito(tipo, null, Basicos with { BloqueaAcceso = true }), tce);
        Sellar(porRiesgo.AnadirRequisito(tipo, null, Basicos), tce);
        Sellar(otro.AnadirRequisito(Tipo(), null, Basicos), otro.TenantId);

        RequisitoEfectivo Simular(params ExcepcionRequisito[] excepciones) =>
            ResolucionRequisitosPorCapas.SimularParaTrabajador([EnCapa(porActividad, comun)], tce, Contrato, 0,
                lectura.TenantTecId, lectura.TrabajadorId, null, Hoy, lectura, [], [oficio, porActividad, porRiesgo, otro],
                excepciones, [], []).Single();

        Simular().CubreNiveles.Should().Be(3);
        Simular().BloqueaAcceso.Should().BeTrue();
        var exceptuado = Simular(Sellar(NoAplica(individual, lectura.TrabajadorId), tce));
        exceptuado.CubreNiveles.Should().Be(2);
        exceptuado.BloqueaAcceso.Should().BeFalse();
        porRiesgo.Retirar();
        Simular().CubreNiveles.Should().Be(2);
    }

    [Fact]
    public void La_correccion_solo_sustituye_el_perfil_del_contrato_desde_su_vigencia_y_con_lectura()
    {
        var tce = Guid.NewGuid();
        var tec = Guid.NewGuid();
        var persona = Guid.NewGuid();
        var oficina = PuestoCatalogo.Nuevo("oficina", "Oficina");
        var obra = PuestoCatalogo.Nuevo("obra", "Obra");
        var lectura = new PerfilLeidoParaSimulacion(tce, Contrato, tec, persona, oficina.Id, [], []);
        var plantilla = Sellar(PlantillaRequisitos.ParaPuesto(obra), tce);
        Sellar(plantilla.AnadirRequisito(Tipo(), null, Basicos), tce);
        var comun = Sellar(_centro.AnadirRequisito(Tipo(), null, Basicos), tce);
        var primera = Sellar(CorreccionPerfilTrabajador.Corregir(Contrato, tec, persona, obra, [], [], Hoy), tce);
        var segunda = Sellar(primera.Cambiar(oficina, [], [], Hoy), tce);
        var ajena = Sellar(CorreccionPerfilTrabajador.Corregir(Guid.NewGuid(), tec, persona, oficina, [], [], Hoy), tce);

        IReadOnlyList<RequisitoEfectivo> Simular(PerfilLeidoParaSimulacion? perfil, DateOnly dia) =>
            ResolucionRequisitosPorCapas.SimularParaTrabajador([EnCapa(_centro, comun)], tce, Contrato, 0,
                tec, persona, null, dia, perfil, [ajena, segunda, primera], [plantilla], [], [], []);

        Simular(lectura, Hoy).Should().HaveCount(2);
        Simular(lectura, Hoy.AddDays(1)).Should().ContainSingle();
        Simular(null, Hoy).Should().ContainSingle().Which.Niveles.Single().Requisito.Should().Be(comun);
        var cruzada = () => Simular(lectura with { TrabajadorId = Guid.NewGuid() }, Hoy);
        cruzada.Should().Throw<ArgumentException>();
        var mismoTenant = () => ResolucionRequisitosPorCapas.SimularParaTrabajador([], tce, Contrato, 0,
            tce, persona, null, Hoy, lectura with { TenantTecId = tce }, [], [], [], [], []);
        mismoTenant.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_retirada_devuelve_el_puesto_declarado_sin_resucitar_la_primera_correccion()
    {
        var tce = Guid.NewGuid();
        var tec = Guid.NewGuid();
        var persona = Guid.NewGuid();
        var declarado = PuestoCatalogo.Nuevo("oficina", "Oficina");
        var corregido = PuestoCatalogo.Nuevo("obra", "Obra");
        var lectura = new PerfilLeidoParaSimulacion(tce, Contrato, tec, persona, declarado.Id, [], []);
        var oficina = Sellar(PlantillaRequisitos.ParaPuesto(declarado), tce);
        var obra = Sellar(PlantillaRequisitos.ParaPuesto(corregido), tce);
        var deOficina = Sellar(oficina.AnadirRequisito(Tipo(), null, Basicos), tce);
        var deObra = Sellar(obra.AnadirRequisito(Tipo(), null, Basicos), tce);
        var primera = Sellar(CorreccionPerfilTrabajador.Corregir(Contrato, tec, persona, corregido, [], [], Hoy), tce);
        var retirada = Sellar(primera.Retirar(Hoy), tce);

        IReadOnlyList<RequisitoEfectivo> Simular(DateOnly dia) =>
            ResolucionRequisitosPorCapas.SimularParaTrabajador([], tce, Contrato, 0,
                tec, persona, null, dia, lectura, [retirada, primera], [oficina, obra], [], [], []);

        Simular(Hoy).Single().Niveles.Single().Requisito.Should().Be(deObra);
        Simular(Hoy.AddDays(1)).Single().Niveles.Single().Requisito.Should().Be(deOficina);
    }

    private static T Sellar<T>(T entidad, Guid tenant) where T : EntidadConTenant
    {
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenant);
        return entidad;
    }

    [Fact]
    public void La_resolucion_del_contrato_no_reparte_el_nivel_por_puesto()
    {
        var tipo = Tipo();
        var plantilla = PlantillaRequisitos.ParaPuesto(PuestoCatalogo.Nuevo("montaje", "Montaje"));
        var individual = plantilla.AnadirRequisito(tipo, null, Basicos with { BloqueaAcceso = true });
        var comun = _centro.AnadirRequisito(tipo, null, Basicos);

        var resultado = Resolver([EnCapa(_centro, comun), EnCapa(plantilla, individual)], sujeto: Guid.NewGuid());

        resultado.Should().ContainSingle().Which.Niveles.Should().ContainSingle().Which.Requisito.Should().Be(comun);
        resultado.Single().BloqueaAcceso.Should().BeFalse();
    }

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
        efectivo.Niveles.Select(n => n.Vigencias.Single().Meses).Should().Equal(24, 12);
        efectivo.BloqueaAcceso.Should().BeTrue("basta con que un nivel bloquee (Q13)");
        efectivo.BloqueaPago.Should().BeFalse();
    }

    [Fact]
    public void El_nivel_de_origen_del_requisito_efectivo_es_el_mas_exigente_de_sus_niveles()
    {
        var tipo = Tipo();
        var n3 = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var n1 = _centro.AnadirRequisito(tipo, Base(NivelExigencia.N1), Basicos with { Origen = OrigenRequisito.LegalN1, BloqueaAcceso = true });

        Resolver([EnCapa(_cliente, n3), EnCapa(_centro, n1)]).Single().NivelOrigen.Should().Be(NivelExigencia.N1);
    }

    [Fact]
    public void La_resolucion_impide_vaciar_los_niveles_y_las_vigencias_o_anadir_cobertura()
    {
        var tipo = Tipo();
        var n1 = _centro.AnadirRequisito(tipo, Base(NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.LegalN1, BloqueaAcceso = true });
        var resultado = Resolver([EnCapa(_centro, n1)]);
        var efectivo = resultado.Single();
        var nivel = efectivo.Niveles.Single();

        ComprobarQueNoSePuedeVaciar(resultado);
        ComprobarQueNoSePuedeVaciar(efectivo.Niveles);
        ComprobarQueNoSePuedeVaciar(nivel.Vigencias);
        ComprobarQueNoSePuedeAnadirCobertura(nivel);

        efectivo.BloqueaAcceso.Should().BeTrue();
        efectivo.NivelOrigen.Should().Be(NivelExigencia.N1);
        nivel.Vigencias.Should().Equal(new VigenciaNivel(ModoVigenciaRequisito.LaPoneElDocumento, null));
        nivel.TiposQueLoCubren.Should().BeEquivalentTo([tipo.Id]);
    }

    private static void ComprobarQueNoSePuedeVaciar<T>(IReadOnlyList<T> lista)
    {
        if (lista is ICollection<T> coleccion)
            FluentActions.Invoking(() => coleccion.Clear()).Should().Throw<NotSupportedException>();
    }

    private static void ComprobarQueNoSePuedeAnadirCobertura(NivelExigido nivel)
    {
        if (nivel.TiposQueLoCubren is ICollection<Guid> tipos)
            FluentActions.Invoking(() => tipos.Add(Guid.NewGuid())).Should().Throw<NotSupportedException>();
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
    public void Una_modalidad_desconocida_conserva_el_N1_y_el_ajuste_Incluir_como_la_modalidad_nula()
    {
        var tipo = Tipo();
        var n1 = _centro.AnadirRequisito(tipo, Base(NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.LegalN1, BloqueaAcceso = true, TiposContratacion = TiposContratacion.Extranjero });
        var incluido = Incluir(tipo, new AtributosInclusionRequisito(
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Autonomo, false, null,
            AmbitoDocumentoRequisito.GeneralTec));
        var capas = new[] { EnCapa(_centro, n1) };

        var sinModelo = Resolver(capas, ajustes: [incluido]).Single();
        var desconocido = Resolver(capas, tipoContratacion: (TipoContratacion)4, ajustes: [incluido]).Single();

        sinModelo.Niveles.Select(n => n.NivelOrigen).Should().Equal(NivelExigencia.N1, NivelExigencia.N3);
        desconocido.Niveles.Select(n => n.Requisito).Should().Equal(sinModelo.Niveles.Select(n => n.Requisito));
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
            capas, Contrato, null, [NoAplica(delCentro), NoAplica(delCliente)], [], [], EntidadRequisito.Trabajador, null, null, Hoy);

        todos.Should().HaveCount(2);
        var sinNiveles = todos.Single(r => r.TipoDocumentoId == tipo.Id);
        ComprobarQueNoSePuedeVaciar(todos);
        ComprobarQueNoSePuedeVaciar(sinNiveles.NivelesNoAplica);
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

    // B-15b: país de la Empresa contratista, ajustes «Modificar» e «Incluir».

    private static TipoDocumento TipoConTolerancia(AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tipo = Tipo(ambito);
        tipo.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        return tipo;
    }

    private static AjusteRequisitoContrato Modificar(
        RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores, DateOnly? desde = null, Guid? contrato = null) =>
        AjusteRequisitoContrato.Modificar(
            contrato ?? Contrato, requisito, tipo, valores, "Andamio a más de 6 m", Guid.NewGuid(), desde ?? Hoy, null, Hoy);

    private static AjusteRequisitoContrato Incluir(TipoDocumento tipo, AtributosInclusionRequisito atributos, DateOnly? desde = null) =>
        AjusteRequisitoContrato.Incluir(Contrato, tipo, atributos, "Lo pide la dirección de la obra", Guid.NewGuid(), desde ?? Hoy, null, Hoy);

    [Fact]
    public void Las_capas_de_Actividad_y_de_riesgo_suman_niveles_del_mismo_tipo()
    {
        var tipo = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos);
        var porActividad = _cliente.AnadirRequisito(tipo, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
        var porRiesgo = _cliente.AnadirRequisito(Tipo(), null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });

        var efectivos = Resolver([
            EnCapa(_centro, delCentro),
            new RequisitoEnCapa(porActividad, TipoPlantillaRequisitos.PorActividad),
            new RequisitoEnCapa(porRiesgo, TipoPlantillaRequisitos.PorRiesgo),
        ]);

        efectivos.Should().HaveCount(2);
        efectivos.Single(r => r.TipoDocumentoId == tipo.Id).Niveles.Select(n => n.Capa)
            .Should().Equal(TipoPlantillaRequisitos.PorActividad, TipoPlantillaRequisitos.DeCentro);
    }

    /// <summary>
    /// CA-16: un nivel que pide un documento específico cuenta lo aceptado desde que se añadió o, si fue después, desde que su capa
    /// alcanzó al contrato. Uno general no tiene corte, tampoco junto a otro específico del mismo tipo.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(1)]
    public void Un_nivel_especifico_de_plantilla_dice_desde_cuando_cuenta_lo_aceptado(int? diasHastaAlcanzar)
    {
        var tipo = Tipo();
        var general = _centro.AnadirRequisito(tipo, null, Basicos);
        var especifico = _cliente.AnadirRequisito(tipo, null,
            Basicos with { Origen = OrigenRequisito.ExigenciaN3, AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoTce });
        DateTime? alcanza = diasHastaAlcanzar is { } dias ? especifico.CreadoEnUtc.AddDays(dias) : null;

        var niveles = Resolver([
            EnCapa(_centro, general),
            new RequisitoEnCapa(especifico, TipoPlantillaRequisitos.PorActividad) { AlcanzaDesdeUtc = alcanza },
        ]).Should().ContainSingle().Subject.Niveles;

        niveles.Single(n => n.Requisito == general).AceptadaDesdeUtc.Should().BeNull();
        niveles.Single(n => n.Requisito == especifico).AceptadaDesdeUtc.Should()
            .Be(diasHastaAlcanzar == 1 ? alcanza : especifico.CreadoEnUtc);
    }

    [Fact]
    public void En_la_Empresa_contratista_SePideA_se_lee_con_el_pais_del_contrato_y_sin_pais_se_pide_todo()
    {
        var nacionales = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), null, Basicos with { SePideA = DestinatarioRequisito.Nacionales });
        var extranjeros = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), null, Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        var todos = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), null, Basicos);
        var capas = new[] { nacionales, extranjeros, todos }.Select(r => EnCapa(_centro, r)).ToList();

        Resolver(capas, entidad: EntidadRequisito.Empresa, pais: "ES").Select(r => r.TipoDocumentoId)
            .Should().BeEquivalentTo([nacionales.TipoDocumentoId, todos.TipoDocumentoId]);
        Resolver(capas, entidad: EntidadRequisito.Empresa, pais: "PT").Select(r => r.TipoDocumentoId)
            .Should().BeEquivalentTo([extranjeros.TipoDocumentoId, todos.TipoDocumentoId]);
        Resolver(capas, entidad: EntidadRequisito.Empresa, pais: null)
            .Should().HaveCount(3, "sin país también se exigen los requisitos por país (decisión 3 del 2026-12-03)");
    }

    [Theory]
    [InlineData(" es ", "ES")]
    [InlineData("es", "ES")]
    [InlineData(" ", null)]
    [InlineData("E1", null)]
    [InlineData("ESP", null)]
    public void El_pais_se_normaliza_como_en_el_contrato_y_sin_codigo_valido_se_pide_todo(string pais, string? normalizado)
    {
        var nacional = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), Base(NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.LegalN1, BloqueaAcceso = true, SePideA = DestinatarioRequisito.Nacionales });
        var extranjero = _centro.AnadirRequisito(Tipo(AmbitoAplicacion.Empresa), null,
            Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        var capas = new[] { EnCapa(_centro, nacional), EnCapa(_centro, extranjero) };

        Resolver(capas, entidad: EntidadRequisito.Empresa, pais: pais).Select(r => r.TipoDocumentoId)
            .Should().Equal(Resolver(capas, entidad: EntidadRequisito.Empresa, pais: normalizado).Select(r => r.TipoDocumentoId));
    }

    [Theory]
    [InlineData("ES")]
    [InlineData("PT")]
    [InlineData(null)]
    public void En_el_Trabajador_decide_la_modalidad_de_contratacion_con_independencia_del_pais_de_la_Empresa_contratista(string? pais)
    {
        var requisito = _centro.AnadirRequisito(Tipo(), null,
            Basicos with { SePideA = DestinatarioRequisito.Nacionales, TiposContratacion = TiposContratacion.CuentaAjena });
        var capa = EnCapa(_centro, requisito);

        Resolver([capa], pais: pais, tipoContratacion: TipoContratacion.CuentaAjena).Should().ContainSingle();
        Resolver([capa], pais: pais, tipoContratacion: TipoContratacion.Extranjero).Should().BeEmpty();
    }

    [Fact]
    public void La_vigencia_fija_solo_admite_de_un_mes_a_ciento_veinte()
    {
        FluentActions.Invoking(() => new VigenciaNivel(ModoVigenciaRequisito.Fija, 0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new VigenciaNivel(ModoVigenciaRequisito.Fija, 121)).Should().Throw<ArgumentOutOfRangeException>();

        var minima = new VigenciaNivel(ModoVigenciaRequisito.Fija, 1);
        var maxima = new VigenciaNivel(ModoVigenciaRequisito.Fija, 120);
        minima.AlMenosTanExigenteQue(maxima).Should().BeTrue();
        maxima.AlMenosTanExigenteQue(minima).Should().BeFalse();
    }

    [Theory]
    [InlineData(ModoVigenciaRequisito.Fija, null)]
    [InlineData(ModoVigenciaRequisito.SinVencimiento, 1)]
    [InlineData(ModoVigenciaRequisito.LaPoneElDocumento, 1)]
    [InlineData((ModoVigenciaRequisito)0, null)]
    public void La_vigencia_rechaza_modos_desconocidos_y_meses_incompatibles(ModoVigenciaRequisito modo, int? meses) =>
        FluentActions.Invoking(() => new VigenciaNivel(modo, meses)).Should().Throw<ArgumentException>();

    [Fact]
    public void Un_Modificar_sustituye_los_valores_de_su_nivel_y_el_otro_nivel_sigue_contando()
    {
        var tipo = TipoConTolerancia();
        var delCentro = _centro.AnadirRequisito(tipo, null,
            Basicos with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12, ToleranciaDias = 15, BloqueaAcceso = true });
        var delCliente = _cliente.AnadirRequisito(tipo, null,
            Basicos with { Origen = OrigenRequisito.ExigenciaN3, ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 24 });
        var ajuste = Modificar(delCentro, tipo, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 36, 30, false));

        var efectivo = Resolver([EnCapa(_centro, delCentro), EnCapa(_cliente, delCliente)], ajustes: [ajuste]).Single();

        var centro = efectivo.Niveles.Single(n => n.Requisito == delCentro);
        centro.Vigencias.Should().Equal(new VigenciaNivel(ModoVigenciaRequisito.Fija, 36));
        centro.ToleranciaDias.Should().Be(30, "en un nivel que no es N1 el ajuste sustituye, también si relaja (decisión 2)");
        centro.BloqueaAcceso.Should().BeFalse();
        efectivo.Niveles.Single(n => n.Requisito == delCliente).Vigencias
            .Should().Equal([new VigenciaNivel(ModoVigenciaRequisito.Fija, 24)], "el ajuste solo toca su nivel");
    }

    [Theory]
    [InlineData(15, null, 15)]
    [InlineData(15, 0, 0)]
    [InlineData(15, 5, 5)]
    [InlineData(0, 5, 5)]
    [InlineData(0, null, 0)]
    [InlineData(null, 0, 0)]
    public void La_tolerancia_del_ajuste_del_requisito_prevalece_sobre_la_del_Centro_y_solo_se_hereda_si_se_omite(
        int? diasCentro, int? diasAjuste, int esperados)
    {
        var tipo = TipoConTolerancia();
        var requisito = _centro.AnadirRequisito(tipo, null, Basicos with { ToleranciaDias = diasCentro });
        var ajuste = Modificar(requisito, tipo, new ValoresModificadosRequisito(null, null, diasAjuste, true));

        var nivel = Resolver([EnCapa(_centro, requisito)], ajustes: [ajuste]).Single().Niveles.Single();

        nivel.ToleranciaDias.Should().Be(esperados);
    }

    [Fact]
    public void Un_Modificar_que_pasa_a_sin_vencimiento_quita_tambien_la_tolerancia_heredada()
    {
        var tipo = TipoConTolerancia();
        var requisito = _centro.AnadirRequisito(tipo, null,
            Basicos with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12, ToleranciaDias = 15 });
        var ajuste = Modificar(requisito, tipo, new ValoresModificadosRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, null));

        var nivel = Resolver([EnCapa(_centro, requisito)], ajustes: [ajuste]).Single().Niveles.Single();

        nivel.Vigencias.Should().Equal(new VigenciaNivel(ModoVigenciaRequisito.SinVencimiento, null));
        nivel.ToleranciaDias.Should().Be(0);
    }

    [Fact]
    public void Un_Modificar_de_otro_contrato_que_no_ha_empezado_o_de_un_requisito_que_no_alcanza_no_cambia_nada()
    {
        var tipo = Tipo();
        var requisito = _centro.AnadirRequisito(tipo, null, Basicos with { BloqueaAcceso = true });
        var tipoOtro = Tipo();
        var otro = _centro.AnadirRequisito(tipoOtro, null, Basicos);
        var valores = new ValoresModificadosRequisito(null, null, null, false);

        Resolver([EnCapa(_centro, requisito)], ajustes: [Modificar(requisito, tipo, valores, contrato: Guid.NewGuid())])
            .Single().BloqueaAcceso.Should().BeTrue();
        Resolver([EnCapa(_centro, requisito)], ajustes: [Modificar(requisito, tipo, valores, desde: Hoy.AddDays(1))])
            .Single().BloqueaAcceso.Should().BeTrue();
        Resolver([EnCapa(_centro, requisito)], ajustes: [Modificar(otro, tipoOtro, new ValoresModificadosRequisito(null, null, null, true))])
            .Select(r => r.TipoDocumentoId).Should().Equal([tipo.Id], "un ajuste sobre un requisito que no alcanza no lo añade");
    }

    /// <summary>
    /// Un requisito y un «Modificar» guardados cuando el requisito aún no era N1, y luego el nivel sube (la FK compuesta lo copia
    /// al ajuste) o solo una de las dos marcas dice N1. El dominio ya no deja crear un ajuste que relaje un N1: esto prueba la
    /// lectura que falla cerrado, con el estado forzado por reflexión.
    /// </summary>
    private NivelExigido NivelDeUnN1ConAjusteAnterior(
        AtributosRequisito atributos, ValoresModificadosRequisito valores, bool requisitoN1 = true, bool copiaN1 = true)
    {
        var tipo = TipoConTolerancia();
        var requisito = _centro.AnadirRequisito(tipo, null, atributos);
        var ajuste = Modificar(requisito, tipo, valores);
        if (requisitoN1)
            typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(requisito, NivelExigencia.N1);
        if (copiaN1)
            typeof(AjusteRequisitoContrato).GetProperty(nameof(AjusteRequisitoContrato.NivelOrigenRequisito))!.SetValue(ajuste, NivelExigencia.N1);
        return Resolver([EnCapa(_centro, requisito)], ajustes: [ajuste]).Single().Niveles.Single();
    }

    private static readonly AtributosRequisito Fija12 =
        Basicos with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12, ToleranciaDias = 15, BloqueaAcceso = true };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Sobre_un_N1_lo_que_relajaria_se_ignora_aunque_solo_lo_diga_el_requisito_o_la_copia_del_ajuste(bool requisitoN1, bool copiaN1)
    {
        var nivel = NivelDeUnN1ConAjusteAnterior(
            Fija12, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 24, 30, false), requisitoN1, copiaN1);

        nivel.BloqueaAcceso.Should().BeTrue("un N1 no deja de bloquear por un ajuste (decisión 1 del 2026-12-03)");
        nivel.ToleranciaDias.Should().Be(15);
        nivel.Vigencias.Should().Equal([new VigenciaNivel(ModoVigenciaRequisito.Fija, 12)],
            "una vigencia más larga relaja con cualquier evidencia: se ignora y vale la del requisito");
    }

    [Fact]
    public void Sobre_un_N1_pasar_a_sin_vencimiento_se_ignora_y_conserva_vigencia_y_tolerancia()
    {
        var nivel = NivelDeUnN1ConAjusteAnterior(
            Fija12, new ValoresModificadosRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, null));

        nivel.Vigencias.Should().Equal(new VigenciaNivel(ModoVigenciaRequisito.Fija, 12));
        nivel.ToleranciaDias.Should().Be(15, "el campo que relaja se ignora: no se endurece de más");
    }

    [Fact]
    public void Sobre_un_N1_una_vigencia_que_endurece_o_que_no_es_comparable_se_suma_a_la_del_requisito()
    {
        var acortada = NivelDeUnN1ConAjusteAnterior(Fija12, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 0, null));
        acortada.ToleranciaDias.Should().Be(0);
        ComprobarQueNoSePuedeVaciar(acortada.Vigencias);
        acortada.Vigencias.Should().Equal(
            [new VigenciaNivel(ModoVigenciaRequisito.Fija, 12), new VigenciaNivel(ModoVigenciaRequisito.Fija, 6)],
            "un «No apto» transcrito sigue vigente con la vigencia del requisito");

        var otroModo = NivelDeUnN1ConAjusteAnterior(
            Fija12, new ValoresModificadosRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null, null));
        otroModo.Vigencias.Should().Equal(
            new VigenciaNivel(ModoVigenciaRequisito.Fija, 12), new VigenciaNivel(ModoVigenciaRequisito.LaPoneElDocumento, null));
    }

    [Fact]
    public void Un_Modificar_puede_hacer_bloquear_un_N1_que_no_bloqueaba()
    {
        var tipo = Tipo();
        var n1 = _centro.AnadirRequisito(tipo, Base(NivelExigencia.N1), Basicos with { Origen = OrigenRequisito.LegalN1, BloqueaAcceso = true });

        // Fila anterior a la guarda de adopción.
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.BloqueaAcceso))!.SetValue(n1, false);
        n1.BloqueaAcceso.Should().BeFalse();
        Resolver([EnCapa(_centro, n1)], ajustes: [Modificar(n1, tipo, new ValoresModificadosRequisito(null, null, null, true))])
            .Single().BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public void Un_Incluir_vigente_anade_un_nivel_N3_que_bloquea_el_pago_y_se_suma_al_de_la_capa()
    {
        var tipo = Tipo();
        var delCentro = _centro.AnadirRequisito(tipo, null, Basicos);
        var soloAutonomos = Tipo();
        var incluido = Incluir(tipo, new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 6, null, true, TiposContratacion.Todos, true, null, AmbitoDocumentoRequisito.GeneralTec));
        var deAutonomos = Incluir(soloAutonomos, new AtributosInclusionRequisito(
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Autonomo, false, null, AmbitoDocumentoRequisito.GeneralTec));
        var futuro = Incluir(Tipo(), new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec),
            desde: Hoy.AddDays(1));

        var efectivos = Resolver([EnCapa(_centro, delCentro)], ajustes: [incluido, deAutonomos, futuro],
            tipoContratacion: TipoContratacion.CuentaAjena);

        var efectivo = efectivos.Should().ContainSingle("la máscara de contratación y la vigencia del ajuste cuentan").Subject;
        efectivo.CubreNiveles.Should().Be(2);
        var nivel = efectivo.Niveles.Single(n => n.Requisito is null);
        nivel.NivelOrigen.Should().Be(NivelExigencia.N3);
        nivel.Vigencias.Should().Equal(new VigenciaNivel(ModoVigenciaRequisito.Fija, 6));
        nivel.BloqueaAcceso.Should().BeTrue();
        nivel.BloqueaPago.Should().BeTrue("el «Incluir» guarda su bloqueo de pago (decisión 6)");
        ComprobarQueNoSePuedeAnadirCobertura(nivel);
        nivel.TiposQueLoCubren.Should().BeEquivalentTo([tipo.Id]);
        Resolver([], ajustes: [incluido], entidad: EntidadRequisito.Empresa).Should().BeEmpty("se pide al sujeto de su tipo");
    }

    [Fact]
    public void Un_No_aplica_quita_el_nivel_aunque_tenga_un_Modificar_y_nunca_quita_un_nivel_incluido()
    {
        var tipo = Tipo();
        var requisito = _centro.AnadirRequisito(tipo, null, Basicos);
        var modificado = Modificar(requisito, tipo, new ValoresModificadosRequisito(null, null, null, true));

        Resolver([EnCapa(_centro, requisito)], [NoAplica(requisito)], ajustes: [modificado]).Should().BeEmpty();

        var incluido = Incluir(tipo, new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec));
        var efectivo = Resolver([EnCapa(_centro, requisito)], [NoAplica(requisito)], ajustes: [incluido]).Single();
        efectivo.Niveles.Should().ContainSingle().Which.Requisito.Should().BeNull();
        efectivo.NivelesNoAplica.Select(n => n.Requisito).Should().Equal(requisito);
    }

    [Fact]
    public void Con_No_aplica_en_todos_sus_niveles_dice_si_quito_un_nivel_que_bloquearia_con_los_valores_del_contrato()
    {
        // Lo usa el valorador: un requisito sin niveles cuenta al día en el informe solo si el «No aplica» quitó un bloqueo.
        var tipo = Tipo();
        var opcional = _centro.AnadirRequisito(tipo, null, Basicos with { BloqueaAcceso = false });
        ResolucionRequisitosPorCapas.Resolver(
                [EnCapa(_centro, opcional)], Contrato, null, [NoAplica(opcional)], [], [], EntidadRequisito.Trabajador, null, null, Hoy)
            .Should().BeEmpty();

        IReadOnlyList<RequisitoEfectivo> ConNoAplica(IEnumerable<AjusteRequisitoContrato> ajustes) =>
            ResolucionRequisitosPorCapas.ResolverConNoAplica(
                [EnCapa(_centro, opcional)], Contrato, null, [NoAplica(opcional)], [], ajustes, EntidadRequisito.Trabajador, null, null, Hoy);

        ConNoAplica([]).Single().NoAplicaQuitaUnBloqueo.Should().BeFalse("el nivel no bloquea");
        var hazloBloquear = Modificar(opcional, tipo, new ValoresModificadosRequisito(null, null, null, true));
        var efectivo = ConNoAplica([hazloBloquear]).Single();
        efectivo.Niveles.Should().BeEmpty("el «No aplica» quita el nivel aunque tenga un «Modificar»");
        efectivo.NoAplicaQuitaUnBloqueo.Should().BeTrue("con el «Modificar» del contrato, el nivel bloquearía");
    }
}
