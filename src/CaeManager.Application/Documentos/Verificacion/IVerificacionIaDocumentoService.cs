using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Documentos.Verificacion;

/// <summary>
/// Qué se encoló: el Documento, cuándo y en qué versión. Sin la hora y la
/// versión del encolado, un análisis que llega tarde no puede saber si
/// alguien decidió el Documento a mano en el intervalo.
/// </summary>
public sealed record EncargoVerificacionIa(Guid DocumentoId, DateTime EncoladoEnUtc, Guid? VersionDocumentoEncolada)
{
    public static EncargoVerificacionIa De(TrabajoAnalisisDocumento trabajo) =>
        new(trabajo.DocumentoId, trabajo.CreadoEnUtc, trabajo.VersionDocumentoEncolada);
}

public interface IVerificacionIaDocumentoService
{
    /// <summary>
    /// Devuelve <c>null</c> solo cuando la verificación se hizo y se aplicó.
    /// Si no llegó a hacerse (no correspondía) o su resultado llegó tarde,
    /// devuelve el motivo, con el que se descarta el trabajo (ver
    /// <see cref="TrabajoAnalisisDocumento.MarcarDescartado"/>). Un fallo real
    /// lanza. El motivo se guarda: es un texto fijo, sin datos personales.
    /// </summary>
    Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default);
}
