using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Informe de cumplimiento documental (IN-53a): por Centro y por Empresa contratista, requisitos al día y no al día de la
/// Empresa y de sus Trabajadores, con totales. «Al día» es el criterio del gate (<c>ValoradorRequisitoInbound</c>, el de «Aptos
/// hoy»); aquí se prueba el recuento y la autorización. Los datos son ficticios. La RLS entre Tenants TCE no se prueba en esta
/// capa: los dobles no tienen Tenants.
/// </summary>
public partial class ObtenerInformeCumplimientoInboundTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly Centro _centro;
    private readonly Empresa _montajes = new("Montajes Moncayo S.L.");
    private readonly ContratoAcceso _contrato;
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumento _seguro;
    private readonly TipoDocumento _formacion;

    public ObtenerInformeCumplimientoInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _centro = new Centro(_cliente, Guid.NewGuid(), "Planta Delta Norte");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.Add(_montajes);
        _contrato = Contrato(_centro.Id, _montajes.Id);

        _seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _formacion = Tipo("Carné de operador de plataforma elevadora", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        _plantilla = PlantillaRequisitos.ParaCentro(_centro.Id);
        Requisito(_plantilla, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Requisito(_plantilla, _formacion, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(_plantilla);
    }

    [Fact]
    public async Task Si_se_pierde_la_cartera_durante_la_lectura_no_entrega_el_recuento_anterior()
    {
        var clientes = new List<Guid> { _cliente };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientes,
            centroIdsVisibles: [_centro.Id]);
        _contratos.AlLeerAsignaciones = _ => clientes.Clear();
        (await Consultar(alcance: cartera)).Should().Be(InformeCumplimientoInboundDto.Vacio);
        clientes.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Centro_dado_de_baja_no_cuenta_en_el_informe_aunque_su_contrato_siga_activo()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Sur");
        _centros.ListaCentros.Add(sur);
        var plantilla = PlantillaRequisitos.ParaCentro(sur.Id);
        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(plantilla);
        _contratos.SembrarAsignacion(Contrato(sur.Id, _montajes.Id), _tenantContratista, Guid.NewGuid());
        (await Consultar()).Centros.Select(c => c.CentroId).Should().BeEquivalentTo([_centro.Id, sur.Id], "control antes de la baja");

        _contratos.CentrosDeBaja.Add(_centro.Id);
        var informe = await Consultar();

        _contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        var centro = informe.Centros.Should().ContainSingle().Which;
        centro.CentroId.Should().Be(sur.Id);
        informe.Total.Should().Be(centro.Total);
        informe.TotalesPorEmpresaContratista.Should().ContainSingle().Which.Recuento.Should().Be(centro.Total);
    }

    [Fact]
    public async Task Un_Centro_que_se_da_de_baja_durante_la_lectura_deja_sin_efecto_el_recuento()
    {
        (await Consultar()).Centros.Should().ContainSingle("control antes de la baja");
        _contratos.AlLeerAsignaciones = _ => _contratos.CentrosDeBaja.Add(_centro.Id);

        (await Consultar()).Should().Be(InformeCumplimientoInboundDto.Vacio);

        _contratos.CentrosDeBaja.Should().Contain(_centro.Id);
    }

    [Fact]
    public async Task Cuenta_una_sola_vez_por_Empresa_a_quien_trabaja_en_dos_Centros_sin_unificar_sus_requisitos()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Sur");
        _centros.ListaCentros.Add(sur);
        var plantilla = PlantillaRequisitos.ParaCentro(sur.Id);
        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(plantilla);
        var segundo = Contrato(sur.Id, _montajes.Id);
        var ana = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, ana);
        _contratos.SembrarAsignacion(segundo, _tenantContratista, ana);
        _contratos.SembrarAsignacion(segundo, _tenantContratista, Guid.NewGuid());

        var informe = await Consultar();

        var empresa = informe.TotalesPorEmpresaContratista.Should().ContainSingle().Which;
        empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
        empresa.TrabajadoresConfirmados.Should().Be(2);
        empresa.ParticipacionesValoradas.Should().BeEquivalentTo(
            new[] { _contrato.Participaciones.Single().Id, segundo.Participaciones.Single().Id });
        empresa.Recuento.Should().Be(informe.Total);
        empresa.Recuento.RequisitosTrabajadorNoAlDia.Should().Be(3);
        informe.Centros.Single(c => c.CentroId == _centro.Id).EmpresasContratistas.Single().TrabajadoresConfirmados.Should().Be(1);
        informe.Centros.Single(c => c.CentroId == sur.Id).EmpresasContratistas.Single().TrabajadoresConfirmados.Should().Be(2);

        var acotado = await Consultar(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id]));
        var visible = acotado.TotalesPorEmpresaContratista.Should().ContainSingle().Which;
        visible.TrabajadoresConfirmados.Should().Be(1);
        visible.ParticipacionesValoradas.Should().Equal(_contrato.Participaciones.Single().Id);
        visible.Recuento.RequisitosTrabajadorNoAlDia.Should().Be(1);
    }

    [Fact]
    public async Task Cuenta_a_quien_no_ha_subido_nada_una_vez_por_Empresa_y_sus_requisitos_en_cada_contrato()
    {
        var segundo = Contrato(_centro.Id, _montajes.Id);
        var ana = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, ana);
        _contratos.SembrarAsignacion(segundo, _tenantContratista, ana);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        _contratos.SembrarAsignacion(segundo, _tenantContratista, Guid.NewGuid()).Retirar(_usuario, Ahora.UtcDateTime);
        var lecturas = new List<Guid>();
        _contratos.AlLeerAsignaciones = lecturas.Add;
        var informe = await Consultar();
        informe.Centros.Single().EmpresasContratistas.Single().TrabajadoresConfirmados.Should().Be(1);
        informe.Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 0, 2));
        lecturas.Should().Equal(_tenantContratista);
    }

    [Fact]
    public async Task Solo_cuentan_las_asignaciones_confirmadas_vigentes_de_cada_Tenant_TEC_en_un_lote_por_Tenant()
    {
        var otroTec = Guid.NewGuid();
        AnadirEmpresaParticipante(otroTec);
        var lecturas = new List<Guid>();
        _contratos.AlLeerAsignaciones = lecturas.Add;
        var emision = new DateOnly(2026, 6, 1);
        var pilar = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, pilar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        Dar(pilar, "Pilar", _formacion, emision)
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Dar(pilar, "Pilar", _formacion, emision, tenantTecId: otroTec);
        var ivan = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, ivan, EstadoAsignacionTrabajadorContrato.Rechazada);
        Dar(ivan, "Iván", _formacion, emision);
        var ana = Guid.NewGuid();
        Dar(ana, "Ana", _formacion, emision)
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, ana).Retirar(_usuario, Ahora.UtcDateTime);

        (await Consultar()).Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 1, 0));
        lecturas.Should().BeEquivalentTo(new[] { _tenantContratista, otroTec });

        _contratos.SembrarAsignacion(_contrato, _tenantContratista, ana);
        (await Consultar()).Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 1, 1),
            "tras la reincorporación vuelve a contar la evidencia rechazada de Ana");
    }

    [Fact]
    public async Task Sin_linea_Inbound_vigente_el_informe_no_devuelve_ni_siquiera_el_seguro_de_Empresa_pendiente()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var mediador = new MediatorFalso { Respuesta = false };

        var resultado = await CrearHandler(mediador).Handle(new ObtenerInformeCumplimientoInboundQuery(), CancellationToken.None);

        resultado.Should().BeNull();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<LineaInboundVigenteQuery>();
    }

    [Fact]
    public async Task Si_falla_el_segundo_lote_de_asignaciones_no_se_devuelve_un_informe_parcial()
    {
        var otroTec = Guid.NewGuid();
        AnadirEmpresaParticipante(otroTec);
        Dar(Guid.NewGuid(), "Pilar", _formacion, new DateOnly(2026, 6, 1));
        Dar(Guid.NewGuid(), "Ana", _formacion, new DateOnly(2026, 6, 1), tenantTecId: otroTec);
        var lecturas = 0;
        _contratos.AlLeerAsignaciones = _ =>
        {
            if (++lecturas == 2)
                throw new InvalidOperationException("Fallo de lectura de asignaciones");
        };

        await FluentActions.Awaiting(() => Consultar()).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Fallo de lectura de asignaciones");
    }

    [Fact]
    public async Task Un_requisito_obligatorio_validado_y_vigente_esta_al_dia()
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var recuento = (await Consultar()).Total;

        recuento.Should().Be(new RecuentoCumplimientoInbound(1, 0, 1, 0));
    }

    [Fact]
    public async Task Un_documento_subido_sin_veredicto_no_esta_al_dia()
    {
        // Sin validar no hay evidencia: el seguro está subido, pero el Gestor CAE aún no lo ha validado.
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var recuento = (await Consultar()).Total;

        recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 1, 0));
    }

    [Fact]
    public async Task Una_evidencia_rechazada_no_esta_al_dia()
    {
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);

        var recuento = (await Consultar()).Total;

        recuento.RequisitosTrabajadorAlDia.Should().Be(0);
        recuento.RequisitosTrabajadorNoAlDia.Should().Be(1);
    }

    [Theory]
    [InlineData("2025-11-10", 1, 0, "venció hace 7 días: dentro de los 15 de tolerancia, como el gate")]
    [InlineData("2025-10-01", 0, 1, "venció hace más de 15 días: fuera de tolerancia")]
    public async Task La_tolerancia_del_requisito_se_respeta_como_en_el_gate(string emision, int alDia, int noAlDia, string porQue)
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, DateOnly.Parse(emision));

        var recuento = (await Consultar()).Total;

        (recuento.RequisitosTrabajadorAlDia, recuento.RequisitosTrabajadorNoAlDia).Should().Be((alDia, noAlDia), porQue);
    }

    [Fact]
    public async Task Un_requisito_opcional_sin_documento_no_cuenta_como_no_al_dia()
    {
        var curso = Tipo("Curso de orden y limpieza", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(_plantilla, curso, ModoVigenciaRequisito.Fija, 12, bloquea: false);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var recuento = (await Consultar()).Total;

        recuento.Should().Be(new RecuentoCumplimientoInbound(1, 0, 1, 0), "el opcional vacío ni suma ni resta");
    }

    [Fact]
    public async Task Los_totales_por_Centro_y_el_general_suman_las_filas_por_Empresa_contratista()
    {
        // Centro 1, Montajes: seguro validado; Pilar al día e Iván vencido fuera de tolerancia.
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(Guid.NewGuid(), "Iván Bescós Lacasa", _formacion, new DateOnly(2025, 1, 1));
        // Centro 1, otra Empresa contratista sin nada validado: su seguro no está al día.
        var cimentaciones = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(cimentaciones);
        Contrato(_centro.Id, cimentaciones.Id);
        // Centro 2, solo un requisito de Empresa, validado.
        var centro2 = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(centro2);
        var plantilla2 = PlantillaRequisitos.ParaCentro(centro2.Id);
        Requisito(plantilla2, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla2);
        var contrato2 = Contrato(centro2.Id, _montajes.Id);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1), contrato: contrato2);

        var informe = await Consultar();

        informe.Centros.Select(c => c.Centro).Should().Equal("Almacén Delta Sur", "Planta Delta Norte");
        var norte = informe.Centros.Single(c => c.CentroId == _centro.Id);
        norte.EmpresasContratistas.Select(e => e.EmpresaContratista).Should().Equal("Cimentaciones Cinca S.A.", "Montajes Moncayo S.L.");
        norte.EmpresasContratistas.Single(e => e.EmpresaContratistaId == _montajes.Id).Recuento.Should().Be(new RecuentoCumplimientoInbound(1, 0, 1, 1));
        norte.EmpresasContratistas.Single(e => e.EmpresaContratistaId == cimentaciones.Id).Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 0));
        norte.Total.Should().Be(new RecuentoCumplimientoInbound(1, 1, 1, 1));
        informe.Centros.Single(c => c.CentroId == centro2.Id).Total.Should().Be(new RecuentoCumplimientoInbound(1, 0, 0, 0));
        informe.Total.Should().Be(new RecuentoCumplimientoInbound(2, 1, 1, 1));
        informe.Total.TotalAlDia.Should().Be(3);
        informe.Total.TotalNoAlDia.Should().Be(2);
    }

    [Fact]
    public async Task El_No_aplica_y_el_ajuste_solo_afectan_a_su_contrato_aunque_los_Centros_compartan_exigencias()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        Contrato(sur.Id, _montajes.Id);
        var comunes = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var recibo = Tipo("Recibo del seguro", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var certificado = Tipo("Certificado de cobertura", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var exento = Requisito(comunes, recibo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var ajustado = Requisito(comunes, certificado, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(comunes);
        var dia = new DateOnly(2026, 11, 17);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, exento, null, "Pago exento", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, dia, null, dia));
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(
            _contrato.Id, ajustado, certificado, new ValoresModificadosRequisito(null, null, null, false),
            "Solo informativo", _usuario, dia, null, dia));
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var centros = (await Consultar()).Centros;

        centros.Single(c => c.CentroId == _centro.Id).Total.Should().Be(new RecuentoCumplimientoInbound(2, 0, 0, 0),
            "cuentan el seguro y el «No aplica», pero el certificado ya no bloquea");
        centros.Single(c => c.CentroId == sur.Id).Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 0, 0));
    }

    [Fact]
    public async Task Solo_acredita_la_equivalencia_de_su_Centro_con_ambos_tipos_sin_archivar()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        var plantillaSur = PlantillaRequisitos.ParaCentro(sur.Id);
        var seguroSur = Requisito(plantillaSur, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantillaSur);
        var poliza = Tipo("Póliza general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var anterior = Tipo("Póliza anterior", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var seguroNorte = _plantilla.Requisitos.Single(r => r.TipoDocumentoId == _seguro.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, seguroNorte));
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(anterior, seguroSur));
        var emision = new DateOnly(2026, 1, 1);
        var vence = new DateOnly(2027, 1, 1);
        Dar(null, "Montajes Moncayo S.L.", poliza, emision, venc: vence);
        Dar(null, "Montajes Moncayo S.L.", poliza, emision, contratoSur, venc: vence);
        Dar(null, "Montajes Moncayo S.L.", anterior, emision, contratoSur, venc: vence);
        anterior.Archivar(sustituto: null);

        var centros = (await Consultar()).Centros;

        centros.Single(c => c.CentroId == _centro.Id).Total.Should().Be(new RecuentoCumplimientoInbound(1, 0, 0, 0));
        centros.Single(c => c.CentroId == sur.Id).Total.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 0));
    }

    [Fact]
    public async Task El_lote_separa_plantillas_asignaciones_y_No_aptos_por_Centro_y_lee_una_vez_por_Tenant_TEC()
    {
        var aptitud = Aptitud();
        var pilar = Guid.NewGuid();
        var emision = new DateOnly(2026, 6, 1);
        Dar(pilar, "Pilar", _formacion, emision);
        Dar(pilar, "Pilar", aptitud, emision, conclusion: ConclusionAptitud.Apto);
        var otroTec = Guid.NewGuid();
        AnadirEmpresaParticipante(otroTec);
        Dar(Guid.NewGuid(), "Ana", _formacion, emision, tenantTecId: otroTec);

        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var plantilla = PlantillaRequisitos.ParaCentro(sur.Id);
        Requisito(plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(plantilla);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        Dar(pilar, "Pilar", aptitud, new DateOnly(2026, 9, 1), contratoSur, conclusion: ConclusionAptitud.NoApto);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván", aptitud, emision, contratoSur, conclusion: ConclusionAptitud.Apto, asignar: false);
        _contratos.SembrarAsignacion(contratoSur, _tenantContratista, ivan, centroId: _centro.Id);

        var informe = await Consultar();

        _contratos.TenantsTecConsultados.Should().BeEquivalentTo(new[] { _tenantContratista, otroTec });
        informe.Centros.Select(c => c.CentroId).Should().Equal(sur.Id, _centro.Id);
        informe.Centros[0].Total.Should().Be(new RecuentoCumplimientoInbound(0, 0, 0, 1),
            "solo se pide la aptitud de Pilar y la asignación de Iván indica otro Centro");
        informe.Centros[1].Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 3, 1),
            "el No apto del Sur no bloquea a Pilar en el Norte y solo falta la aptitud de Ana entre los Trabajadores");
    }

    [Fact]
    public async Task Dos_Tenants_TEC_en_el_mismo_contrato_cuentan_solo_sus_evidencias_en_su_Empresa_contratista()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var conUna = (await Consultar()).Centros.Single().EmpresasContratistas.Single();
        conUna.EmpresaContratistaId.Should().Be(_montajes.Id);
        conUna.Recuento.Should().Be(new RecuentoCumplimientoInbound(1, 0, 1, 0));

        var otroTenantTec = Guid.NewGuid();
        var cimentaciones = AnadirEmpresaParticipante(otroTenantTec);
        Dar(Guid.NewGuid(), "Iván Bescós Lacasa", _formacion, new DateOnly(2025, 1, 1), tenantTecId: otroTenantTec);

        var informe = await Consultar();

        var centro = informe.Centros.Single();
        centro.EmpresasContratistas.Should().HaveCount(2).And.Contain(conUna);
        var otra = centro.EmpresasContratistas.Single(e => e.EmpresaContratistaId == cimentaciones.Id);
        otra.EmpresaContratista.Should().Be(cimentaciones.RazonSocial);
        otra.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 1));
        centro.Total.Should().Be(new RecuentoCumplimientoInbound(1, 1, 1, 1));
        informe.Total.Should().Be(centro.Total);
    }

    [Fact]
    public async Task La_participacion_retirada_hoy_no_aporta_evidencias_y_la_vigente_sin_evidencias_debe_el_seguro()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        var cimentaciones = AnadirEmpresaParticipante(Guid.NewGuid());
        _contrato.RetirarParticipacion(_montajes.Id, DateOnly.FromDateTime(Ahora.UtcDateTime), _usuario, Ahora.UtcDateTime);

        var informe = await Consultar();

        var unica = informe.Centros.Single().EmpresasContratistas.Single();
        unica.EmpresaContratistaId.Should().Be(cimentaciones.Id);
        unica.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 0));
        informe.Total.Should().Be(unica.Recuento);
    }

    [Fact]
    public async Task El_Centro_cuenta_con_una_participacion_vinculada_aunque_el_contrato_no_tenga_el_vinculo_de_compatibilidad()
    {
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.TenantContratistaId))!.SetValue(_contrato, null);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var informe = await Consultar();

        informe.Centros.Single().CentroId.Should().Be(_centro.Id);
        informe.Total.Should().Be(new RecuentoCumplimientoInbound(1, 0, 0, 0));
    }

    [Fact]
    public async Task Dos_participaciones_vigentes_del_mismo_Tenant_TEC_no_permiten_elegir_una_Empresa_contratista()
    {
        AnadirEmpresaParticipante(_tenantContratista);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        (await Consultar()).Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_contrato_que_no_cuenta_hoy_no_entra_en_el_informe()
    {
        _contrato.Suspender();

        (await Consultar()).Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_contrato_sin_participacion_vigente_y_vinculada_no_entra_en_el_informe_aunque_la_columna_siga_vinculada()
    {
        // IN-44, parte 2c1: el universo del informe es el del gate. Montajes se retira hoy (D3: el día de la retirada ya no
        // cuenta) y la Empresa contratista que la releva no está vinculada con ningún Tenant TEC; ContratosAcceso.TenantContratistaId
        // sigue con valor, así que el filtro por la columna lo contaría.
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        _contrato.RetirarParticipacion(_montajes.Id, DateOnly.FromDateTime(Ahora.UtcDateTime), _usuario, Ahora.UtcDateTime);
        _contrato.TenantContratistaId.Should().NotBeNull("control: la columna de compatibilidad sigue vinculada");

        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        (await Consultar()).Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task La_peticion_no_lleva_ninguna_coordenada_de_Tenant_ni_de_Centro()
    {
        // La RLS aísla a otro Tenant TCE en la base (no se modela aquí); lo que sí se fija es que la petición no puede
        // transportar un Tenant, un Centro ni una cartera a los que apuntar.
        typeof(ObtenerInformeCumplimientoInboundQuery).GetProperties()
            .Where(p => p.Name != "EqualityContract").Should().BeEmpty();
    }

    [Theory]
    [InlineData(CapacidadInbound.LeerInbound)]
    [InlineData(CapacidadInbound.GestionarInbound)]
    [InlineData(CapacidadInbound.ControlarAcceso)]
    public async Task Sin_ValidarInbound_se_deniega_el_informe_aunque_haya_datos(CapacidadInbound concedida)
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var informe = await Consultar(new AutorizacionInboundSoloCon(concedida));

        informe.Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_usuario_de_portal_no_obtiene_el_informe_aunque_tenga_la_capacidad()
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var informe = await Consultar(alcance: new AlcanceDatosServiceFalso(ladoDeGestion: false));

        informe.Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task Una_cartera_acotada_solo_ve_los_Centros_de_su_alcance()
    {
        var centro2 = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(centro2);
        Contrato(centro2.Id, _montajes.Id);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var informe = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []));

        var centro = informe.Centros.Should().ContainSingle().Which;
        centro.Centro.Should().Be("Planta Delta Norte", "el otro Centro no sale ni por nombre");
        var fila = centro.EmpresasContratistas.Should().ContainSingle().Which;
        fila.EmpresaContratistaId.Should().Be(_montajes.Id);
        fila.EmpresaContratista.Should().BeNull();
        fila.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 1, 0));
    }

    [Fact]
    public async Task Una_cartera_sin_Centros_visibles_no_obtiene_nada()
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var informe = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []));

        informe.Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio);
    }

    [Fact]
    public async Task Una_cartera_que_no_ve_al_Cliente_empresarial_del_contrato_no_ve_el_Centro()
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var informe = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro.Id]));

        informe.Should().BeEquivalentTo(InformeCumplimientoInboundDto.Vacio, "el Centro es visible, pero ningún contrato lo es");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_No_apto_de_otro_contrato_activo_bloquea_sin_sumar_al_Trabajador_con_asignacion_pendiente_o_retirada(bool retirada)
    {
        var aptitud = Aptitud();
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar", aptitud, new DateOnly(2026, 9, 1), conclusion: ConclusionAptitud.Apto);
        var otro = Contrato(_centro.Id, Guid.NewGuid());
        var asignacion = _contratos.SembrarAsignacion(otro, _tenantContratista, pilar,
            retirada ? EstadoAsignacionTrabajadorContrato.Confirmada : EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        if (retirada)
            asignacion.Retirar(_usuario, Ahora.UtcDateTime);
        (await Consultar()).Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 2, 0));

        Dar(pilar, "Pilar", aptitud, new DateOnly(2026, 10, 1), otro, conclusion: ConclusionAptitud.NoApto, asignar: false);
        var informe = await Consultar();

        informe.Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 1, 1),
            "cuentan ambas Empresas, pero solo la formación y la aptitud del contrato confirmado");
        informe.Centros.Single().EmpresasContratistas.Single(e => e.EmpresaContratistaId == _montajes.Id)
            .Recuento.RequisitosTrabajadorNoAlDia.Should().Be(1);
    }

    [Fact]
    public async Task Un_No_apto_de_un_contrato_suspendido_del_Centro_deja_al_Trabajador_no_al_dia()
    {
        var aptitud = Aptitud();
        var t = Guid.NewGuid();
        var ajeno = Contrato(_centro.Id, Guid.NewGuid());
        ajeno.Suspender();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 3, 1), conclusion: ConclusionAptitud.Apto);
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 9, 1), contrato: ajeno, conclusion: ConclusionAptitud.NoApto);

        var recuento = (await Consultar()).Total;

        (recuento.RequisitosTrabajadorAlDia, recuento.RequisitosTrabajadorNoAlDia).Should().Be((1, 1), "como el gate, el No apto ajeno gana al Apto propio");
    }

    [Fact]
    public async Task Un_No_apto_de_un_contrato_de_un_Cliente_empresarial_que_la_cartera_no_ve_no_cuenta()
    {
        var aptitud = Aptitud();
        var t = Guid.NewGuid();
        var ajeno = Contrato(_centro.Id, Guid.NewGuid(), Guid.NewGuid());
        ajeno.Suspender();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 3, 1), conclusion: ConclusionAptitud.Apto);
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 9, 1), contrato: ajeno, conclusion: ConclusionAptitud.NoApto);

        var recuento = (await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id]))).Total;

        (recuento.RequisitosTrabajadorAlDia, recuento.RequisitosTrabajadorNoAlDia).Should().Be((2, 0), "ese No apto es de un contrato que el actor no ve");
    }

    [Fact]
    public async Task Dos_contratos_de_la_misma_Empresa_contratista_en_un_Centro_suman_en_su_fila()
    {
        Contrato(_centro.Id, _montajes.Id);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var informe = await Consultar();

        informe.Centros.Single().EmpresasContratistas.Should().ContainSingle()
            .Which.Recuento.Should().Be(new RecuentoCumplimientoInbound(1, 1, 0, 0), "un seguro validado en un contrato y ninguno en el otro");
    }

    [Fact]
    public async Task El_mismo_tipo_pedido_por_la_plantilla_del_Centro_y_por_el_Cliente_empresarial_cuenta_una_vez()
    {
        var delCliente = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(delCliente, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(delCliente);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var recuento = (await Consultar()).Total;

        (recuento.RequisitosEmpresaAlDia, recuento.RequisitosEmpresaNoAlDia).Should().Be((1, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_mismo_tipo_con_resultados_distintos_en_dos_plantillas_cuenta_el_peor(bool laEstrictaEsLaDelCentro)
    {
        // El gate evalúa cada plantilla por separado y basta que una bloquee: aquí el seguro está al día para la que deja
        // al documento fijar el vencimiento (2027) y vencido para la que lo fija en 6 meses desde la emisión (julio de 2026).
        // Se prueba con la estricta en cada plantilla porque el orden entre dos requisitos del mismo tipo no está fijado.
        _plantillas.Plantillas.Clear();
        var delCentro = PlantillaRequisitos.ParaCentro(_centro.Id);
        var delCliente = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(delCentro, _seguro, laEstrictaEsLaDelCentro ? ModoVigenciaRequisito.Fija : ModoVigenciaRequisito.LaPoneElDocumento,
            laEstrictaEsLaDelCentro ? 6 : null);
        Requisito(delCliente, _seguro, laEstrictaEsLaDelCentro ? ModoVigenciaRequisito.LaPoneElDocumento : ModoVigenciaRequisito.Fija,
            laEstrictaEsLaDelCentro ? null : 6);
        _plantillas.Plantillas.Add(delCentro);
        _plantillas.Plantillas.Add(delCliente);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var recuento = (await Consultar()).Total;

        (recuento.RequisitosEmpresaAlDia, recuento.RequisitosEmpresaNoAlDia).Should().Be((0, 1), "cuenta el peor de los dos, no el mejor ni el primero");
    }

    [Fact]
    public async Task Un_contrato_que_cuenta_pero_la_cartera_no_ve_no_aporta_filas_ni_requisitos_ni_No_aptos_si_hay_otro_visible()
    {
        var aptitud = Aptitud();
        var cimentaciones = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(cimentaciones);
        var clienteNoVisible = Guid.NewGuid();
        var delClienteNoVisible = PlantillaRequisitos.ParaExigenciasDe(clienteNoVisible);
        var curso = Tipo("Curso de orden y limpieza", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(delClienteNoVisible, curso, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(delClienteNoVisible);
        var noVisible = Contrato(_centro.Id, cimentaciones.Id, clienteNoVisible);
        var t = Guid.NewGuid();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 3, 1), conclusion: ConclusionAptitud.Apto);
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 9, 1), contrato: noVisible, conclusion: ConclusionAptitud.NoApto);

        var informe = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [_montajes.Id]));

        var fila = informe.Centros.Single().EmpresasContratistas.Should().ContainSingle("la Empresa del contrato no visible no sale").Subject;
        fila.EmpresaContratista.Should().Be("Montajes Moncayo S.L.");
        fila.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 2, 0),
            "ni sus exigencias ni su No apto afectan al contrato visible");
    }

    [Fact]
    public async Task El_mismo_tipo_en_dos_plantillas_sin_documento_cuenta_una_vez_como_no_al_dia()
    {
        var delCliente = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(delCliente, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(delCliente);

        var recuento = (await Consultar()).Total;

        (recuento.RequisitosEmpresaAlDia, recuento.RequisitosEmpresaNoAlDia).Should().Be((0, 1));
    }

    [Fact]
    public async Task Las_exigencias_de_un_Cliente_empresarial_no_cuentan_en_el_contrato_de_otro_y_el_informe_coincide_con_la_aptitud()
    {
        // CA-1: el Cliente empresarial A exige un requisito de Empresa y otro de Trabajador que no están en la plantilla del
        // Centro; el contrato del Cliente empresarial B en el mismo Centro no los recibe, ni en el informe ni en la aptitud.
        var planPrevencion = Tipo("Plan de prevención de riesgos laborales", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var confinados = Tipo("Formación en espacios confinados", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        var exigenciasDeA = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigenciasDeA, planPrevencion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Requisito(exigenciasDeA, confinados, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(exigenciasDeA);
        var cimentaciones = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(cimentaciones);
        var contratoDeB = Contrato(_centro.Id, cimentaciones.Id, Guid.NewGuid());
        var pilar = Guid.NewGuid();
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        var ivan = Guid.NewGuid();
        Dar(null, "Cimentaciones Cinca S.A.", _seguro, new DateOnly(2026, 1, 1), contratoDeB, venc: new DateOnly(2027, 1, 1));
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), contratoDeB);

        var informe = await Consultar();
        var aptitud = await EvaluarAptitud();

        var filas = informe.Centros.Single().EmpresasContratistas;
        filas.Single(f => f.EmpresaContratistaId == _montajes.Id).Recuento.Should().Be(new RecuentoCumplimientoInbound(1, 1, 1, 1),
            "al contrato de A le cuentan la plantilla del Centro y las exigencias de A");
        filas.Single(f => f.EmpresaContratistaId == cimentaciones.Id).Recuento.Should().Be(new RecuentoCumplimientoInbound(1, 0, 1, 0),
            "las exigencias de A no alcanzan al contrato de B");
        aptitud.Trabajadores.Single(t => t.Dto.TrabajadorId == pilar).Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto,
            "como en el informe, a Pilar le falta lo que exige A");
        var deIvan = aptitud.Trabajadores.Single(t => t.Dto.TrabajadorId == ivan);
        deIvan.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "como en el informe, el contrato de B está al día");
        deIvan.Pendientes.Should().BeEmpty();
    }

    [Fact]
    public void La_revalidacion_de_un_nivel_no_oculta_otro_sin_acreditar_ni_revela_datos_reservados()
    {
        var tipo = _seguro.Id;
        var valor = new RequisitoValorado("Seguro", SujetoDelRequisitoInbound.EmpresaContratista,
            new ResultadoRequisito(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null),
            false, false)
        { HayRevalidacionPendiente = true };
        var pendiente = new RequisitoDeSujetoInbound(tipo, null, null, valor, []);
        var mixto = pendiente with { Valorado = valor with { TiposPorNivelBloqueado = [new HashSet<Guid> { tipo }] } };
        var reservado = pendiente with { ReservadoEnPrevision = true };
        var dia = new DateOnly(2026, 11, 17);
        ObtenerPreviaDocumentalPagoQueryHandler.Resumir(dia, [pendiente, mixto, reservado])
            .Should().Be(new PreviaDocumentalPagoDto(dia, 0, 0, 0, 1, 1, 0));
    }

    private async Task<PreviaDocumentalPagoDto?> Pago(AlcanceDatosServiceFalso? alcance = null, Guid? participacion = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerPreviaDocumentalPagoQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            alcance ?? new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite(),
            new UsuarioLecturaInboundFalso(), new MediatorFalso { Respuesta = true },
            new CaeManager.Application.Common.InvalidadorAlcanceInerte());
        return await handler.Handle(new ObtenerPreviaDocumentalPagoQuery(_centro.Id, _contrato.Id,
            participacion ?? _contrato.Participaciones.Single(p => p.EmpresaContratistaId == _montajes.Id).Id), CancellationToken.None);
    }

    private TipoDocumento ExigirParaPago(AmbitoAplicacion ambito)
    {
        var tipo = Tipo("Justificante para el pago", ambito, GrupoTipoDocumento.SegurosYMutua);
        _plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, false, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        { BloqueaPago = true });
        return tipo;
    }

    [Fact]
    public async Task La_previa_de_pago_se_sigue_pudiendo_consultar_con_el_Centro_de_baja()
    {
        var tipo = ExigirParaPago(AmbitoAplicacion.Empresa);
        var dia = new DateOnly(2026, 11, 17);
        Dar(null, "Montajes", tipo, dia.AddDays(-10), venc: dia.AddDays(-1));
        var antes = await Pago();
        antes.Should().Be(new PreviaDocumentalPagoDto(dia, 0, 0, 1, 0, 0, 0));

        _contratos.CentrosDeBaja.Add(_centro.Id);

        (await Pago()).Should().Be(antes);
        (await Consultar()).Centros.Should().BeEmpty();
    }

    [Fact]
    public async Task El_pago_solo_cuenta_sus_niveles_y_las_evidencias_de_la_participacion_elegida()
    {
        var dia = new DateOnly(2026, 11, 17);
        (await Pago()).Should().Be(new PreviaDocumentalPagoDto(dia, 0, 0, 0, 0, 0, 0));
        var tipo = ExigirParaPago(AmbitoAplicacion.Empresa);
        var otro = Guid.NewGuid();
        AnadirEmpresaParticipante(otro);
        Dar(null, "Cinca", tipo, dia.AddDays(-10), venc: dia.AddDays(2), tenantTecId: otro);
        (await Pago()).Should().Be(new PreviaDocumentalPagoDto(dia, 0, 0, 0, 1, 0, 0));
        (await Pago(participacion: _contrato.Participaciones.Single(p => p.TenantContratistaId == otro).Id))
            .Should().Be(new PreviaDocumentalPagoDto(dia, 1, 0, 0, 0, 0, 0));
        Dar(null, "Montajes", tipo, dia.AddDays(-10), venc: dia.AddDays(-1));
        (await Pago()).Should().Be(new PreviaDocumentalPagoDto(dia, 0, 0, 1, 0, 0, 0));
        (await Consultar()).Total.Should().Be(new RecuentoCumplimientoInbound(0, 2, 0, 0));
    }

    [Fact]
    public async Task La_previa_de_pago_incluye_asignaciones_confirmadas_y_se_descarta_si_cambia_la_cartera()
    {
        ExigirParaPago(AmbitoAplicacion.Trabajador);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        (await Pago())!.SinAcreditar.Should().Be(1);
        (await Pago(participacion: Guid.NewGuid())).Should().BeNull();
        var clientes = new List<Guid> { _cliente };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientes,
            centroIdsVisibles: [_centro.Id]);
        _contratos.AlLeerAsignaciones = _ => clientes.Clear();
        (await Pago(cartera)).Should().BeNull();
        clientes.Should().BeEmpty();
    }

    private async Task<EvaluacionAptitudCentro> EvaluarAptitud()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var evaluador = new EvaluadorAptitudInbound(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            new AlcanceDatosServiceFalso());
        return await evaluador.EvaluarAsync(_centro.Id, null, CancellationToken.None);
    }

    private async Task<InformeCumplimientoInboundDto> Consultar(IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, puerta, alcance);
        return await handler.Handle(new ObtenerInformeCumplimientoInboundQuery(), CancellationToken.None)
            ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba un informe.");
    }

    private ObtenerInformeCumplimientoInboundQueryHandler CrearHandler(
        MediatorFalso mediador, IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null) =>
        new(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            _centros, _empresas, alcance ?? new AlcanceDatosServiceFalso(),
            puerta ?? new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso(), mediador, new CaeManager.Application.Common.InvalidadorAlcanceInerte());

    // El certificado de aptitud es de solo conclusión (Apto / No apto) y entra como requisito del Trabajador en el Centro.
    private TipoDocumento Aptitud()
    {
        var tipo = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        tipo.EstablecerSoloConclusionAptitud(true);
        Requisito(_plantilla, tipo, ModoVigenciaRequisito.Fija, 12);
        return tipo;
    }

    private ContratoAcceso Contrato(Guid centroId, Guid empresaId, Guid? clienteId = null)
    {
        var contrato = ContratoAcceso.Crear(clienteId ?? _cliente, centroId, empresaId, new DateOnly(2026, 1, 1), null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private Empresa AnadirEmpresaParticipante(Guid tenantTecId)
    {
        var empresa = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(empresa);
        var participacion = _contrato.AnadirParticipacion(empresa.Id, new DateOnly(2026, 6, 1));
        // El dominio solo vincula hoy a la primera Empresa contratista. Simulamos el segundo vínculo en memoria.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, tenantTecId);
        return empresa;
    }

    private TipoDocumento Tipo(
        string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento grupo,
        SensibilidadDocumental sensibilidad = SensibilidadDocumental.SinDatosPersonales)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private static RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses, int? tolerancia = null,
        bool bloquea = true) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant,
            modo, meses, tolerancia, bloquea, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private EvidenciaInbound Dar(
        Guid? trabajador, string nombre, TipoDocumento tipo, DateOnly emision, ContratoAcceso? contrato = null, DateOnly? venc = null,
        ConclusionAptitud? conclusion = null, Guid? tenantTecId = null, bool asignar = true)
    {
        var tenantOrigenId = tenantTecId ?? _tenantContratista;
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia((contrato ?? _contrato).Id, tenantOrigenId, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(trabajador, nombre, trabajador is null ? null : "12345678Z"),
            emision, venc, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime);
        _evidencias.Add(evidencia);
        if (asignar && trabajador is { } trabajadorId)
            _contratos.SembrarAsignacion(contrato ?? _contrato, tenantOrigenId, trabajadorId);
        return evidencia;
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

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
