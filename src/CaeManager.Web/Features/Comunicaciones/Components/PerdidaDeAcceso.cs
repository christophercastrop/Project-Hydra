using CaeManager.Domain.Common;

namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Qué rechazos del servidor dicen, o pueden decir, que la persona ya no alcanza la Conversación abierta. El servidor responde lo
/// mismo a lo que no existe y a lo que no se ve, así que «no encontrado» sobre algo que cuelga de ella (un adjunto, una sugerencia)
/// o que se eligió para ella (un Cliente empresarial) no basta para cerrarla: hay que volver a leerla.
/// </summary>
internal static class PerdidaDeAcceso
{
    private const string ConversacionNoEncontrada = "Conversacion.NoEncontrada";

    /// <summary>El rechazo es sobre la propia Conversación.</summary>
    public static bool EsDeLaConversacion(Error error) => error.Codigo == ConversacionNoEncontrada;

    /// <summary>El rechazo es compatible con haberla perdido: se comprueba leyéndola.</summary>
    public static bool HayQueComprobarla(Error error) =>
        error.Codigo.EndsWith(".NoEncontrada", StringComparison.Ordinal)
        || error.Codigo.EndsWith(".NoEncontrado", StringComparison.Ordinal);
}
