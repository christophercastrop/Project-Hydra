using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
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
    private readonly LectorFalso _lector = new();
    private readonly List<Guid> _centrosOcultos = [];

    private ContratoAcceso Contrato(Guid? cliente = null, bool vinculado = true)
    {
        var contrato = ContratoAcceso.Crear(cliente ?? _cliente, Guid.NewGuid(), _empresa, new DateOnly(2026, 3, 1), null, null);
        if (vinculado)
            contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private Task<IReadOnlyList<TrabajadorContratistaDto>?> Consultar(
        bool ladoDeGestion = true, IAutorizacionInbound? autorizacion = null, string? despliegueConEscritura = null) =>
        new ObtenerTrabajadoresContratistasQueryHandler(_contratos,
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], ladoDeGestion: ladoDeGestion,
                    centroIdsVisibles: [.. _contratos.ListaContratos.Select(c => c.CentroId).Except(_centrosOcultos)]),
                autorizacion ?? new AutorizacionInboundQuePermite(), _mediador, _lector,
                despliegueConEscritura is null
                    ? null
                    : new DisponibilidadEscrituraTrabajadoresContratistas("Production", () => "true", () => despliegueConEscritura))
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
            Asignacion(uno, luis, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, "00000001R", apellidos: "Abad"),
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

    [Fact]
    public async Task Con_la_escritura_cerrada_en_produccion_no_pide_la_lectura_que_da_el_DNI_de_los_pendientes()
    {
        var contrato = Contrato();
        _mediador.Respuestas[contrato.Id] = [Asignacion(contrato, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)];

        var fila = (await Consultar(despliegueConEscritura: "produccion"))!.Should().ContainSingle().Which;

        (fila.Dni, fila.Correccion).Should().Be((null, null));
        _lector.Pedidos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_retirada_posterior_al_rechazo_no_concede_correccion_ni_identidad()
    {
        var contrato = Contrato();
        _lector.Respuestas[contrato.Id] = [new TrabajadorDelContratoLeido(
            Guid.NewGuid(), Guid.NewGuid(), "Ana", "Abad", "12345678Z", "Rechazada", contrato.CentroId,
            "Soldadora", Guid.NewGuid(), true) { Retirada = true }];

        var ficha = (await Consultar(despliegueConEscritura: "staging"))!.Single();

        ficha.Asignaciones.Single().Retirada.Should().BeTrue();
        ficha.Correccion.Should().BeNull();
        ficha.Dni.Should().BeNull();
        ficha.Puesto.Should().BeNull();
    }

    [Fact]
    public async Task Con_la_escritura_abierta_lee_pendientes_y_altas_propias_y_dice_por_que_contrato_se_corrigen()
    {
        var (uno, otro) = (Contrato(), Contrato());
        Contrato(cliente: Guid.NewGuid());
        var (ana, luis, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        TrabajadorDelContratoLeido Leido(Guid trabajador, string apellidos, ContratoAcceso? contrato, string? estado, bool corregible, string? dni) =>
            new(contrato is null ? null : Guid.NewGuid(), trabajador, "Ana", apellidos, dni, estado, contrato?.CentroId, "Soldadora", version, corregible);
        _lector.Respuestas[uno.Id] =
        [
            Leido(ana, "Pérez", uno, "PendienteDeConfirmar", true, "12345678Z"),
            Leido(luis, "Abad", null, null, true, "X1234567L"),
        ];
        _lector.Respuestas[otro.Id] = [Leido(ana, "Pérez", otro, "Confirmada", true, "12345678Z")];

        var filas = await Consultar(despliegueConEscritura: "staging");

        _mediador.Pedidos.Should().BeEmpty();
        _lector.Pedidos.Should().BeEquivalentTo([uno.Id, otro.Id]);
        filas!.Select(f => f.TrabajadorId).Should().Equal(luis, ana);
        filas![0].Asignaciones.Should().BeEmpty();
        filas[0].Correccion.Should().Be(new CorreccionDeTrabajadorContratistaDto(uno.Id, version, AdmiteAsignar: true));
        filas[1].Correccion.Should().Be(new CorreccionDeTrabajadorContratistaDto(otro.Id, version, AdmiteAsignar: true),
            "la asignación confirmada permite asignar; la pendiente, solo corregir");
        (filas[1].Dni, filas[1].Puesto).Should().Be(("12345678Z", "Soldadora"));

        _lector.Respuestas.Remove(otro.Id);
        filas = await Consultar(despliegueConEscritura: "staging");
        filas![1].Correccion.Should().Be(new CorreccionDeTrabajadorContratistaDto(uno.Id, version, AdmiteAsignar: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_Trabajador_cambia_entre_dos_lecturas_sus_datos_y_su_version_salen_de_la_misma(bool primeroElPendiente)
    {
        var (uno, otro) = (Contrato(), Contrato());
        var (pendiente, confirmado) = primeroElPendiente ? (uno, otro) : (otro, uno);
        var (ana, version) = (Guid.NewGuid(), Guid.NewGuid());
        _lector.Respuestas[pendiente.Id] =
            [new(Guid.NewGuid(), ana, "Ana", "Pérez", "X1234567L", "PendienteDeConfirmar", pendiente.CentroId, "Soldadora", Guid.NewGuid(), true)];
        _lector.Respuestas[confirmado.Id] =
            [new(Guid.NewGuid(), ana, "Anna", "Peris", "12345678Z", "Confirmada", confirmado.CentroId, null, version, true)];

        var fila = (await Consultar(despliegueConEscritura: "staging"))!.Should().ContainSingle().Which;

        fila.Correccion.Should().Be(new CorreccionDeTrabajadorContratistaDto(confirmado.Id, version, AdmiteAsignar: true));
        (fila.Nombre, fila.Apellidos, fila.Dni, fila.Puesto).Should().Be(("Anna", "Peris", "12345678Z", null),
            "mezclarlos guardaría el DNI anterior con la versión nueva");
        fila.Asignaciones.Should().HaveCount(2);
    }

    [Fact]
    public async Task Con_la_escritura_abierta_no_lee_los_contratos_de_un_Centro_que_no_se_ve()
    {
        var (visible, oculto) = (Contrato(), Contrato());
        _centrosOcultos.Add(oculto.CentroId);

        await Consultar(despliegueConEscritura: "staging");

        _lector.Pedidos.Should().Equal(visible.Id);
    }

    private sealed class LectorFalso : ILectorTrabajadoresContratistas
    {
        public Dictionary<Guid, IReadOnlyList<TrabajadorDelContratoLeido>> Respuestas { get; } = [];
        public List<Guid> Pedidos { get; } = [];

        public Task<IReadOnlyList<TrabajadorDelContratoLeido>> TrabajadoresDelContratoAsync(
            Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            Pedidos.Add(contratoAccesoId);
            return Task.FromResult(Respuestas.GetValueOrDefault(contratoAccesoId, []));
        }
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
