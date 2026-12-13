using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

public sealed class InvitacionAltaTecInboundTests
{
    private static readonly DateTime Solicitud = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Reserva = Solicitud.AddMinutes(1);
    private readonly InvitacionAltaTecInbound _invitacion = InvitacionAltaTecInbound.Solicitar(Guid.NewGuid(), Solicitud);

    [Fact]
    public void La_solicitud_nace_sin_intentos_y_solo_la_aceptacion_confirma_el_envio()
    {
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Pendiente);
        _invitacion.SolicitadaEnUtc.Should().Be(Solicitud);
        _invitacion.Intentos.Should().Be(0);
        _invitacion.UltimoIntentoEnUtc.Should().BeNull();
        _invitacion.EnviadaEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(() => _invitacion.ReservarReintentoManual(Reserva));

        _invitacion.ReservarEnvio(Reserva);
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        _invitacion.Intentos.Should().Be(1);
        _invitacion.UltimoIntentoEnUtc.Should().Be(Reserva);
        _invitacion.EnviadaEnUtc.Should().BeNull();
        ExigirReservasBloqueadas();

        _invitacion.ConfirmarEnvio(Reserva.AddSeconds(1));
        ExigirReservasBloqueadas();
        ExigirResolucionBloqueada();
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        _invitacion.EnviadaEnUtc.Should().Be(Reserva.AddSeconds(1));
        _invitacion.Intentos.Should().Be(1);
    }

    [Fact]
    public void Solo_un_fallo_confirmado_admite_un_reintento_manual_y_conserva_la_solicitud()
    {
        ExigirResolucionBloqueada();
        _invitacion.ReservarEnvio(Solicitud);
        _invitacion.ConfirmarFalloSinEnvio();
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Fallida);
        _invitacion.Intentos.Should().Be(1);
        _invitacion.EnviadaEnUtc.Should().BeNull();
        ExigirResolucionBloqueada();
        Assert.Throws<InvalidOperationException>(() => _invitacion.ReservarEnvio(Reserva));

        _invitacion.ReservarReintentoManual(Reserva);
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        _invitacion.SolicitadaEnUtc.Should().Be(Solicitud);
        _invitacion.UltimoIntentoEnUtc.Should().Be(Reserva);
        _invitacion.Intentos.Should().Be(2);
        ExigirReservasBloqueadas();
        _invitacion.ConfirmarEnvio(Reserva);
        _invitacion.EnviadaEnUtc.Should().Be(Reserva);
    }

    [Fact]
    public void Rechaza_un_contrato_vacio_y_fechas_sin_UTC_o_anteriores_sin_consumir_intentos()
    {
        var sinZona = DateTime.SpecifyKind(Reserva, DateTimeKind.Unspecified);
        Assert.Throws<ArgumentException>(() => InvitacionAltaTecInbound.Solicitar(Guid.Empty, Solicitud));
        Assert.Throws<ArgumentException>(() => InvitacionAltaTecInbound.Solicitar(Guid.NewGuid(), sinZona));
        Assert.Throws<ArgumentException>(() => _invitacion.ReservarEnvio(sinZona));
        Assert.Throws<ArgumentOutOfRangeException>(() => _invitacion.ReservarEnvio(Solicitud.AddTicks(-1)));
        _invitacion.ReservarEnvio(Reserva);
        Assert.Throws<ArgumentException>(() => _invitacion.ConfirmarEnvio(sinZona));
        Assert.Throws<ArgumentOutOfRangeException>(() => _invitacion.ConfirmarEnvio(Solicitud));
        _invitacion.ConfirmarFalloSinEnvio();
        Assert.Throws<ArgumentOutOfRangeException>(() => _invitacion.ReservarReintentoManual(Solicitud));
        _invitacion.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Fallida);
        _invitacion.Intentos.Should().Be(1);
        _invitacion.UltimoIntentoEnUtc.Should().Be(Reserva);
        _invitacion.EnviadaEnUtc.Should().BeNull();
    }

    private void ExigirReservasBloqueadas()
    {
        Assert.Throws<InvalidOperationException>(() => _invitacion.ReservarEnvio(Reserva.AddMinutes(1)));
        Assert.Throws<InvalidOperationException>(() => _invitacion.ReservarReintentoManual(Reserva.AddMinutes(1)));
    }

    private void ExigirResolucionBloqueada()
    {
        Assert.Throws<InvalidOperationException>(() => _invitacion.ConfirmarEnvio(Reserva.AddMinutes(1)));
        Assert.Throws<InvalidOperationException>(_invitacion.ConfirmarFalloSinEnvio);
    }
}
