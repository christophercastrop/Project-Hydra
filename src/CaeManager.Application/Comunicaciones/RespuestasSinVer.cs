using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Evita la segunda respuesta a un hilo que otra persona ya contestó: quien envía dice cuántos mensajes salientes tenía a la
/// vista y, si ya hay más, no sale nada. Tras releer el hilo, el mismo texto se puede enviar: decide quien responde.
///
/// <para>
/// Límite: compara con lo guardado, así que dos envíos que coincidan en los segundos que tarda el proveedor pasan los dos.
/// </para>
/// </summary>
public static class RespuestasSinVer
{
    public const string Codigo = "Conversacion.RespuestaSinVer";

    /// <param name="salientesVistos"><c>null</c> cuando quien envía no responde desde el hilo abierto (un recordatorio): no se comprueba.</param>
    public static Result Comprobar(Conversacion conversacion, int? salientesVistos) =>
        salientesVistos is { } vistos && conversacion.Mensajes.Count(m => m.Direccion == DireccionMensaje.Saliente) > vistos
            ? Result.Fallo(Error.Crear(Codigo,
                "No se ha enviado: ya ha salido otra respuesta en esta conversación. Léela y, si la tuya sigue haciendo falta, vuelve a enviarla."))
            : Result.Exito();
}