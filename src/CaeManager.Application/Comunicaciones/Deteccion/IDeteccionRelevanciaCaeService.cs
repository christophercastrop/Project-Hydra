using CaeManager.Domain.Common;

namespace CaeManager.Application.Comunicaciones.Deteccion;

/// <summary>
/// Proveedor de IA de texto que decide si una conversación con un Cliente ya tiene alguna gestión
/// CAE real que hacer (alta de Centro/Trabajador, documentación requerida, etc.) o si todavía es
/// solo contexto de negocio — el cliente copia al gestor desde el inicio de una negociación
/// comercial, antes de que exista ninguna gestión. Mismo criterio de "clasifica, nunca decide" que
/// <see cref="IDeteccionVisitaCorreoService"/>/<see cref="IDeteccionGestionCorreoService"/> — el
/// llamador (<c>RelevanciaCaeService</c>) decide qué hacer con el resultado.
/// </summary>
public interface IDeteccionRelevanciaCaeService
{
    /// <param name="mensajes">
    /// Los mensajes del hilo en orden cronológico, sin recortar. Quien implementa los pasa a texto plano, los enmascara y
    /// acota lo que sale: conserva el principio de cada mensaje y da prioridad a los más recientes. Sin texto que
    /// analizar, o si el análisis agota su plazo, no envía nada y devuelve un fallo.
    /// </param>
    Task<Result<DeteccionRelevanciaCaeDto>> DetectarAsync(
        IReadOnlyList<MensajeParaRelevanciaCae> mensajes, CancellationToken cancellationToken = default);
}

/// <summary>Un mensaje del hilo: la línea que dice quién escribió y cuándo, y su cuerpo tal como llegó.</summary>
public record MensajeParaRelevanciaCae(string Encabezado, string CuerpoHtml);

public record DeteccionRelevanciaCaeDto(bool EsAccionableCae, string? Resumen, int Confianza);
