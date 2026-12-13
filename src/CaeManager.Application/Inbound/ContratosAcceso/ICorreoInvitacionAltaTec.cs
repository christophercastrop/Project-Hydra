using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>Indica si la conexión permite consultar invitaciones, incluso para preparar un envío o reintento.</summary>
public delegate bool PuedeConsultarInvitacionesAltaTec();

public interface ICorreoInvitacionAltaTec
{
    bool Habilitado { get; }
    Task<Result> EnviarAsync(string destinatario, CancellationToken cancellationToken);
}
