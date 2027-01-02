using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El servicio extraído de «Aptos hoy» con el filtro opcional por Trabajador (AF-05a): un Trabajador que existe en el Centro sale
/// con el mismo resultado que en la lista completa; uno que no existe, vacío; y un requisito de salud no filtra ni la conclusión
/// médica ni su fecha. Los datos son ficticios.
/// </summary>
public partial class EvaluadorAptitudInboundTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly TipoDocumento _aptitud;

    public EvaluadorAptitudInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);

        _formacion = Tipo("Carné de operador de plataforma elevadora", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        _aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        _aptitud.EstablecerSoloConclusionAptitud(true);

        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        Requisito(plantilla, _aptitud, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(plantilla);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alta_sin_documentos_de_Trabajador_no_da_fila_en_Aptos_hoy_aunque_se_cumpla_lo_pedido(bool pideEmpresa)
    {
        var persona = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, persona);
        _plantillas.Plantillas.Clear();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Plantillas.Add(plantilla);
        var emision = new DateOnly(2026, 6, 1);
        if (pideEmpresa)
        {
            var tipo = Tipo("Certificado A1", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
            Requisito(plantilla, tipo, ModoVigenciaRequisito.Fija, 12);
            Dar(null, "Empresa A", tipo, emision);
        }

        var hoy = new DateOnly(2026, 11, 17);
        async Task<bool> PideFormacion() => (await TiposPedidosInbound.NivelesQueLoPidenAsync(
            _contratos, _plantillasConsulta, _tipos, _contrato, persona, _formacion.Id, hoy, CancellationToken.None)).Count > 0;

        (await PideFormacion()).Should().BeFalse();
        (await Evaluar(null)).Trabajadores.Should().BeEmpty();
        (await Evaluar(persona)).Trabajadores.Should().BeEmpty();

        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12);
        (await PideFormacion()).Should().BeTrue();
        (await Evaluar(null)).Trabajadores.Should().BeEmpty("pedir el documento todavía no acredita la identidad");
        Dar(persona, "Pilar Sanjuán", _formacion, emision, asignar: false);
        (await Evaluar(null)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Con_documentacion_al_dia_solo_la_asignacion_individual_confirmada_y_vigente_da_aptitud()
    {
        var trabajador = Guid.NewGuid();
        Dar(trabajador, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), asignar: false);
        Dar(trabajador, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, asignar: false);

        (await Evaluar(trabajador)).Trabajadores.Should().BeEmpty("la participación de Empresa y las evidencias no bastan");

        var asignacion = _contratos.SembrarAsignacion(_contrato, _tenantContratista, trabajador);
        (await Evaluar(null)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);

        asignacion.Retirar(_usuario, Ahora.UtcDateTime);
        (await Evaluar(trabajador)).Trabajadores.Should().BeEmpty("la retirada corta la aptitud con las mismas evidencias");
    }

    [Theory]
    [InlineData("pendiente")]
    [InlineData("rechazada")]
    [InlineData("otro Centro")]
    [InlineData("otro contrato del mismo Centro")]
    [InlineData("otro Tenant TEC")]
    [InlineData("otro Trabajador")]
    public async Task Una_asignacion_individual_que_no_coincide_o_no_esta_confirmada_no_da_aptitud(string caso)
    {
        var trabajador = Guid.NewGuid();
        Dar(trabajador, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), asignar: false);
        Dar(trabajador, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, asignar: false);
        var contrato = caso == "otro contrato del mismo Centro"
            ? ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null)
            : _contrato;
        var estado = caso switch
        {
            "pendiente" => EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "rechazada" => EstadoAsignacionTrabajadorContrato.Rechazada,
            _ => EstadoAsignacionTrabajadorContrato.Confirmada,
        };
        _contratos.SembrarAsignacion(contrato, caso == "otro Tenant TEC" ? Guid.NewGuid() : _tenantContratista,
            caso == "otro Trabajador" ? Guid.NewGuid() : trabajador, estado, caso == "otro Centro" ? Guid.NewGuid() : null);

        (await Evaluar(null)).Trabajadores.Should().BeEmpty();
        (await Evaluar(trabajador)).Trabajadores.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_filtro_un_Trabajador_que_existe_sale_solo_y_con_el_mismo_resultado_que_en_la_lista_completa()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 11, 10)); // vencida hace 7 días: en tolerancia
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1)); // sin aptitud: no apto

        var completa = await Evaluar(null);
        var filtrada = await Evaluar(pilar);

        completa.Trabajadores.Should().HaveCount(2);
        var delFiltro = filtrada.Trabajadores.Should().ContainSingle().Subject;
        delFiltro.Dto.TrabajadorId.Should().Be(pilar);
        delFiltro.Dto.Estado.Should().Be(EstadoAptitudInbound.EnTolerancia);
        delFiltro.Dto.Should().BeEquivalentTo(completa.Trabajadores.Single(t => t.Dto.TrabajadorId == pilar).Dto);
        delFiltro.Dto.EmpresasContratistaIds.Should().Equal(_contrato.EmpresaContratistaId);
    }

    [Fact]
    public async Task Con_filtro_un_Trabajador_que_no_existe_en_el_Centro_da_vacio()
    {
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var evaluacion = await Evaluar(Guid.NewGuid());

        evaluacion.Trabajadores.Should().BeEmpty();
    }

    [Theory]
    [InlineData("vencido")]
    [InlineData("no apto transcrito")]
    public async Task Un_requisito_de_salud_que_no_se_acredita_sale_como_NoAcreditado_y_sin_fecha(string caso)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        if (caso == "vencido")
            Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2024, 1, 1), ConclusionAptitud.Apto);
        else
            Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto);

        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Subject.Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Requisito.Should().Be(_aptitud.Nombre);
        fila.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
        fila.FechaVencimiento.Should().BeNull("la fecha delataría la conclusión médica (art. 9 RGPD)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_certificado_devuelto_no_acredita_ni_retira_el_que_ya_valia(bool conValidoAnterior)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        if (conValidoAnterior)
            Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _evidencias.Add(EvidenciaInbound.DevolverCertificado(
            new(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), _aptitud.Id, new(pilar, "Pilar Sanjuán Aznar", "12345678Z"),
            new DateOnly(2026, 10, 1), null, MotivoDevolucionCertificado.FechaEmision, _usuario, Ahora.UtcDateTime));

        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Subject.Dto;

        fila.Estado.Should().Be(conValidoAnterior ? EstadoAptitudInbound.Apto : EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Un_certificado_devuelto_o_sin_conclusion_no_levanta_un_No_apto_anterior()
    {
        // El contrato no pide el certificado: levantar el «No apto» es lo único que decide.
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.Add(plantilla);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto);
        _evidencias.Add(EvidenciaInbound.DevolverCertificado(
            new(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), _aptitud.Id, new(pilar, "Pilar Sanjuán Aznar", "12345678Z"),
            new DateOnly(2026, 10, 1), new DateOnly(2027, 10, 1), MotivoDevolucionCertificado.FechaEmision, _usuario, Ahora.UtcDateTime));
        (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);

        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 2), ConclusionAptitud.Apto, venc: new DateOnly(2027, 10, 2));
        (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control: un «Apto» sí lo levanta");
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.ConclusionAptitud))!.SetValue(_evidencias[^1], null);
        (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
    }

    /// <summary>La base y el dominio lo impiden: la lectura no depende solo de ellos.</summary>
    [Fact]
    public async Task Un_certificado_sin_conclusion_no_se_da_por_apto_aunque_constara_aceptado()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.ConclusionAptitud))!.SetValue(_evidencias[^1], null);

        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Subject.Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Con_filtro_un_requisito_de_Empresa_acreditado_sigue_contando_igual_que_en_la_lista_completa()
    {
        var seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua,
            SensibilidadDocumental.SinDatosPersonales);
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(exigencias);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        Dar(null, "Montajes Moncayo S.L.", seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var completa = await Evaluar(null);
        var filtrada = await Evaluar(pilar);

        completa.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        filtrada.Trabajadores.Single().Dto.Should().BeEquivalentTo(completa.Trabajadores.Single().Dto);
    }

    [Theory]
    [InlineData("suspendido")]
    [InlineData("finalizado")]
    public async Task Con_filtro_un_NoApto_vigente_de_un_contrato_que_no_cuenta_sigue_bloqueando_igual_que_en_la_lista_completa(string estado)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        if (estado == "suspendido") otro.Suspender(); else otro.Finalizar(new DateOnly(2026, 6, 30));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, otro);

        var completa = await Evaluar(null);
        var filtrada = await Evaluar(pilar);

        completa.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        filtrada.Trabajadores.Single().Dto.Should().BeEquivalentTo(completa.Trabajadores.Single().Dto);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_No_apto_de_otro_contrato_activo_bloquea_con_asignacion_pendiente_o_retirada(bool retirada)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        var asignacion = _contratos.SembrarAsignacion(otro, _tenantContratista, pilar,
            retirada ? EstadoAsignacionTrabajadorContrato.Confirmada : EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        if (retirada)
            asignacion.Retirar(_usuario, Ahora.UtcDateTime);
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);

        Dar(pilar, "Pilar", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, otro, asignar: false);
        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which;

        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.ContratoOrigenAjenoId.Should().Be(otro.Id);
    }

    [Fact]
    public async Task Con_filtro_un_NoApto_de_otro_contrato_que_cuenta_bloquea_igual_que_en_la_lista_completa()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, otro);

        var completa = await Evaluar(null);
        var filtrada = await Evaluar(pilar);

        completa.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        filtrada.Trabajadores.Single().Dto.Should().BeEquivalentTo(completa.Trabajadores.Single().Dto);
        filtrada.Trabajadores.Single().ContratoOrigenAjenoId.Should().Be(completa.Trabajadores.Single().ContratoOrigenAjenoId);
    }

    [Fact]
    public async Task Un_requisito_de_Trabajador_que_exige_un_Cliente_empresarial_no_alcanza_al_contrato_de_otro_Cliente_empresarial()
    {
        // CA-1: las exigencias del Cliente empresarial A alcanzan a los contratos de A, no a los de B en el mismo Centro.
        var confinados = Tipo("Formación en espacios confinados", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        var exigenciasDeA = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigenciasDeA, confinados, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(exigenciasDeA);
        var contratoDeB = ContratoDeOtroClienteEmpresarial();
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), contrato: contratoDeB);
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contratoDeB);

        var evaluacion = await Evaluar(null);

        var deA = evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == pilar);
        deA.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        deA.Dto.Requisito.Should().Be(confinados.Nombre);
        deA.Dto.SujetoDelRequisito.Should().Be(SujetoDelRequisitoInbound.Trabajador);
        var deB = evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == ivan);
        deB.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "las exigencias del Cliente empresarial A no alcanzan al contrato de B");
        deB.Pendientes.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_requisito_de_Empresa_que_exige_un_Cliente_empresarial_no_alcanza_al_contrato_de_otro_Cliente_empresarial()
    {
        var seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua,
            SensibilidadDocumental.SinDatosPersonales);
        var exigenciasDeA = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigenciasDeA, seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(exigenciasDeA);
        var contratoDeB = ContratoDeOtroClienteEmpresarial();
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), contrato: contratoDeB);
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contratoDeB);

        var evaluacion = await Evaluar(null);

        var deA = evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == pilar);
        deA.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        deA.Dto.Requisito.Should().Be(seguro.Nombre);
        deA.Dto.SujetoDelRequisito.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);
        var deB = evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == ivan);
        deB.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "las exigencias del Cliente empresarial A no alcanzan al contrato de B");
        deB.Pendientes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_NoApto_ajeno_de_un_contrato_de_otro_Cliente_empresarial_solo_cuenta_si_el_contrato_propio_exige_ese_tipo(
        bool clienteEmpresarialBLoExige)
    {
        // El Trabajador solo figura en un contrato del Cliente empresarial B; su «No apto» está en un contrato suspendido del
        // Cliente empresarial A, que exige el tipo. El tipo no está en la plantilla del Centro.
        var alturas = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        alturas.EstablecerSoloConclusionAptitud(true);
        var exigenciasDeA = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigenciasDeA, alturas, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(exigenciasDeA);
        var contratoDeB = ContratoDeOtroClienteEmpresarial();
        if (clienteEmpresarialBLoExige)
        {
            var exigenciasDeB = PlantillaRequisitos.ParaExigenciasDe(contratoDeB.ClienteEmpresarialId);
            Requisito(exigenciasDeB, alturas, ModoVigenciaRequisito.Fija, 12);
            _plantillas.Plantillas.Add(exigenciasDeB);
        }

        var suspendidoDeA = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        suspendidoDeA.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(suspendidoDeA);
        suspendidoDeA.Suspender();

        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), contrato: contratoDeB);
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contratoDeB);
        Dar(ivan, "Iván Bescós Lacasa", alturas, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contratoDeB);
        Dar(ivan, "Iván Bescós Lacasa", alturas, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, suspendidoDeA);

        var fila = (await Evaluar(null)).Trabajadores.Should().ContainSingle().Subject;

        if (clienteEmpresarialBLoExige)
        {
            fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
            fila.Dto.Requisito.Should().Be(alturas.Nombre);
            fila.Dto.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
            fila.ContratoOrigenAjenoId.Should().Be(suspendidoDeA.Id);
        }
        else
        {
            fila.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto,
                "ni el Centro ni el Cliente empresarial B exigen el tipo; las exigencias de A no alcanzan al contrato de B");
            fila.Pendientes.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(TiposContratacion.Autonomo, "Formación de personal autónomo")]
    [InlineData(TiposContratacion.Extranjero, "Permiso de trabajo")]
    public async Task El_Tenant_TCE_sin_conocer_la_modalidad_exige_el_requisito_bloqueante(TiposContratacion mascara, string nombre)
    {
        var tipo = Tipo(nombre, AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, tipo, ModoVigenciaRequisito.Fija, 12, contratacion: mascara);
        _plantillas.Plantillas.Add(exigencias);
        var pilar = PilarAcreditada();

        var antes = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which;

        antes.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        antes.Dto.Requisito.Should().Be(tipo.Nombre);
        antes.Dto.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);

        Dar(pilar, "Pilar Sanjuán Aznar", tipo, new DateOnly(2026, 6, 1));

        var despues = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which;
        despues.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        despues.Pendientes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_NoApto_ajeno_se_atribuye_al_contrato_que_aun_bloquea(bool suspendido)
    {
        var alturas = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        alturas.EstablecerSoloConclusionAptitud(true);
        var actividad = new ActividadCatalogo("trabajos-en-altura", "Trabajos en altura");
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        Requisito(plantilla, alturas, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        var contratoVigente = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        var contratoConEvidenciaVencida = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        foreach (var ajeno in new[] { contratoVigente, contratoConEvidenciaVencida })
        {
            ajeno.VincularTenantContratista(_tenantContratista);
            _contratos.ListaContratos.Add(ajeno);
        }
        var pilar = Guid.NewGuid();
        foreach (var contrato in new[] { _contrato, contratoVigente, contratoConEvidenciaVencida })
        {
            Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), contrato: contrato);
            Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato);
        }
        Dar(pilar, "Pilar Sanjuán Aznar", alturas, new DateOnly(2026, 8, 1), ConclusionAptitud.Apto,
            venc: new DateOnly(2027, 8, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", alturas, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, contratoVigente,
            venc: new DateOnly(2027, 9, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", alturas, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, contratoConEvidenciaVencida,
            venc: new DateOnly(2026, 11, 16));
        if (suspendido)
            contratoVigente.Suspender();

        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Which;

        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Dto.Requisito.Should().Be(alturas.Nombre);
        // El bloqueo es de la persona también en el contrato donde se presentó: si cuenta, la fila es la suya y no cita uno ajeno.
        if (suspendido)
            fila.ContratoOrigenAjenoId.Should().Be(contratoVigente.Id, "el otro «No apto» ya venció");
        else
            (fila.Dto.ContratoAccesoId, fila.ContratoOrigenAjenoId).Should().Be((contratoVigente.Id, null));
    }

    /// <summary>
    /// Un contrato vigente en el mismo Centro, de otro Cliente empresarial y con otra Empresa contratista. Solo existe en estos
    /// dobles: la FK (TenantId, CentroId, ClienteEmpresarialId) contra (TenantId, Id, ClienteId) de Centro no deja persistirlo y
    /// la titularidad del Centro es inmutable (cambiar de titular es un Centro nuevo), así que los tests de CA-1 que lo usan no
    /// tienen hoy efecto observable; protegen el filtro por si ese invariante cambia algún día.
    /// </summary>
    private ContratoAcceso ContratoDeOtroClienteEmpresarial()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    [Fact]
    public async Task Un_tipo_que_piden_el_Centro_y_el_Cliente_sale_una_vez_y_manda_el_nivel_que_peor_esta()
    {
        // El Centro pide la formación con 12 meses y tolerancia de 15 días; el Cliente empresarial, la misma con 6 meses.
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, ModoVigenciaRequisito.Fija, 6);
        _plantillas.Plantillas.Add(exigencias);
        var pilar = Guid.NewGuid();
        // Emitida el 10/11/2025: para el Centro vence el 10/11/2026 y está en tolerancia; para el Cliente venció el 10/05/2026.
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 11, 10));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var evaluada = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Subject;

        evaluada.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        evaluada.Dto.Causa.Should().Be(CausaNoAptitudInbound.Vencido);
        evaluada.Dto.FechaVencimiento.Should().Be(new DateOnly(2026, 5, 10));
        var pendiente = evaluada.Pendientes.Should().ContainSingle("un requisito que piden dos capas se pide una vez").Subject;
        pendiente.Nombre.Should().Be(_formacion.Nombre);
        pendiente.Estado.Should().Be(EstadoAptitudInbound.NoApto, "manda el nivel que peor está, no el que está en tolerancia");
    }

    [Fact]
    public async Task La_evidencia_de_un_equivalente_que_no_admite_tolerancia_no_la_tiene_aunque_la_admita_el_requisito()
    {
        var formacionPrl = Equivalente("Curso PRL 60 h", GrupoTipoDocumento.FormacionPrl, SensibilidadDocumental.DatosPersonales);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", formacionPrl, new DateOnly(2025, 11, 10)); // vencida el 10/11/2026, hace 7 días
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto, "R-6 se decide por el tipo que acredita");
        fila.Causa.Should().Be(CausaNoAptitudInbound.Vencido);
    }

    [Fact]
    public async Task Un_requisito_cubierto_por_un_equivalente_de_salud_no_filtra_causa_ni_fecha()
    {
        var reconocimiento = Equivalente("Reconocimiento médico", GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", reconocimiento, new DateOnly(2024, 1, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
        fila.FechaVencimiento.Should().BeNull("un tipo de salud que cubre el requisito lo vuelve de salud (art. 9 RGPD)");
    }

    [Fact]
    public async Task Si_otro_nivel_deja_el_mismo_estado_por_lo_propio_la_fila_no_cita_el_No_apto_ajeno()
    {
        // La aptitud la pide el Centro con 12 meses y el Cliente empresarial con 6. El apto propio vale para el Centro y venció
        // para el Cliente; un «No apto» vigente de un contrato suspendido deja No apto el nivel del Centro por lo ajeno.
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _aptitud, ModoVigenciaRequisito.Fija, 6);
        _plantillas.Plantillas.Add(exigencias);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 3, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        otro.Suspender();
        _contratos.ListaContratos.Add(otro);
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, otro);

        var evaluada = (await Evaluar(pilar)).Trabajadores.Single();

        evaluada.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        evaluada.ContratoOrigenAjenoId.Should().BeNull("el nivel del Cliente ya lo deja No apto por lo propio");
    }

    [Fact]
    public async Task Un_requisito_que_un_equivalente_vuelve_de_salud_pierde_la_tolerancia_tambien_con_el_tipo_propio()
    {
        // Decisión de falla cerrada (B-15a): con un tipo de salud entre los que lo cubren, el requisito entero es de salud, no
        // tiene tolerancia y no saca causa ni fecha, aunque la evidencia presentada sea del tipo propio, que sí la admite.
        Equivalente("Reconocimiento médico", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 11, 10)); // vencida hace 7 días; tolerancia de 15
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
        fila.FechaVencimiento.Should().BeNull();
    }

    /// <summary>Un tipo de Trabajador que la equivalencia activa hace cubrir el requisito de formación del Centro.</summary>
    private TipoDocumento Equivalente(string nombre, GrupoTipoDocumento grupo, SensibilidadDocumental sensibilidad)
    {
        var formacion = _plantillas.Plantillas.Single().Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        var tipo = Tipo(nombre, AmbitoAplicacion.Trabajador, grupo, sensibilidad);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(tipo, formacion));
        return tipo;
    }

    [Fact]
    public async Task Un_No_aplica_vigente_del_Trabajador_quita_el_requisito_y_el_de_otro_Trabajador_no()
    {
        var plantilla = _plantillas.Plantillas.Single();
        var formacion = plantilla.Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        var pilar = Guid.NewGuid();
        var ivan = Guid.NewGuid();
        foreach (var (id, nombre) in new[] { (pilar, "Pilar Sanjuán Aznar"), (ivan, "Iván Bescós Lacasa") })
            Dar(id, nombre, _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, formacion, pilar, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));

        var evaluacion = await Evaluar(null);

        evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == pilar).Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        evaluacion.Trabajadores.Single(t => t.Dto.TrabajadorId == ivan).Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Una_evidencia_de_un_tipo_equivalente_acredita_el_requisito()
    {
        var equivalente = Equivalente("Certificado de formación IPAF", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", equivalente, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Theory]
    [InlineData(0, EstadoAptitudInbound.Apto)]
    [InlineData(1, EstadoAptitudInbound.EnTolerancia)]
    [InlineData(15, EstadoAptitudInbound.EnTolerancia)]
    [InlineData(16, EstadoAptitudInbound.NoApto)]
    public async Task La_fecha_del_documento_acorta_los_doce_meses_y_fija_el_ultimo_dia_de_tolerancia(
        int diasTranscurridos, EstadoAptitudInbound estado)
    {
        var persona = Guid.NewGuid();
        var vence = new DateOnly(2026, 11, 17).AddDays(-diasTranscurridos);
        Dar(persona, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), venc: vence);
        Dar(persona, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var fila = (await Evaluar(persona)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(estado);
        fila.FechaVencimiento.Should().Be(vence);
    }

    // B-15b: capas de Actividad y de riesgos del contrato, país de la Empresa contratista y ajustes por contrato. Pilar tiene
    // acreditado todo lo del Centro; cada prueba añade una capa o un ajuste.

    private Guid PilarAcreditada()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        return pilar;
    }

    /// <summary>Otro contrato Activo, vinculado y vigente del mismo Centro y Cliente empresarial, en el que Pilar no tiene evidencias.</summary>
    private ContratoAcceso OtroContratoDelCentro()
    {
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        return otro;
    }

    private RequisitoPlantilla FormacionDelCentro() =>
        _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro).Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);

    private AjusteRequisitoContrato Modificar(
        RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores, DateOnly? hechoEl = null)
    {
        var ajuste = AjusteRequisitoContrato.Modificar(
            _contrato.Id, requisito, tipo, valores, "Trabajos en altura", _usuario, new DateOnly(2026, 11, 1), null,
            hechoEl ?? new DateOnly(2026, 11, 1));
        _plantillasConsulta.Ajustes.Add(ajuste);
        return ajuste;
    }

    [Fact]
    public async Task Una_Actividad_del_contrato_suma_los_requisitos_de_su_plantilla()
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var carne = Tipo("Carné de montador de andamios", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, carne, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        var pilar = PilarAcreditada();
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(OtroContratoDelCentro().Id, actividad, _usuario));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto,
            "el contrato aún no tiene esa Actividad, y la de otro contrato del mismo Centro no le alcanza");

        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));
        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;
        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Requisito.Should().Be(carne.Nombre);
    }

    /// <summary>
    /// B15b-5 L3: la aptitud del Tenant TCE solo cuenta una Actividad del contrato que vale en él el día que se valora (hoy,
    /// 17/11/2026; el contrato empezó el 01/01/2026), como la lectura del Tenant TEC. Los dos bordes son inclusivos.
    /// </summary>
    [Theory]
    [InlineData("anulada", false)]
    [InlineData("cerrada ayer", false)]
    [InlineData("empieza mañana", false)]
    [InlineData("cerrada hoy", true)]
    [InlineData("empieza hoy", true)]
    public async Task Solo_cuenta_una_Actividad_del_contrato_que_vale_el_dia_que_se_valora(string caso, bool cuenta)
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var carne = Tipo("Carné de montador de andamios", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, carne, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        var pilar = PilarAcreditada();
        _contratos.ListaActividades.Add(ActividadDelContrato(actividad, caso));

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(cuenta ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto,
            cuenta ? "la Actividad vale hoy y pide un carné que Pilar no tiene" : "la Actividad no vale hoy en el contrato");
        if (cuenta)
            fila.Requisito.Should().Be(carne.Nombre);
    }

    [Fact]
    public void Una_Actividad_no_cuenta_en_un_contrato_que_aun_no_ha_empezado()
    {
        var hoy = new DateOnly(2026, 11, 17);
        var futuro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 12, 1), null, null);
        var sinPrimerDia = ActividadContrato.Anadir(futuro.Id, new ActividadCatalogo("izado-de-cargas", "Izado de cargas"), _usuario);

        sinPrimerDia.EstaVigenteEn(hoy).Should().BeTrue("su ventana propia no tiene límites");
        ValoradorRequisitoInbound.ActividadCuentaEn(sinPrimerDia, futuro, hoy, ignorarInicioDelContrato: false).Should()
            .BeFalse("antes de que empiece el contrato no vale nada en él");
        ValoradorRequisitoInbound.ActividadCuentaEn(sinPrimerDia, futuro, new DateOnly(2026, 12, 1), ignorarInicioDelContrato: false)
            .Should().BeTrue("desde el día en que empieza el contrato");
        ValoradorRequisitoInbound.ActividadCuentaEn(sinPrimerDia, futuro, hoy, ignorarInicioDelContrato: true).Should()
            .BeTrue("el simulador «qué se le pedirá» valora las Actividades de un contrato futuro en su inicio");
        var conPrimerDiaAlInicio = ActividadContrato.Anadir(
            futuro, new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios"), _usuario, futuro.FechaInicio, hoy);
        ValoradorRequisitoInbound.ActividadCuentaEn(conPrimerDiaAlInicio, futuro, hoy, ignorarInicioDelContrato: true).Should()
            .BeTrue("tiene el mismo primer día efectivo que la que no tiene primer día propio");
        ValoradorRequisitoInbound.ActividadCuentaEn(conPrimerDiaAlInicio, futuro, hoy, ignorarInicioDelContrato: false).Should()
            .BeFalse();
        var despuesDelInicio = ActividadContrato.Anadir(
            futuro, new ActividadCatalogo("izado-tardio", "Izado tardío"), _usuario, futuro.FechaInicio.AddDays(3), hoy);
        ValoradorRequisitoInbound.ActividadCuentaEn(despuesDelInicio, futuro, hoy, ignorarInicioDelContrato: true).Should()
            .BeFalse("IN-08 no enseña Actividades que empiezan después de la fecha de valoración");
    }

    private ActividadContrato ActividadDelContrato(ActividadCatalogo actividad, string caso)
    {
        static DateTime A(int dia) => new(2026, 11, dia, 9, 0, 0, DateTimeKind.Utc);
        switch (caso)
        {
            case "anulada":
                // Hecha el 10/11 para empezar el 15/11 y anulada el mismo 10/11, antes de empezar; sin anular, hoy valdría.
                var anulada = ActividadContrato.Anadir(_contrato, actividad, _usuario, new DateOnly(2026, 11, 15), new DateOnly(2026, 11, 10));
                anulada.Anular(_contrato, "Ya no se hará", _usuario, A(10));
                return anulada;
            case "cerrada ayer":
            case "cerrada hoy":
                var dia = caso == "cerrada hoy" ? 17 : 16;
                var cerrada = ActividadContrato.Anadir(_contrato.Id, actividad, _usuario);
                cerrada.Cerrar(_contrato, new DateOnly(2026, 11, dia), "Fin de los trabajos", _usuario, A(dia));
                return cerrada;
            default:
                var desde = new DateOnly(2026, 11, caso == "empieza hoy" ? 17 : 18);
                return ActividadContrato.Anadir(_contrato, actividad, _usuario, desde, new DateOnly(2026, 11, 17));
        }
    }

    [Fact]
    public async Task Solo_un_riesgo_Validado_del_propio_contrato_suma_los_requisitos_de_su_plantilla()
    {
        var riesgo = RiesgoCatalogo.Nuevo("caida-en-altura", "Caída de personas a distinto nivel");
        var plantilla = PlantillaRequisitos.ParaRiesgo(riesgo);
        var arnes = Tipo("Formación en uso de arnés", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, arnes, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        var pilar = PilarAcreditada();
        var propuesto = RiesgoContrato.Proponer(_contrato.Id, riesgo, _usuario);
        _contratos.ListaRiesgos.Add(propuesto);
        var deOtro = RiesgoContrato.Proponer(OtroContratoDelCentro().Id, riesgo, _usuario);
        deOtro.Validar(_usuario, Ahora.UtcDateTime);
        _contratos.ListaRiesgos.Add(deOtro);

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado
            .Should().Be(EstadoAptitudInbound.Apto, "un riesgo propuesto no suma (CA-4), ni uno validado de otro contrato");

        propuesto.Validar(_usuario, Ahora.UtcDateTime);
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Requisito.Should().Be(arnes.Nombre);
    }

    [Fact]
    public async Task Las_exigencias_de_otro_Cliente_empresarial_del_mismo_Centro_no_alcanzan_al_contrato()
    {
        var otroCliente = Guid.NewGuid();
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(otroCliente);
        Requisito(exigencias, Tipo("Certificado de su plan de autoprotección", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales), ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(exigencias);
        var otro = ContratoAcceso.Crear(otroCliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        var pilar = PilarAcreditada();

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Un_requisito_de_Empresa_solo_para_extranjeras_se_pide_sin_pais_y_no_a_una_Empresa_espanola()
    {
        var a1 = Tipo("Certificado A1", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro).AnadirRequisito(a1, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
            DestinatarioRequisito.Extranjeros, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        var pilar = PilarAcreditada();

        var sinPais = (await Evaluar(pilar)).Trabajadores.Single().Dto;
        sinPais.Estado.Should().Be(EstadoAptitudInbound.NoApto, "sin país se pide todo (decisión 3)");
        sinPais.SujetoDelRequisito.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);

        _contrato.FijarPaisEmpresaContratista("ES");
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Un_Modificar_que_deja_de_bloquear_quita_su_nivel_pero_el_de_otra_capa_sigue_mandando()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        Modificar(FormacionDelCentro(), _formacion, new ValoresModificadosRequisito(null, null, null, false));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado
            .Should().Be(EstadoAptitudInbound.Apto, "en este contrato la formación del Centro ya no bloquea");

        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(exigencias);
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Requisito
            .Should().Be(_formacion.Nombre, "el ajuste sustituye solo su nivel (decisión 2)");
    }

    [Fact]
    public async Task Un_Modificar_anulado_que_dejaba_de_bloquear_no_quita_el_bloqueo()
    {
        // B15b-5: hecho el 30/10/2026 para empezar el 01/11/2026 y anulado el 31/10/2026, antes de empezar; sin anular, hoy
        // quitaría el bloqueo de la formación.
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        Modificar(FormacionDelCentro(), _formacion, new ValoresModificadosRequisito(null, null, null, false), hechoEl: new DateOnly(2026, 10, 30))
            .Anular("Ya no hace falta", _usuario, new DateTime(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc));

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto, "la aptitud del Tenant TCE no aplica un ajuste anulado, como la lectura del Tenant TEC");
        fila.Requisito.Should().Be(_formacion.Nombre);
    }

    [Fact]
    public async Task Un_Modificar_puede_acortar_la_vigencia_de_su_nivel()
    {
        var pilar = PilarAcreditada(); // formación emitida el 01/06/2026: con 12 meses vale; con 3, venció el 01/09/2026
        Modificar(FormacionDelCentro(), _formacion, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, 0, null));

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.FechaVencimiento.Should().Be(new DateOnly(2026, 9, 1));
    }

    /// <summary>Un requisito del Centro de 12 meses que bloquea, que pasa a N1 (como si subiera después de tener un ajuste).</summary>
    private RequisitoPlantilla RequisitoQueSubeAN1(TipoDocumento tipo)
    {
        var requisito = Requisito(_plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro), tipo, ModoVigenciaRequisito.Fija, 12);
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(requisito, NivelExigencia.N1);
        return requisito;
    }

    [Fact]
    public async Task Un_N1_con_la_vigencia_acortada_mantiene_un_No_apto_vigente_con_la_vigencia_del_requisito()
    {
        // N1 de 12 meses y un «Modificar» a 6: un «No apto» transcrito, sin fecha de documento y emitido hace 8 meses, sigue
        // vigente con los 12 meses del requisito; acortar la vigencia no lo caduca antes. El apto posterior, emitido hace 7 meses,
        // ya venció con los 6 del ajuste y no lo levanta: el «No apto» se mide con la vigencia más larga y el apto, con la más corta.
        var altura = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        altura.EstablecerSoloConclusionAptitud(true);
        Modificar(RequisitoQueSubeAN1(altura), altura, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));
        var pilar = PilarAcreditada();
        Dar(pilar, "Pilar Sanjuán Aznar", altura, new DateOnly(2026, 3, 17), ConclusionAptitud.NoApto);
        Dar(pilar, "Pilar Sanjuán Aznar", altura, new DateOnly(2026, 4, 17), ConclusionAptitud.Apto);
        var levantado = Guid.NewGuid();
        Dar(levantado, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1));
        Dar(levantado, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 6, 1), ConclusionAptitud.Apto);
        Dar(levantado, "Iván Bescós Lacasa", altura, new DateOnly(2026, 3, 17), ConclusionAptitud.NoApto);
        Dar(levantado, "Iván Bescós Lacasa", altura, new DateOnly(2026, 9, 17), ConclusionAptitud.Apto);

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Requisito.Should().Be(altura.Nombre);
        (await Evaluar(levantado)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "su apto sigue vigente con las dos");
    }

    [Fact]
    public async Task Un_Modificar_sobre_un_N1_no_relaja_la_vigencia_ni_el_bloqueo()
    {
        // El dominio ya no deja crear este ajuste sobre un N1 (opción A): se guarda antes de que el requisito suba a N1.
        var altura = Tipo("Formación en trabajos en altura", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        var requisito = Requisito(_plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro), altura, ModoVigenciaRequisito.Fija, 12);
        Modificar(requisito, altura, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 24, 30, false));
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(requisito, NivelExigencia.N1);
        var pilar = PilarAcreditada();
        Dar(pilar, "Pilar Sanjuán Aznar", altura, new DateOnly(2025, 11, 10)); // con 12 meses venció el 10/11/2026

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto, "en un N1 el ajuste solo endurece (decisión 1 del 2026-12-03)");
        fila.Causa.Should().Be(CausaNoAptitudInbound.Vencido);
        fila.FechaVencimiento.Should().Be(new DateOnly(2026, 11, 10));
    }

    [Fact]
    public async Task Un_Incluir_vigente_pide_su_tipo_en_el_contrato()
    {
        var epi = Tipo("Entrega de EPI", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(
            _contrato.Id, epi, new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec),
            "Lo pide la dirección de la obra", _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));
        var pilar = PilarAcreditada();

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;
        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Requisito.Should().Be(epi.Nombre);

        Dar(pilar, "Pilar Sanjuán Aznar", epi, new DateOnly(2026, 11, 2));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    // ---------------------------------------------------------------- IN-44, parte 2c1: la aptitud decide por participación

    // La otra participación activa es de una Empresa contratista sin Tenant TEC (la base todavía no admite otro vínculo), así que
    // el contrato entero deja de contar. El filtro por Tenant TEC dentro de un contrato que sí cuenta lo miden los dos tests de
    // «otro Tenant TEC» de más abajo. En «anulada» el alta además es futura: la Anulada con el alta pasada la mide el dominio.
    [Theory]
    [InlineData("retirada")]
    [InlineData("retirada hoy")]
    [InlineData("sin empezar")]
    [InlineData("anulada")]
    public async Task Sin_participacion_vigente_de_su_Empresa_contratista_el_Trabajador_no_sale_aunque_otra_participacion_del_contrato_siga_activa(
        string caso)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Evaluar(pilar)).Trabajadores.Should().ContainSingle("control: con la participación de su Empresa contratista vigente, sale")
            .Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        var hoy = new DateOnly(2026, 11, 17);
        var suEmpresa = _contrato.EmpresaContratistaId;
        var otraEmpresa = Guid.NewGuid();
        _contrato.AnadirParticipacion(otraEmpresa, new DateOnly(2026, 6, 1));

        _contrato.RetirarParticipacion(suEmpresa, caso == "retirada hoy" ? hoy : hoy.AddDays(-7), _usuario, Ahora.UtcDateTime);
        if (caso is "sin empezar" or "anulada")
        {
            var vuelve = _contrato.AnadirParticipacion(suEmpresa, hoy.AddDays(14), TratamientoRequisitosReingreso.Conservar,
                _usuario, Ahora.UtcDateTime);
            vuelve.TenantContratistaId.Should().Be(_tenantContratista, "la que vuelve es de su mismo Tenant TEC: lo que falta es que empiece");
            if (caso == "anulada")
                _contrato.AnularParticipacion(suEmpresa, _usuario, Ahora.UtcDateTime);
        }

        _contrato.TenantContratistaId.Should().Be(_tenantContratista, "el contrato sigue vinculado: esa columna ya no decide");
        _contrato.VigenteEn(hoy).Should().BeTrue("el contrato sigue Activo y vigente");
        _contrato.Participaciones.Should().Contain(p => p.EmpresaContratistaId == otraEmpresa && p.VigenteEn(hoy), "la otra participación sigue activa");
        (await Evaluar(pilar)).Trabajadores.Should().BeEmpty("la participación de su Empresa contratista no cuenta hoy");
        (await Evaluar(null)).Trabajadores.Should().BeEmpty();
    }

    [Fact]
    public async Task Las_evidencias_de_un_Tenant_TEC_sin_participacion_en_el_contrato_no_dan_fila_aunque_el_contrato_cuente_por_otro_Tenant_TEC()
    {
        // El contrato cuenta por la participación vigente de su Tenant TEC; las evidencias que cuelgan de él con otro Tenant de
        // origen no toman prestada esa participación.
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otroTenantTec = Guid.NewGuid();
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), tenantOrigen: otroTenantTec);
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, tenantOrigen: otroTenantTec);

        var fila = (await Evaluar(null)).Trabajadores.Should().ContainSingle("solo sale el Trabajador del Tenant TEC con participación").Subject;

        fila.Dto.TrabajadorId.Should().Be(pilar);
        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        (await Evaluar(ivan)).Trabajadores.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConclusionAptitud.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(ConclusionAptitud.Apto, EstadoAptitudInbound.Apto)]
    public async Task Cada_Trabajador_se_evalua_con_los_certificados_de_su_Empresa_contratista(
        ConclusionAptitud enLaPrimera, EstadoAptitudInbound esperadoEnLaPrimera)
    {
        // Decisión del 2026-12-26. Dar pone el mismo documento de identidad a todos.
        var enUna = Guid.NewGuid();
        Dar(enUna, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(enUna, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 1), enLaPrimera);
        var otroTenantTec = Guid.NewGuid();
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(otroTenantTec);
        _contratos.ListaContratos.Add(otro);
        var enOtra = Guid.NewGuid();
        Dar(enOtra, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), contrato: otro, tenantOrigen: otroTenantTec);
        Dar(enOtra, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, otro, tenantOrigen: otroTenantTec);

        var filas = (await Evaluar(null)).Trabajadores.Select(t => (t.Dto.TrabajadorId, t.Dto.Estado));

        filas.Should().BeEquivalentTo([(enUna, esperadoEnLaPrimera), (enOtra, EstadoAptitudInbound.Apto)]);
        (await Evaluar(enOtra)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Un_NoApto_de_un_Tenant_TEC_sin_participacion_en_un_contrato_que_cuenta_sigue_bloqueando_donde_si_la_tiene()
    {
        var otroTenantTec = Guid.NewGuid();
        var suyo = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        suyo.VincularTenantContratista(otroTenantTec);
        _contratos.ListaContratos.Add(suyo);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1), contrato: suyo, tenantOrigen: otroTenantTec);
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, suyo, tenantOrigen: otroTenantTec);
        (await Evaluar(ivan)).Trabajadores.Should().ContainSingle("control: en su contrato sale Apto")
            .Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        // En el otro contrato del Centro, que cuenta por otro Tenant TEC, su Tenant TEC no tiene participación.
        Dar(ivan, "Iván Bescós Lacasa", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, tenantOrigen: otroTenantTec);

        var fila = (await Evaluar(ivan)).Trabajadores.Should().ContainSingle().Subject;

        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto, "no dar fila en un contrato no borra su «No apto»: falla cerrado");
        fila.Dto.ContratoAccesoId.Should().Be(suyo.Id);
        fila.Dto.EmpresasContratistaIds.Should().Equal(suyo.EmpresaContratistaId);
    }

    [Fact]
    public async Task Con_la_retirada_de_su_Empresa_contratista_fechada_manana_el_Trabajador_todavia_sale_hoy()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        // Registrada mañana con fecha de mañana; la evaluación es la de hoy (17/11), la víspera.
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, new DateOnly(2026, 11, 18), _usuario, Ahora.UtcDateTime.AddDays(1));

        var fila = (await Evaluar(pilar)).Trabajadores.Should().ContainSingle().Subject.Dto;

        fila.Estado.Should().Be(EstadoAptitudInbound.Apto);
        fila.EmpresaContratistaId.Should().Be(_contrato.EmpresaContratistaId);
    }

    [Fact]
    public async Task Un_NoApto_de_un_contrato_cuya_participacion_ya_no_cuenta_sigue_bloqueando_en_otro_contrato_del_Centro()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, otro);
        otro.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        otro.RetirarParticipacion(otro.EmpresaContratistaId, new DateOnly(2026, 11, 10), _usuario, Ahora.UtcDateTime);

        var evaluacion = await Evaluar(pilar);

        var fila = evaluacion.Trabajadores.Should().ContainSingle().Subject;
        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto, "salir de un contrato no borra un «No apto»: falla cerrado");
        fila.Dto.ContratoAccesoId.Should().Be(_contrato.Id, "del contrato que ya no cuenta no sale ninguna fila");
        fila.Dto.EmpresasContratistaIds.Should().Equal(_contrato.EmpresaContratistaId);
        evaluacion.ContratosPorId.Should().NotContainKey(otro.Id);
    }

    /// <summary>La Empresa contratista puede subir otro certificado sin esperar: el acceso que ya da el validado no depende de ello.</summary>
    [Theory]
    [InlineData("rechazado como Apto", EstadoAptitudInbound.Apto)]
    [InlineData("rechazado como No apto", EstadoAptitudInbound.NoApto)]
    [InlineData("validado como No apto", EstadoAptitudInbound.NoApto)]
    public async Task El_certificado_de_aptitud_validado_da_acceso_hasta_que_se_valida_el_que_lo_sustituye(
        string nuevo, EstadoAptitudInbound esperado)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control");

        // Mientras el otro certificado espera no hay evidencia nueva (solo la crea la decisión del Cliente): es el control.
        Dar(pilar, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 11, 2),
            nuevo == "rechazado como Apto" ? ConclusionAptitud.Apto : ConclusionAptitud.NoApto, asignar: false);
        if (nuevo.StartsWith("rechazado", StringComparison.Ordinal))
            _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Certificado de otra persona", _usuario, Ahora.UtcDateTime);

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Fact]
    public async Task Una_rechazada_no_da_identidad_en_su_contrato_ni_quita_el_acceso_que_da_otro_del_mismo_Centro()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(pilar, "Nombre incorrecto", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Nombre incorrecto", _usuario, Ahora.UtcDateTime);

        var evaluacion = await Evaluar(pilar);
        evaluacion.Identidades[(pilar, otro.Id)].ContratoAccesoId.Should().Be(_contrato.Id);
        evaluacion.EmpresasContratistas[(pilar, otro.Id)].Should().Be(otro.EmpresaContratistaId);
        var fila = evaluacion.Trabajadores.Single().Dto;
        (fila.Nombre, fila.Estado, fila.ContratoAccesoId).Should().Be(("Pilar Sanjuán", EstadoAptitudInbound.Apto, _contrato.Id));
    }

    [Theory]
    [InlineData(2025)]
    [InlineData(2026)]
    public async Task Con_solo_rechazadas_en_un_contrato_el_estado_y_la_identidad_son_los_del_otro(int ano)
    {
        _plantillas.Plantillas.Clear();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var tipo = Tipo("Certificado A1", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, tipo, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(plantilla);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(null, "Empresa A", tipo, new DateOnly(2026, 6, 1));
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(null, "Empresa B", tipo, new DateOnly(ano, 11, 10), contrato: otro);
        Dar(pilar, "Nombre incorrecto", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Nombre incorrecto", _usuario, Ahora.UtcDateTime);

        var evaluacion = await Evaluar(pilar);
        var fila = evaluacion.Trabajadores.Single().Dto;
        (fila.Estado, fila.ContratoAccesoId, fila.Nombre).Should().Be((EstadoAptitudInbound.Apto, _contrato.Id, "Pilar Sanjuán"));
        fila.EmpresasContratistaIds.Should().BeEquivalentTo([_contrato.EmpresaContratistaId, otro.EmpresaContratistaId]);
        evaluacion.Identidades[(pilar, otro.Id)].ContratoAccesoId.Should().Be(_contrato.Id);
    }

    [Theory]
    [InlineData(2026, 2024, EstadoAptitudInbound.Apto)]
    [InlineData(2025, 2024, EstadoAptitudInbound.EnTolerancia)]
    [InlineData(2024, 2026, EstadoAptitudInbound.NoApto)]
    public async Task Un_contrato_sin_nada_del_Trabajador_ni_empeora_ni_acredita_aunque_solo_pida_requisitos_de_Empresa(
        int suyo, int ajeno, EstadoAptitudInbound estado)
    {
        _plantillas.Plantillas.Clear();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var tipo = Tipo("Certificado A1", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, tipo, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(plantilla);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(null, "Empresa A", tipo, new DateOnly(suyo, 11, 10));
        var otro = OtroContratoDelCentro();
        Dar(null, "Empresa B", tipo, new DateOnly(ajeno, 11, 10), contrato: otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, pilar);

        foreach (var filtro in new Guid?[] { pilar, null })
            (await Evaluar(filtro)).Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(estado);
    }

    /// <summary>
    /// El «No apto» vigente es de la persona: no entra por un contrato que no pide el certificado
    /// (decisión del 2026-11-17, P3, punto 2). Que el certificado falte o esté caducado es solo de ese contrato.
    /// </summary>
    [Theory]
    [InlineData("sin certificado", EstadoAptitudInbound.Apto)]
    [InlineData("caducado", EstadoAptitudInbound.Apto)]
    [InlineData("vigente", EstadoAptitudInbound.NoApto)]
    [InlineData("vigente en uno suspendido", EstadoAptitudInbound.NoApto)]
    public async Task Un_No_apto_vigente_bloquea_aunque_otro_contrato_en_regla_no_pida_el_certificado(
        string noApto, EstadoAptitudInbound esperado)
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(delCentro, _formacion, ModoVigenciaRequisito.Fija, 12);
        var deActividad = PlantillaRequisitos.ParaActividad(actividad);
        Requisito(deActividad, _aptitud, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.AddRange([delCentro, deActividad]);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        var otro = OtroContratoDelCentro();
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(otro, actividad, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1)));
        _contratos.SembrarAsignacion(otro, _tenantContratista, pilar);
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control: entra por el que no lo pide");
        var origen = otro;
        if (noApto == "vigente en uno suspendido")
        {
            origen = OtroContratoDelCentro();
            origen.Suspender();
        }
        if (noApto != "sin certificado")
            Dar(pilar, "Pilar Sanjuán", _aptitud, new DateOnly(noApto == "caducado" ? 2025 : 2026, 9, 1), ConclusionAptitud.NoApto, origen);

        var evaluacion = await Evaluar(pilar);
        var fila = evaluacion.Trabajadores.Should().ContainSingle().Subject;
        fila.Dto.Estado.Should().Be(esperado);
        var participacion = _contrato.Participaciones.Single();
        evaluacion.AcreditaParaPermiso(_centro, pilar, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, new DateOnly(2026, 11, 17))
            .Should().Be(esperado == EstadoAptitudInbound.Apto);
        if (esperado == EstadoAptitudInbound.NoApto)
            fila.Pendientes.Should().ContainSingle("lo demás que falte en ese contrato no impide entrar por el otro").Which.RevelaSalud.Should().BeTrue("la portería solo ve el texto genérico");
    }

    [Fact]
    public async Task Sin_identidad_acreditada_en_ningun_contrato_del_Centro_las_asignaciones_no_dan_fila()
    {
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        var sinNada = Guid.NewGuid();
        var soloRechazada = Guid.NewGuid();
        Dar(soloRechazada, "Iván Bescós", _formacion, new DateOnly(2026, 6, 1));
        _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Ilegible", _usuario, Ahora.UtcDateTime);
        foreach (var persona in new[] { sinNada, soloRechazada })
            _contratos.SembrarAsignacion(otro, _tenantContratista, persona);
        // El mismo identificador en otro Tenant TEC no es la misma persona: su asignación no cuenta para Pilar.
        var otroTec = Guid.NewGuid();
        var ajeno = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        ajeno.VincularTenantContratista(otroTec);
        _contratos.ListaContratos.Add(ajeno);
        _contratos.SembrarAsignacion(ajeno, otroTec, pilar);

        var fila = (await Evaluar(null)).Trabajadores.Should().ContainSingle().Subject.Dto;
        (fila.TrabajadorId, fila.Estado).Should().Be((pilar, EstadoAptitudInbound.Apto));
    }

    [Fact]
    public async Task Un_contrato_incompleto_no_cuenta_como_otro_ni_afecta_a_otro_Trabajador_del_mismo_Tenant_TEC()
    {
        var pilar = PilarAcreditada();
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván", _formacion, new DateOnly(2026, 6, 1));
        var otro = OtroContratoDelCentro();

        var evaluacion = await Evaluar(null);

        evaluacion.TieneOtroSinCompletar(_tenantContratista, ivan, otro.Id).Should().BeTrue();
        evaluacion.TieneOtroSinCompletar(_tenantContratista, ivan, _contrato.Id).Should().BeFalse();
        evaluacion.TieneOtroSinCompletar(_tenantContratista, pilar, otro.Id).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_contrato_sin_completar_solo_cuenta_para_la_persona_de_su_Tenant_TEC(bool conIdentidadPropia)
    {
        var pilar = PilarAcreditada();
        var otroTec = Guid.NewGuid();
        var ajeno = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        ajeno.VincularTenantContratista(otroTec);
        _contratos.ListaContratos.Add(ajeno);
        if (conIdentidadPropia)
            Dar(pilar, "Otra persona", _formacion, new DateOnly(2026, 6, 1), contrato: ajeno, tenantOrigen: otroTec);
        else
        {
            var acreditador = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
            acreditador.VincularTenantContratista(otroTec);
            _contratos.ListaContratos.Add(acreditador);
            Dar(pilar, "Otra persona", _formacion, new DateOnly(2026, 6, 1), contrato: acreditador, tenantOrigen: otroTec);
            _contratos.SembrarAsignacion(ajeno, otroTec, pilar);
        }

        var evaluacion = await Evaluar(null);

        evaluacion.SinCompletar.Should().Contain((otroTec, pilar, ajeno.Id));
        evaluacion.TieneOtroSinCompletar(_tenantContratista, pilar, _contrato.Id).Should().BeFalse();
        evaluacion.TieneOtroSinCompletar(otroTec, pilar, Guid.NewGuid()).Should().BeTrue();
    }

    private async Task<EvaluacionAptitudCentro> Evaluar(Guid? trabajador)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var evaluador = new EvaluadorAptitudInbound(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            new AlcanceDatosServiceFalso());
        return await evaluador.EvaluarAsync(_centro, trabajador, CancellationToken.None);
    }

    private TipoDocumento Tipo(string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento? grupo, SensibilidadDocumental sensibilidad)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private static RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses, int? tolerancia = null,
        TiposContratacion contratacion = TiposContratacion.Todos) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant,
            modo, meses, tolerancia, true, null, DestinatarioRequisito.Todos, contratacion, [],
            AmbitoDocumentoRequisito.GeneralTec)).AnadidoEl(new DateOnly(2026, 1, 1));

    private void Dar(
        Guid? trabajador, string nombre, TipoDocumento tipo, DateOnly emision, ConclusionAptitud? conclusion = null,
        ContratoAcceso? contrato = null, DateOnly? venc = null, Guid? tenantOrigen = null, bool asignar = true)
    {
        if (asignar && trabajador is { } trabajadorId)
            _contratos.SembrarAsignacion(contrato ?? _contrato, tenantOrigen ?? _tenantContratista, trabajadorId);
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia((contrato ?? _contrato).Id, tenantOrigen ?? _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id,
            new EvidenciaInbound.Sujeto(trabajador, nombre, trabajador is null ? null : "12345678Z"),
            emision, venc, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime));
    }
    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
