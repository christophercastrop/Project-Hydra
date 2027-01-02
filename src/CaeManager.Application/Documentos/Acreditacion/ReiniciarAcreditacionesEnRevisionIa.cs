using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Documentos.Acreditacion;

internal sealed class ReiniciarAcreditacionesEnRevisionIa(IAcreditacionDocumentoPlataformaRepository repositorio)
    : INotificationHandler<VigenciaCambiadaEnRevisionIa>
{
    public async Task Handle(VigenciaCambiadaEnRevisionIa notification, CancellationToken cancellationToken)
    {
        var acreditaciones = await repositorio.ObtenerPorDocumentoIdActualizadasAsync(notification.DocumentoId, cancellationToken);
        foreach (var acreditacion in acreditaciones)
            acreditacion.ReiniciarPorRenovacionDocumento();
    }
}
