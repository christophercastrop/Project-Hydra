using System.Text.Json;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class AvisoConclusionAptitudCorregidaTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly DirectorioRolesEnOrigen _directorio = new();
    private readonly NotificacionUsuarioRepositorioFalso _notificaciones = new();

    [Fact]
    public async Task Avisa_a_los_demas_Administradores_activos_de_ese_Tenant()
    {
        var (quienCorrige, otro, desactivado) = (Administrador(_tenant), Administrador(_tenant), Administrador(_tenant));
        Administrador(Guid.NewGuid());
        _directorio.Asignar(Guid.NewGuid(), _tenant, "GestorCae");
        _directorio.Desactivar(desactivado);
        var evento = Evento(new(Guid.NewGuid(), _contrato, quienCorrige));

        await Suscriptor(_tenant).ProcesarAsync(evento, CancellationToken.None);

        var aviso = _notificaciones.Notificaciones.Should().ContainSingle().Subject;
        aviso.UsuarioDestinatarioId.Should().Be(otro);
        aviso.EventoOrigenId.Should().Be(evento.Id);
        aviso.UrlAccion.Should().Be($"/inbound/contratos/{_contrato}", "allí se ve lo que queda por corregir");
    }

    [Fact]
    public async Task Sin_otro_Administrador_no_avisa_a_nadie_y_el_evento_se_da_por_procesado()
    {
        await Suscriptor(_tenant).ProcesarAsync(Evento(new(Guid.NewGuid(), _contrato, Administrador(_tenant))), CancellationToken.None);

        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_Tenant_o_con_un_evento_que_no_cuadra_falla_sin_avisar()
    {
        Administrador(_tenant);
        var evento = Evento(new(Guid.NewGuid(), _contrato, Guid.NewGuid()));

        await FluentActions.Awaiting(() => Suscriptor(null).ProcesarAsync(evento, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => Suscriptor(_tenant).ProcesarAsync(evento with { AgregadoId = Guid.NewGuid() }, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public void Lo_que_se_guarda_son_solo_identificadores()
    {
        using var guardado = JsonDocument.Parse(JsonSerializer.Serialize(
            new ConclusionAptitudCorregida(Guid.NewGuid(), _contrato, Guid.NewGuid(), Guid.NewGuid())));

        guardado.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["EvidenciaId", "ContratoAccesoId", "UsuarioId", "CorregidaPorEvidenciaId"]);
    }

    [Fact]
    public void Retirar_una_conclusion_y_corregirla_despues_son_dos_eventos_distintos()
    {
        var retirada = new ConclusionAptitudCorregida(Guid.NewGuid(), _contrato, Guid.NewGuid());

        (retirada with { CorregidaPorEvidenciaId = Guid.NewGuid() }).ClaveIdempotencia.Should().NotBe(retirada.ClaveIdempotencia);
    }

    private Guid Administrador(Guid tenant)
    {
        var id = Guid.NewGuid();
        _directorio.Asignar(id, tenant, "Administrador");
        return id;
    }

    private SuscriptorConclusionAptitudCorregida Suscriptor(Guid? tenant) =>
        new(new Configuracion.TenantActualFijo(tenant), _directorio, _notificaciones, TimeProvider.System);

    private static EventoBandejaSalidaLeido Evento(ConclusionAptitudCorregida hecho) =>
        new(Guid.NewGuid(), ConclusionAptitudCorregida.TipoEstable, 1, hecho.EvidenciaId, JsonSerializer.Serialize(hecho), DateTime.UtcNow);
}
