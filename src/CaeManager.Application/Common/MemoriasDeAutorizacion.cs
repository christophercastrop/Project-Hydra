namespace CaeManager.Application.Common;

/// <summary>
/// Para volver a autorizar dentro de un Command: justo antes de un efecto que no se deshace (un mensaje que sale hacia el
/// proveedor) y al reabrir la puerta para averiguar por qué no se pudo aprobar un recordatorio
/// (<see cref="Comunicaciones.PuertaEnvioConversacion.ReabrirAsync"/>). Descarta todo lo que el ámbito tiene memoizado sobre
/// quién ve qué, para que la comprobación siguiente lea la base y no repita la respuesta de la primera.
///
/// <para>
/// Descarta lo mismo que <see cref="InvalidacionAlcanceBehavior{TRequest,TResponse}"/> hace una vez, antes del handler: el
/// alcance (<see cref="IInvalidadorAlcance"/>) y todas las memorias por contexto (<see cref="IMemoPorContexto"/>), entre
/// ellas la de <see cref="CriterioDeOutbound"/>. <see cref="AmbitoComunicacionesSoloInbound"/> no es una memoria sino el
/// marco que <see cref="GuardaPorServicioBehavior{TRequest,TResponse}"/> fija para todo el Command:
/// <see cref="VolverAAcotarComunicacionesAsync"/> lo recalcula, y solo puede estrecharlo. También lo pide
/// <see cref="Comunicaciones.LecturaConVisibilidad"/> en una consulta, dentro de su instantánea.
/// </para>
///
/// <para>
/// <b>Lo que no se vuelve a decidir</b> hasta el Command siguiente. La Sesión Privilegiada: su memoria no está aquí y se
/// revalida al empezar cada escritura y en la revalidación periódica del circuito, así que una concesión revocada o una
/// sesión cerrada desde otra pestaña a mitad de un Command no detiene ese envío; es la ventana que declara
/// <c>SesionPrivilegiadaActual</c>. Y el permiso de escritura (rol y encargo), que
/// <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/> comprueba una sola vez, antes del handler. Lo que se
/// repite es el alcance (quién ve la conversación y el buzón) y el Producto Contratado del Tenant activo.
/// </para>
/// </summary>
public sealed class MemoriasDeAutorizacion(
    IInvalidadorAlcance invalidador, IEnumerable<IMemoPorContexto> memos, ICurrentUserService usuarioActual,
    ICriterioDeOutbound criterioDeOutbound)
{
    public void Descartar()
    {
        invalidador.Invalidar();
        foreach (var memo in memos) memo.Invalidar();
    }

    /// <summary>
    /// ¿Hay que acotar Comunicaciones a los hilos con Empresa contratista, según lo guardado ahora? Sí si el marco ya la
    /// acotaba (nunca se abre a mitad de una petición) o si el Tenant activo ha pasado a ser solo Inbound desde que empezó.
    /// Quien llama fija el resultado con <see cref="AmbitoComunicacionesSoloInbound.Fijar"/> alrededor de su comprobación.
    /// </summary>
    public async Task<bool> VolverAAcotarComunicacionesAsync(CancellationToken cancellationToken) =>
        AmbitoComunicacionesSoloInbound.Activo
        || await criterioDeOutbound.CierraPorSoloInboundAsync(await usuarioActual.ObtenerPapelActivoAsync(), cancellationToken);
}