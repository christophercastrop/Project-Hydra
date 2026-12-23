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
    /// siempre suma uno a los intentos.
    /// </summary>
    Task<EventoWebhook?> RenovarReclamoAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default);

    /// <summary>
    /// Eventos del proveedor indicado que llevan más de <paramref name="umbral"/>
    /// en <see cref="EstadoEventoWebhook.Procesando"/> — candidatos a
    /// <see cref="EventoWebhook.RecuperarSiEstancado"/>.
    /// </summary>
    Task<IReadOnlyList<EventoWebhook>> ObtenerEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, CancellationToken cancellationToken = default);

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
}
