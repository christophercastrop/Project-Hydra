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

        // Misma identidad firmada del Tenant lector, en otra conexión. La función de lectura confirma su traza aunque la
        // comprobación devuelva conflicto o falle el guardado del veredicto. La conexión se abre antes de empezar la
        // transacción y de tomar el cerrojo: así el cerrojo nunca se retiene esperando una plaza del pool. Cuesta dos
        // conexiones por veredicto mientras dura.
        await using var contextoLectura = dbContext.CrearContextoIndependiente();
        await contextoLectura.Database.OpenConnectionAsync(cancellationToken);
        var lector = new LectorDocumentosInboundEnBase(contextoLectura);

        TResult? resultado = null;
        Exception? primerFallo = null;
        var veredictoIntentado = false;
        try
        {
            await transaccion.EjecutarAsync(async ct =>
            {
                // La transacción descarta el seguimiento tras un fallo. El veredicto puede haber mutado una entidad
                // rastreada o haber llegado al COMMIT antes de perder la respuesta, así que solo se reintenta hasta antes de
                // escribir; si no, se propaga el fallo del primer intento, que es el que lo explica.
                // Sin primer fallo registrado, lo que falló fue la confirmación (o el recálculo previo), fuera de esta lambda.
                if (veredictoIntentado)
                    throw new InvalidOperationException(
                        primerFallo is null
                            ? "El guardado del veredicto Inbound ya se intentó y falló al confirmarse."
                            : "El guardado del veredicto Inbound ya se intentó.",
                        primerFallo);

                try
                {
                    await CerrojoFechasDocumento.TomarAsync(dbContext, documentoId, ct);
                    var documentos = await lector.DocumentosAutorizadosAsync(contratoAccesoId, ct);
                    veredictoIntentado = true;
                    resultado = await operacion(documentos.FirstOrDefault(d => d.DocumentoId == documentoId), ct);
                    return resultado;
                }
                catch (Exception fallo) when (veredictoIntentado && primerFallo is null)
                {
                    primerFallo = fallo;
                    throw;
                }
            }, cancellationToken);
        }
        finally
        {
            await contextoLectura.Database.CloseConnectionAsync();
        }

        return resultado!;
    }
}
