namespace CaeManager.Application.Documentos;

/// <summary>
/// Puerto del Núcleo: firmar un Documento en campo cambia su archivo, y Outbound devuelve a Pendiente de subir lo que se
/// llevó a cada Plataforma CAE. Quien firma no conoce las acreditaciones.
/// </summary>
public interface IReinicioTrasFirmaEnCampo
{
    /// <summary>
    /// Deja preparados los cambios en la unidad de trabajo en curso, sin guardar: se confirman en el mismo guardado que el
    /// archivo nuevo, o no se confirma ninguno. Se llama justo antes de ese guardado.
    /// </summary>
    Task PrepararAsync(Guid documentoId, CancellationToken cancellationToken);
}
