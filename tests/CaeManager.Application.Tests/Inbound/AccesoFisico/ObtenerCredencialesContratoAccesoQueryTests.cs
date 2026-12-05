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
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// La lectura de las credenciales de un contrato de acceso en el Tenant TCE: la misma respuesta nula para «sin capacidad», «fuera
/// de la cartera», «no existe» y «usuario de portal»; PuedeGestionar según GestionarInbound; los Trabajadores salen de las
/// evidencias del contrato (H5), con la Emitida antes que la Revocada y su serie. La denegación sin capacidad también la cubre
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
    private readonly ContratoAcceso _contrato;

    public ObtenerCredencialesContratoAccesoQueryTests()
    {
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);
        _evidencias.Add(Evidencia(_contrato.Id, _ana, "Ana Pérez"));
        _evidencias.Add(Evidencia(_contrato.Id, _luis, "Luis Gómez"));
    }

    private EvidenciaInbound Evidencia(Guid contratoId, Guid trabajador, string nombre) =>
        EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contratoId, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(trabajador, nombre, "12345678Z"), new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, Ahora.UtcDateTime);

    private CredencialAcceso Credencial(Guid trabajador, int? serieAnterior = null)
    {
        var credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tenantContratista, trabajador, "Instantánea", null), _usuario, Ahora.UtcDateTime, serieAnterior);
        _credenciales.Add(credencial);
        return credencial;
    }

    private AlcanceDatosServiceFalso EnCartera(bool ladoDeGestion = true) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro], ladoDeGestion: ladoDeGestion);

    private async Task<CredencialesContratoDto?> Consultar(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null, Guid? contratoId = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerCredencialesContratoAccesoQueryHandler(
            _contratos, new EvidenciasFalsas(_evidencias), new PlantillasRequisitosQueryContextFalso(new PlantillaRequisitosRepositorioFalso()),
            new TiposDocumentoQueryContextFalso(), new CredencialesFalsas(_credenciales), alcance ?? EnCartera(), new RelojFijo(Ahora),
            autorizacion ?? new AutorizacionInboundQuePermite());
        return await handler.Handle(new ObtenerCredencialesContratoAccesoQuery(contratoId ?? _contrato.Id), CancellationToken.None);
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
            nueva.Id, EstadoCredencialAcceso.Emitida, 2, Ahora.UtcDateTime, null, null, null));
        dto.Trabajadores[1].Credencial.Should().BeNull("Luis no tiene carné");
    }

    [Fact]
    public async Task Sin_Emitida_sale_la_ultima_Revocada_con_su_motivo()
    {
        var revocada = Credencial(_luis);
        revocada.Revocar(MotivoRevocacionCredencial.UsoIndebido, _usuario, Ahora.UtcDateTime.AddHours(1));

        var luis = (await Consultar())!.Trabajadores.Single(t => t.TrabajadorOrigenId == _luis);

        luis.Credencial.Should().BeEquivalentTo(new CredencialResumenDto(
            revocada.Id, EstadoCredencialAcceso.Revocada, 1, Ahora.UtcDateTime, Ahora.UtcDateTime.AddHours(1),
            MotivoRevocacionCredencial.UsoIndebido, null));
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

    private sealed class AutorizacionSolo(params CapacidadInbound[] capacidades) : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(capacidades.Contains(capacidad));
        }
    }

    private sealed class CredencialesFalsas(List<CredencialAcceso> filas) : ICredencialAccesoRepository
    {
        public Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
            IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CredencialAcceso>>(filas.Where(c => trabajadorOrigenIds.Contains(c.TrabajadorOrigenId)).ToList());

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
