using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Alcance de lo que cuelga de un <c>Mensaje</c> —las sugerencias de Visita y los ítems de Gestión que la IA detecta
/// en él—: es el de la Conversación dueña del mensaje, y nada más. Es el mismo criterio con el que
/// <c>ObtenerConversacionPorIdQuery</c> entrega esas sugerencias, con su Id, a la Bandeja de Comunicaciones: quien no
/// puede abrir el hilo no ve el ítem, así que tampoco puede resolverlo conociendo su Guid.
/// </summary>
public static class AlcanceDeMensajesDeConversacion
{
    /// <summary>
    /// ¿Alcanza quien mira la Conversación del mensaje <paramref name="mensajeId"/>? Falla cerrado: un mensaje que no
    /// existe, o cuya Conversación no se encuentra, responde false. El criterio de la Conversación es
    /// <see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/> (cartera del ancla y buzón personal).
    /// </summary>
    public static async Task<bool> MensajeVisibleAsync(
        this IAlcanceDatosService alcance, IComunicacionesQueryContext comunicaciones, Guid mensajeId,
        CancellationToken cancellationToken = default)
    {
        // Las anclas proyectadas, no la entidad: la que el circuito ya rastree puede ser de antes de una reasignación.
        var ancla = await (
            from mensaje in comunicaciones.Mensajes
            where mensaje.Id == mensajeId
            join c in RepartoAdjuntos.Anclas(comunicaciones) on mensaje.ConversacionId equals c.Id
            select c)
            .FirstOrDefaultAsync(cancellationToken);

        return ancla is not null && await alcance.ConversacionVisibleAsync(
            ancla.ClienteEmpresarialId, ancla.EmpresaId, ancla.ConexionIntegracionId, cancellationToken);
    }

    /// <summary>
    /// Lo guardado de la conversación si quien mira la alcanza <b>con lo guardado</b>; <c>null</c> si no existe o no la
    /// alcanza, sin distinguirlo. No usa la instancia que el circuito tenga cargada, que puede ser de antes de una
    /// reasignación.
    /// </summary>
    internal static async Task<AnclaGuardadaConversacion?> ObtenerAnclaVisibleAsync(
        this IAlcanceDatosService alcance, IConversacionRepository conversaciones, Guid conversacionId,
        CancellationToken cancellationToken)
    {
        var guardada = await conversaciones.ObtenerAnclaGuardadaAsync(conversacionId, cancellationToken);
        return guardada is not null && await alcance.ConversacionVisibleAsync(
            guardada.ClienteEmpresarialId, guardada.EmpresaId, guardada.ConexionIntegracionId, cancellationToken)
            ? guardada
            : null;
    }

    /// <summary>El mismo código que <see cref="PuertaEnvioConversacion.CambiosSinGuardar"/>, sin hablar de un mensaje que aquí no hay.</summary>
    private static readonly Error CambiosSinGuardar = Error.Crear(
        PuertaEnvioConversacion.CambiosSinGuardar.Codigo,
        "Hay cambios sin guardar y no se ha hecho nada. Recarga la página y vuelve a intentarlo.");

    /// <summary>
    /// La conversación que un Command va a modificar: visible con lo guardado (si no, <paramref name="noEncontrada"/>) y
    /// cargada en la misma versión con la que se ha decidido el acceso.
    ///
    /// <para>
    /// Si la que tenía el circuito es de otra versión, responde el conflicto de concurrencia, el mismo que daría el token
    /// <c>Version</c> al guardar, y no espera a ese token porque solo se compara si la fila cambia. La copia antigua se
    /// suelta para que el reintento parta de lo guardado. Desde la lectura del ancla hasta el guardado, un cambio de otra
    /// persona lo frena el token, siempre que el Command modifique la conversación: si puede escribir solo en otra tabla, pide
    /// la comparación con <see cref="IConversacionRepository.ExigirMismaVersionAlGuardar"/>.
    /// </para>
    ///
    /// <para>
    /// Con cambios del circuito sin guardar, en esta conversación o en cualquier otra cosa, no se sigue: el guardado del
    /// Command los volcaría sin que nadie lo hubiera decidido, y releer o un conflicto los perdería.
    /// </para>
    /// </summary>
    internal static async Task<Result<Conversacion>> CargarParaModificarAsync(
        this IAlcanceDatosService alcance, IConversacionRepository conversaciones, Guid conversacionId, Error noEncontrada,
        CancellationToken cancellationToken)
    {
        // El ancla va antes que la carga: si alguien guarda entre las dos lecturas, la conversación que se lea entonces ya
        // trae otra versión, y la que el circuito tuviera cargada choca con el token al guardar.
        var guardada = await alcance.ObtenerAnclaVisibleAsync(conversaciones, conversacionId, cancellationToken);
        if (guardada is null)
            return Result.Fallo<Conversacion>(noEncontrada);
        if (conversaciones.HayCambiosPendientes())
            return Result.Fallo<Conversacion>(CambiosSinGuardar);

        var conversacion = await conversaciones.ObtenerPorIdAsync(conversacionId, cancellationToken);
        if (conversacion is null)
            return Result.Fallo<Conversacion>(noEncontrada);
        if (conversacion.Version == guardada.Version)
            return Result.Exito(conversacion);

        await conversaciones.ObtenerActualPorIdAsync(conversacionId, cancellationToken);
        return Result.Fallo<Conversacion>(ConcurrenciaOptimista.Conflicto("esta conversación"));
    }

    /// <summary>
    /// Como <see cref="CargarParaModificarAsync"/>, para el Command que solo escribe en otra tabla: relee la conversación en
    /// vez de partir de la copia del circuito, así que una copia antigua no da conflicto. Solo lo da un cambio de otra
    /// persona durante el Command, que al guardar se comprueba con <see cref="IConversacionRepository.ExigirMismaVersionAlGuardar"/>.
    /// </summary>
    internal static async Task<Result<Conversacion>> CargarActualAsync(
        this IAlcanceDatosService alcance, IConversacionRepository conversaciones, Guid conversacionId, Error noEncontrada,
        CancellationToken cancellationToken)
    {
        var guardada = await alcance.ObtenerAnclaVisibleAsync(conversaciones, conversacionId, cancellationToken);
        if (guardada is null)
            return Result.Fallo<Conversacion>(noEncontrada);
        if (conversaciones.HayCambiosPendientes())
            return Result.Fallo<Conversacion>(CambiosSinGuardar);

        var conversacion = await conversaciones.ObtenerActualPorIdAsync(conversacionId, cancellationToken);
        if (conversacion is null)
            return Result.Fallo<Conversacion>(noEncontrada);
        return conversacion.Version == guardada.Version
            ? Result.Exito(conversacion)
            : Result.Fallo<Conversacion>(ConcurrenciaOptimista.Conflicto("esta conversación"));
    }

    /// <summary><see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/> sobre una conversación leída sin rastreo.</summary>
    public static Task<bool> ConversacionVisibleAsync(
        this IAlcanceDatosService alcance, Conversacion conversacion, CancellationToken cancellationToken = default) =>
        alcance.ConversacionVisibleAsync(
            conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId, cancellationToken);

    /// <summary>De quién es el hilo, para comparar si cambió entre dos lecturas.</summary>
    internal static (Guid? ClienteEmpresarial, Guid? Empresa) Anclas(this Conversacion conversacion) =>
        (conversacion.ClienteId, conversacion.EmpresaId);

    /// <summary>Sin Cliente empresarial ni Empresa, el hilo está en triage y ninguna cartera lo atiende todavía.</summary>
    public static bool TieneAncla(this Conversacion conversacion) =>
        conversacion.ClienteId is not null || conversacion.EmpresaId is not null;
}
