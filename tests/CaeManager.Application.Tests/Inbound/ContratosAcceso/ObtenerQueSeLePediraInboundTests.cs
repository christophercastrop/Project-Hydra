using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Simulador «qué se le pedirá» (IN-08). No tiene resolución propia: lo que se prueba aquí es que devuelve lo que
/// <c>ResolucionRequisitosPorCapas</c> resuelve (la misma lista que la aptitud) con su nivel, su efecto, su base normativa y su
/// capa, que un contrato hipotético pide lo mismo que uno guardado con las mismas Actividades y que quien no tiene la capacidad o
/// el alcance no obtiene nada. Los datos son ficticios.
/// </summary>
public class ObtenerQueSeLePediraInboundTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Dia = new(2026, 11, 17);
    private const string BaseDelCarne = "RD 2177/2004, art. 4";

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();
    private readonly Centro _centro;
    private readonly ContratoAcceso _contrato;
    private readonly ActividadCatalogo _actividad = new("montaje-de-andamios", "Montaje de andamios");
    private readonly RiesgoCatalogo _riesgo = RiesgoCatalogo.Nuevo("caida-en-altura", "Caída de personas a distinto nivel");
    private readonly PlantillaRequisitos _plantillaCentro;
    private readonly TipoDocumento _seguro;
    private readonly TipoDocumento _certificadoSeguridadSocial;
    private readonly TipoDocumento _formacion;
    private readonly TipoDocumento _carne;
    private readonly TipoDocumento _arnes;

    public ObtenerQueSeLePediraInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _centro = new Centro(_cliente, Guid.NewGuid(), "Planta Delta Norte");
        _centros.ListaCentros.Add(_centro);
        _contrato = ContratoAcceso.Crear(_cliente, _centro.Id, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(_contrato);

        _seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _certificadoSeguridadSocial = Tipo(
            "Certificado de estar al corriente con la Seguridad Social", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _formacion = Tipo("Formación en prevención de riesgos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        _carne = Tipo("Carné de montador de andamios", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        _arnes = Tipo("Formación en uso de arnés", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);

        // Capa del Centro: el seguro (bloquea el acceso) y la formación (N3, propia).
        _plantillaCentro = PlantillaRequisitos.ParaCentro(_centro.Id);
        Requisito(_plantillaCentro, _seguro);
        Requisito(_plantillaCentro, _formacion);
        _plantillas.Plantillas.Add(_plantillaCentro);

        // Capa de las exigencias del Cliente empresarial: el mismo seguro, que ahí bloquea el pago, y el certificado, que solo
        // bloquea el pago.
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _seguro, OrigenRequisito.ExigenciaN3, bloqueaAcceso: false, bloqueaPago: true);
        Requisito(exigencias, _certificadoSeguridadSocial, OrigenRequisito.ExigenciaN3, bloqueaAcceso: false, bloqueaPago: true);
        _plantillas.Plantillas.Add(exigencias);

        // Capa de la Actividad: el carné y, otra vez, la formación, esta vez con una norma detrás (N1).
        var delaActividad = PlantillaRequisitos.ParaActividad(_actividad);
        Requisito(delaActividad, _carne, OrigenRequisito.LegalN1, baseNormativa: BaseDelCarne);
        Requisito(delaActividad, _formacion, OrigenRequisito.LegalN1, baseNormativa: "Ley 31/1995, art. 19");
        _plantillas.Plantillas.Add(delaActividad);

        // Capa del riesgo Validado: una formación que solo avisa.
        var delRiesgo = PlantillaRequisitos.ParaRiesgo(_riesgo);
        Requisito(delRiesgo, _arnes, bloqueaAcceso: false);
        _plantillas.Plantillas.Add(delRiesgo);

        _catalogo.Actividades.Add(_actividad);
        _catalogo.Riesgos.Add(_riesgo);
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, _actividad, _usuario));
        var riesgoDelContrato = RiesgoContrato.Proponer(_contrato.Id, _riesgo, _usuario);
        riesgoDelContrato.Validar(_usuario, Ahora.UtcDateTime);
        _contratos.ListaRiesgos.Add(riesgoDelContrato);
    }

    [Fact]
    public async Task Devuelve_la_misma_lista_que_ResolucionRequisitosPorCapas_con_las_tres_capas_y_el_riesgo()
    {
        var capas = _plantillas.Plantillas.SelectMany(p => p.Requisitos.Select(r => new RequisitoEnCapa(r, p.Tipo))).ToList();
        capas.Select(c => c.Capa).Distinct().Should().BeEquivalentTo(
            [TipoPlantillaRequisitos.DeCentro, TipoPlantillaRequisitos.ExigenciasClienteEmpresarial,
             TipoPlantillaRequisitos.PorActividad, TipoPlantillaRequisitos.PorRiesgo], "el caso tiene todas las capas");

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        foreach (var (entidad, devuelto) in new[]
                 { (EntidadRequisito.Empresa, dto.EmpresaContratista), (EntidadRequisito.Trabajador, dto.Trabajadores) })
        {
            var esperado = ResolucionRequisitosPorCapas.Resolver(
                capas, _contrato.Id, _contrato.PaisEmpresaContratista, [], [], [], entidad, null, null, Dia);
            esperado.Should().NotBeEmpty($"el caso pide requisitos a {entidad}");
            Proyectar(devuelto).Should().Equal(Proyectar(esperado), $"la lista de {entidad} es la de la resolución por capas");
        }
    }

    [Fact]
    public async Task Lo_que_bloquea_el_acceso_es_lo_que_exige_la_aptitud()
    {
        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            _contratos, _plantillasConsulta, _tipos, _centro.Id, [_contrato], Dia, ignorarInicioDelContrato: false,
            CancellationToken.None);

        foreach (var (entidad, devuelto) in new[]
                 { (EntidadRequisito.Empresa, dto.EmpresaContratista), (EntidadRequisito.Trabajador, dto.Trabajadores) })
        {
            var aptitud = exigencias.De(_contrato, entidad, null);
            aptitud.Should().NotBeEmpty();
            var delSimulador = devuelto
                .Select(r => (r.TipoDocumentoId, Bloquean: r.Niveles.Count(n => n.Efecto.HasFlag(EfectoRequisito.BloqueaAcceso))))
                .Where(x => x.Bloquean > 0)
                .OrderBy(x => x.TipoDocumentoId);
            delSimulador.Should().Equal(
                aptitud.Select(r => (r.TipoDocumentoId, Bloquean: r.Niveles.Count)).OrderBy(x => x.TipoDocumentoId),
                $"lo que bloquea el acceso a {entidad} es lo que la aptitud valora, nivel por nivel");
        }
    }

    [Fact]
    public async Task Comparar_perfiles_suma_solo_al_Trabajador_y_separa_los_niveles_del_mismo_documento()
    {
        var actividad = _plantillas.Plantillas.Single(p => p.ActividadId == _actividad.Id);
        var extra = Tipo("Empresa en montaje", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        Requisito(actividad, extra);
        var peticion = ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id) with
        {
            CompararPerfiles = new(new(RiesgoIds: [_riesgo.Id]), new([_actividad.Id, _actividad.Id]))
        };
        var resultado = (await Pedir(peticion)).Valor;
        resultado.EmpresaContratista.Should().NotContain(r => r.TipoDocumentoId == extra.Id);
        resultado.Trabajadores.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(_formacion.Id);
        var cambios = resultado.Comparacion!;
        cambios.Should().HaveCount(3);
        var formacion = cambios.Single(r => r.TipoDocumentoId == _formacion.Id);
        formacion.Actual!.Niveles.Should().ContainSingle();
        formacion.Propuesto!.Niveles.Should().HaveCount(2);
        formacion.NivelesAnadidos.Should().Be(1);
        formacion.NivelesRetirados.Should().Be(0);
        cambios.Single(r => r.TipoDocumentoId == _carne.Id).Actual.Should().BeNull();
        cambios.Single(r => r.TipoDocumentoId == _arnes.Id).Propuesto.Should().BeNull();

        var comun = (await Pedir(peticion with { ActividadIds = [_actividad.Id] })).Valor;
        comun.EmpresaContratista.Should().Contain(r => r.TipoDocumentoId == extra.Id);
        comun.Comparacion!.Single(r => r.TipoDocumentoId == _formacion.Id).NivelesAnadidos.Should().Be(0);
        comun.Comparacion!.Single(r => r.TipoDocumentoId == _carne.Id).Actual.Should().NotBeNull();
    }

    [Fact]
    public async Task Comparar_perfiles_no_admite_contrato_guardado_ni_catalogo_invalido_ni_perdida_de_cartera()
    {
        var valida = ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id) with
        {
            CompararPerfiles = new(new(), new([_actividad.Id]))
        };
        var validador = new ObtenerQueSeLePediraInboundQueryValidator();
        validador.Validate(valida).IsValid.Should().BeTrue();
        foreach (var invalida in new[]
        {
            valida with { ContratoAccesoId = _contrato.Id, CentroId = null },
            valida with { CompararPerfiles = new(new(), new(RiesgoIds: Enumerable.Repeat(_riesgo.Id, 101).ToList())) },
            valida with { CompararPerfiles = new(null!, new()) }
        })
        {
            validador.Validate(invalida).IsValid.Should().BeFalse();
            (await Pedir(invalida)).Error.Codigo.Should().Be("QueSeLePedira.ComparacionNoValida");
        }
        var ausente = valida with { CompararPerfiles = new(new([Guid.NewGuid()]), new()) };
        (await Pedir(ausente)).Error.Codigo.Should().Be("QueSeLePedira.ActividadORiesgoNoValido");
        var centros = new List<Guid> { _centro.Id };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: centros);
        (await Pedir(valida, alcance: cartera, invalidador: new RetirarCentro(centros))).Error.Codigo.Should().Be("QueSeLePedira.NoEncontrado");
        centros.Should().BeEmpty();
    }

    private sealed class RetirarCentro(List<Guid> centros) : IInvalidadorAlcance
    {
        public void Invalidar() => centros.Clear();
    }

    [Fact]
    public async Task Un_contrato_hipotetico_con_las_mismas_Actividades_y_riesgos_pide_lo_mismo_que_el_guardado()
    {
        var guardado = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        var hipotetico = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(
            _centro.Id, [_actividad.Id], [_riesgo.Id]))).Valor;

        hipotetico.ContratoAccesoId.Should().BeNull();
        hipotetico.CentroId.Should().Be(_centro.Id);
        hipotetico.ClienteEmpresarialId.Should().Be(_cliente, "sale del Cliente empresarial del Centro");
        hipotetico.Should().BeEquivalentTo(guardado, o => o.Excluding(d => d.ContratoAccesoId));
    }

    [Fact]
    public async Task De_un_contrato_guardado_no_cuenta_una_Actividad_cerrada_antes_de_hoy()
    {
        // B15b-5 L3, como en la aptitud: la Actividad se cerró ayer, 16/11/2026, con último día ayer.
        _contratos.ListaActividades.Single()
            .Cerrar(_contrato, Dia.AddDays(-1), "Fin de los trabajos", _usuario, Ahora.UtcDateTime.AddDays(-1));

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        dto.Trabajadores.Should().NotContain(r => r.TipoDocumentoId == _carne.Id, "la Actividad ya no vale en el contrato");
        dto.Trabajadores.Single(r => r.TipoDocumentoId == _formacion.Id).Niveles.Should()
            .ContainSingle("solo queda el nivel de la capa del Centro");
    }

    [Fact]
    public async Task De_un_contrato_guardado_que_aun_no_ha_empezado_pide_lo_de_sus_Actividades_como_si_empezara_hoy()
    {
        var futuro = ContratoFuturoConLaActividad();

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(futuro.Id))).Valor;

        dto.Trabajadores.Should().Contain(r => r.TipoDocumentoId == _carne.Id,
            "IN-08 valora el contrato como si empezara hoy: su Actividad sin primer día propio cuenta");
        dto.Trabajadores.Single(r => r.TipoDocumentoId == _formacion.Id).Niveles.Should()
            .HaveCount(2, "la formación la piden la capa del Centro y la de la Actividad");
    }

    [Fact]
    public async Task La_aptitud_del_mismo_contrato_que_aun_no_ha_empezado_no_cuenta_sus_Actividades()
    {
        var futuro = ContratoFuturoConLaActividad();

        var aptitud = (await ValoradorRequisitoInbound.ExigidosAsync(
                _contratos, _plantillasConsulta, _tipos, _centro.Id, [futuro], Dia, ignorarInicioDelContrato: false,
                CancellationToken.None))
            .De(futuro, EntidadRequisito.Trabajador, null);

        aptitud.Should().NotContain(r => r.TipoDocumentoId == _carne.Id,
            "en la aptitud, antes de que empiece el contrato su Actividad no vale en él");
        aptitud.Should().Contain(r => r.TipoDocumentoId == _formacion.Id, "control: la capa del Centro sí se exige");
    }

    [Fact]
    public async Task De_un_contrato_futuro_cuenta_la_Actividad_que_empieza_con_el_contrato_y_en_la_aptitud_no()
    {
        // Primer día propio = inicio del contrato (01/12/2026, hoy 17/11/2026): el mismo primer día efectivo que sin fecha propia.
        var futuro = ContratoFuturoConLaActividad(conPrimerDiaIgualAlInicio: true);

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(futuro.Id))).Valor;
        var aptitud = (await ValoradorRequisitoInbound.ExigidosAsync(
                _contratos, _plantillasConsulta, _tipos, _centro.Id, [futuro], Dia, ignorarInicioDelContrato: false,
                CancellationToken.None))
            .De(futuro, EntidadRequisito.Trabajador, null);

        dto.Trabajadores.Should().Contain(r => r.TipoDocumentoId == _carne.Id,
            "IN-08 valora las Actividades de un contrato futuro en su inicio, y esta empieza ese día");
        aptitud.Should().NotContain(r => r.TipoDocumentoId == _carne.Id, "en la aptitud, hoy la Actividad aún no vale");
    }

    [Fact]
    public async Task De_un_contrato_ya_empezado_no_cuenta_una_Actividad_que_empieza_manana()
    {
        _contratos.ListaActividades.Clear();
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _actividad, _usuario, Dia.AddDays(1), Dia));

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        dto.Trabajadores.Should().NotContain(r => r.TipoDocumentoId == _carne.Id,
            "con el contrato ya empezado, IN-08 valora hoy y la Actividad empieza mañana");
    }

    /// <summary>
    /// Un contrato guardado del mismo Centro que empieza dentro de 14 días, con la Actividad sin primer día propio o con primer día
    /// propio igual al inicio del contrato.
    /// </summary>
    private ContratoAcceso ContratoFuturoConLaActividad(bool conPrimerDiaIgualAlInicio = false)
    {
        var futuro = ContratoAcceso.Crear(_cliente, _centro.Id, Guid.NewGuid(), Dia.AddDays(14), null, null);
        _contratos.ListaContratos.Add(futuro);
        _contratos.ListaActividades.Add(conPrimerDiaIgualAlInicio
            ? ActividadContrato.Anadir(futuro, _actividad, _usuario, futuro.FechaInicio, Dia)
            : ActividadContrato.Anadir(futuro.Id, _actividad, _usuario));
        return futuro;
    }

    [Theory]
    [InlineData(TipoPlantillaRequisitos.DeCentro, "Seguro de responsabilidad civil")]
    [InlineData(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, "Certificado de estar al corriente con la Seguridad Social")]
    [InlineData(TipoPlantillaRequisitos.PorActividad, "Carné de montador de andamios")]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo, "Formación en uso de arnés")]
    public async Task Cada_capa_aporta_su_requisito_y_dice_de_cual_viene(TipoPlantillaRequisitos capa, string nombre)
    {
        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        var requisito = dto.EmpresaContratista.Concat(dto.Trabajadores).Single(r => r.Nombre == nombre);

        requisito.Niveles.Should().Contain(n => n.Capa == capa);
    }

    [Fact]
    public async Task Una_Actividad_y_un_riesgo_que_no_alcanzan_al_contrato_no_suman_sus_requisitos()
    {
        var sinNada = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id))).Valor;

        sinNada.Trabajadores.Select(r => r.Nombre).Should().BeEquivalentTo("Formación en prevención de riesgos");
        sinNada.Trabajadores.Single().Niveles.Should().ContainSingle().Which.Capa.Should().Be(TipoPlantillaRequisitos.DeCentro);
        sinNada.EmpresaContratista.Select(r => r.Nombre).Should().BeEquivalentTo(
            "Seguro de responsabilidad civil", "Certificado de estar al corriente con la Seguridad Social");
        var seguro = sinNada.EmpresaContratista.Single(r => r.TipoDocumentoId == _seguro.Id);
        seguro.Niveles.Select(n => n.Capa).Should().BeEquivalentTo(
            new TipoPlantillaRequisitos?[] { TipoPlantillaRequisitos.DeCentro, TipoPlantillaRequisitos.ExigenciasClienteEmpresarial });
        seguro.Efecto.Should().Be(EfectoRequisito.BloqueaAcceso | EfectoRequisito.BloqueaPago);
    }

    [Fact]
    public async Task Un_riesgo_propuesto_y_no_validado_no_suma_en_un_contrato_guardado()
    {
        var otroRiesgo = RiesgoCatalogo.Nuevo("atrapamiento", "Atrapamiento");
        var plantilla = PlantillaRequisitos.ParaRiesgo(otroRiesgo);
        var tipo = Tipo("Formación en atrapamientos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(plantilla, tipo);
        _plantillas.Plantillas.Add(plantilla);
        _catalogo.Riesgos.Add(otroRiesgo);
        _contratos.ListaRiesgos.Add(RiesgoContrato.Proponer(_contrato.Id, otroRiesgo, _usuario));

        var guardado = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;
        var hipotetico = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(
            _centro.Id, [_actividad.Id], [_riesgo.Id, otroRiesgo.Id]))).Valor;

        guardado.Trabajadores.Should().NotContain(r => r.TipoDocumentoId == tipo.Id, "CA-4: solo suman los riesgos Validados");
        hipotetico.Trabajadores.Should().Contain(r => r.TipoDocumentoId == tipo.Id, "los riesgos del hipotético se dan por Validados");
    }

    [Fact]
    public async Task Un_requisito_que_piden_dos_capas_sale_una_vez_con_el_nivel_mas_exigente_y_la_base_de_la_norma()
    {
        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        var formacion = dto.Trabajadores.Should().ContainSingle(r => r.TipoDocumentoId == _formacion.Id).Subject;

        formacion.NivelOrigen.Should().Be(NivelExigencia.N1, "R-2: gana el más exigente");
        formacion.Niveles.Select(n => (n.NivelOrigen, n.Capa)).Should().Equal(
            (NivelExigencia.N1, TipoPlantillaRequisitos.PorActividad), (NivelExigencia.N3, TipoPlantillaRequisitos.DeCentro));
        formacion.BaseNormativa.Should().Be("Ley 31/1995, art. 19", "la del nivel más exigente que la cita");
        formacion.Niveles.Single(n => n.Capa == TipoPlantillaRequisitos.DeCentro).BaseNormativa.Should().BeNull();
    }

    [Fact]
    public async Task Un_N1_sin_base_normativa_propia_devuelve_el_Fundamento_del_requisito_de_base_que_adopta()
    {
        var examen = Tipo("Reconocimiento médico específico", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(_plantillaCentro, examen, OrigenRequisito.LegalN1, baseNormativa: null);

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        var requisito = dto.Trabajadores.Single(r => r.TipoDocumentoId == examen.Id);
        requisito.NivelOrigen.Should().Be(NivelExigencia.N1);
        requisito.BaseNormativa.Should().Be(FundamentoDe(examen), "sin base normativa en la plantilla, la del requisito de base");
        requisito.Niveles.Should().ContainSingle().Which.BaseNormativa.Should().Be(FundamentoDe(examen));
        // Y si la plantilla cita la suya, gana ella y no el fundamento: son textos distintos.
        var carne = dto.Trabajadores.Single(r => r.TipoDocumentoId == _carne.Id);
        carne.BaseNormativa.Should().Be(BaseDelCarne).And.NotBe(FundamentoDe(_carne));
    }

    [Fact]
    public async Task El_Fundamento_se_lee_tambien_del_requisito_de_base_retirado_despues_de_adoptarlo()
    {
        var examen = Tipo("Reconocimiento médico específico", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(_plantillaCentro, examen, OrigenRequisito.LegalN1, baseNormativa: null);
        _catalogo.Requisitos.Single(r => r.Fundamento == FundamentoDe(examen)).Retirar();

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        dto.Trabajadores.Single(r => r.TipoDocumentoId == examen.Id).BaseNormativa.Should().Be(FundamentoDe(examen));
    }

    [Fact]
    public async Task Una_Actividad_o_un_riesgo_retirado_o_inexistente_se_rechaza_con_un_unico_error_en_un_contrato_hipotetico()
    {
        var actividadRetirada = new ActividadCatalogo("desmontaje-de-andamios", "Desmontaje de andamios");
        actividadRetirada.Retirar();
        var riesgoRetirado = RiesgoCatalogo.Nuevo("golpe-por-objeto", "Golpe por objeto");
        riesgoRetirado.Retirar();
        _catalogo.Actividades.Add(actividadRetirada);
        _catalogo.Riesgos.Add(riesgoRetirado);

        var peticiones = new[]
        {
            ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, [_actividad.Id, actividadRetirada.Id]),
            ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, [_actividad.Id], [_riesgo.Id, riesgoRetirado.Id]),
            ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, [Guid.NewGuid()]),
            ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, riesgoIds: [Guid.NewGuid()]),
        };

        var errores = new List<Error>();
        foreach (var peticion in peticiones)
        {
            var resultado = await Pedir(peticion);
            resultado.EsFallido.Should().BeTrue();
            errores.Add(resultado.Error);
        }

        errores.Select(e => e.Codigo).Distinct().Should().ContainSingle("no distingue retirada de inexistente")
            .Which.Should().Be("QueSeLePedira.ActividadORiesgoNoValido");
        errores.Select(e => e.Mensaje).Distinct().Should().ContainSingle();
        (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, [_actividad.Id], [_riesgo.Id]))).EsExitoso
            .Should().BeTrue("las activas siguen admitiéndose");
    }

    [Fact]
    public async Task El_efecto_es_acceso_pago_ambos_o_solo_aviso_y_el_de_un_requisito_con_varios_niveles_es_la_union()
    {
        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;

        Efecto(dto, "Seguro de responsabilidad civil").Should().Be(EfectoRequisito.BloqueaAcceso | EfectoRequisito.BloqueaPago,
            "el Centro bloquea el acceso y las exigencias del Cliente empresarial, el pago");
        Efecto(dto, "Certificado de estar al corriente con la Seguridad Social").Should().Be(EfectoRequisito.BloqueaPago);
        Efecto(dto, "Carné de montador de andamios").Should().Be(EfectoRequisito.BloqueaAcceso);
        Efecto(dto, "Formación en uso de arnés").Should().Be(EfectoRequisito.SoloAviso, "un requisito que solo avisa también se pide");
    }

    [Fact]
    public async Task Un_ajuste_Incluir_del_contrato_guardado_sale_como_nivel_sin_capa()
    {
        var epi = Tipo("Entrega de EPI", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(
            _contrato.Id, epi,
            new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, false, TiposContratacion.Todos, true, null,
                AmbitoDocumentoRequisito.GeneralTec),
            "Lo pide la dirección de la obra", _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));

        var guardado = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;
        var hipotetico = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(
            _centro.Id, [_actividad.Id], [_riesgo.Id]))).Valor;

        var nivel = guardado.Trabajadores.Single(r => r.TipoDocumentoId == epi.Id).Niveles.Should().ContainSingle().Subject;
        nivel.Capa.Should().BeNull("no es de ninguna plantilla");
        nivel.NivelOrigen.Should().Be(NivelExigencia.N3);
        nivel.Efecto.Should().Be(EfectoRequisito.BloqueaPago);
        hipotetico.Trabajadores.Should().NotContain(r => r.TipoDocumentoId == epi.Id, "un contrato que no existe no tiene ajustes");
    }

    [Fact]
    public async Task Un_No_aplica_vigente_quita_el_requisito_del_contrato_guardado_y_no_del_hipotetico()
    {
        var arnes = _plantillas.Plantillas.SelectMany(p => p.Requisitos).Single(r => r.TipoDocumentoId == _arnes.Id);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, arnes, null, "No hay trabajos en altura", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), _usuario,
            new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));

        var guardado = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor;
        var hipotetico = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(
            _centro.Id, [_actividad.Id], [_riesgo.Id]))).Valor;

        guardado.Trabajadores.Should().NotContain(r => r.TipoDocumentoId == _arnes.Id);
        hipotetico.Trabajadores.Should().Contain(r => r.TipoDocumentoId == _arnes.Id);
    }

    [Theory]
    [InlineData("ES", false, true)]
    [InlineData("es", false, true)]
    [InlineData("PT", true, false)]
    [InlineData(null, true, true)]
    [InlineData(" ", true, true)]
    public async Task El_pais_decide_a_que_Empresa_contratista_se_le_pide_cada_requisito(string? pais, bool extranjero, bool nacional)
    {
        var registro = Tipo("Registro fiscal en el país de origen", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var apostilla = Tipo("Certificado de la Agencia Tributaria", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        Requisito(_plantillaCentro, registro, sePideA: DestinatarioRequisito.Extranjeros);
        Requisito(_plantillaCentro, apostilla, sePideA: DestinatarioRequisito.Nacionales);

        var dto = (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, paisEmpresaContratista: pais))).Valor;

        dto.EmpresaContratista.Any(r => r.TipoDocumentoId == registro.Id).Should().Be(extranjero);
        dto.EmpresaContratista.Any(r => r.TipoDocumentoId == apostilla.Id).Should().Be(nacional);
        dto.PaisEmpresaContratista.Should().Be(string.IsNullOrWhiteSpace(pais) ? null : pais.ToUpperInvariant());
    }

    [Fact]
    public async Task El_pais_del_contrato_guardado_es_el_que_decide()
    {
        var registro = Tipo("Registro fiscal en el país de origen", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        Requisito(_plantillaCentro, registro, sePideA: DestinatarioRequisito.Extranjeros);

        (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor.EmpresaContratista
            .Should().Contain(r => r.TipoDocumentoId == registro.Id, "sin país se pide todo");
        _contrato.FijarPaisEmpresaContratista("ES");
        (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id))).Valor.EmpresaContratista
            .Should().NotContain(r => r.TipoDocumentoId == registro.Id, "España es nacional");
    }

    [Fact]
    public async Task Un_pais_mal_formado_sin_el_pipeline_es_un_error_y_no_pide_todo_en_silencio()
    {
        var resultado = await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id, paisEmpresaContratista: "ESP"));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("QueSeLePedira.PaisNoValido");
    }

    [Theory]
    [InlineData(CapacidadInbound.GestionarInbound)]
    [InlineData(CapacidadInbound.ValidarInbound)]
    [InlineData(CapacidadInbound.GobernarInbound)]
    [InlineData(CapacidadInbound.ControlarAcceso)]
    [InlineData(CapacidadInbound.ParticipanteTec)]
    public async Task Sin_LeerInbound_se_rechaza_aunque_haya_datos(CapacidadInbound concedida)
    {
        foreach (var peticion in new[]
                 { ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id), ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id) })
        {
            var resultado = await Pedir(peticion, puerta: new AutorizacionInboundSoloCon(concedida));

            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        }
    }

    [Fact]
    public async Task Con_LeerInbound_y_nada_mas_se_obtiene()
    {
        var resultado = await Pedir(
            ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id), puerta: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound));

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_usuario_de_portal_se_rechaza_aunque_tenga_la_capacidad()
    {
        var resultado = await Pedir(
            ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id), alcance: new AlcanceDatosServiceFalso(ladoDeGestion: false));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
    }

    [Fact]
    public async Task Una_cartera_que_no_ve_al_Cliente_empresarial_o_al_Centro_no_obtiene_nada_y_no_distingue_de_que_no_exista()
    {
        var sinElCliente = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro.Id]);
        var sinElCentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []);
        var errores = new List<string>();

        foreach (var alcance in new[] { sinElCliente, sinElCentro })
        {
            foreach (var peticion in new[]
                     { ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id), ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id) })
            {
                var resultado = await Pedir(peticion, alcance: alcance);
                resultado.EsFallido.Should().BeTrue();
                errores.Add(resultado.Error.Codigo);
            }
        }

        foreach (var peticion in new[]
                 { ObtenerQueSeLePediraInboundQuery.DeUnContrato(Guid.NewGuid()), ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(Guid.NewGuid()) })
        {
            var resultado = await Pedir(peticion);
            resultado.EsFallido.Should().BeTrue();
            errores.Add(resultado.Error.Codigo);
        }

        errores.Distinct().Should().Equal("QueSeLePedira.NoEncontrado");
    }

    [Fact]
    public async Task Una_cartera_que_ve_el_Centro_y_el_Cliente_obtiene_la_lista()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id]);

        (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContrato(_contrato.Id), alcance: alcance)).EsExitoso.Should().BeTrue();
        (await Pedir(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(_centro.Id), alcance: alcance)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public void El_validador_exige_un_contrato_o_un_Centro_y_rechaza_lo_que_se_ignoraria()
    {
        var validador = new ObtenerQueSeLePediraInboundQueryValidator();
        var id = Guid.NewGuid();

        validador.Validate(new ObtenerQueSeLePediraInboundQuery()).IsValid.Should().BeFalse("ni contrato ni Centro");
        validador.Validate(new ObtenerQueSeLePediraInboundQuery(ContratoAccesoId: id, CentroId: id)).IsValid.Should().BeFalse("los dos");
        validador.Validate(ObtenerQueSeLePediraInboundQuery.DeUnContrato(Guid.Empty)).IsValid.Should().BeFalse();
        validador.Validate(ObtenerQueSeLePediraInboundQuery.DeUnContrato(id)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerQueSeLePediraInboundQuery(ContratoAccesoId: id, ActividadIds: [id])).IsValid.Should().BeFalse(
            "un contrato guardado ya tiene sus Actividades");
        validador.Validate(new ObtenerQueSeLePediraInboundQuery(ContratoAccesoId: id, PaisEmpresaContratista: "PT")).IsValid.Should().BeFalse();
        validador.Validate(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(id, [id], [id], "pt")).IsValid.Should().BeTrue();
        validador.Validate(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(id, paisEmpresaContratista: "P1")).IsValid.Should().BeFalse();
        validador.Validate(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(
            id, Enumerable.Range(0, ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos + 1).Select(_ => Guid.NewGuid()).ToList()))
            .IsValid.Should().BeFalse();
    }

    // Lo que dice el resultado de cada requisito, comparable: tipo, nivel, efecto y, por cada nivel, su origen, su capa y su efecto.
    private static List<string> Proyectar(IEnumerable<RequisitoQueSePideDto> devuelto) =>
        devuelto.Select(r => Linea(
                r.TipoDocumentoId, r.NivelOrigen, r.Efecto, r.Niveles.Select(n => (n.NivelOrigen, n.Capa, n.Efecto))))
            .Order().ToList();

    private static List<string> Proyectar(IEnumerable<RequisitoEfectivo> esperado) =>
        esperado.Select(r => Linea(
                r.TipoDocumentoId, r.NivelOrigen, Efecto(r.BloqueaAcceso, r.BloqueaPago),
                r.Niveles.Select(n => (n.NivelOrigen, n.Capa, Efecto(n.BloqueaAcceso, n.BloqueaPago)))))
            .Order().ToList();

    private static string Linea(
        Guid tipo, NivelExigencia nivel, EfectoRequisito efecto, IEnumerable<(NivelExigencia Nivel, TipoPlantillaRequisitos? Capa, EfectoRequisito Efecto)> niveles) =>
        $"{tipo}|{nivel}|{efecto}|{string.Join(",", niveles.Select(n => $"{n.Nivel}/{n.Capa}/{n.Efecto}").Order())}";

    private static EfectoRequisito Efecto(bool acceso, bool pago) =>
        (acceso ? EfectoRequisito.BloqueaAcceso : EfectoRequisito.SoloAviso) | (pago ? EfectoRequisito.BloqueaPago : EfectoRequisito.SoloAviso);

    private static EfectoRequisito Efecto(QueSeLePediraInboundDto dto, string nombre) =>
        dto.EmpresaContratista.Concat(dto.Trabajadores).Single(r => r.Nombre == nombre).Efecto;

    private async Task<Result<QueSeLePediraInboundDto>> Pedir(
        ObtenerQueSeLePediraInboundQuery peticion, IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null,
        IInvalidadorAlcance? invalidador = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerQueSeLePediraInboundQueryHandler(
            _contratos, _plantillasConsulta, _tipos, _centros, _catalogo, alcance ?? new AlcanceDatosServiceFalso(),
            puerta ?? new AutorizacionInboundQuePermite(), invalidador ?? new InvalidadorAlcanceInerte(),
            new Configuracion.TenantActualFijo(Guid.NewGuid()), new CurrentUserServiceFalso(_usuario));
        return await handler.Handle(peticion, CancellationToken.None);
    }

    private TipoDocumento Tipo(string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento grupo)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumento tipo, OrigenRequisito origen = OrigenRequisito.PropioTenant, bool bloqueaAcceso = true,
        bool bloqueaPago = false, string? baseNormativa = null, DestinatarioRequisito sePideA = DestinatarioRequisito.Todos)
    {
        // Un requisito legal adopta uno del catálogo base de su nivel (CA-3, CA-7), cuyo fundamento es un texto distinto de la base
        // normativa de la plantilla; los demás son propios o exigencias del Cliente empresarial.
        var requisitoBase = origen == OrigenRequisito.LegalN1
            ? new RequisitoBase($"base-{Guid.NewGuid():N}", "Requisito de base", FundamentoDe(tipo), NivelExigencia.N1)
            : null;
        if (requisitoBase is not null)
            _catalogo.Requisitos.Add(requisitoBase);
        return plantilla.AnadirRequisito(tipo, requisitoBase, new AtributosRequisito(
            origen, ModoVigenciaRequisito.LaPoneElDocumento, null, null, bloqueaAcceso, null, sePideA, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec)
        {
            BloqueaPago = bloqueaPago,
            BaseNormativa = baseNormativa,
        });
    }

    private static string FundamentoDe(TipoDocumento tipo) => $"Fundamento del catálogo base de {tipo.Nombre}";

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
