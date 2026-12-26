using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <summary>
/// Orquesta la detección de altas/bajas de personal a partir de un
/// Documento de Empresa recién subido — ver DeteccionTrabajadoresService
/// para la lógica real. Corre en la cola, después de guardar el Documento:
/// su fallo nunca impide que la subida se complete.
/// </summary>
public interface IDeteccionTrabajadoresService
{
    /// <summary>
    /// Devuelve <c>null</c> solo cuando el listado se leyó y se comparó,
    /// también si no encontró altas ni bajas. El procesador guarda las
    /// detecciones y sus avisos junto con el cierre del trabajo.
    /// Si la detección no correspondía, devuelve el motivo para descartar
    /// el trabajo (ver <see cref="TrabajoAnalisisDocumento.MarcarDescartado"/>).
    /// Un fallo real lanza. El motivo se guarda: es un texto fijo, sin datos
    /// personales.
    /// </summary>
    Task<string?> ProcesarDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default);
}
