using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// La lectura de las credenciales de un contrato de acceso en el Tenant TCE: la misma respuesta nula para «sin capacidad», «fuera
/// de la cartera», «no existe» y «usuario de portal»; PuedeGestionar según GestionarInbound; los Trabajadores salen de las
/// evidencias del contrato, con la Emitida antes que la Revocada y su serie. La denegación sin capacidad también la cubre
/// HandlersInboundDeniegaSinCapacidadTests; lo que garantiza la base (RLS de CredencialesAcceso), CredencialesAccesoBajoRuntimeTests.
/// </summary>
public class ObtenerCredencialesContratoAccesoQueryTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _ana = Guid.NewGuid();
    private readonly Guid _luis = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly List<CredencialAcceso> _credenciales = [];
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly List<AjusteRequisitoContrato> _ajustes = [];
    private readonly ContratoAcceso _contrato;
    private int _desfaseDeLaBase;

    public ObtenerCredencialesContratoAccesoQueryTests()
    {
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);
        _contratos.Evidencias = _evidencias;
        _contratos.Credenciales = _credenciales;
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez"));
        _evidencias.Add(Evidencia(_contrato.Id, _luis, "Luis Gómez"));
    }

    private EvidenciaInbound Evidencia(
        Guid contratoId, Guid? trabajador, string nombre, Guid? tipoId = null, DateOnly? emision = null, DateOnly? vencimiento = null,
        DateTime? subida = null, string documento = "12345678Z", DateTime? validada = null)
    {
        if (trabajador is { } trabajadorId)
        {
            _contratos.SembrarAsignacion(_contratos.ListaContratos.Single(c => c.Id == contratoId), _tenantContratista, trabajadorId);
            _contratos.DocumentosActuales.TryAdd((_tenantContratista, trabajadorId), documento);
        }
        return EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contratoId, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), tipoId ?? Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(trabajador, nombre, trabajador is null ? null : documento), emision ?? new DateOnly(2026, 3, 1),
            emision is null ? new DateOnly(2027, 3, 1) : vencimiento,
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, validada ?? Ahora.UtcDateTime, subida);
    }

    /// <summary>
    /// El Centro pide una formación que bloquea, de 12 meses y con 15 días de tolerancia (como en AptosHoyDelCentroTests). Desde
    /// aquí, Ana y Luis, sin esa formación, son No aptos.
    /// </summary>
    private TipoDocumento ConFormacionQueBloquea()
    {
        var formacion = new TipoDocumento(
            "Carné de operador de plataforma elevadora", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        formacion.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        _tipos.ListaTiposDocumento.Add(formacion);
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        delCentro.AnadirRequisito(formacion, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, 15, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _plantillas.Plantillas.Add(delCentro);
        return formacion;
    }

    private CredencialAcceso Credencial(Guid trabajador, int? serieAnterior = null)
    {
        var credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tenantContratista, trabajador, "Instantánea", "12345678Z"), _usuario, Ahora.UtcDateTime, serieAnterior);
        _credenciales.Add(credencial);
        return credencial;
    }

    private Action? _alListarCredenciales;

    private AlcanceDatosServiceFalso EnCartera(bool ladoDeGestion = true) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro], ladoDeGestion: ladoDeGestion);

    private async Task<CredencialesContratoDto?> Consultar(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null, Guid? contratoId = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var plantillas = new PlantillasRequisitosQueryContextFalso(_plantillas);
        plantillas.Ajustes.AddRange(_ajustes);
        var handler = new ObtenerCredencialesContratoAccesoQueryHandler(
            _contratos, new EvidenciasFalsas(_evidencias), plantillas,
            _tipos, new CredencialesFalsas(_credenciales, _desfaseDeLaBase, _alListarCredenciales), alcance ?? EnCartera(), new InvalidadorAlcanceInerte(), new RelojFijo(Ahora),
            autorizacion ?? new AutorizacionInboundQuePermite());
        return await handler.Handle(new ObtenerCredencialesContratoAccesoQuery(contratoId ?? _contrato.Id), CancellationToken.None);
    }

    /// <summary>«Aptos hoy» del Centro del contrato en el mismo escenario: la referencia con la que se compara AccesoHoy.</summary>
    private async Task<IReadOnlyDictionary<Guid, AptoHoyDto>> AptosHoy(IAutorizacionInbound autorizacion)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerAptosHoyDelCentroQueryHandler(
            _contratos, new EvidenciasFalsas(_evidencias), new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, EnCartera(),
            autorizacion);
        return (await handler.Handle(new ObtenerAptosHoyDelCentroQuery(_centro), CancellationToken.None))
            .ToDictionary(f => f.TrabajadorId);
    }

    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, EstadoAptitudInbound.Apto)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, EstadoAptitudInbound.NoApto)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, EstadoAptitudInbound.NoApto)]
    public async Task El_panel_de_carnes_exige_el_documento_del_ambito_que_pide_hoy_la_inclusion(
        AmbitoDocumentoRequisito nuevo, EstadoAptitudInbound esperado)
    {
        var formacion = ConFormacionQueBloquea();
        var evaluacion = new TipoDocumento("Evaluación de riesgos", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(evaluacion);
        AjusteRequisitoContrato Incluir(AmbitoDocumentoRequisito ambito, DateOnly desde, DateOnly hechoEl) =>
            AjusteRequisitoContrato.Incluir(_contrato.Id, evaluacion,
                new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false,
                    null, ambito), "Lo pide la dirección de la obra", _usuario, desde, null, hechoEl);
        var general = Incluir(AmbitoDocumentoRequisito.GeneralTec, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        _ajustes.Add(general);
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez", formacion.Id, new DateOnly(2026, 6, 1)));
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez", evaluacion.Id, new DateOnly(2026, 11, 2),
            validada: new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc)));
        Credencial(_ana);
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).AccesoHoy
            .Should().Be(EstadoAptitudInbound.Apto, "control: pedía uno general");

        general.Retirar(new DateOnly(2026, 11, 17));
        _ajustes.Add(Incluir(nuevo, new DateOnly(2026, 11, 18), new DateOnly(2026, 11, 17)));

        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).AccesoHoy.Should().Be(esperado);
    }

    [Fact]
    public async Task El_panel_y_Aptos_hoy_deniegan_la_entrada_hasta_reemitir()
    {
        _contratos.DocumentosActuales[(_tenantContratista, _ana)] = "87654321X";
        var anterior = Credencial(_ana);
        var fila = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        fila.AccesoHoy.Should().Be(EstadoAptitudInbound.NoApto);
        var completa = (await AptosHoy(new AutorizacionInboundQuePermite()))[_ana];
        completa.Estado.Should().Be(fila.AccesoHoy!.Value);
        completa.Causa.Should().Be(CausaNoAptitudInbound.RequiereReemision);
        completa.Requisito.Should().BeNull();
        completa.FechaVencimiento.Should().BeNull();
        var restringida = (await AptosHoy(new AutorizacionSolo(CapacidadInbound.LeerInbound)))[_ana];
        restringida.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        restringida.Causa.Should().BeNull();
        (fila.RequiereReemision, fila.FaltaValidarDocumento, fila.PuedeRegenerar, fila.PuedeRevocar).Should().Be((true, true, false, true));

        anterior.Revocar(MotivoRevocacionCredencial.Otro, _usuario, Ahora.UtcDateTime);
        var revocada = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        (revocada.RequiereReemision, revocada.FaltaValidarDocumento, revocada.PuedeEmitir).Should().Be((false, true, false));
    }

    [Fact]
    public async Task El_acceso_de_hoy_exige_estar_en_regla_en_uno_de_los_contratos_del_Centro()
    {
        var formacion = ConFormacionQueBloquea();
        foreach (var (persona, nombre, ano) in new[] { (_ana, "Ana Pérez", 2026), (_luis, "Luis Gómez", 2024) })
            _evidencias.Add(Evidencia(_contrato.Id, persona, nombre, formacion.Id, new DateOnly(ano, 6, 1)));
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _ana);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _luis);

        var filas = (await Consultar())!.Trabajadores.ToDictionary(t => t.TrabajadorOrigenId, t => t.AccesoHoy);

        filas[_ana].Should().Be(EstadoAptitudInbound.Apto);
        filas[_luis].Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Quien_solo_lee_no_recibe_el_aviso_de_reemision()
    {
        _contratos.DocumentosActuales[(_tenantContratista, _ana)] = "87654321X";
        Credencial(_ana);
        var lectura = await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound));
        var fila = lectura!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        fila.AccesoHoy.Should().Be(EstadoAptitudInbound.NoApto);
        (fila.RequiereReemision, fila.FaltaValidarDocumento).Should().Be((false, false));
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, EstadoAptitudInbound.Apto)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoAptitudInbound.NoApto)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoAptitudInbound.NoApto)]
    public async Task El_panel_de_credenciales_aplica_la_eleccion_al_acceso_de_hoy(
        TratamientoRequisitosReingreso tratamiento, EstadoAptitudInbound esperado)
    {
        var hoy = new DateOnly(2026, 11, 18);
        var corte = Ahora.UtcDateTime.AddHours(-1);
        var formacion = ConFormacionQueBloquea();
        _contrato.AnadirParticipacion(Guid.NewGuid(), hoy.AddDays(-2));
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, hoy.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, hoy, tratamiento, _usuario, corte);
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez", formacion.Id, subida: corte.AddDays(-2)));
        _evidencias.Add(Evidencia(_contrato.Id, _luis, "Luis Gómez", formacion.Id, subida: corte.AddMinutes(1)));

        var filas = (await Consultar())!.Trabajadores;
        filas.Single(t => t.TrabajadorOrigenId == _ana).AccesoHoy.Should().Be(esperado);
        filas.Single(t => t.TrabajadorOrigenId == _luis).AccesoHoy.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Con_un_contrato_visible_de_dos_el_panel_permite_emitir_y_revocar_pero_no_regenerar()
    {
        var otro = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, _ana, "Ana Pérez"));
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).PuedeEmitir.Should().BeTrue();
        Credencial(_ana);

        var fila = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);

        (fila.PuedeEmitir, fila.PuedeRegenerar, fila.PuedeRevocar).Should().Be((false, false, true));

        _contratos.DocumentosActuales[(_tenantContratista, _ana)] = "87654321X";
        fila = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        (fila.RequiereReemision, fila.PuedeRegenerar, fila.PuedeRevocar).Should().Be((true, false, true));
    }

    /// <summary>
    /// A-4: tras la baja del Centro, el panel no ofrece emitir ni regenerar, y sí revocar, como los comandos. Tampoco da un
    /// acceso de hoy a nadie, y conserva las filas.
    /// </summary>
    [Fact]
    public async Task Con_el_Centro_dado_de_baja_el_panel_no_ofrece_emitir_ni_regenerar_y_si_revocar()
    {
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _luis).PuedeEmitir.Should().BeTrue("control antes de la baja");
        Credencial(_ana);
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).PuedeRegenerar.Should().BeTrue("control antes de la baja");
        (await Consultar())!.Trabajadores.Should().OnlyContain(t => t.AccesoHoy == EstadoAptitudInbound.Apto, "control antes de la baja");
        _contratos.CentrosDeBaja.Add(_centro);

        var filas = (await Consultar())!.Trabajadores;

        filas.Should().HaveCount(2).And.OnlyContain(t => t.AccesoHoy == null);
        filas.Single(t => t.TrabajadorOrigenId == _luis).PuedeEmitir.Should().BeFalse();
        var ana = filas.Single(t => t.TrabajadorOrigenId == _ana);
        (ana.PuedeRegenerar, ana.PuedeRevocar).Should().Be((false, true));
        ana.RevisarRevocacionPorFin.Should().BeFalse();
    }

    /// <summary>La baja quita el Centro de los visibles de la cartera, pero el carné sigue emitido: hay que poder revocarlo.</summary>
    [Fact]
    public async Task Con_el_Centro_dado_de_baja_solo_lee_el_panel_quien_ya_veia_el_Centro_y_solo_para_revocar()
    {
        AlcanceDatosServiceFalso Cartera(Guid cliente) => new(tieneAccesoTotal: false, clienteIdsVisibles: [cliente], centroIdsVisibles: []);
        Credencial(_ana);
        (await Consultar(Cartera(_cliente))).Should().BeNull("el Centro está vigente y no lo ve");
        (await Consultar())!.Trabajadores.Should().OnlyContain(t => t.AccesoHoy == EstadoAptitudInbound.Apto, "control antes de la baja");
        _contratos.CentrosDeBaja.Add(_centro);

        (await Consultar(Cartera(Guid.NewGuid()))).Should().BeNull("es de otro Cliente empresarial");
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            (await Consultar(Cartera(_cliente))).Should().BeNull();
        foreach (var alcance in new[] { Cartera(_cliente), new AlcanceDatosServiceFalso() })
        {
            var filas = (await Consultar(alcance))!.Trabajadores;
            filas.Should().HaveCount(2).And.OnlyContain(t => t.AccesoHoy == null && !t.PuedeEmitir && !t.PuedeRegenerar && !t.FaltaValidarDocumento);
            filas.Single(t => t.TrabajadorOrigenId == _ana).PuedeRevocar.Should().BeTrue();
        }
    }

    /// <summary>Otro contrato del mismo Trabajador, con su Centro vigente, permite emitir y regenerar desde su propia ficha, no desde esta.</summary>
    [Fact]
    public async Task Desde_el_contrato_de_un_Centro_de_baja_no_se_emite_ni_regenera_aunque_otro_contrato_lo_permita()
    {
        var otro = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, _ana, "Ana Pérez"));
        _evidencias.Add(Evidencia(otro.Id, _luis, "Luis Gómez"));
        Credencial(_ana);
        var alcance = new AlcanceDatosServiceFalso();
        _contratos.CentrosDeBaja.Add(_centro);

        (await Consultar(alcance))!.Trabajadores.Should().HaveCount(2).And.OnlyContain(t => !t.PuedeEmitir && !t.PuedeRegenerar);
        var desdeElOtro = (await Consultar(alcance, contratoId: otro.Id))!.Trabajadores;
        desdeElOtro.Single(t => t.TrabajadorOrigenId == _luis).PuedeEmitir.Should().BeTrue();
        desdeElOtro.Single(t => t.TrabajadorOrigenId == _ana).PuedeRegenerar.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_finalizar_el_contrato_el_fin_de_la_relacion_se_propone_con_el_Centro_de_baja_y_no_si_esta_vigente_y_no_se_ve(bool deBaja)
    {
        Credencial(_ana);
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        if (deBaja)
            _contratos.CentrosDeBaja.Add(_centro);

        var panel = await Consultar(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []));

        if (deBaja)
            panel!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).RevisarRevocacionPorFin.Should().BeTrue();
        else
            panel.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_fin_de_un_contrato_no_propone_revocar_si_otro_sostiene_el_carne(bool visible)
    {
        Credencial(_ana);
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        var otro = ContratoAcceso.Crear(visible ? _cliente : Guid.NewGuid(), _centro, Guid.NewGuid(),
            new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, _ana, "Ana Pérez"));

        var ana = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        ana.RevisarRevocacionPorFin.Should().BeFalse();
        ana.PuedeRevocar.Should().Be(visible, "la revocación ordinaria sigue la decisión A-3");
    }

    [Fact]
    public async Task Suspender_o_programar_el_cierre_para_el_futuro_no_propone_revocar()
    {
        Credencial(_ana);
        // La base no devuelve las asignaciones de un contrato suspendido o con cierre: solo su estado impide proponerlo.
        _contratos.AsignacionesIndividuales.Clear();
        _contrato.Suspender();
        (await Consultar())!.Trabajadores.Should().OnlyContain(t => !t.RevisarRevocacionPorFin);
        _contrato.Reanudar();
        _contrato.Finalizar(new DateOnly(2026, 11, 19));
        (await Consultar())!.Trabajadores.Should().OnlyContain(t => !t.RevisarRevocacionPorFin);
    }

    [Fact]
    public async Task Las_credenciales_se_leen_en_la_misma_foto_que_lo_que_decide_las_acciones()
    {
        Credencial(_ana);
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez"));
        var leidasDentro = new List<bool>();
        _alListarCredenciales = () => leidasDentro.Add(_contratos.DentroDeInstantanea);

        (await Consultar()).Should().NotBeNull();

        leidasDentro.Should().Equal(true);
        _contratos.LecturasFueraDeInstantanea.Should().Be(0);
    }

    [Fact]
    public async Task Sin_LeerInbound_responde_null_y_no_pide_otra_capacidad()
    {
        var autorizacion = new AutorizacionSolo(CapacidadInbound.GestionarInbound);

        (await Consultar(autorizacion: autorizacion)).Should().BeNull();
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.LeerInbound);
    }

    [Fact]
    public async Task Fuera_de_la_cartera_responde_lo_mismo_que_un_contrato_inexistente()
    {
        Credencial(_ana);

        var clienteAjeno = await Consultar(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro]));
        var centroAjeno = await Consultar(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()]));
        var inexistente = await Consultar(contratoId: Guid.NewGuid());

        clienteAjeno.Should().BeNull("no revela qué Trabajadores ni qué carnés hay en carteras ajenas");
        centroAjeno.Should().BeNull();
        inexistente.Should().BeNull();
    }

    [Fact]
    public async Task Un_usuario_de_portal_no_lee_las_credenciales()
    {
        (await Consultar(EnCartera(ladoDeGestion: false))).Should().BeNull();
    }

    [Fact]
    public async Task PuedeGestionar_sale_de_GestionarInbound()
    {
        var conGestionar = await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound, CapacidadInbound.GestionarInbound));
        var soloLeer = await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound));

        conGestionar!.PuedeGestionar.Should().BeTrue();
        soloLeer!.PuedeGestionar.Should().BeFalse();
        soloLeer.Trabajadores.Should().HaveCount(2, "leer no depende de poder gestionar");
        soloLeer.LeidoEnUtc.Should().Be(Ahora.UtcDateTime);
    }

    [Fact]
    public async Task Cada_Trabajador_del_contrato_sale_una_vez_con_su_Emitida_antes_que_la_Revocada_y_su_serie()
    {
        var perdida = Credencial(_ana);
        perdida.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _usuario, Ahora.UtcDateTime);
        var nueva = Credencial(_ana, serieAnterior: perdida.Serie);
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez"));

        var dto = await Consultar();

        dto!.Trabajadores.Select(t => t.Nombre).Should().Equal("Ana Pérez", "Luis Gómez");
        var ana = dto.Trabajadores[0];
        (ana.TenantOrigenId, ana.TrabajadorOrigenId, ana.TieneDocumentoValidado).Should().Be((_tenantContratista, _ana, true));
        ana.Credencial.Should().BeEquivalentTo(new CredencialResumenDto(
            nueva.Id, EstadoCredencialAcceso.Emitida, 2, Ahora.UtcDateTime, null, null, null, nueva.Version),
            "la versión vista es la que regenerar y revocar devuelven");
        dto.Trabajadores[1].Credencial.Should().BeNull("Luis no tiene carné");
    }

    [Fact]
    public async Task Sin_Emitida_sale_la_ultima_Revocada_con_su_motivo()
    {
        var revocada = Credencial(_luis);
        revocada.Revocar(MotivoRevocacionCredencial.UsoIndebido, _usuario, Ahora.UtcDateTime.AddHours(1));

        var luis = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _luis);

        luis.PuedeEmitir.Should().BeTrue("la revocación no retira la asignación individual");
        luis.Credencial.Should().BeEquivalentTo(new CredencialResumenDto(
            revocada.Id, EstadoCredencialAcceso.Revocada, 1, Ahora.UtcDateTime, Ahora.UtcDateTime.AddHours(1),
            MotivoRevocacionCredencial.UsoIndebido, null, revocada.Version));
    }

    [Fact]
    public async Task Una_evidencia_aceptada_sin_asignacion_vigente_no_basta_para_emitir()
    {
        _contratos.AsignacionesIndividuales.Single(a => a.TrabajadorId == _ana).Retirar(_usuario, Ahora.UtcDateTime);

        var filas = (await Consultar())!.Trabajadores.ToDictionary(t => t.TrabajadorOrigenId);
        filas[_ana].TieneDocumentoValidado.Should().BeTrue();
        filas[_ana].PuedeEmitir.Should().BeFalse();
        filas[_luis].PuedeEmitir.Should().BeTrue();
        filas.Values.Should().OnlyContain(t => !t.PuedeRegenerar && !t.PuedeRevocar);
        (await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound)))!.Trabajadores
            .Should().OnlyContain(t => !t.PuedeEmitir);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Para_regenerar_basta_una_aceptada_coincidente_aunque_otro_contrato_tenga_una_posterior(int minutos)
    {
        _contratos.DocumentosActuales[(_tenantContratista, _ana)] = "87654321X";
        Credencial(_ana);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, _ana, "Ana Pérez", documento: "87654321X", validada: Ahora.UtcDateTime.AddMinutes(minutos)));

        var fila = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        fila.RequiereReemision.Should().BeTrue();
        fila.PuedeRegenerar.Should().BeTrue();
        fila.FaltaValidarDocumento.Should().BeFalse();
    }

    [Fact]
    public async Task Otro_contrato_de_la_cartera_permite_emitir_sin_dar_aptitud_en_el_contrato_consultado()
    {
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, _ana, "Ana Pérez"));
        _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == _contrato.Id && a.TrabajadorId == _ana)
            .Retirar(_usuario, Ahora.UtcDateTime);

        var filas = (await Consultar())!.Trabajadores;
        var ana = filas.Single(t => t.TrabajadorOrigenId == _ana);
        ana.TieneDocumentoValidado.Should().BeTrue();
        ana.PuedeEmitir.Should().BeTrue();
        ana.AccesoHoy.Should().BeNull();
        filas.Single(t => t.TrabajadorOrigenId == _luis).AccesoHoy.Should().Be(EstadoAptitudInbound.Apto);
        (await Consultar(contratoId: otro.Id))!.Trabajadores.Single().AccesoHoy.Should().Be(EstadoAptitudInbound.Apto);
    }

    /// <summary>
    /// Emitir exige una evidencia Aceptada en este contrato: de ella salen el nombre y el documento que enseña el diálogo. Que otro
    /// contrato de la Asignación de Cartera sostenga la emisión no basta, porque la fila enseñaría la identidad de una evidencia
    /// rechazada y el carné saldría con la de la otra.
    /// </summary>
    [Fact]
    public async Task Sin_evidencia_aceptada_en_este_contrato_no_se_ofrece_emitir_aunque_otro_contrato_de_la_cartera_la_sostenga()
    {
        var marta = Guid.NewGuid();
        var rechazada = Evidencia(_contrato.Id, marta, "Marta Ruis");
        rechazada.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuario, Ahora.UtcDateTime);
        _evidencias.Add(rechazada);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, marta, "Marta Ruiz"));

        var fila = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == marta);

        fila.TieneDocumentoValidado.Should().BeFalse();
        fila.PuedeEmitir.Should().BeFalse();
    }
    [Fact]
    public async Task Un_Trabajador_con_evidencia_solo_en_otro_contrato_no_sale_y_el_acceso_de_hoy_es_el_de_Aptos_hoy()
    {
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _evidencias.Add(Evidencia(otro.Id, Guid.NewGuid(), "Marta Ruiz"));

        var dto = await Consultar();

        dto!.Trabajadores.Select(t => t.TrabajadorOrigenId).Should().BeEquivalentTo([_ana, _luis]);
        dto.Trabajadores.Should().OnlyContain(t => t.AccesoHoy == EstadoAptitudInbound.Apto,
            "sin ningún requisito que bloquee, quien tiene evidencia en un contrato que cuenta hoy es Apto en «Aptos hoy»");
    }

    /// <summary>
    /// AccesoHoy es la fila de «Aptos hoy» del mismo Trabajador con la misma autorización: con ValidarInbound, «en tolerancia» sale
    /// tal cual; sin ella, como apto (proyección restringida, Q-10). El No apto sale siempre No apto.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccesoHoy_coincide_con_Aptos_hoy_en_tolerancia_y_No_apto_con_y_sin_ValidarInbound(bool conValidar)
    {
        var formacion = ConFormacionQueBloquea();
        var pilar = Guid.NewGuid();
        var ivan = Guid.NewGuid();
        var aldonza = Guid.NewGuid();
        _evidencias.Add(Evidencia(_contrato.Id, pilar, "Pilar Sanjuán", formacion.Id, new DateOnly(2025, 11, 10))); // venció hace 8 días
        _evidencias.Add(Evidencia(_contrato.Id, ivan, "Iván Bescós", formacion.Id, new DateOnly(2025, 10, 1))); // hace 48: fuera
        _evidencias.Add(Evidencia(_contrato.Id, aldonza, "Aldonza Pardo", formacion.Id, new DateOnly(2026, 6, 1)));
        IAutorizacionInbound Autorizacion() => conValidar
            ? new AutorizacionSolo(CapacidadInbound.LeerInbound, CapacidadInbound.ValidarInbound)
            : new AutorizacionSolo(CapacidadInbound.LeerInbound);

        var filas = (await Consultar(autorizacion: Autorizacion()))!.Trabajadores.ToDictionary(t => t.TrabajadorOrigenId, t => t.AccesoHoy);
        var aptosHoy = await AptosHoy(Autorizacion());

        filas.Should().BeEquivalentTo(aptosHoy.ToDictionary(a => a.Key, a => (EstadoAptitudInbound?)a.Value.Estado),
            "la misma evaluación y la misma proyección que «Aptos hoy»");
        filas[pilar].Should().Be(conValidar ? EstadoAptitudInbound.EnTolerancia : EstadoAptitudInbound.Apto);
        filas[ivan].Should().Be(EstadoAptitudInbound.NoApto);
        filas[_ana].Should().Be(EstadoAptitudInbound.NoApto, "sin la formación que bloquea");
        filas[aldonza].Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Una_evidencia_de_la_Empresa_contratista_no_da_fila_y_sin_evidencia_Aceptada_no_tiene_documento_validado()
    {
        _evidencias.Add(Evidencia(_contrato.Id, null, "Montajes Moncayo S.L."));
        var marta = Guid.NewGuid();
        var rechazada = Evidencia(_contrato.Id, marta, "Marta Ruiz");
        rechazada.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuario, Ahora.UtcDateTime);
        _evidencias.Add(rechazada);

        var dto = await Consultar();

        dto!.Trabajadores.Select(t => t.TrabajadorOrigenId).Should().BeEquivalentTo([_ana, _luis, marta],
            "la evidencia de la Empresa contratista no es de ningún Trabajador");
        var fila = dto.Trabajadores.Single(t => t.TrabajadorOrigenId == marta);
        fila.TieneDocumentoValidado.Should().BeFalse("su única evidencia está rechazada");
        fila.AccesoHoy.Should().BeNull("ni siquiera sin requisitos bloqueantes hay identidad acreditada");
        fila.PuedeEmitir.Should().BeFalse();
        fila.Nombre.Should().Be("Marta Ruiz", "sin evidencia Aceptada, el nombre sale de la más reciente");
        dto.Trabajadores.Where(t => t.TrabajadorOrigenId != marta).Should().OnlyContain(t => t.TieneDocumentoValidado);
    }

    /// <summary>
    /// R4-01: la credencial de Ana la sostiene un contrato de otra Asignación de Cartera (Cliente empresarial Y). En este contrato
    /// Ana conserva su evidencia Aceptada, pero su asignación individual está retirada: ningún contrato de la cartera propia la
    /// sostiene. La fila enseña la credencial y no ofrece ni regenerar ni revocar, porque el Command lo rechazaría. Si se perdiera
    /// la búsqueda fuera de la cartera, la evidencia Aceptada de aquí activaría la revocación subsidiaria y el test fallaría
    /// (revisión de Codex de la #447). Control: Luis, cuya credencial sostiene este contrato, sí las tiene; sin GestionarInbound,
    /// nadie.
    /// </summary>
    [Fact]
    public async Task Una_credencial_que_sostiene_otra_cartera_no_ofrece_regenerar_ni_revocar()
    {
        var clienteY = Guid.NewGuid();
        var deY = ContratoAcceso.Crear(clienteY, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        deY.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(deY);
        _evidencias.Add(Evidencia(deY.Id, _ana, "Ana Pérez"));
        _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == _contrato.Id && a.TrabajadorId == _ana)
            .Retirar(_usuario, Ahora.UtcDateTime);
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).PuedeEmitir.Should().BeFalse(
            "el único contrato que la sostiene está fuera de la Asignación de Cartera");
        Credencial(_ana);
        Credencial(_luis);

        var gestiona = (await Consultar())!.Trabajadores.ToDictionary(t => t.TrabajadorOrigenId);
        var soloLee = (await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound)))!.Trabajadores;

        gestiona[_ana].TieneDocumentoValidado.Should().BeTrue("la evidencia Aceptada de este contrato sigue ahí");
        gestiona[_ana].Credencial!.Estado.Should().Be(EstadoCredencialAcceso.Emitida, "la credencial se ve: es una por Trabajador y Tenant TCE");
        (gestiona[_ana].PuedeRegenerar, gestiona[_ana].PuedeRevocar).Should().Be((false, false),
            "la sostiene un contrato de otra Asignación de Cartera");
        (gestiona[_luis].PuedeRegenerar, gestiona[_luis].PuedeRevocar).Should().Be((true, true), "control: la sostiene este contrato");
        gestiona[_luis].PuedeEmitir.Should().BeFalse("ya hay una credencial Emitida");
        soloLee.Should().OnlyContain(t => !t.PuedeRegenerar && !t.PuedeRevocar, "sin GestionarInbound no se ofrece ninguna acción");
    }

    /// <summary>
    /// Con el contrato acabado, ningún contrato sostiene ya la credencial: el Command de revocar la acepta para la cartera del
    /// contrato con la evidencia Aceptada (el carné sigue en el bolsillo) y el de regenerar no. La fila ofrece solo revocar.
    /// </summary>
    [Fact]
    public async Task Con_el_contrato_acabado_la_fila_ofrece_revocar_y_no_regenerar()
    {
        Credencial(_ana);
        _contrato.Finalizar(new DateOnly(2026, 11, 1));

        var ana = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);

        (ana.PuedeRegenerar, ana.PuedeRevocar).Should().Be((false, true));
        ana.RevisarRevocacionPorFin.Should().BeTrue();
        (await Consultar(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound)))!
            .Trabajadores.Should().OnlyContain(t => !t.RevisarRevocacionPorFin);

        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _ana);
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana)
            .RevisarRevocacionPorFin.Should().BeFalse("otra asignación confirmada basta, incluso sin evidencia aceptada");
    }

    [Fact]
    public async Task Al_cambiar_el_dia_no_se_ofrece_emitir_ni_regenerar_con_asignaciones_de_ayer()
    {
        Credencial(_ana);
        var antes = (await Consultar())!.Trabajadores;
        antes.Single(t => t.TrabajadorOrigenId == _ana).PuedeRegenerar.Should().BeTrue();
        antes.Single(t => t.TrabajadorOrigenId == _luis).PuedeEmitir.Should().BeTrue();
        _desfaseDeLaBase = -1;

        var filas = (await Consultar())!.Trabajadores;

        filas.Should().OnlyContain(t => !t.PuedeEmitir && !t.PuedeRegenerar);
        filas.Single(t => t.TrabajadorOrigenId == _ana).PuedeRevocar.Should().BeTrue();
    }

    /// <summary>
    /// Si el día de la transacción y el de la aplicación no coinciden, Revocar
    /// rechaza el fin de la relación, así que el panel no lo propone. La revocación ordinaria sigue disponible.
    /// </summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Con_dias_distintos_en_la_base_y_en_la_aplicacion_no_se_propone_el_fin_de_la_relacion(int desfase)
    {
        Credencial(_ana);
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).RevisarRevocacionPorFin.Should().BeTrue("control con el mismo día");
        _desfaseDeLaBase = desfase;

        var ana = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);

        (ana.RevisarRevocacionPorFin, ana.PuedeRevocar).Should().Be((false, true));
    }

    private sealed class AutorizacionSolo(params CapacidadInbound[] capacidades) : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(capacidades.Contains(capacidad));
        }
    }

    private sealed class CredencialesFalsas(List<CredencialAcceso> filas, int desfaseDeLaBase, Action? alListar) : ICredencialAccesoRepository
    {
        public Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken cancellationToken) =>
            Task.FromResult(DiaDeNegocio.Hoy().AddDays(desfaseDeLaBase));

        public Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
            Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
            Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> operacion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
            IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default)
        {
            alListar?.Invoke();
            return Task.FromResult<IReadOnlyList<CredencialAcceso>>(filas.Where(c => trabajadorOrigenIds.Contains(c.TrabajadorOrigenId)).ToList());
        }

        public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La lectura no modifica: no lee con seguimiento.");

        public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No es la comprobación en portería.");

        public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Lee todas las de los Trabajadores de una vez.");

        public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La lectura no emite.");

        public void Agregar(CredencialAcceso credencial) => throw new InvalidOperationException("La lectura no emite.");
    }

    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
