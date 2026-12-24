using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.TrabajadoresContratistas;

/// <summary>
/// El listado de Trabajadores de las Empresas contratistas: quién lo puede pedir, qué contratos consulta y cómo reúne a un
/// Trabajador con varias asignaciones. La lectura de cada contrato es la de <see cref="ObtenerAsignacionesContratoAccesoQuery"/>.
/// </summary>
public class ObtenerTrabajadoresContratistasQueryTests
{
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _empresa = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly MediadorFalso _mediador = new();

    private ContratoAcceso Contrato(Guid? cliente = null, bool vinculado = true)
    {
        var contrato = ContratoAcceso.Crear(cliente ?? _cliente, Guid.NewGuid(), _empresa, new DateOnly(2026, 3, 1), null, null);
        if (vinculado)
            contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private Task<IReadOnlyList<TrabajadorContratistaDto>?> Consultar(bool ladoDeGestion = true, IAutorizacionInbound? autorizacion = null) =>
        new ObtenerTrabajadoresContratistasQueryHandler(_contratos,
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], ladoDeGestion: ladoDeGestion),
                autorizacion ?? new AutorizacionInboundQuePermite(), _mediador)
            .Handle(new ObtenerTrabajadoresContratistasQuery(), CancellationToken.None);

    private static AsignacionContratoAccesoDto Asignacion(
        ContratoAcceso contrato, Guid trabajador, EstadoAsignacionTrabajadorContrato estado, string? dni = null, string apellidos = "Pérez") =>
        new(Guid.NewGuid(), trabajador, "Ana", apellidos, dni, estado, contrato.CentroId, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), null);

    [Fact]
    public async Task Sin_GestionarInbound_o_desde_el_portal_responde_null_sin_leer_ningun_contrato()
    {
        Contrato();

        (await Consultar(autorizacion: new AutorizacionSoloLectura())).Should().BeNull();
        (await Consultar(ladoDeGestion: false)).Should().BeNull();
        _mediador.Pedidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_pide_los_contratos_vinculados_de_la_cartera()
    {
        var propio = Contrato();
        Contrato(cliente: Guid.NewGuid());
        Contrato(vinculado: false);

        (await Consultar()).Should().BeEmpty();

        _mediador.Pedidos.Should().Equal(propio.Id);
    }

    [Fact]
    public async Task Reune_las_asignaciones_de_un_Trabajador_y_ordena_por_apellidos()
    {
        var (uno, otro) = (Contrato(), Contrato());
        var (ana, luis) = (Guid.NewGuid(), Guid.NewGuid());
        _mediador.Respuestas[uno.Id] =
        [
            Asignacion(uno, ana, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar),
            Asignacion(uno, luis, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, apellidos: "Abad"),
        ];
        _mediador.Respuestas[otro.Id] = [Asignacion(otro, ana, EstadoAsignacionTrabajadorContrato.Confirmada, "12345678Z")];

        var filas = await Consultar();

        filas!.Select(f => (f.TrabajadorId, f.Dni)).Should().Equal((luis, (string?)null), (ana, "12345678Z"));
        filas![1].EmpresaContratistaId.Should().Be(_empresa);
        filas[1].Asignaciones.Select(a => (a.ContratoAccesoId, a.CentroId, a.Estado)).Should().BeEquivalentTo(new[]
        {
            (uno.Id, uno.CentroId, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar),
            (otro.Id, otro.CentroId, EstadoAsignacionTrabajadorContrato.Confirmada),
        });
    }

    [Fact]
    public async Task Un_contrato_denegado_a_mitad_de_la_lectura_no_aporta_filas()
    {
        var contrato = Contrato();
        _mediador.Respuestas[contrato.Id] = null;

        (await Consultar()).Should().NotBeNull().And.BeEmpty();
    }

    private sealed class AutorizacionSoloLectura : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound);
    }

    private sealed class MediadorFalso : ISender
    {
        public Dictionary<Guid, IReadOnlyList<AsignacionContratoAccesoDto>?> Respuestas { get; } = [];
        public List<Guid> Pedidos { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var id = ((ObtenerAsignacionesContratoAccesoQuery)(object)request).ContratoAccesoId;
            Pedidos.Add(id);
            return Task.FromResult((TResponse)(Respuestas.TryGetValue(id, out var filas) ? filas : [])!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
