namespace CaeManager.Domain.Inbound.ContratosAcceso;

public interface IInvitacionAltaTecRepository
{
    /// <summary>Sin transacción exterior ni cambios que pudieran confirmarse junto con la invitación.</summary>
    bool PuedeIniciar { get; }

    /// <summary>Relee la fila y su versión, incluso entre dos transacciones del mismo circuito.</summary>
    Task<InvitacionAltaTecInbound?> ObtenerAsync(Guid contratoAccesoId, CancellationToken cancellationToken);

    void Agregar(InvitacionAltaTecInbound invitacion);
}
