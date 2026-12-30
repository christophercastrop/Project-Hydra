using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Documentos.PaqueteDocumental;

/// <summary>Una aceptación y todas las aperturas del ZIP se guardan en la misma transacción.</summary>
public static class RegistroSalidaPaquete
{
    public static async Task<bool> RegistrarAsync(
        ITransaccionDeComando transaccion, IRegistroAccesoDocumentoSensibleService registroAcceso,
        IEnumerable<Guid> documentos, RevisionFirmas? revision, Func<RevisionFirmas, Task<bool>>? confirmarFirmasAsync,
        CancellationToken cancellationToken)
    {
        ILoteAccesosSensibles? lote = null;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            // Cada intento vuelve a validar la aceptación y escribe sus propias trazas.
            // La primera SalidaConfirmada permite reconocer un COMMIT con respuesta perdida.
            if (revision is not null && confirmarFirmasAsync is not null && !await confirmarFirmasAsync(revision))
                return Result.Fallo(Error.Crear("Paquete.RevisarFirmas", "Falta confirmar las firmas del paquete."));

            lote = registroAcceso.IniciarLote();
            foreach (var id in documentos)
                await lote.RegistrarSiSensibleAsync(id, TipoAccesoDocumentoSensible.Apertura, ct);
            return Result.Exito();
        }, cancellationToken);

        if (resultado.EsFallido || lote is null) return false;
        // El contador de extracción masiva solo recibe las señales del intento confirmado.
        await lote.EmitirSenalesAsync(CancellationToken.None);
        return true;
    }
}
