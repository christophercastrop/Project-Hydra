using System.Runtime.ExceptionServices;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SerializacionFechasDocumentoOriginal(
    CaeManagerDbContext dbContext, TransaccionDeComando transaccion, IInvalidadorAlcance invalidadorAlcance,
    ILectorDocumentosInbound lector)
    : ISerializacionFechasDocumentoOriginal
{
    public Task<bool> CoincideIdentidadBajoBloqueoAsync(Guid tenantOrigen, Guid contratoId, Guid documentoId,
        Guid trabajadorId, NumeroIdentidadVisto vista, CancellationToken dentro)
    {
        if (lector is not ICotejoIdentidadDocumentoInbound cotejo)
            throw new InvalidOperationException("El lector Inbound no admite el cotejo bajo bloqueo.");

        return cotejo.CoincideIdentidadBajoBloqueoAsync(dbContext, tenantOrigen, contratoId, documentoId, trabajadorId, vista, dentro);
    }

    public async Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado,
        Func<CancellationToken, Task<TResult?>> comprobarCartera,
        Func<DocumentoInboundDto?, FechasDocumentoOriginalBloqueado?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken,
        Action? confirmarOConservarEfectos = null, bool esCertificadoAptitud = false)
        where TResult : Result
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El veredicto Inbound necesita su propia transacción.");

        // La estrategia vuelve a listar antes de reintentar un bloqueo fallido.
        var estrategia = dbContext.Database.CreateExecutionStrategy();
        var (resultado, fallo) = await estrategia.ExecuteAsync<(TResult?, ExceptionDispatchInfo?)>(async ct =>
        {
            var veredictoIntentado = false;
            try
            {
                invalidadorAlcance.Invalidar();
                if (await comprobarCartera(ct) is { } negativa)
                    return (negativa, null);

                var documentos = await lector.DocumentosAutorizadosAsync(contratoAccesoId, ct);
                var original = documentos.FirstOrDefault(d => d.DocumentoId == documentoId);
                var res = (TResult)await transaccion.EjecutarAsync(async dentro =>
                {
                    if (await comprobarCartera(dentro) is { } sinCartera)
                        return sinCartera;

                    FechasDocumentoOriginalBloqueado? fechas = null;
                    if (original is not null)
                    {
                        fechas = await BloquearAsync(contratoAccesoId, documentoId, referenciaArchivoAutorizado, esCertificadoAptitud, dentro);

                        invalidadorAlcance.Invalidar();
                        if (await comprobarCartera(dentro) is { } revocada)
                            return revocada;
                    }

                    veredictoIntentado = true;
                    return await operacion(original, fechas, dentro);
                }, ct, confirmarOConservarEfectos);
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

    public Task<FechasDocumentoOriginalBloqueado?> BloquearAsync(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado, CancellationToken dentro) =>
        BloquearAsync(contratoAccesoId, documentoId, referenciaArchivoAutorizado, esCertificadoAptitud: false, dentro);

    private async Task<FechasDocumentoOriginalBloqueado?> BloquearAsync(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado, bool esCertificadoAptitud, CancellationToken dentro)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo del Documento original exige una transacción.");

        var referencia = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)referenciaArchivoAutorizado ?? DBNull.Value };
        if (esCertificadoAptitud)
        {
            var certificados = await dbContext.Database.SqlQuery<FechasDocumentoOriginalBloqueado>($"SELECT * FROM public.app_inbound_bloquear_certificado_aptitud({contratoAccesoId}, {documentoId}, {referencia})").ToListAsync(dentro);
            return certificados.SingleOrDefault();
        }

        var filas = await dbContext.Database.SqlQuery<FechasDocumentoOriginalBloqueado>($"SELECT * FROM public.app_inbound_bloquear_fechas_documento({contratoAccesoId}, {documentoId}, {referencia})").ToListAsync(dentro);
        return filas.SingleOrDefault();
    }
}
