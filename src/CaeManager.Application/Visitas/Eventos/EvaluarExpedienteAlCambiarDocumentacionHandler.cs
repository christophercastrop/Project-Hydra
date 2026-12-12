using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Visitas.Antelacion;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Eventos;

/// <summary>
/// Puente entre "ha cambiado documentación" y "el expediente de esta visita ya
/// está completo". Traga sus propios errores: el alta de un Documento no debe
/// fallar porque el sellado de una Visita no pudiera calcularse.
/// <para>
/// Excepción: si el alta o la renovación corren dentro de una transacción de quien las envía
/// (la subida del Tenant TEC a un requerimiento, que bloquea la asignación del Trabajador), un
/// error de base de esta evaluación deja esa transacción abortada aunque aquí se trague, y la
/// subida falla entera (<c>BloqueoAsignacionTrabajadorContratoEnBase</c> lo detecta antes del COMMIT
/// en vez de dejar que PostgreSQL lo convierta en un ROLLBACK silencioso). Un fallo que no llega a
/// la base, o el del propio guardado (va en su punto de guardado), sigue sin afectar al alta.
/// </para>
/// </summary>
public class EvaluarExpedienteAlCambiarDocumentacionHandler(
    IEvaluadorExpedienteVisitaService evaluador,
    ILogger<EvaluarExpedienteAlCambiarDocumentacionHandler> logger)
    : INotificationHandler<DocumentacionCambiadaEvent>
{
    public async Task Handle(DocumentacionCambiadaEvent notification, CancellationToken cancellationToken)
    {
        try
        {
            await evaluador.EvaluarPorDocumentoAsync(notification.DocumentoId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "No se pudieron evaluar los expedientes de visita afectados por el documento {DocumentoId}. {Diagnostico}",
                notification.DocumentoId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
