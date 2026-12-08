using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Bajo el cerrojo de fechas, comprueba la autoridad antes de releer el Documento original. Un resultado de
/// <c>comprobarAntesDeLeer</c> interrumpe la operación sin dar lectura. La traza se confirma antes de abrir la
/// transacción del veredicto y el cerrojo se mantiene hasta que esta termina.
/// <c>confirmarOConservarEfectos</c> se invoca si el COMMIT se confirma o si pudo aplicarse y no se pudo confirmar
/// el rollback. Permite conservar los efectos externos que podría referenciar una evidencia confirmada.
/// </summary>
public interface ISerializacionFechasDocumentoOriginal
{
    Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, Func<CancellationToken, Task<TResult?>> comprobarAntesDeLeer,
        Func<DocumentoInboundDto?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken, Action? confirmarOConservarEfectos = null) where TResult : Result;
}
