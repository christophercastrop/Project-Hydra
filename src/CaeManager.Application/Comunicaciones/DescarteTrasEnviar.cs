using CaeManager.Application.Common;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>El descarte de lo que quedó sin guardar cuando el mensaje ya ha salido.</summary>
internal static class DescarteTrasEnviar
{
    /// <summary>
    /// Suelta lo pendiente sin lanzar nunca. El envío no se puede deshacer, y una excepción aquí llegaría a quien envió como un
    /// error que invita a repetirlo, o taparía el fallo original: quien la llame deja antes su propia traza.
    /// </summary>
    /// <returns>True si el contexto quedó limpio: lo que se lea después sale de la base. Con false no se puede seguir usando.</returns>
    public static bool DescartarTrasEnviar(this IDescarteCambiosPendientes descarteCambios, ILogger logger)
    {
        try
        {
            descarteCambios.DescartarCambiosPendientes();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // El circuito se cerró y con él su contexto: ya no queda nada pendiente que pueda guardarse.
            return false;
        }
#pragma warning disable CA1031 // El mensaje ya salió: ningún fallo de su registro puede llegar a quien lo envió.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(
                "No se pudieron soltar los cambios del registro de un mensaje ya enviado: el circuito podría guardarlos después. Requiere reconciliación manual. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }
}
