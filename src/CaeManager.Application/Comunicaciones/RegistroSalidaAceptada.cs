using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>Indicio de salida de una prioridad o reclamación, independiente del registro posterior de la operación.</summary>
public sealed class RegistroSalidaAceptada(
    IRegistroAccesoDatoSensibleRepository auditoria, IActorAuditoria actorAuditoria, ITenantActual tenantActual)
{
    internal Task<ActorAuditoria> ActorAntesDeEnviarAsync() => actorAuditoria.ObtenerAsync();

    internal static async Task<bool> SigueLaIdentidadAsync(
        IActorAuditoria identidad, ITenantActual tenant, ActorAuditoria autorizadoPor, Guid tenantPropietarioId)
    {
        var actual = await identidad.ObtenerAsync();
        return tenant.TenantId == tenantPropietarioId
            && (actual with { EncargoAdministracionId = null }) == (autorizadoPor with { EncargoAdministracionId = null });
    }

    private static RegistroAuditoria Preparar(
        ActorAuditoria actor, Guid? centroId, Guid? envioReclamacionId, DateTime salidaUtc, bool confirmada)
    {
        var origen = centroId.HasValue ? OrigenSalidaComunicacion.PrioridadValidacion : OrigenSalidaComunicacion.Reclamacion;
        var datos = JsonSerializer.Serialize(new { criterios = new { origen = origen.ToString(), centroId, envioReclamacionId } });
        return RegistroAuditoria.SalidaMensaje(salidaUtc, confirmada, datos,
            actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId, (TipoActorAuditoria)actor.ResolverTipoActor(),
            actor.ActorRealUsuarioId, (TipoViaAccesoAuditoria)actor.Via, actor.ViaAccesoId);
    }

    internal async Task RegistrarAsync(
        ActorAuditoria autorizadoPor, Guid tenantPropietarioId, Guid? centroId, Guid? envioReclamacionId,
        DateTime salidaUtc, bool confirmada, ILogger logger)
    {
        if (centroId is null && envioReclamacionId is null)
            return;

        try
        {
            using var plazo = new CancellationTokenSource(RegistroEnvioAceptado.Tope);
            var salida = Preparar(autorizadoPor, centroId, envioReclamacionId, salidaUtc, confirmada);
            if (await SigueLaIdentidadAsync(actorAuditoria, tenantActual, autorizadoPor, tenantPropietarioId))
                await auditoria.GuardarAsync(salida, plazo.Token);
            else
                logger.LogWarning("Cambió la identidad durante el envío. Falta registrar la salida.");
        }
        catch (Exception ex)
        {
            // El proveedor pudo aceptar el correo. Conservar su resultado aunque falle la auditoría.
            logger.LogWarning("No se pudo registrar la salida del correo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
    }
}
