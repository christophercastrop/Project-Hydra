using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Comprueba la Asignación de Cartera antes del listado, antes de bloquear el Documento original y después de la espera.
/// La traza del listado se confirma en autocommit. La operación recibe el Documento listado y las fechas obtenidas
/// con el bloqueo de fila, que dura hasta que termina la transacción del veredicto. Si se aporta la referencia de la
/// apertura autorizada, el bloqueo comprueba si sigue siendo el binario que puede copiarse.
/// <c>esCertificadoAptitud</c> dice si el original listado era de un tipo marcado «solo conclusión de aptitud»: el binario
/// solo coincide si la marca sigue igual con la fila bloqueada. Sin él, el binario de un certificado nunca coincide, y así
/// queda fuera del veredicto previo, del lote y del modo sombra.
/// <c>confirmarOConservarEfectos</c> se invoca si se confirma el COMMIT o si un fallo impide confirmar el rollback.
/// Permite conservar los efectos externos que podría referenciar una evidencia confirmada.
/// </summary>
public interface ISerializacionFechasDocumentoOriginal
{
    /// <summary>Repite la autorización y el bloqueo para otro contrato del lote dentro de la misma transacción.</summary>
    Task<FechasDocumentoOriginalBloqueado?> BloquearAsync(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado, CancellationToken dentro);

    Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado,
        Func<CancellationToken, Task<TResult?>> comprobarCartera,
        Func<DocumentoInboundDto?, FechasDocumentoOriginalBloqueado?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken, Action? confirmarOConservarEfectos = null,
        bool esCertificadoAptitud = false) where TResult : Result;
}

public sealed record FechasDocumentoOriginalBloqueado(DateOnly FechaEmision, DateOnly? FechaVencimiento, bool ArchivoCoincide)
{
    public bool CoincidenCon(DocumentoInboundDto listado) =>
        FechaEmision == listado.FechaEmision && FechaVencimiento == listado.FechaVencimiento;
}
