using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class DecisionRiesgoContratoTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _persona = Guid.NewGuid();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
    private readonly RiesgoCatalogo _tipo = RiesgoCatalogo.Nuevo("altura", "Trabajos en altura");
    private readonly RiesgoContrato _riesgo;
    private readonly AlcanceMemoizadoFalso _cartera;
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly BandejaSalidaFalsa _eventos = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly Riesgos _riesgos;

    public DecisionRiesgoContratoTests()
    {
        _contratos.Agregar(TenantDeEntidad.Fijar(_contrato, _tenant));
        _riesgo = TenantDeEntidad.Fijar(RiesgoContrato.Proponer(_contrato.Id, _tipo, Guid.NewGuid()), _tenant);
        _riesgos = new Riesgos(_riesgo);
        _cartera = new AlcanceMemoizadoFalso(Permisos());
    }

    private AlcanceDatosServiceFalso Permisos(bool clienteEmpresarialVisible = true, bool centroVisible = true) =>
        new(tieneAccesoTotal: false,
            clienteIdsVisibles: clienteEmpresarialVisible ? [_contrato.ClienteEmpresarialId] : [],
            centroIdsVisibles: centroVisible ? [_contrato.CentroId] : []);

    private Task<Result<Guid>> DecidirAsync(bool validar, string rol = "GestorCae")
    {
        var usuario = new UsuarioLecturaInboundFalso(PapelActivo.TenantDeOrigen, rol, _persona);
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.Add(_contrato);
        var catalogo = new CatalogoBaseQueryContextFalso();
        catalogo.Riesgos.Add(_tipo);
        var handler = new GestionarRiesgoContratoCommandHandler(_contratos, _riesgos, consultas, catalogo,
            new TenantActualFijo(_tenant), usuario, new ActorAuditoriaFijoFalso(), _cartera,
            _cartera, new AutorizacionInbound(usuario), _transaccion, _unidad, _eventos, new Reloj());
        return handler.Handle(new(_contrato.Id, _contrato.Version,
            new CambioRiesgoContrato.Decidir(_riesgo.Id, _riesgo.Version, validar)), default);
    }

    private void ComprobarRechazo(Result<Guid> resultado, string codigo)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        _riesgo.Validado.Should().BeFalse();
        _riesgo.ValidadoPorUsuarioId.Should().BeNull();
        _riesgo.ValidadoEnUtc.Should().BeNull();
        _riesgo.Descartado.Should().BeFalse();
        _riesgo.DescartadoPorUsuarioId.Should().BeNull();
        _riesgo.DescartadoEnUtc.Should().BeNull();
        _eventos.Registrados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_rol_Consulta_no_decide_sobre_un_riesgo_visible(bool validar)
    {
        ComprobarRechazo(await DecidirAsync(validar, "Consulta"), AutorizacionInboundErrores.SinCapacidad.Codigo);
        _transaccion.Ejecutadas.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Gestor_CAE_que_solo_ve_el_Centro_no_accede_al_riesgo(bool validar)
    {
        _cartera.Sustituir(Permisos(clienteEmpresarialVisible: false));

        ComprobarRechazo(await DecidirAsync(validar), ContratoAccesoErrores.NoEncontrado.Codigo);
        _contratos.Bloqueados.Should().BeEmpty();
        _riesgos.Leido.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Gestor_CAE_que_solo_ve_al_Cliente_empresarial_no_accede_al_riesgo(bool validar)
    {
        _cartera.Sustituir(Permisos(centroVisible: false));

        ComprobarRechazo(await DecidirAsync(validar), ContratoAccesoErrores.NoEncontrado.Codigo);
        _contratos.Bloqueados.Should().BeEmpty();
        _riesgos.Leido.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Perder_el_Centro_o_el_Cliente_empresarial_al_leer_el_riesgo_deja_la_propuesta_pendiente(
        bool validar, bool pierdeCentro)
    {
        _riesgos.AlLeer = () => _cartera.Sustituir(pierdeCentro
            ? Permisos(centroVisible: false)
            : Permisos(clienteEmpresarialVisible: false));

        ComprobarRechazo(await DecidirAsync(validar), AutorizacionInboundErrores.SinCapacidad.Codigo);
        _riesgos.Leido.Should().BeTrue();
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_se_trata_como_no_encontrado_aunque_el_Centro_sea_visible()
    {
        TenantDeEntidad.Fijar(_contrato, Guid.NewGuid());

        ComprobarRechazo(await DecidirAsync(true), ContratoAccesoErrores.NoEncontrado.Codigo);
        _contratos.Bloqueados.Should().BeEmpty();
        _riesgos.Leido.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_contrato_visible_no_autoriza_decidir_sobre_un_riesgo_de_otro_Tenant(bool validar)
    {
        TenantDeEntidad.Fijar(_riesgo, Guid.NewGuid());

        ComprobarRechazo(await DecidirAsync(validar), "RiesgoContrato.Invalido");
        _riesgos.Leido.Should().BeTrue();
    }

    [Fact]
    public async Task El_Gestor_CAE_con_cartera_valida_la_propuesta_del_Tenant_y_solicita_el_recalculo()
    {
        var resultado = await DecidirAsync(true);

        resultado.EsExitoso.Should().BeTrue();
        _riesgo.ValidadoPorUsuarioId.Should().Be(_persona);
        var evento = _eventos.Registrados.Should().ContainSingle().Which.Evento;
        evento.Should().BeOfType<RecalcularCumplimientoInbound>().Which.ContratoAccesoId.Should().Be(_contrato.Id);
        _unidad.VecesGuardado.Should().Be(1);
    }

    private sealed class Riesgos(RiesgoContrato propuesta) : IRiesgosContrato
    {
        public bool Leido { get; private set; }
        public Action? AlLeer { get; set; }

        public Task<RiesgoContrato?> ReleerAsync(Guid contratoId, Guid id, CancellationToken ct)
        {
            Leido = true;
            AlLeer?.Invoke();
            return Task.FromResult(contratoId == propuesta.ContratoAccesoId && id == propuesta.Id ? propuesta : null);
        }

        public void Agregar(RiesgoContrato riesgo) => throw new InvalidOperationException();
    }

    private sealed class Reloj : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 5, 12, 0, 0, TimeSpan.Zero);
    }
}
