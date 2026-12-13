using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

public enum EstadoInvitacionAltaTecInbound
{
    Pendiente,
    ResultadoIncierto,
    Enviada,
    Fallida
}

/// <summary>Una invitación por contrato de acceso del Tenant propietario TCE, incluso tras su baja lógica.</summary>
public sealed class InvitacionAltaTecInbound : EntidadConTenant, IVersionable
{
    public Guid ContratoAccesoId { get; private set; }
    public EstadoInvitacionAltaTecInbound Estado { get; private set; }
    public DateTime SolicitadaEnUtc { get; private set; }
    public DateTime? UltimoIntentoEnUtc { get; private set; }
    public DateTime? EnviadaEnUtc { get; private set; }
    public int Intentos { get; private set; }
    public Guid Version { get; private set; } = Guid.NewGuid();

    private InvitacionAltaTecInbound() { }

    public static InvitacionAltaTecInbound Solicitar(Guid contratoAccesoId, DateTime ahoraUtc)
    {
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("Falta el contrato de acceso.", nameof(contratoAccesoId));
        ExigirUtc(ahoraUtc);
        return new InvitacionAltaTecInbound
        {
            ContratoAccesoId = contratoAccesoId,
            Estado = EstadoInvitacionAltaTecInbound.Pendiente,
            SolicitadaEnUtc = ahoraUtc
        };
    }

    public void ReservarEnvio(DateTime ahoraUtc) =>
        Reservar(EstadoInvitacionAltaTecInbound.Pendiente, ahoraUtc);

    public void ReservarReintentoManual(DateTime ahoraUtc) =>
        Reservar(EstadoInvitacionAltaTecInbound.Fallida, ahoraUtc);

    // La reserva se confirma antes del envío. Una caída o una respuesta dudosa dejan bloqueado el reenvío.
    private void Reservar(EstadoInvitacionAltaTecInbound origen, DateTime ahoraUtc)
    {
        ExigirEstado(origen);
        ExigirUtc(ahoraUtc);
        if (ahoraUtc < (UltimoIntentoEnUtc ?? SolicitadaEnUtc))
            throw new ArgumentOutOfRangeException(nameof(ahoraUtc), "El intento es anterior a la solicitud o al último intento.");

        Intentos = checked(Intentos + 1);
        UltimoIntentoEnUtc = ahoraUtc;
        Estado = EstadoInvitacionAltaTecInbound.ResultadoIncierto;
    }

    public void ConfirmarEnvio(DateTime ahoraUtc)
    {
        ExigirEstado(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        ExigirUtc(ahoraUtc);
        if (ahoraUtc < UltimoIntentoEnUtc)
            throw new ArgumentOutOfRangeException(nameof(ahoraUtc), "El envío es anterior a la reserva.");

        EnviadaEnUtc = ahoraUtc;
        Estado = EstadoInvitacionAltaTecInbound.Enviada;
    }

    /// <summary>Solo con evidencia de que el mensaje no salió en el intento reservado.</summary>
    public void ConfirmarFalloSinEnvio()
    {
        ExigirEstado(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        Estado = EstadoInvitacionAltaTecInbound.Fallida;
    }

    private void ExigirEstado(EstadoInvitacionAltaTecInbound esperado)
    {
        if (Estado != esperado)
            throw new InvalidOperationException($"La invitación está en estado {Estado} y se requiere {esperado}.");
    }

    private static void ExigirUtc(DateTime ahoraUtc)
    {
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La fecha debe estar en UTC.", nameof(ahoraUtc));
    }
}
