using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso;

public interface ICorreoInvitacionAltaTec
{
    bool Habilitado { get; }
    Task<Result> EnviarAsync(string destinatario, CancellationToken cancellationToken);
}
