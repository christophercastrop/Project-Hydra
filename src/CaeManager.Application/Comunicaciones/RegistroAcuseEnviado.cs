using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Registra en su conversación el acuse automático que el buzón ya ha enviado, con <see cref="RegistroEnvioAceptado"/>: ante
/// un choque relee la conversación y repite el registro, nunca el envío. No lanza y deja su propia traza si no lo consigue.
/// Puede soltar todo el contexto: lo que quien llama tuviera cargado deja de estar rastreado.
/// </summary>
public class RegistroAcuseEnviado(
    IConversacionRepository conversaciones, IComunicacionesQueryContext comunicaciones, IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios, IActorAuditoria actorAuditoria, ITenantActual tenantActual,
    ITransaccionDeComando transaccion, ILogger<RegistroAcuseEnviado> logger)
{
    /// <param name="autorizadoPor">La identidad que había antes de enviar: el registro exige que siga siendo la misma.</param>
    public Task RegistrarAsync(Conversacion conversacion, string buzonRemitente, string cuerpoHtml, ActorAuditoria autorizadoPor)
    {
        var aceptado = new EnvioAceptado(
            "Graph", DateTime.UtcNow, autorizadoPor, conversacion.TenantId, conversacion.Canal, MensajeExternoId: null);
        return new RegistroEnvioAceptado(
                conversaciones, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, logger)
            .RegistrarAsync(conversacion, aceptado, (destino, intento) =>
            {
                // Automático: no cuenta como respuesta de una persona ni para el plazo ni para la respuesta sugerida.
                destino.AgregarMensaje(
                    DireccionMensaje.Saliente, aceptado.Canal, buzonRemitente, cuerpoHtml, intento.AceptadoEnUtc,
                    esAutomatico: true, mensajeId: intento.MensajeId);
                return Task.CompletedTask;
            }, transaccion);
    }

    /// <summary>Suelta lo que dejó a medias un acuse que falló, sin lanzar nunca.</summary>
    /// <returns>Con false el contexto no se puede seguir usando: ver <see cref="DescarteTrasEnviar.DescartarTrasEnviar"/>.</returns>
    public bool SoltarPendiente() => descarteCambios.DescartarTrasEnviar(logger);
}
