using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

/// <summary>
/// <see cref="TieneContratoAccesoVinculadoQuery"/>: el grupo «Mis Clientes» aparece cuando el Tenant TEC tiene al menos un contrato
/// de acceso vinculado, en cualquier estado (bloqueo de usabilidad n.º 4, opción A, 2026-12-05). Qué contratos cuentan como
/// vinculados (los del Tenant TEC del contexto firmado, no los de otro Tenant TEC, no los eliminados y solo de Tenants TCE con la
/// línea Inbound vigente) lo decide <c>app_inbound_tec_contratos_vinculados()</c> y lo prueba la integración bajo
/// <c>cae_app_runtime</c>, en CI; aquí se prueba que la Query no filtra nada más y que la capacidad va primero.
/// </summary>
public class TieneContratoAccesoVinculadoQueryTests
{
    private readonly LectorFalso _lector = new();

    private Task<bool> LeerAsync(IAutorizacionInbound? autorizacion = null) =>
        new TieneContratoAccesoVinculadoQueryHandler(_lector, autorizacion ?? new AutorizacionInboundQuePermite())
            .Handle(new TieneContratoAccesoVinculadoQuery(), CancellationToken.None);

    private void Vincular(EstadoContratoAcceso estado) =>
        _lector.Contratos.Add(new ContratoVinculadoTecDto(
            Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), null, estado.ToString(),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30),
            estado is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado ? new DateOnly(2026, 3, 1) : null));

    [Fact]
    public async Task Sin_ningun_contrato_vinculado_no_hay_grupo()
    {
        (await LeerAsync()).Should().BeFalse();
        _lector.Llamadas.Should().Be(1, "control positivo: la respuesta sale del lector");
    }

    public static TheoryData<EstadoContratoAcceso> Estados()
    {
        var datos = new TheoryData<EstadoContratoAcceso>();
        foreach (var estado in Enum.GetValues<EstadoContratoAcceso>()) datos.Add(estado);
        return datos;
    }

    [Theory]
    [MemberData(nameof(Estados))]
    public async Task Un_contrato_vinculado_en_cualquier_estado_abre_el_grupo(EstadoContratoAcceso estado)
    {
        Vincular(estado);

        (await LeerAsync()).Should().BeTrue($"un contrato {estado} cuenta: la opción A no filtra por estado");
    }

    [Fact]
    public async Task Sin_la_capacidad_ParticipanteTec_no_abre_el_grupo_ni_lee_los_contratos()
    {
        Vincular(EstadoContratoAcceso.Activo);
        var puerta = new AutorizacionInboundQueNiega();

        (await LeerAsync(puerta)).Should().BeFalse();

        puerta.Pedidas.Should().Equal(CapacidadInbound.ParticipanteTec);
        _lector.Llamadas.Should().Be(0, "sin la capacidad no se cruza a otro Tenant");
    }

    [Fact]
    public async Task Un_error_del_lector_se_propaga_y_no_se_lee_como_un_si()
    {
        // Sin contexto firmado la función responde 42501; la Query no lo convierte en respuesta: el puerto de la interfaz
        // (EsTenantTecPorContratoVinculado) lo lee como «no».
        _lector.Error = new InvalidOperationException("42501");

        var leer = () => LeerAsync();

        await leer.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class LectorFalso : ILectorContratosVinculadosTec
    {
        public List<ContratoVinculadoTecDto> Contratos { get; } = [];
        public int Llamadas { get; private set; }
        public Exception? Error { get; set; }

        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Error is null
                ? Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(Contratos)
                : Task.FromException<IReadOnlyList<ContratoVinculadoTecDto>>(Error);
        }

        // Basta con que el contrato esté vinculado: el handler no mira si da lectura hoy.
        public Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Aquí no se asigna.");

        public Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("TieneContratoAccesoVinculado no mira la Participación vigente.");
    }

    private sealed class AutorizacionInboundQueNiega : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(false);
        }
    }
}
