using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.AccesoFisico;

public class SolicitudExcepcionAccesoTests
{
    private static readonly DateOnly Dia = new(2026, 10, 25);
    private static readonly DateTime Desde = DiaDeNegocio.InicioEnUtc(Dia);
    private static readonly DateTime Hasta = DiaDeNegocio.InicioEnUtc(Dia.AddDays(1));
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Dia, Dia, null);
    private readonly AsignacionParaExcepcion _asignacion;
    private readonly Guid _actor = Guid.NewGuid();

    public SolicitudExcepcionAccesoTests()
    {
        var origen = Guid.NewGuid();
        _contrato.VincularTenantContratista(origen);
        _asignacion = new(Guid.NewGuid(), _contrato.TenantId, _contrato.CentroId, _contrato.Id, origen, Guid.NewGuid());
    }

    private SolicitudExcepcionAcceso Nueva(DateTime? hasta = null, string motivo = "Cambio de turno") =>
        new(_contrato, _asignacion, _contrato.Participaciones.Single().Id, Desde, hasta ?? Hasta, motivo,
            _actor, Desde.AddHours(-1));

    [Fact]
    public void La_autorizacion_caduca_al_final_exclusivo_del_dia_de_25_horas()
    {
        var solicitud = Nueva();
        var responsable = Guid.NewGuid();
        solicitud.Estado(_contrato, _asignacion, Desde.AddMinutes(-10)).Should().Be(EstadoSolicitudExcepcion.Pendiente);
        solicitud.Decidir(_contrato, _asignacion, true, "  Revisado  ", responsable, Desde.AddMinutes(-5));
        solicitud.Estado(_contrato, _asignacion, Desde.AddTicks(-1)).Should().Be(EstadoSolicitudExcepcion.AutorizadaSinComenzar);
        solicitud.Estado(_contrato, _asignacion, Desde).Should().Be(EstadoSolicitudExcepcion.AutorizadaEnFranja);
        solicitud.Estado(_contrato, _asignacion, Desde.AddHours(24)).Should().Be(EstadoSolicitudExcepcion.AutorizadaEnFranja);
        solicitud.Estado(_contrato, _asignacion, Hasta).Should().Be(EstadoSolicitudExcepcion.Caducada);
        solicitud.MotivoDecision.Should().Be("Revisado");
        solicitud.DecididaPorUsuarioId.Should().Be(responsable);
        FluentActions.Invoking(() => solicitud.Retirar("Tarde", _actor, Hasta)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Nueva(Hasta.AddTicks(1))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Si_cambia_el_vinculo_individual_la_decision_no_se_traslada()
    {
        var solicitud = Nueva();
        AsignacionParaExcepcion?[] invalidas = [null, _asignacion with { Id = Guid.NewGuid() },
            _asignacion with { TrabajadorId = Guid.NewGuid() }, _asignacion with { TenantTecId = Guid.NewGuid() },
            _asignacion with { TenantTceId = Guid.NewGuid() }, _asignacion with { ContratoAccesoId = Guid.NewGuid() },
            _asignacion with { CentroId = Guid.NewGuid() }];
        foreach (var otra in invalidas)
        {
            solicitud.Estado(_contrato, otra, Desde).Should().Be(EstadoSolicitudExcepcion.VinculoModificado);
            FluentActions.Invoking(() => solicitud.Decidir(_contrato, otra!, true, "Revisado", _actor, Desde))
                .Should().Throw<InvalidOperationException>();
        }
        solicitud.Decidir(_contrato, _asignacion, true, "Revisado", _actor, Desde);
        foreach (var otra in invalidas)
            solicitud.Estado(_contrato, otra, Desde).Should().Be(EstadoSolicitudExcepcion.VinculoModificado);
        _contrato.Suspender();
        solicitud.Estado(_contrato, _asignacion, Desde).Should().Be(EstadoSolicitudExcepcion.VinculoModificado);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Retirar_conserva_la_traza_y_cierra_la_solicitud(bool decidida)
    {
        var solicitud = Nueva();
        if (decidida) solicitud.Decidir(_contrato, _asignacion, true, "Revisado", Guid.NewGuid(), Desde);
        var actor = Guid.NewGuid();
        solicitud.Retirar("Se cancela", actor, Desde.AddMinutes(2));
        solicitud.Estado(_contrato, null, Hasta).Should().Be(EstadoSolicitudExcepcion.Retirada);
        solicitud.SolicitadaPorUsuarioId.Should().Be(_actor);
        solicitud.MotivoDecision.Should().Be(decidida ? "Revisado" : null);
        solicitud.RetiradaPorUsuarioId.Should().Be(actor);
        FluentActions.Invoking(() => solicitud.Decidir(_contrato, _asignacion, true, "Otro", actor, Desde.AddMinutes(3)))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => solicitud.Retirar("Otro", actor, Desde.AddMinutes(3))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_admite_decision_tardia_doble_sin_motivo_o_retroactiva()
    {
        var solicitud = Nueva();
        solicitud.Estado(_contrato, _asignacion, Hasta).Should().Be(EstadoSolicitudExcepcion.Caducada);
        FluentActions.Invoking(() => solicitud.Decidir(_contrato, _asignacion, true, "Tarde", _actor, Hasta))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => solicitud.Decidir(_contrato, _asignacion, true, " ", _actor, Desde))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => solicitud.Decidir(_contrato, _asignacion, true, "Antes", _actor, Desde.AddHours(-2)))
            .Should().Throw<ArgumentException>();
        solicitud.Decidir(_contrato, _asignacion, false, "Falta información", _actor, Desde);
        FluentActions.Invoking(() => solicitud.Decidir(_contrato, _asignacion, true, "Cambio", _actor, Desde))
            .Should().Throw<InvalidOperationException>();
        solicitud.Estado(_contrato, _asignacion, Hasta).Should().Be(EstadoSolicitudExcepcion.Denegada);
    }

    [Fact]
    public void Rechaza_franja_vacia_fecha_sin_zona_y_motivo_invalido()
    {
        FluentActions.Invoking(() => Nueva(Desde)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Nueva(DateTime.SpecifyKind(Hasta, DateTimeKind.Unspecified))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Nueva(motivo: " ")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Nueva(motivo: "a\nb")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Nueva(motivo: new string('a', SolicitudExcepcionAcceso.LongitudMotivo + 1)))
            .Should().Throw<ArgumentException>();
    }
}
