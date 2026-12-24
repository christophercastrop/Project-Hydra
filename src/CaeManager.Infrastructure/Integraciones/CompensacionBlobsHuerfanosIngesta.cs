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
/// Solo borra un archivo si consta que ningún adjunto confirmado lo referencia: el guardado
/// se rechazó con certeza, o ni se intentó, y la consulta de referencias confirmadas bajo la
/// coordenada del Tenant propietario no lo encuentra. Si no puede decidir el borrado, conserva
/// los archivos y avisa con el motivo y la cantidad, sin registrar las claves.
/// </summary>
internal static class CompensacionBlobsHuerfanosIngesta
{
    internal delegate Task<List<string>> ConsultarClavesConfirmadas(
        Guid tenantPropietarioId, IReadOnlyList<string> claves, CancellationToken cancellationToken);

    /// <summary>
    /// Falló el guardado final de la ingesta de un evento de webhook de WhatsApp. Un guardado previo al final pudo confirmar adjuntos y
    /// también pudo ser el que falló: si la ingesta no se completó, no se borra nada.
    /// </summary>
    public static async Task CompensarWhatsAppAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, Exception falloGuardado,
        IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        if (archivosGuardados.Count == 0)
            return;

        if (evento.Estado != EstadoEventoWebhook.Completado)
        {
            AvisarConservacion(logger, evento.Id, "EventoNoCompletado", archivosGuardados.Count);
            return;
        }

        await CompensarGuardadoFallidoAsync(evento, archivosGuardados, falloGuardado, ambitoFactory, logger);
    }

    /// <summary>
    /// Falló el único guardado de la ingesta de un correo, que no tiene ninguno intermedio, o uno de la de WhatsApp.
    /// </summary>
    public static async Task CompensarGuardadoFallidoAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, Exception falloGuardado,
        IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        if (archivosGuardados.Count == 0)
            return;

        if (!EsRechazoCierto(falloGuardado))
        {
            AvisarConservacion(logger, evento.Id, "ResultadoGuardadoIncierto", archivosGuardados.Count);
            return;
        }

        await EliminarNoReferenciadosAsync(evento, archivosGuardados, ambitoFactory, logger);
    }

    /// <summary>
    /// La clase 23 de SQLSTATE identifica un rechazo por integridad. Una desconexión o cancelación puede dejar un commit en curso.
    /// </summary>
    private static bool EsRechazoCierto(Exception falloGuardado) => falloGuardado is DbUpdateConcurrencyException
        || (falloGuardado is DbUpdateException { InnerException: PostgresException postgres }
            && postgres.SqlState.StartsWith("23", StringComparison.Ordinal));

    /// <summary>
    /// La ingesta de un correo se cortó (apagado o excepción) antes de su único guardado: consta que no se guardó nada, sea
    /// cual sea el estado que la ingesta le hubiera puesto al evento en memoria.
    /// </summary>
    public static async Task CompensarCorreoCortadoAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        if (archivosGuardados.Count == 0)
            return;

        await EliminarNoReferenciadosAsync(evento, archivosGuardados, ambitoFactory, logger);
    }

    /// <summary>
    /// La ingesta de un mensaje de WhatsApp se cortó (apagado o excepción) sin llegar a su guardado final. Un guardado
    /// previo pudo confirmar adjuntos, o fallar con resultado incierto: no se borra nada.
    /// </summary>
    public static void ConservarWhatsAppCortado(EventoWebhook evento, IReadOnlyList<string> archivosGuardados, ILogger logger)
    {
        if (archivosGuardados.Count > 0)
            AvisarConservacion(logger, evento.Id, "IngestaCortada", archivosGuardados.Count);
    }

    /// <summary>
    /// La ingesta de WhatsApp descartó lo que no había guardado: falló algún mensaje, o chocó un guardado previo y se repite. Se
    /// borra lo que ningún mensaje guardado use, salvo que alguno de <paramref name="fallosDeGuardadosPrevios"/> deje la duda de
    /// si se confirmó.
    /// </summary>
    public static async Task CompensarWhatsAppDescartadoAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, IReadOnlyList<Exception> fallosDeGuardadosPrevios,
        IServiceScopeFactory ambitoFactory, ILogger logger)
    {
        var incierto = fallosDeGuardadosPrevios.FirstOrDefault(f => !EsRechazoCierto(f));
        if (incierto is not null)
            await CompensarGuardadoFallidoAsync(evento, archivosGuardados, incierto, ambitoFactory, logger);
        else if (archivosGuardados.Count > 0)
            await EliminarNoReferenciadosAsync(evento, archivosGuardados, ambitoFactory, logger);
    }

    private static async Task EliminarNoReferenciadosAsync(
        EventoWebhook evento, IReadOnlyList<string> archivosGuardados, IServiceScopeFactory ambitoFactory, ILogger logger)
    {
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
            "La compensación de la ingesta conservó {CantidadClavesConservadas} archivos del evento {EventoWebhookId} por {Motivo}.",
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
