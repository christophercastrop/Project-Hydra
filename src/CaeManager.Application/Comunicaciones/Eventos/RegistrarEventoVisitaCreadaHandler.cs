using CaeManager.Application.Common;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Eventos;

/// <summary>
/// Traduce un hecho de Visitas en una entrada del Unified Timeline de la
/// Conversacion que lo originó (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.3/§ 16.7).
/// Falla sola, sin deshacer la Visita ya creada — mismo criterio de "mejor
/// esfuerzo tras el commit principal" que ya usa CrearVisitaCommandHandler
/// para el paquete documental automático. El evento que no se pudo guardar no
/// queda pendiente: otro guardado del circuito lo escribiría sin volver a
/// comprobar la Conversación.
/// </summary>
public class RegistrarEventoVisitaCreadaHandler(
    IEventoConversacionRepository repositorio, IUnitOfWork unitOfWork, ILogger<RegistrarEventoVisitaCreadaHandler> logger,
    IDescarteCambiosPendientes descarteCambios)
    : INotificationHandler<VisitaCreadaEvent>
{
    public async Task Handle(VisitaCreadaEvent notification, CancellationToken cancellationToken)
    {
        try
        {
            var evento = new EventoConversacion(
                notification.ConversacionId, TipoEventoConversacion.VisitaCreada, notification.VisitaId, DateTime.UtcNow);
            repositorio.Agregar(evento);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "No se pudo registrar el evento de Visita creada en la conversación {ConversacionId}. {Diagnostico}",
                notification.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            // Vacía el contexto entero, no solo el evento. El alta guardó lo que había pendiente antes de publicarlo; lo que
            // algo posterior a ese guardado hubiera dejado sin guardar también se descarta.
            descarteCambios.DescartarCambiosPendientes();
        }
    }
}
