using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Evita la segunda respuesta a un hilo que otra persona ya contestó: quien envía dice qué mensajes tenía a la vista y no sale
/// nada si ha salido una respuesta que no está entre ellos, o si alguno ya no está en el hilo (otra persona lo vinculó con otra
/// conversación y la respuesta puede estar allí). Tras releer el hilo, el mismo texto se puede enviar: decide quien responde.
///
/// <para>
/// Van los identificadores y no un recuento: un hilo vaciado al vincularlo tiene menos respuestas, no más.
/// </para>
///
/// <para>
/// Límite: compara con lo guardado, así que dos envíos que coincidan en los segundos que tarda el proveedor pasan los dos.
/// </para>
/// </summary>
public static class RespuestasSinVer
{
    public const string Codigo = "Conversacion.RespuestaSinVer";

    /// <summary>
    /// Lee los mensajes guardados, no los del agregado: el contexto de datos vive lo que el circuito y una conversación que quien
    /// envía ya tenía cargada conserva los mensajes que otra persona se llevó a otra.
    /// </summary>
    /// <param name="mensajesVistos"><c>null</c> cuando quien envía no tiene el hilo abierto: no se comprueba.</param>
    public static async Task<Result> ComprobarAsync(
        IConversacionRepository conversaciones, Guid conversacionId, IReadOnlyCollection<Guid>? mensajesVistos, CancellationToken cancellationToken)
    {
        if (mensajesVistos is null) return Result.Exito();

        var guardados = await conversaciones.ObtenerMensajesGuardadosAsync(conversacionId, cancellationToken);
        var vistos = mensajesVistos.ToHashSet();
        if (guardados.Any(m => Cuenta(m.Direccion, m.EsAutomatico) && !vistos.Contains(m.Id)))
            return Result.Fallo(Error.Crear(Codigo,
                "No se ha enviado: ya ha salido otra respuesta en esta conversación. Léela y, si la tuya sigue haciendo falta, vuelve a enviarla."));

        return vistos.IsSubsetOf(guardados.Select(m => m.Id))
            ? Result.Exito()
            : Result.Fallo(Error.Crear(Codigo,
                "No se ha enviado: los mensajes que tenías a la vista ya no están en esta conversación, porque se ha vinculado con otra. "
                + "Comprueba si ya se ha respondido allí antes de volver a enviar."));
    }

    /// <summary>Un acuse automático no es la respuesta de nadie. La presencia de uno sin ver no impide enviar.</summary>
    public static bool Cuenta(DireccionMensaje direccion, bool esAutomatico) => direccion == DireccionMensaje.Saliente && !esAutomatico;
}