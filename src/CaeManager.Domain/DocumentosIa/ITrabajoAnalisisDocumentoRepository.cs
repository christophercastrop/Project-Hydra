namespace CaeManager.Domain.DocumentosIa;

public interface ITrabajoAnalisisDocumentoRepository
{
    void Agregar(TrabajoAnalisisDocumento trabajo);

    /// <summary>
    /// El más antiguo todavía <see cref="EstadoTrabajoAnalisisDocumento.Pendiente"/>
    /// del tenant ya activo en este ámbito (ver <c>ITenantActual</c>/
    /// <c>AmbitoTenantExplicito</c>) — nunca cruza tenants, el filtro global
    /// ya lo garantiza.
    ///
    /// Solo lectura, sin bloqueo de fila — para <c>ReclamarSiguientePendienteAsync</c>,
    /// que sí reclama. Este método existe para vistas de solo observación (p.
    /// ej. medir antigüedad del más antiguo pendiente) que no deben competir
    /// por el mismo lock que el reclamo real.
    /// </summary>
    Task<TrabajoAnalisisDocumento?> ObtenerSiguientePendienteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclama atómicamente el trabajo <see cref="EstadoTrabajoAnalisisDocumento.Pendiente"/>
    /// que lleva más tiempo disponible (<see cref="TrabajoAnalisisDocumento.DisponibleDesdeUtc"/>): su
    /// <see cref="TrabajoAnalisisDocumento.SiguienteIntentoEnUtc"/>
    /// ya pasó (o nunca se fijó). Uno aplazado vuelve detrás de los que ya esperaban: por fecha de creación, unos pocos
    /// que se aplazan una y otra vez no dejarían pasar a los demás. Lo marca <see cref="EstadoTrabajoAnalisisDocumento.Procesando"/>
    /// y confirma ambas cosas dentro de una única transacción con
    /// <c>FOR UPDATE SKIP LOCKED</c>.
    ///
    /// Existe porque <see cref="ObtenerSiguientePendienteAsync"/> + un
    /// <c>MarcarEnProceso</c>/<c>SaveChanges</c> posterior deja una ventana
    /// entre el SELECT y el UPDATE sin ningún bloqueo de fila: la única
    /// exclusión real era el advisory lock de elección de líder
    /// (<c>EleccionLiderPostgresService</c>), que protege frente a dos
    /// réplicas sondeando a la vez pero NO frente a que esa misma conexión
    /// de advisory lock se caiga a mitad de un lote — PostgreSQL libera el
    /// lock solo, sin que el proceso que seguía trabajando se entere, y una
    /// segunda réplica podía entonces reclamar el mismo trabajo que la
    /// primera ya tenía en curso. <c>SKIP LOCKED</c> cierra esa ventana en la
    /// capa que de verdad la garantiza (PostgreSQL), independientemente de si
    /// la elección de líder falla.
    ///
    /// Si al confirmar se pierde la respuesta, se repite: devuelve el mismo trabajo si consta que se confirmó y nadie más ha
    /// vuelto a escribir su fila, con un <see cref="TrabajoAnalisisDocumento.IniciadoEnUtc"/> nuevo; si no se confirmó, reclama
    /// el siguiente, que puede ser él; y si lo ha escrito otro, no lo toca. Si al final no puede entregarlo, lo devuelve a la
    /// cola sin gastar un intento antes de lanzar el fallo. Si tampoco puede devolverlo, sigue en
    /// <see cref="EstadoTrabajoAnalisisDocumento.Procesando"/> y <see cref="TrabajoAnalisisDocumento.RecuperarSiEstancado"/>
    /// gasta uno.
    /// Exige un contexto sin cambios pendientes y descarta lo que tuviera rastreado.
    /// </summary>
    Task<TrabajoAnalisisDocumento?> ReclamarSiguientePendienteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Trabajos del tenant activo que llevan más de <paramref name="umbral"/>
    /// en <see cref="EstadoTrabajoAnalisisDocumento.Procesando"/> — candidatos
    /// a <see cref="TrabajoAnalisisDocumento.RecuperarSiEstancado"/>.
    /// </summary>
    Task<IReadOnlyList<TrabajoAnalisisDocumento>> ObtenerEstancadosAsync(
        TimeSpan umbral, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cuántos trabajos del tenant activo siguen <see cref="EstadoTrabajoAnalisisDocumento.Pendiente"/>
    /// o <see cref="EstadoTrabajoAnalisisDocumento.Procesando"/> — un COUNT,
    /// no una carga de entidades: es lo que alimenta el gauge de
    /// "profundidad de cola de IA" (Horizonte 2.3,
    /// <c>Observabilidad.ActualizarColaIaProfundidad</c>) sin pagar el coste
    /// de traer los trabajos completos solo para contarlos.
    /// </summary>
    Task<int> ContarActivosAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Los trabajos de ese tipo de los Documentos indicados, el más reciente primero. Se leen siempre de la base: el contexto
    /// de un circuito puede tener rastreado el estado de antes de que el procesador, que usa otro, los terminara.
    /// </summary>
    Task<IReadOnlyList<TrabajoAnalisisDocumento>> ObtenerPorDocumentosAsync(
        IReadOnlyCollection<Guid> documentoIds, TipoAnalisisDocumento tipo, CancellationToken cancellationToken = default);
}
