using System.Runtime.ExceptionServices;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SerializacionFechasDocumentoOriginal(
    CaeManagerDbContext dbContext, TransaccionDeComando transaccion, IInvalidadorAlcance invalidadorAlcance)
    : ISerializacionFechasDocumentoOriginal
{
    public async Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, Func<CancellationToken, Task<TResult?>> comprobarAntesDeLeer,
        Func<DocumentoInboundDto?, CancellationToken, Task<TResult>> operacion, CancellationToken cancellationToken,
        Action? confirmarOConservarEfectos = null)
        where TResult : Result
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El veredicto Inbound necesita su propia transacción.");

        // Una sola estrategia engloba toda la sesión. Si se pierde, ningún paso interior se puede reintentar en
        // otra conexión sin volver a tomar el cerrojo y reevaluar la lectura.
        var estrategia = dbContext.Database.CreateExecutionStrategy();
        var (resultado, fallo) = await estrategia.ExecuteAsync<(TResult?, ExceptionDispatchInfo?)>(async ct =>
        {
            var veredictoIntentado = false;
            try
            {
                var res = await CerrojoFechasDocumento.EjecutarEnSesionAsync(dbContext, documentoId, async token =>
                {
                    invalidadorAlcance.Invalidar();
                    if (await comprobarAntesDeLeer(token) is { } negativa)
                        return negativa;

                    var documentos = await new LectorDocumentosInboundEnBase(dbContext).DocumentosAutorizadosAsync(contratoAccesoId, token);
                    var original = documentos.FirstOrDefault(d => d.DocumentoId == documentoId);
                    return (TResult)await transaccion.EjecutarAsync(async dentro =>
                    {
                        await CerrojoFechasDocumento.ExigirEnTransaccionAsync(dbContext, documentoId, dentro);
                        veredictoIntentado = true;
                        return await operacion(original, dentro);
                    }, token, confirmarOConservarEfectos);
                }, ct);
                return (res, null);
            }
            catch (Exception error) when (veredictoIntentado)
            {
                // El COMMIT pudo aplicarse o fallar el cierre posterior. Se propaga fuera de la estrategia para que
                // tampoco se repita un veredicto confirmado cuya respuesta se perdió.
                return (null, ExceptionDispatchInfo.Capture(error));
            }
        }, cancellationToken);

        fallo?.Throw();
        return resultado!;
    }
}
