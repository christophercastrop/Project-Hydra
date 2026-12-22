using CaeManager.Application.Common;

namespace CaeManager.Application.Comunicaciones.Presencia;

/// <summary>
/// De quién es una entrada: el Tenant activo, el usuario efectivo y el actor real con su vía de acceso. Si cambia cualquiera de
/// ellos (<see cref="EsLaMismaQue"/>), la entrada ya no es suya.
/// </summary>
public sealed record IdentidadEnConversacion(Guid TenantId, Guid UsuarioId, ActorAuditoria Actor)
{
    /// <summary>
    /// Mismo Tenant, usuario efectivo, actor real y vía. El Encargo de administración no cuenta: solo sube el rol efectivo, no
    /// concede acceso, y darlo o quitarlo no cambia quién está en el hilo.
    /// </summary>
    public bool EsLaMismaQue(IdentidadEnConversacion otra) =>
        this with { Actor = Actor with { EncargoAdministracionId = null } }
        == otra with { Actor = otra.Actor with { EncargoAdministracionId = null } };
}

/// <summary>Otra persona con la misma conversación abierta; <paramref name="Escribiendo"/> si tiene una respuesta a medias.</summary>
public sealed record PersonaEnConversacion(Guid UsuarioId, bool Escribiendo);

/// <summary>
/// Quién tiene abierta cada conversación ahora mismo, en memoria y sin guardar nada. Es un aviso, no un bloqueo: lo que evita
/// que salgan dos respuestas es <see cref="RespuestasSinVer"/>, al enviar.
///
/// <para>
/// No autoriza nada: la identidad sale de <c>ComprobarPresenciaEnConversacionQuery</c>, que comprueba la visibilidad del hilo, y
/// quien llama la repite mientras siga dentro. Solo se cruzan las entradas del mismo Tenant y la misma conversación, y solo
/// viajan identificadores; el nombre lo resuelve quien mira, con su propio directorio.
/// </para>
/// <para>
/// Costura multi-réplica: como <see cref="Eventos.INotificadorMensajesTiempoReal"/>, la implementación en proceso solo ve a
/// quien está en la misma réplica.
/// </para>
/// </summary>
public interface IPresenciaEnConversaciones
{
    /// <param name="alCambiar">Se llama, en el hilo de quien provoca el cambio, cuando otra entrada de la conversación aparece, se va o cambia.</param>
    IEntradaEnConversacion Entrar(IdentidadEnConversacion identidad, Guid conversacionId, Action alCambiar);
}

/// <summary>La presencia de una pantalla en una conversación. Soltarla (<see cref="IDisposable.Dispose"/>) es irse.</summary>
public interface IEntradaEnConversacion : IDisposable
{
    /// <summary>Las demás personas, una vez cada una aunque tengan varias pestañas; nunca quien mira.</summary>
    IReadOnlyList<PersonaEnConversacion> Otras();

    void Escribiendo(bool escribiendo);
}