using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Documentos;

// Notificación interna previa al guardado. Los suscriptores preparan cambios en la misma unidad de trabajo.
internal sealed record VigenciaCambiadaEnRevisionIa(Guid DocumentoId) : INotification;

internal static class VigenciaRevisionIa
{
    // La confirmación individual, en bloque y la corrección manual siguen la misma regla
    // que RenovarDocumento. Las acreditaciones y la revisión se guardan juntas.
    internal static async Task AplicarAsync(Documento documento, DateOnly emision, VigenciaDocumento vigencia,
        IPublisher publisher, CancellationToken cancellationToken)
    {
        var cambianLosDatos = documento.FechaEmision != emision || documento.Vigencia != vigencia;
        documento.CorregirVigencia(emision, vigencia);
        if (cambianLosDatos)
            await publisher.Publish(new VigenciaCambiadaEnRevisionIa(documento.Id), cancellationToken);
    }
}
