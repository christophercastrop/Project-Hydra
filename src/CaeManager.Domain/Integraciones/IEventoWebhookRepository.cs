namespace CaeManager.Domain.Integraciones;

public interface IEventoWebhookRepository
{
    /// <summary>
    /// Reclama atómicamente el evento <see cref="EstadoEventoWebhook.Pendiente"/>
    /// más antiguo cuya conexión pertenece al proveedor indicado y cuyo
    /// <see cref="EventoWebhook.SiguienteIntentoEnUtc"/> ya pasó (o nunca se
    /// fijó) — cada consumidor (Microsoft 365, WhatsApp) drena SOLO su cola,
    /// para que un backlog de correo no retrase el chat ni al revés.
    ///
    /// Lo marca <see cref="EstadoEventoWebhook.Procesando"/> y confirma ambas
    /// cosas dentro de una única transacción con <c>FOR UPDATE SKIP LOCKED</c>
    /// — sin esto, el SELECT y el UPDATE posterior dejaban una ventana sin
    /// bloqueo de fila cuya única exclusión real era el advisory lock de
    /// elección de líder (frágil si esa conexión se cae a mitad de un lote).
    ///
    /// Si al confirmar se pierde la respuesta, se repite: devuelve el mismo evento si consta que se confirmó y nadie más ha vuelto
    /// a escribir su fila, con un <see cref="EventoWebhook.IniciadoEnUtc"/> nuevo: su plazo cuenta desde que se renueva esa marca,
    /// antes de guardarla y confirmarla, igual que en un reclamo ordinario; si no se confirmó, reclama el siguiente, que puede ser
    /// él; y si lo ha escrito otro, no lo toca. Si al final no puede entregarlo, lo devuelve a la cola sin gastar un intento antes
    /// de lanzar el fallo. Si tampoco puede devolverlo, sigue en <see cref="EstadoEventoWebhook.Procesando"/> y
    /// <see cref="RecuperarEstancadoAsync"/> gasta uno.
    /// Exige un contexto sin cambios pendientes y descarta lo que tuviera rastreado.
    /// </summary>
    Task<EventoWebhook?> ReclamarSiguientePendienteAsync(ProveedorIntegracion proveedor, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renueva el reclamo de un evento para repetir su ingesta tras un choque de versión, en un contexto limpio: con la fila
    /// bloqueada comprueba que sigue en <see cref="EstadoEventoWebhook.Procesando"/> por el mismo reclamo y guarda un
    /// <see cref="EventoWebhook.IniciadoEnUtc"/> nuevo, para que cada ingesta tenga su propio plazo antes de darse por
    /// estancada. No toca <see cref="EventoWebhook.Intentos"/>.
    ///
    /// Null, sin escribir nada, si otro lo resolvió o lo recuperó, aunque ya lo haya vuelto a reclamar: repetirlo lo
    /// procesaría dos veces. <paramref name="intentosAlReclamar"/> identifica el reclamo, porque recuperar un evento ajeno
    /// siempre suma uno a los intentos, y las salidas que no lo suman solo las guarda el propio reclamo al terminar. No se mira
    /// <see cref="EventoWebhook.IniciadoEnUtc"/>: un aplazamiento (<see cref="AplazarRecuperacionAsync"/>) la cambia sin quitarle
    /// el evento a nadie. Exige un contexto sin cambios pendientes y descarta lo que tuviera rastreado.
    /// </summary>
    Task<EventoWebhook?> RenovarReclamoAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los Ids de los eventos del proveedor indicado que llevan más de <paramref name="umbral"/>
    /// en <see cref="EstadoEventoWebhook.Procesando"/>, como mucho <paramref name="maximo"/> y primero los de
    /// <see cref="EventoWebhook.IniciadoEnUtc"/> más antiguo — candidatos a <see cref="RecuperarEstancadoAsync"/>. Se leen sin
    /// bloqueo: sirven para localizarlos, no para decidir, porque otro proceso puede estar renovando su reclamo.
    /// </summary>
    /// <param name="excluidos">Los que no se devuelven ni ocupan sitio en <paramref name="maximo"/>.</param>
    Task<IReadOnlyList<Guid>> ObtenerIdsEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, int maximo, IReadOnlyCollection<Guid> excluidos,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// De <paramref name="ids"/>, los que siguen estancados con el mismo criterio que <see cref="ObtenerIdsEstancadosAsync"/>,
    /// sin orden. También sin bloqueo.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> FiltrarEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Recupera un evento estancado (<see cref="EventoWebhook.RecuperarSiEstancado"/>): con la fila bloqueada comprueba que
    /// sigue en <see cref="EstadoEventoWebhook.Procesando"/> desde hace más de <paramref name="umbral"/> y lo guarda. Null,
    /// sin escribir nada, si otro lo resolvió, lo recuperó o renovó su reclamo (<see cref="RenovarReclamoAsync"/>) entre
    /// medias. Exige un contexto sin cambios pendientes y descarta lo que tuviera rastreado.
    /// </summary>
    /// <param name="antesDeGuardar">Lo que debe guardarse con la recuperación, en su misma transacción y por el mismo
    /// contexto. Solo se llama si se recupera, y otra vez si un fallo transitorio obliga a repetirla.</param>
    Task<EventoWebhook?> RecuperarEstancadoAsync(
        Guid id, TimeSpan umbral, Func<EventoWebhook, Task>? antesDeGuardar = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para un evento estancado cuya recuperación (<see cref="RecuperarEstancadoAsync"/>) falló: solo adelanta
    /// <see cref="EventoWebhook.IniciadoEnUtc"/>, de modo que no vuelva a intentarse hasta dentro de <paramref name="umbral"/>.
    /// No escribe nada si ya no estaba estancado. Es una escritura directa y mínima, sin cargar la entidad ni auditarla:
    /// guardarla es justo lo que falló.
    ///
    /// No cambia el estado ni <see cref="EventoWebhook.Intentos"/>: no se ha vuelto a ingerir, y sumarlos lo descartaría sin
    /// hacerlo. La marca adelantada no es un reclamo nuevo, solo un plazo: nadie más lo está ingiriendo, y si quien lo reclamó
    /// sigue vivo, el reclamo continúa siendo suyo: su guardado final choca, porque la marca que leyó ya no es la guardada. La
    /// ingesta se repite tras renovarlo (<see cref="RenovarReclamoAsync"/>) solo si se completó, le quedan repeticiones y, en
    /// WhatsApp, no se intentó la respuesta automática; si no, el evento sigue en Procesando hasta que se recupere, y eso gasta
    /// un intento.
    /// </summary>
    Task AplazarRecuperacionAsync(Guid id, TimeSpan umbral, DateTime ahoraUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Devuelve a la cola, sin gastar un intento, un evento cuya ingesta cortó el apagado
    /// (<see cref="EventoWebhook.DevolverAPendienteTrasCancelacion"/>). Con la fila bloqueada comprueba que sigue en
    /// <see cref="EstadoEventoWebhook.Procesando"/> por el mismo reclamo, igual que <see cref="RenovarReclamoAsync"/>: si la
    /// ingesta llegó a confirmarse o el evento ya es de otro, devuelve null y no escribe nada. Exige un contexto sin cambios
    /// pendientes, así que no puede guardar lo que la ingesta dejó a medias en el suyo.
    ///
    /// Si un fallo transitorio obliga a repetirla, depende de cuándo llegó. Antes de intentar confirmar, consta que no se guardó
    /// nada y se vuelve a decidir igual, aunque entre medias se haya aplazado (<see cref="AplazarRecuperacionAsync"/>).
    /// Después, pudo confirmarse sin que llegara la respuesta, y otro haberlo reclamado con los mismos intentos: solo se repite si
    /// nadie ha vuelto a escribir la fila desde que se leyó, prueba de que no se guardó. La
    /// <see cref="EventoWebhook.IniciadoEnUtc"/> no basta: dos réplicas con los relojes desfasados pueden dejar la misma. Si se
    /// escribió, devuelve null sin tocarla; si fue un aplazamiento, lo recupera <see cref="RecuperarEstancadoAsync"/>.
    ///
    /// Los intentos solo identifican el reclamo mientras el evento no haya podido salir de
    /// <see cref="EstadoEventoWebhook.Procesando"/> sin sumar uno. No se llama tras empezar un guardado que lo deje en espera de
    /// verificación o <see cref="EstadoEventoWebhook.Retenido"/>: si se confirmó, otro pudo reclamarlo con los mismos.
    /// </summary>
    Task<EventoWebhook?> DevolverAPendienteAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default);

    /// <summary>
    /// Eventos en un estado terminal (Completado/DescartadoDefinitivo), sin
    /// redactar todavía, recibidos antes de <paramref name="limiteUtc"/> —
    /// candidatos a <see cref="EventoWebhook.RedactarPayload"/> (auditoría
    /// módulo 6: retención de PayloadCrudo). Acotado a
    /// <paramref name="maximo"/> filas por lote para que un backlog grande
    /// no cargue todo en memoria de una vez.
    /// </summary>
    Task<IReadOnlyList<EventoWebhook>> ObtenerParaRedactarAsync(
        DateTime limiteUtc, int maximo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Eventos <see cref="EstadoEventoWebhook.Retenido"/> de la conexión <paramref name="conexionId"/>, del Tenant
    /// de la sesión, candidatos a <see cref="EventoWebhook.Liberar"/> cuando la conexión vuelve a estar verificada.
    /// </summary>
    Task<IReadOnlyList<EventoWebhook>> ObtenerRetenidosAsync(Guid conexionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si la conexión <paramref name="conexionId"/>, del Tenant de la sesión, tiene algún evento de recuperación del hueco
    /// (<see cref="EventoWebhook.EsRecuperacionHueco"/>) sin terminar: Pendiente, Procesando o Retenido. Mientras lo haya,
    /// la marca del hueco no se limpia. Lee la base, no lo rastreado.
    /// </summary>
    Task<bool> ExistenRecuperacionesSinIngerirAsync(Guid conexionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los payloads de los eventos de recuperación del hueco de la conexión <paramref name="conexionId"/>, del Tenant de la
    /// sesión, que siguen Pendientes o Procesando. Sus Ids no se vuelven a encolar: o se ingieren, o el evento se descarta,
    /// y entonces la marca retrocede y la recuperación se anula. Lee la base, no lo rastreado.
    /// </summary>
    Task<IReadOnlyList<string>> ObtenerPayloadsDeRecuperacionesEnCursoAsync(Guid conexionId, CancellationToken cancellationToken = default);

    void Agregar(EventoWebhook evento);

    /// <summary>
    /// Vuelve a seguir <paramref name="evento"/>, reclamado en este contexto, después de descartar todo lo que tenía cargado
    /// (<c>IDescarteCambiosPendientes</c>): sin esto, lo que se le cambie no se guarda. Hay que llamarlo antes de cambiarlo,
    /// porque lo que tenga al volver cuenta como lo ya guardado. No relee la fila.
    /// </summary>
    void VolverASeguir(EventoWebhook evento);
}
