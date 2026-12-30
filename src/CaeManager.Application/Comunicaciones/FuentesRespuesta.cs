using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

internal static class FuentesRespuesta
{
    // El llamador ya comprobó el hilo. Vega solo recibe su asunto y el entrante, no datos de la macro.
    internal static async Task<bool> VigentesAsync(this IComunicacionesQueryContext datos, RespuestaSugerida respuesta,
        RellenoMacroRespuesta? relleno, CancellationToken ct)
    {
        if (!await datos.Mensajes.AnyAsync(m => m.Id == respuesta.MensajeOrigenId &&
            m.ConversacionId == respuesta.ConversacionId && m.Direccion == DireccionMensaje.Entrante && !m.EsAutomatico, ct))
            return false;
        if (respuesta.Origen == OrigenRespuestaSugerida.Vega)
            return respuesta.MacroId is null;
        if (relleno is null || respuesta.MacroId is not { } id || respuesta.HuellaFuentesMacro is null)
            return false;

        var hilo = await datos.Conversaciones.AsNoTracking().SingleOrDefaultAsync(c => c.Id == respuesta.ConversacionId, ct);
        if (hilo is null) return false;
        var actual = await relleno.PrepararAsync(hilo, id, ct);
        if (actual.EsFallido || actual.Valor.Huella != respuesta.HuellaFuentesMacro) return false;
        var texto = hilo.Canal == CanalConversacion.WhatsApp
            ? VariablesPlantillaRespuesta.HtmlATexto(actual.Valor.Texto) : actual.Valor.Texto;
        return string.Equals(texto, respuesta.Texto, StringComparison.Ordinal);
    }
}
