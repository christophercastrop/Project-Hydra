using CaeManager.Domain.Common;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Un componente del hilo ha recibido un rechazo que confirma, o puede confirmar, que la persona ya no alcanza la Conversación con la
/// que lanzó la operación. Con <paramref name="Concluyente"/> el rechazo es sobre la propia Conversación: la página la cierra sin leer
/// nada más, porque esa lectura podría fallar y dejarla a la vista. Sin él, la página la vuelve a leer y solo esa lectura la cierra.
/// De qué apertura procede lo sabe el callback, que la página entrega con la apertura con la que pintó el componente.
/// </summary>
public readonly record struct RechazoDeAcceso(Guid ConversacionId, bool Concluyente);

/// <summary>
/// Qué rechazos del servidor dicen, o pueden decir, que la persona ya no alcanza la Conversación abierta. El servidor responde lo
/// mismo a lo que no existe y a lo que no se ve, así que «no encontrado» sobre algo que cuelga de ella (un adjunto, una sugerencia)
/// o que se eligió para ella (un Cliente empresarial) no basta para cerrarla: hay que volver a leerla.
/// </summary>
internal static class PerdidaDeAcceso
{
    /// <summary>El rechazo es sobre la propia Conversación.</summary>
    public static bool EsDeLaConversacion(Error error) =>
        error.Codigo is "Conversacion.NoEncontrada" or "TiempoGestion.ConversacionNoEncontrada";

    /// <summary>
    /// El rechazo es compatible con haberla perdido: se comprueba leyéndola. «Sin permiso» de una alerta crítica y «sin acceso» de un
    /// contacto de la agenda también los da el rol, o el contacto, sin que la Conversación haya cambiado. El Centro que no se encuentra
    /// al registrar una Incidencia lo eligió la persona: puede haber salido él de su Asignación de Cartera, o los dos.
    /// </summary>
    public static bool HayQueComprobarla(Error error) =>
        EsDeLaConversacion(error)
        || error.Codigo is "AlertaCritica.SinPermiso" or "ContactoAgenda.SinAcceso" or "Incidencia.CentroNoEncontrado"
        || error.Codigo.EndsWith(".NoEncontrada", StringComparison.Ordinal)
        || error.Codigo.EndsWith(".NoEncontrado", StringComparison.Ordinal);

    /// <summary>
    /// Se lo dice a la página si procede. <paramref name="aviso"/> y <paramref name="conversacionId"/> son los de antes de lanzar la
    /// operación: el componente puede enseñar ya otra Conversación. Se llama antes de cualquier otra lectura, que podría fallar y
    /// dejar a la página sin enterarse. Devuelve si la página la ha cerrado por ser concluyente: no queda nada que volver a leer.
    /// </summary>
    public static async Task<bool> AvisarAsync(EventCallback<RechazoDeAcceso> aviso, Guid conversacionId, Error error)
    {
        if (!aviso.HasDelegate || !HayQueComprobarla(error)) return false;

        var concluyente = EsDeLaConversacion(error);
        await aviso.InvokeAsync(new RechazoDeAcceso(conversacionId, concluyente));
        return concluyente;
    }
}
