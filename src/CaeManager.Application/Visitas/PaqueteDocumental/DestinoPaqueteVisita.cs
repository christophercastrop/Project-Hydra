using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Visitas.PaqueteDocumental;

/// <summary>
/// A quién se autorizó a enviar el paquete documental de una Visita: la Conversación y el Cliente empresarial, la Empresa y
/// la conexión que tenía al autorizarla. Con el Id de la Conversación no basta: otra persona puede reasignarla a otro
/// Cliente empresarial que quien crea la Visita también alcanza, y el paquete saldría hacia él.
/// </summary>
public sealed record DestinoPaqueteVisita(
    Guid ConversacionId, Guid? ClienteEmpresarialId, Guid? EmpresaId, Guid? ConexionIntegracionId)
{
    /// <summary>El destino que tiene <paramref name="conversacion"/> tal como está cargada, sea o no lo guardado.</summary>
    public static DestinoPaqueteVisita De(Conversacion conversacion) => new(
        conversacion.Id, conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId);

    /// <summary>¿Sigue siendo este el destino según lo guardado en la base para esta misma Conversación?</summary>
    public bool CoincideCon(AnclaGuardadaConversacion guardada) =>
        (ClienteEmpresarialId, EmpresaId, ConexionIntegracionId)
        == (guardada.ClienteEmpresarialId, guardada.EmpresaId, guardada.ConexionIntegracionId);
}
