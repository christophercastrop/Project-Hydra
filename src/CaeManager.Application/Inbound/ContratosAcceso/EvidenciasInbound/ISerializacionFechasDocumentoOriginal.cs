using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Relee el Documento original con traza de lectura y mantiene el cerrojo de fechas hasta confirmar el veredicto.</summary>
public interface ISerializacionFechasDocumentoOriginal
{
    Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, Func<DocumentoInboundDto?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken) where TResult : Result;
}
