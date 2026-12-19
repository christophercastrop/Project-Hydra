namespace CaeManager.Application.Comunicaciones.Presencia;

/// <summary>Otra persona con la misma conversación abierta; <paramref name="Escribiendo"/> si tiene una respuesta a medias.</summary>
public sealed record PersonaEnConversacion(Guid UsuarioId, bool Escribiendo);

/// <summary>
/// Quién tiene abierta cada conversación ahora mismo, en memoria y sin guardar nada. Es un aviso, no un bloqueo: lo que evita
/// que salgan dos respuestas es <see cref="RespuestasSinVer"/>, al enviar.
///
/// <para>
/// No autoriza nada: quien llama ya ha abierto la conversación con su visibilidad, y solo se cruzan las entradas del mismo
/// Tenant y la misma conversación. Solo viajan identificadores; el nombre lo resuelve quien mira, con su propio directorio.
/// </para>
/// <para>
/// Costura multi-réplica: como <see cref="Eventos.INotificadorMensajesTiempoReal"/>, la implementación en proceso solo ve a
/// quien está en la misma réplica.
/// </para>
/// </summary>
public interface IPresenciaEnConversaciones
{
    /// <param name="alCambiar">Se llama, en el hilo de quien provoca el cambio, cuando otra entrada de la conversación aparece, se va o cambia.</param>
    IEntradaEnConversacion Entrar(Guid tenantId, Guid conversacionId, Guid usuarioId, Action alCambiar);
}

/// <summary>La presencia de una pantalla en una conversación. Soltarla (<see cref="IDisposable.Dispose"/>) es irse.</summary>
public interface IEntradaEnConversacion : IDisposable
{
    /// <summary>Las demás personas, una vez cada una aunque tengan varias pestañas; nunca quien mira.</summary>
    IReadOnlyList<PersonaEnConversacion> Otras();

    void Escribiendo(bool escribiendo);
}