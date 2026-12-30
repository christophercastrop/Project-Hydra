using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// La lectura de las asignaciones de un contrato de acceso en el Tenant TCE, con la función de la base sustituida por un doble
/// que anota la llamada (<see cref="ILectorAsignacionesContratoTce"/>): la misma respuesta nula, sin llamar a la base, para
/// «sin GestionarInbound», «solo lectura», «usuario de portal», «fuera de la cartera» y «no existe»; el DNI de pendientes y
/// confirmadas, nunca de rechazadas. El gate C1 a C3, el otro Tenant TCE y el contrato ajeno los garantiza
/// la base: AsignacionesDelContratoTceBajoRuntimeTests.
/// </summary>
public class ObtenerAsignacionesContratoAccesoQueryTests
{
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly LectorFalso _lector = new();
    private readonly ContratoAcceso _contrato;

    public ObtenerAsignacionesContratoAccesoQueryTests()
    {
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.ListaContratos.Add(_contrato);
    }

    private AlcanceDatosServiceFalso EnCartera(bool ladoDeGestion = true) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro], ladoDeGestion: ladoDeGestion);

    private Task<IReadOnlyList<AsignacionContratoAccesoDto>?> Consultar(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null, Guid? contratoId = null) =>
        new ObtenerAsignacionesContratoAccesoQueryHandler(_contratos, alcance ?? EnCartera(),
                autorizacion ?? new AutorizacionInboundQuePermite(), _lector)
            .Handle(new ObtenerAsignacionesContratoAccesoQuery(contratoId ?? _contrato.Id), CancellationToken.None);

    private AsignacionContratoTceLeida Fila(string estado, string? dni = "12345678Z") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Pérez", dni, estado, _centro, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
            estado == "PendienteDeConfirmar" ? null : new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));

    [Fact]
    public async Task Sin_GestionarInbound_responde_null_sin_llamar_a_la_base_y_solo_lectura_no_basta()
    {
        var soloLectura = new AutorizacionSolo(CapacidadInbound.LeerInbound, CapacidadInbound.ValidarInbound);

        (await Consultar(autorizacion: soloLectura)).Should().BeNull(
            "quien solo lee Inbound no ve a quién se asignó antes de confirmarlo: la lectura es la de la decisión");
        soloLectura.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
        _lector.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_usuario_de_portal_no_lee_las_asignaciones()
    {
        (await Consultar(EnCartera(ladoDeGestion: false))).Should().BeNull();
        _lector.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Fuera_de_la_cartera_responde_lo_mismo_que_un_contrato_inexistente_sin_llamar_a_la_base()
    {
        _lector.Filas.Add(Fila("PendienteDeConfirmar"));

        var clienteAjeno = await Consultar(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro]));
        var centroAjeno = await Consultar(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()]));
        var inexistente = await Consultar(contratoId: Guid.NewGuid());

        clienteAjeno.Should().BeNull("no revela qué Trabajadores hay asignados en carteras ajenas");
        centroAjeno.Should().BeNull();
        inexistente.Should().BeNull();
        _lector.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task En_cartera_devuelve_los_tres_estados_y_el_DNI_de_pendientes_y_confirmadas()
    {
        var porConfirmar = Fila("PendienteDeConfirmar", "23456789D") with { Nombre = "Eva", Apellidos = "Ruiz" };
        var confirmada = Fila("Confirmada");
        var rechazada = Fila("Rechazada", "34567890V") with { Nombre = "Luis", Apellidos = "García" };
        _lector.Filas.AddRange([porConfirmar, confirmada, rechazada, confirmada with { CentroId = Guid.NewGuid() }]);

        var dto = await Consultar();

        _lector.Llamadas.Should().Equal(_contrato.Id);
        dto.Should().NotBeNull();
        dto!.Select(a => (a.AsignacionId, a.TrabajadorId, a.Nombre, a.Apellidos, a.Estado, a.Dni)).Should().Equal(
            (porConfirmar.AsignacionId, porConfirmar.TrabajadorId, "Eva", "Ruiz", EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, (string?)"23456789D"),
            (confirmada.AsignacionId, confirmada.TrabajadorId, "Ana", "Pérez", EstadoAsignacionTrabajadorContrato.Confirmada, "12345678Z"),
            (rechazada.AsignacionId, rechazada.TrabajadorId, "Luis", "García", EstadoAsignacionTrabajadorContrato.Rechazada, (string?)null));
        dto.Should().OnlyContain(a => a.CentroId == _centro);
        dto[1].DecididaEnUtc.Should().Be(confirmada.DecididaEnUtc);
        dto[0].AsignadaEnUtc.Should().Be(porConfirmar.AsignadaEnUtc);
    }

    [Fact]
    public async Task Distingue_dos_empleadoras_homonimas_sin_revelar_la_identidad_del_rechazo()
    {
        var una = Fila("PendienteDeConfirmar") with { EmpresaEmpleadora = "Talleres", ReferenciaEmpleadora = "12a38194" };
        var otra = Fila("PendienteDeConfirmar", "00000001R") with { EmpresaEmpleadora = "Talleres", ReferenciaEmpleadora = "b6508202" };
        _lector.Filas.Add(una with { CentroId = Guid.NewGuid() });
        _lector.Filas.AddRange([una, otra, una with { AsignacionId = Guid.NewGuid(), Estado = "Rechazada" }]);

        var filas = await Consultar();

        filas!.Select(a => (a.EmpresaEmpleadora, a.ReferenciaEmpleadora, a.Dni)).Should().Equal(
            ("Talleres", "12a38194", "12345678Z"), ("Talleres", "b6508202", "00000001R"), (null, null, null));
    }

    [Fact]
    public async Task Sin_filas_de_la_base_devuelve_una_lista_vacia_y_no_null()
    {
        (await Consultar()).Should().NotBeNull().And.BeEmpty("sin el gate C1 a C3 la base no da filas; no es una denegación");
        _lector.Llamadas.Should().Equal(_contrato.Id);
    }

    [Theory]
    [InlineData("Retirada")]
    [InlineData("999")]
    public async Task Un_estado_que_la_aplicacion_no_conoce_falla_en_vez_de_inventar_uno(string estado)
    {
        _lector.Filas.Add(Fila(estado));

        await FluentActions.Awaiting(() => Consultar()).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*estado inesperado: {estado}.");
    }

    private sealed class LectorFalso : ILectorAsignacionesContratoTce
    {
        public List<AsignacionContratoTceLeida> Filas { get; } = [];
        public List<Guid> Llamadas { get; } = [];

        public Task<IReadOnlyList<AsignacionContratoTceLeida>> AsignacionesDelContratoAsync(
            Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add(contratoAccesoId);
            return Task.FromResult<IReadOnlyList<AsignacionContratoTceLeida>>(Filas);
        }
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
}
