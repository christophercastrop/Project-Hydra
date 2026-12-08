using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SerializacionFechasDocumentoOriginal(CaeManagerDbContext dbContext, ITransaccionDeComando transaccion)
    : ISerializacionFechasDocumentoOriginal
{
    public async Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, Func<DocumentoInboundDto?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken) where TResult : Result
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El veredicto Inbound necesita su propia transacción.");

        TResult? resultado = null;
        var veredictoIntentado = false;
        await transaccion.EjecutarAsync(async ct =>
        {
            // La transacción descarta el seguimiento tras un fallo. El veredicto puede haber mutado una entidad rastreada
            // o haber llegado al COMMIT antes de perder la respuesta, así que solo se reintenta hasta antes de escribir.
            if (veredictoIntentado)
                throw new InvalidOperationException("El guardado del veredicto Inbound ya se intentó.");

            await CerrojoFechasDocumento.TomarAsync(dbContext, documentoId, ct);

            // Misma identidad firmada del Tenant lector, en otra conexión. La función de lectura confirma su traza
            // aunque la comprobación devuelva conflicto o falle el guardado del veredicto.
            await using var contextoLectura = dbContext.CrearContextoIndependiente();
            var lector = new LectorDocumentosInboundEnBase(contextoLectura);
            var documentos = await lector.DocumentosAutorizadosAsync(contratoAccesoId, ct);
            veredictoIntentado = true;
            resultado = await operacion(documentos.FirstOrDefault(d => d.DocumentoId == documentoId), ct);
            return resultado;
        }, cancellationToken);
        return resultado!;
    }
}
