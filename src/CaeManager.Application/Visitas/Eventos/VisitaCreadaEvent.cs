using MediatR;

namespace CaeManager.Application.Visitas.Eventos;

/// <summary>
/// Publicado por <c>CrearVisitaCommandHandler</c> DESPUÉS de confirmar la
/// transacción (mismo patrón que <c>MensajeWhatsAppRecibidoEvent</c> —
/// Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 6.5: "el orquestador publica, no
/// invoca") — solo cuando la Visita se creó desde una <c>SugerenciaVisitaCorreo</c>
/// y su Conversacion, según lo guardado al publicar, sigue siendo la que se
/// autorizó: si se reasignó o se vinculó a otra, no se publica. Una Visita creada
/// directamente desde <c>/visitas</c> (sin sugerencia) no tiene hilo al que
/// avisar y no publica nada. Sin TenantId explícito: a diferencia de
/// <c>MensajeWhatsAppRecibidoEvent</c> (publicado desde un hosted service que
/// cambia de tenant en cada iteración), esto se publica en el mismo ámbito
/// scoped que ya resolvió el tenant de la petición — el sellado de
/// <c>EventoConversacion</c> lo hace el interceptor de tenant, no este evento.
/// </summary>
/// <param name="ConversacionId">La Conversación que se autorizó.</param>
/// <param name="VisitaId">La Visita, ya guardada.</param>
/// <param name="VersionConversacion">
/// La versión guardada de la Conversación, leída antes de comprobar que sigue siendo la autorizada. Quien escriba en ella por
/// este evento tiene que compararla al guardar: con otra, lo comprobado ya no vale.
/// </param>
public sealed record VisitaCreadaEvent(Guid ConversacionId, Guid VisitaId, Guid VersionConversacion) : INotification;
