namespace CaeManager.Application.Common;

/// <summary>
/// ¿Puede el actor <b>modificar</b> las asignaciones de un Centro? Es un eje
/// distinto de <see cref="IAlcanceDatosService"/>, y la distinción es la razón
/// de que este servicio exista en vez de reutilizar aquel.
///
/// <para>
/// <b>«Es visible» no implica «puede modificar»</b> (decisión del propietario,
/// 2026-08-29). El caso que lo demuestra sin ambigüedad es el rol
/// <c>Consulta</c>: <see cref="IAlcanceDatosService.TieneAccesoTotalAsync"/>
/// le devuelve <c>true</c> —ve toda la organización— y no debe poder tocar
/// una sola asignación. Derivar la autoridad de la visibilidad habría
/// convertido a un rol de solo lectura en administrador de carteras. Que hoy
/// <c>AutorizacionEscrituraBehavior</c> lo pare antes por lista blanca no
/// cambia el diseño: esa es <i>otra</i> comprobación, en otra capa, y
/// apoyarse en ella para no hacer esta es exactamente el acoplamiento que la
/// regla prohíbe.
/// </para>
///
/// <para>
/// <b>Tampoco es «la asignación es mía».</b> Reducir la autoridad a
/// <c>Asignacion.UsuarioId == UsuarioActual</c> dejaría fuera al
/// <c>CoordinadorCae</c>, que tiene autoridad sobre las asignaciones de los
/// gestores a su cargo. La regla es:
/// <code>actor → rol → ámbito bajo su autoridad → asignación objetivo</code>
/// </para>
///
/// <para>
/// El ámbito se deriva de la misma cartera operativa que alimenta el alcance
/// de lectura —no hay una segunda fuente de verdad que mantener sincronizada—
/// pero <b>solo para los roles con capacidad administrativa sobre él</b>. Para
/// los demás la respuesta es <c>false</c> aunque lo vean todo.
/// </para>
/// </summary>
public interface IAutoridadAsignacionesService
{
    /// <summary>
    /// True si el actor puede crear o dar de baja asignaciones en
    /// <paramref name="centroId"/>. Falso también cuando el centro no existe o
    /// no es del tenant: no se distingue «no existe» de «no es tuyo», mismo
    /// criterio que las consultas <c>*PorId*</c> — decir cuál de las dos es
    /// confirmar la existencia de un centro ajeno.
    /// </summary>
    Task<bool> PuedeModificarAsignacionesDelCentroAsync(
        Guid centroId, CancellationToken cancellationToken = default);

    /// <summary>
    /// El subconjunto de <paramref name="centroIds"/> sobre el que el actor
    /// tiene autoridad. Para los lotes: resuelve el ámbito una sola vez en vez
    /// de una consulta por centro, y deja que el llamador decida qué hacer con
    /// los que quedan fuera (rechazar el lote entero o informar de cuántos se
    /// omitieron, según lo que ya haga ese comando con los inválidos).
    /// </summary>
    Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(
        IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// True si el actor tiene autoridad sobre las Asignaciones de <paramref name="trabajadorId"/>,
    /// un Trabajador de su cartera — auditoría Módulo 5, hallazgo crítico 6/9. Que exista en el
    /// Tenant no basta: asignarlo lo traería a la cartera del actor, con su DNI, su contacto y su
    /// documentación médica. El alta nueva se rige por
    /// <see cref="FiltrarTrabajadoresParaAltaAsync"/>, y deshacer una baja, por la autoridad sobre el Centro y su plazo. Mismo criterio de "no
    /// existe" vs. "no es tuyo" que <see cref="PuedeModificarAsignacionesDelCentroAsync"/>.
    /// </summary>
    Task<bool> PuedeModificarAsignacionesDelTrabajadorAsync(
        Guid trabajadorId, CancellationToken cancellationToken = default);

    /// <summary>El subconjunto de <paramref name="trabajadorIds"/> sobre el que el actor tiene autoridad — para los lotes.</summary>
    Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(
        IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// El subconjunto de <paramref name="trabajadorIds"/> al que el actor puede dar de alta en un
    /// Centro: los de <see cref="FiltrarTrabajadoresConAutoridadAsync"/> y, solo para el Gestor CAE,
    /// los de una Subcontrata que gestiona sin ninguna Asignación activa en todo el Tenant
    /// propietario (decisión de Chris, 2026-12-25); una baja con fecha futura cuenta como activa hasta ese día. Quien ya trabaja en un Centro de otra cartera
    /// no entra. No autoriza el Centro de destino, que se comprueba aparte, ni cambia qué
    /// Trabajadores ve el actor hasta que el alta se guarda. Se decide otra vez dentro del candado
    /// de altas: entre medias otra persona pudo asignarlo.
    /// </summary>
    Task<IReadOnlyList<Guid>> FiltrarTrabajadoresParaAltaAsync(
        IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
        FiltrarTrabajadoresConAutoridadAsync(trabajadorIds, cancellationToken);
}
