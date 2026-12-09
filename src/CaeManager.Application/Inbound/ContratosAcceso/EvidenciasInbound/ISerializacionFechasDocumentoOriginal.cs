using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Comprueba la Asignación de Cartera antes del listado, antes de bloquear el Documento original y después de la espera.
/// La traza del listado se confirma en autocommit. La operación recibe el Documento listado y las fechas obtenidas
/// con el bloqueo de fila, que dura hasta que termina la transacción del veredicto.
/// <c>confirmarOConservarEfectos</c> se invoca si se confirma el COMMIT o si un fallo impide confirmar el rollback.
/// Permite conservar los efectos externos que podría referenciar una evidencia confirmada.
/// </summary>
public interface ISerializacionFechasDocumentoOriginal
{
    Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, Func<CancellationToken, Task<TResult?>> comprobarCartera,
        Func<DocumentoInboundDto?, FechasDocumentoOriginalBloqueado?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken, Action? confirmarOConservarEfectos = null) where TResult : Result;
}

public sealed record FechasDocumentoOriginalBloqueado(DateOnly FechaEmision, DateOnly? FechaVencimiento, Guid Version)
{
    public bool CoincidenCon(DocumentoInboundDto listado) =>
        FechaEmision == listado.FechaEmision && FechaVencimiento == listado.FechaVencimiento;
}
