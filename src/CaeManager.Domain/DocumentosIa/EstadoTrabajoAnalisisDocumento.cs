namespace CaeManager.Domain.DocumentosIa;

/// <summary>Estado de un <see cref="TrabajoAnalisisDocumento"/> en la cola durable.</summary>
public enum EstadoTrabajoAnalisisDocumento
{
    Pendiente,
    Procesando,
    Completado,
    Fallido,

    /// <summary>
    /// El análisis no se hizo porque no correspondía (p. ej. el Tenant
    /// propietario no tiene habilitado el tratamiento con IA) o llegó tarde:
    /// entre el encolado y la escritura, alguien decidió el Documento a mano o
    /// el Documento dejó de ser el que se encoló (ver
    /// <see cref="TrabajoAnalisisDocumento.MarcarDescartado"/>). El intento que
    /// lo descarta no escribió nada sobre el Documento, y no es un fallo: no se
    /// reintenta.
    /// </summary>
    Descartado
}
