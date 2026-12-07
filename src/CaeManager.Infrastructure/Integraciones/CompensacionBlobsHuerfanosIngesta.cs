using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Compensación best-effort compartida por <see cref="IngestaWebhookHostedService"/>
/// e <see cref="IngestaWebhookWhatsAppHostedService"/> (auditoría módulo 6).
/// En WhatsApp, el guardado previo a la respuesta automática puede confirmar adjuntos
/// antes del guardado final del evento. La compensación comprueba las referencias
/// confirmadas bajo la coordenada del Tenant propietario. Si no puede decidir el borrado,
/// conserva los archivos y avisa con el motivo y la cantidad, sin registrar las claves.
/// </summary>
internal static class CompensacionBlobsHuerfanosIngesta
{
    internal delegate Task<List<string>> ConsultarClavesConfirmadas(
        Guid tenantPropietarioId, IReadOnlyList<string> claves, CancellationToken cancellationToken);

    public static async Task CompensarWhatsAppAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, Exception falloGuardado,
        IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        if (archivosGuardados.Count == 0)
            return;

        // Un fallo de ingesta puede venir del guardado intermedio.
        if (evento.Estado != EstadoEventoWebhook.Completado)
        {
            AvisarConservacion(logger, evento.Id, "EventoNoCompletado", archivosGuardados.Count);
            return;
        }

        // La clase 23 de SQLSTATE identifica un rechazo por integridad.
        // Una desconexión o cancelación puede dejar un commit en curso.
        var guardadoRechazado = falloGuardado is DbUpdateConcurrencyException
            || (falloGuardado is DbUpdateException { InnerException: PostgresException postgres }
                && postgres.SqlState.StartsWith("23", StringComparison.Ordinal));
        if (!guardadoRechazado)
        {
            AvisarConservacion(logger, evento.Id, "ResultadoGuardadoIncierto", archivosGuardados.Count);
            return;
        }

        var tenantPropietarioId = evento.TenantId;
        if (tenantPropietarioId == Guid.Empty || AmbitoTenantExplicito.TenantIdActual != tenantPropietarioId)
        {
            AvisarConservacion(logger, evento.Id, "CoordenadaTenantPropietarioNoValida", archivosGuardados.Count);
            return;
        }

        try
        {
            // Una nueva unidad de trabajo lee filas confirmadas, fuera del guardado fallido.
            await using var ambitoVerificacion = ambitoFactory.CreateAsyncScope();
            var servicios = ambitoVerificacion.ServiceProvider;
            if (servicios.GetRequiredService<ITenantActual>().TenantId != tenantPropietarioId)
            {
                AvisarConservacion(logger, evento.Id, "TenantEfectivoDistintoDelPropietario", archivosGuardados.Count);
                return;
            }

            var consultar = servicios.GetRequiredService<ConsultarClavesConfirmadas>();
            var confirmadas = (await consultar(tenantPropietarioId, archivosGuardados, CancellationToken.None))
                .ToHashSet(StringComparer.Ordinal);
            // Cada subida devuelve una clave nueva. Si otra réplica reingiere el media
            // durante la compensación, sus adjuntos nunca apuntan a las claves de este intento.
            var huerfanas = archivosGuardados.Where(clave => !confirmadas.Contains(clave)).ToArray();
            await EliminarSiOrfanosAsync(evento.Id, huerfanas, servicios.GetRequiredService<IFileStorageService>(), logger);
        }
        catch (Exception)
        {
            AvisarConservacion(logger, evento.Id, "VerificacionAdjuntosFallida", archivosGuardados.Count);
        }
    }

    private static void AvisarConservacion(ILogger logger, Guid eventoId, string motivo, int cantidadClaves) =>
        logger.LogWarning(
            "La compensación de WhatsApp conservó {CantidadClavesConservadas} archivos del evento {EventoWebhookId} por {Motivo}.",
            cantidadClaves, eventoId, motivo);

    public static async Task EliminarSiOrfanosAsync(
        Guid eventoId, IReadOnlyList<string> archivosGuardados, IFileStorageService almacenamiento, ILogger logger)
    {
        foreach (var archivoUrl in archivosGuardados)
        {
            try
            {
                await almacenamiento.EliminarAsync(archivoUrl, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Sin la clave del fichero ni el mensaje de la excepción (suele repetirla): Id del evento y tipo.
                logger.LogWarning(
                    "No se pudo eliminar un blob huérfano tras un fallo de guardado en la ingesta del evento de webhook {EventoWebhookId} ({TipoExcepcion}).",
                    eventoId, ex.GetType().Name);
            }
        }
    }
}
