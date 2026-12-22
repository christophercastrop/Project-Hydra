using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Deja constancia en la conversación de un mensaje que el proveedor (Microsoft 365 o WhatsApp) ya ha aceptado. El envío no
/// se puede deshacer, así que registrarlo no depende de que la persona siga en la pantalla, y nada de lo que falle aquí sale
/// como error ni como excepción: invitaría a repetir el envío.
///
/// <para>
/// Si el guardado falla (otra persona guardó la conversación entre medias, o la base no responde), suelta lo local, relee la
/// conversación y, si el mensaje no consta, lo vuelve a añadir sobre lo guardado: lo que cambió la otra persona se conserva y
/// el token concurrente se sigue comparando. Agotados los intentos queda una traza para reconciliarlo a mano, sin datos personales.
/// </para>
///
/// <para>
/// No vuelve a pasar <see cref="PuertaEnvioConversacion"/>: el envío ya se autorizó. Tampoco amplía nada: lee con el filtro de
/// Tenant y la RLS del propio circuito y solo escribe en la misma conversación del mismo Tenant propietario.
/// </para>
/// </summary>
internal static class RegistroEnvioAceptado
{
    public const int MaximoIntentos = 3;

    /// <param name="mensajeExternoId">El identificador del proveedor que se guarda en el mensaje, si se guarda alguno.</param>
    /// <param name="anadirMensaje">
    /// Añade el mensaje, con la fecha de aceptación, a la conversación que recibe. Se ejecuta una vez por intento, sobre la
    /// conversación recién leída, así que no puede tener efectos fuera de ella.
    /// </param>
    public static async Task RegistrarAsync(
        IConversacionRepository repositorio, IComunicacionesQueryContext comunicaciones, IUnitOfWork unitOfWork,
        IDescarteCambiosPendientes descarteCambios, ILogger logger, string canal, Conversacion conversacion,
        string? mensajeExternoId, Func<Conversacion, DateTime, Task<Mensaje>> anadirMensaje)
    {
        var conversacionId = conversacion.Id;
        var tenantPropietarioId = conversacion.TenantId;
        var aceptadoEnUtc = DateTime.UtcNow;
        // Un guardado puede confirmarse y fallar después: cuenta el mensaje de cualquiera de los intentos.
        var idsLocales = new List<Guid>();
        Exception? fallo = null;

        // shortcut: los intentos van seguidos, sin espera; cubre choques y cortes breves. Si las trazas de reconciliación muestran cortes más largos, reintentar en segundo plano.
        // La vuelta de más solo comprueba si el último intento llegó a guardarse.
        for (var intento = 1; intento <= MaximoIntentos + 1; intento++)
        {
            try
            {
                var destino = conversacion;
                var absorbida = false;
                if (intento > 1)
                {
                    if (await comunicaciones.Mensajes.AsNoTracking().AnyAsync(
                            m => m.TenantId == tenantPropietarioId &&
                                 (idsLocales.Contains(m.Id) || (mensajeExternoId != null && m.MensajeExternoId == mensajeExternoId)),
                            CancellationToken.None))
                        return;
                    if (intento > MaximoIntentos)
                        break;

                    var releida = await repositorio.ObtenerPorIdAsync(conversacionId, CancellationToken.None);
                    // Sin conversación en este Tenant no hay dónde escribir, y repetir no lo cambia.
                    if (releida is null || releida.TenantId != tenantPropietarioId)
                        break;
                    destino = releida;
                    absorbida = (await repositorio.ObtenerAnclaGuardadaAsync(conversacionId, CancellationToken.None))?.Absorbida == true;
                }

                idsLocales.Add((await anadirMensaje(destino, aceptadoEnUtc)).Id);
                await unitOfWork.SaveChangesAsync(CancellationToken.None);

                if (absorbida)
                    logger.LogWarning(
                        "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, que se vinculó a otra mientras salía. Requiere revisión manual.",
                        canal, conversacionId);
                return;
            }
#pragma warning disable CA1031 // El mensaje ya salió: ningún fallo de su registro puede llegar a quien lo envió.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                fallo = ex;
                Soltar(descarteCambios);
            }
        }

        logger.LogError(
            "El mensaje se envió por {Canal} pero no se pudo registrar localmente en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
            canal, conversacionId, fallo is null ? null : DiagnosticoExcepcion.Describir(fallo));
    }

    private static void Soltar(IDescarteCambiosPendientes descarteCambios)
    {
        try
        {
            descarteCambios.DescartarCambiosPendientes();
        }
        catch (ObjectDisposedException)
        {
            // El circuito se cerró y con él su contexto: ya no queda nada pendiente que pueda guardarse.
        }
    }
}