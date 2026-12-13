namespace CaeManager.Application.Inbound.Senales;

/// <summary>
/// Emite la señal sin datos X-3 (B-12, D-3) con la que un Tenant TEC avisa a los Tenants TCE que leen sus Documentos por X-1
/// de que uno ha cambiado (y a los que leen el perfil de un Trabajador de que su perfil ha cambiado).
/// Tanto en la entrega inmediata como en la recuperación, el Tenant TEC sale del contexto firmado y los
/// Tenants TCE y sus contratos de acceso los calcula la función con la misma condición que la lectura X-1, así que el
/// llamante solo pasa el id del Documento y no aprende a quién avisó. Un Documento que ningún Tenant TCE puede leer hoy no
/// deja ninguna señal; repetir la llamada con una señal sin procesar del mismo objeto no deja otra (idempotente).
/// </summary>
/// <remarks>
/// La señal es un aviso, no el dato: el procesador (B-12b) relee el objeto por X-1. Por eso quien la emite después de
/// guardar no deshace lo guardado si la señal falla. Un fallo se propaga como excepción y es el llamante quien decide.
/// </remarks>
public interface ISenalizadorInbound
{
    /// <summary>Señal <c>DocumentoSubido</c> para un Documento del Tenant TEC del contexto firmado.</summary>
    Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default);

    /// <summary>Solo como Sistema en el despacho. La base obtiene el Documento del evento pendiente.</summary>
    Task RecuperarSenalAsync(Guid eventoId, CancellationToken cancellationToken);

    /// <summary>
    /// Señal <c>PerfilTrabajadorCambiado</c> (IN-43b) para un Trabajador del Tenant TEC del contexto firmado: avisa solo a los
    /// Tenants TCE que leerían su perfil por <c>app_inbound_perfiles_del_contrato</c> (mismo predicado en la base). Sin perfil
    /// declarado no avisa a nadie. La base solo la emite en READ COMMITTED (25000 si no).
    /// </summary>
    Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default);
}
