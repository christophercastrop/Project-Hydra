using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Visitas.PaqueteDocumental;

/// <summary>
/// A quién se autorizó a enviar el paquete documental de una Visita: la Conversación y el Cliente empresarial, la Empresa y
/// la conexión que tenía al autorizarla. Con el Id de la Conversación no basta: otra persona puede reasignarla a otro
/// Cliente empresarial que quien crea la Visita también alcanza, y el paquete saldría hacia él. El mensaje del que nació la
/// sugerencia la ata a su hilo: si se vinculó a otra Conversación, el mensaje se fue con ella, aunque esta se reabra después.
/// </summary>
public sealed record DestinoPaqueteVisita(
    Guid ConversacionId, Guid? ClienteEmpresarialId, Guid? EmpresaId, Guid? ConexionIntegracionId, Guid MensajeOrigenId)
{
    /// <summary>El destino que tiene <paramref name="conversacion"/> tal como está cargada, sea o no lo guardado.</summary>
    public static DestinoPaqueteVisita De(Conversacion conversacion, Guid mensajeOrigenId) => new(
        conversacion.Id, conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId, mensajeOrigenId);

    /// <summary>
    /// ¿Es la Conversación del Cliente empresarial del Centro de la Visita o, si está anclada a una Empresa, de la Empresa que opera
    /// en él? Solo entonces puede recibir el paquete y quedar enlazada: quien alcanza el hilo de otro no tiene por qué alcanzar ese
    /// Centro. Sin ancla no se sabe de quién es, y cuenta como de otro.
    /// </summary>
    public bool EsDelCentro(Guid clienteEmpresarialDelCentroId, Guid empresaDelCentroId) =>
        ClienteEmpresarialId is { } cliente ? cliente == clienteEmpresarialDelCentroId : EmpresaId == empresaDelCentroId;

    /// <summary>¿Tiene esta misma Conversación, según lo guardado en la base, el Cliente empresarial, la Empresa y la conexión autorizados?</summary>
    public bool CoincideCon(AnclaGuardadaConversacion guardada) =>
        (ClienteEmpresarialId, EmpresaId, ConexionIntegracionId)
        == (guardada.ClienteEmpresarialId, guardada.EmpresaId, guardada.ConexionIntegracionId);
}
