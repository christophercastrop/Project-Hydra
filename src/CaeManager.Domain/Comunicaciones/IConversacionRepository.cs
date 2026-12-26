using CaeManager.Domain.Common;

namespace CaeManager.Domain.Comunicaciones;

public interface IConversacionRepository
{
    Task<Conversacion?> ObtenerUltimaCerradaPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default);

    /// <summary>Incluye Mensajes y Participantes — es lo que necesita la pantalla de detalle/respuesta.</summary>
    Task<Conversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="ObtenerPorIdAsync"/>, pero con lo que hay guardado y no con lo que el contexto —que en Blazor
    /// Server vive lo que el circuito— ya tenía cargado: raíz, Mensajes con sus Adjuntos y Participantes, también los
    /// mensajes que otra persona movió aquí al vincular dos conversaciones. No pierde trabajo pendiente: una conversación
    /// con cambios sin guardar en este contexto se devuelve tal cual, sin releer. Por eso quien decida un envío hace dos
    /// comprobaciones, y ninguna basta sola: que no haya nada sin guardar (<see cref="HayCambiosPendientes"/>), porque la
    /// versión solo cambia al guardar, y que su <c>Version</c> sea la de <see cref="ObtenerAnclaGuardadaAsync"/>, porque
    /// otra persona pudo guardar después de esta lectura.
    /// </summary>
    Task<Conversacion?> ObtenerActualPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lo guardado que decide quién ve la conversación y si todavía se puede enviar desde ella, y su versión, leído de la
    /// base sin pasar por las instancias cargadas. Null si no existe o el contexto no la ve.
    /// </summary>
    Task<AnclaGuardadaConversacion?> ObtenerAnclaGuardadaAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si este contexto tiene algo sin guardar, sea de una conversación o no. Lo pregunta el Command que va a guardar o a
    /// enviar antes de cambiar nada: su guardado confirmaría también lo ajeno, y su conflicto lo descartaría. La versión no lo
    /// delata, porque solo cambia al guardar.
    /// </summary>
    bool HayCambiosPendientes();

    /// <summary>
    /// Si este contexto tiene algo sin guardar en esa conversación: la raíz, un Mensaje, un Adjunto, un Participante o un
    /// cambio de estado. Más estrecha que <see cref="HayCambiosPendientes"/>, para quien solo decide si lo cargado de una
    /// conversación es lo guardado y puede tener pendiente trabajo propio de otra entidad, como al dar de alta una Visita.
    /// Un Adjunto con cambios cargado sin su Mensaje cuenta para cualquier conversación, porque no se sabe de cuál es.
    /// </summary>
    bool TieneCambiosPendientes(Guid id);

    /// <summary>
    /// El guardado siguiente falla por concurrencia si otra persona guardó la conversación después de cargarla, aunque lo
    /// que se guarde esté en otra tabla. No renueva la <c>Version</c>, salvo que el guardado cambie también otro dato de su
    /// fila: quien la tenga cargada para registrar un mensaje que ya ha salido no choca con este guardado.
    /// </summary>
    void ExigirMismaVersionAlGuardar(Conversacion conversacion);

    /// <summary>
    /// Como <see cref="ExigirMismaVersionAlGuardar"/>, y además el guardado renueva siempre la <c>Version</c>, aunque de su fila no
    /// cambie nada más: quien la cargó antes choca también al guardarla después. Para añadir algo que una reasignación decidida
    /// sin conocerlo se llevaría a otra cartera.
    /// </summary>
    void RenovarVersionAlGuardar(Conversacion conversacion);

    /// <summary>
    /// El guardado siguiente inserta lo que se haya añadido a la conversación (sus mensajes) y no escribe su fila ni compara su
    /// versión: lo que otra persona haya guardado en ella se conserva, y los cambios de esta copia en sus propios datos se
    /// pierden, también la versión que renovó <see cref="Conversacion.AgregarMensaje"/>. Por eso se bloquea antes
    /// (<see cref="BloquearSiConservaTitularAsync"/> o <see cref="BloquearYRenovarVersionAsync"/>), que la renueva en la base:
    /// sin ello, quien la tenga cargada no chocaría. Solo para dejar constancia de un mensaje que ya ha salido cuando los
    /// guardados que sí comparan chocan una y otra vez.
    /// </summary>
    void GuardarSoloLoAnadido(Conversacion conversacion);

    /// <summary>
    /// Bloquea la fila de la conversación hasta que termine la transacción en curso, solo si en la base sigue abierta y con el
    /// titular (Cliente empresarial y Empresa) de esta copia. False si no: no la bloquea y no se debe escribir en ella sin
    /// volver a leerla. Hasta entonces nadie más puede reasignarla ni cerrarla. Solo renueva su <c>Version</c>, en la base y en
    /// esta copia: lo que esperaba el bloqueo, y todo lo que se cargó antes, choca al guardarse en vez de llevarse a otra cartera
    /// lo que se añada. Si la transacción se deshace, la versión vuelve a ser la de antes y esta copia deja de valer.
    /// Para añadir un mensaje sin comparar la versión (<see cref="GuardarSoloLoAnadido"/>). Exige una transacción abierta.
    /// </summary>
    Task<bool> BloquearSiConservaTitularAsync(Conversacion conversacion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="BloquearSiConservaTitularAsync"/>, sea de quien sea y aunque esté cerrada: para un mensaje que ya ha salido
    /// de esa misma conversación, o de otra que se vinculó a ella mientras salía. False si no se ve desde este contexto. Se lee después: la copia que ya estuviera cargada no
    /// recibe la versión nueva. Exige una transacción abierta.
    /// </summary>
    Task<bool> BloquearYRenovarVersionAsync(Guid conversacionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adelanta la fecha del último mensaje si la guardada es anterior, en el acto y sin esperar a ningún guardado. De la
    /// conversación solo cambia eso y su <c>Version</c>: quien la tenga cargada choca al guardarla. Si la guardada no es
    /// anterior, o la conversación no se ve desde este contexto, no cambia nada y no avisa. Completa
    /// <see cref="GuardarSoloLoAnadido"/>, que no escribe su fila.
    /// </summary>
    Task AdelantarFechaUltimoMensajeAsync(Guid conversacionId, DateTime fechaUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para la ingesta de webhook (P3-33): encuentra el hilo existente al que
    /// se suma un mensaje entrante nuevo, o null si es el primero del hilo o el anterior está cerrado.
    /// Acotado por <paramref name="conexionIntegracionId"/> (auditoría módulo
    /// 6) — Graph puede asignar el MISMO conversationId a un hilo que
    /// participan dos buzones conectados distintos del mismo tenant (está
    /// documentado por Microsoft: comparten conversationId los
    /// participantes de Exchange Online de la misma organización); sin este
    /// filtro, el mensaje de un buzón se colaría en el hilo del otro.
    /// </summary>
    Task<Conversacion?> ObtenerPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Idempotencia ante reintentos de notificación de webhook (P3-33): true
    /// si ya existe un Mensaje con ese Id externo (Message-Id de Graph o
    /// wamid de WhatsApp) EN ESA CONEXIÓN o, si es de Microsoft 365, en otra del mismo buzón: conectarlo de
    /// nuevo crea otra conexión y sus correos conservan el Id. Acotado por
    /// <paramref name="conexionIntegracionId"/> (auditoría módulo 6): el
    /// espacio de Message-Id/wamid pertenece al buzón/línea que lo emitió,
    /// no al tenant entero — sin este filtro, dos conexiones del mismo
    /// tenant no podrían tener nunca el mismo Id externo aunque pertenezcan
    /// a proveedores o buzones distintos. No hay índice único compuesto con
    /// ConexionIntegracionId en Mensajes (ver MensajeConfiguration — mismo
    /// motivo que impide una FK compuesta con TenantId, auditoría Módulo 8):
    /// el filtro se aplica aquí, en la consulta, vía el Id de conversación.
    /// </summary>
    Task<bool> ExisteMensajeExternoAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deja en la conversación un aviso <see cref="TipoEventoConversacion.AdjuntosSinGuardar"/> por cada archivo que falta de un
    /// mensaje recibido. Se guardan con él, en la misma unidad de trabajo.
    /// </summary>
    void AvisarDeArchivosSinGuardar(Mensaje mensaje, int cuantos);

    /// <summary>
    /// El correo ya recibido con ese Id externo si tiene avisos de que le faltan archivos; si no, null. Trae su conversación, el
    /// mensaje con los adjuntos que constan y sus avisos, que solo sirven para retirarlos con <see cref="RetirarAvisos"/>. El Id
    /// externo es el de Microsoft 365, único en su buzón: no hace falta saber por qué conexión entró.
    /// </summary>
    Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConArchivosSinGuardarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default);

    /// <summary>Retira avisos que ha devuelto este repositorio, en la misma unidad de trabajo. Otro tipo de entidad lanza.</summary>
    void RetirarAvisos(IEnumerable<EntidadConTenant> avisos);

    /// <summary>Deja en el historial, con la fecha del correo, que no se terminó de procesar.</summary>
    void AvisarDeCorreoSinCompletar(Mensaje mensaje);

    /// <summary>El correo ya recibido con ese Id externo, en su conversación con mensajes y participantes, si tiene ese aviso; si no, null.</summary>
    Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConCorreoSinCompletarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserva el acuse automático de este buzón a este remitente, sin distinguir mayúsculas, y devuelve si la obtuvo:
    /// no la obtiene si hay otra dentro del <paramref name="intervalo"/>. Queda confirmada al volver, sin esperar a
    /// SaveChanges, y de varias llamadas simultáneas solo una la obtiene.
    /// </summary>
    Task<bool> ReservarAcuseAsync(
        Guid tenantId, Guid conexionIntegracionId, string remitente, DateTime ahoraUtc, TimeSpan intervalo,
        CancellationToken cancellationToken = default);

    /// <summary>Hilo WhatsApp: la conversación más reciente NO cerrada de ese teléfono en esa línea, o null si toca crear una nueva. Incluye Mensajes.</summary>
    Task<Conversacion?> ObtenerAbiertaPorTelefonoAsync(Guid conexionIntegracionId, string telefonoContacto, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para los statuses[] de WhatsApp (delivered/read/failed): localiza el
    /// mensaje saliente por su wamid, acotado a <paramref name="conexionIntegracionId"/>
    /// — el wamid es de la línea que lo emitió (ver <see cref="ExisteMensajeExternoAsync"/>).
    /// </summary>
    Task<Mensaje?> ObtenerMensajePorExternoIdAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default);

    /// <summary>Reparto equitativo del pool inbound: conversaciones WhatsApp vivas (<see cref="TransicionesEstadoConversacion.EstadosVivos"/>) asignadas a cada uno de los ejecutivos dados. Los ejecutivos sin ninguna no aparecen en el diccionario.</summary>
    Task<IReadOnlyDictionary<Guid, int>> ContarWhatsAppVivasPorEjecutivoAsync(
        IReadOnlyCollection<Guid> ejecutivoIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Candidatas iniciales del motor de coincidencia (§ 13.2): conversaciones vivas
    /// (<see cref="TransicionesEstadoConversacion.EstadosVivos"/>) del mismo Cliente empresarial,
    /// excluyendo <paramref name="excluirConversacionId"/>. El motor aplica la regla de visibilidad
    /// del detalle antes de elegir una candidata, así que las anclas salen de la base y no de lo que el contexto tuviera
    /// cargado: se devuelven sin rastreo, solo para leer. La consulta prescinde de Mensajes y Participantes.
    /// </summary>
    Task<IReadOnlyList<Conversacion>> ObtenerAbiertasPorClienteAsync(
        Guid clienteId, Guid excluirConversacionId, CancellationToken cancellationToken = default);

    void Agregar(Conversacion conversacion);
}

/// <summary>
/// El ancla de una conversación (Cliente empresarial o Empresa contraparte), su conexión, su versión y su estado, tal como
/// están guardados.
/// </summary>
/// <param name="Absorbida">
/// Se vinculó a otra conversación, que se quedó con sus mensajes, y desde entonces no le ha escrito nadie: lo que se enviara
/// desde ella no se vería en la de destino. No sale de la versión ni del estado: la versión cambia al vincularla, pero también
/// con cualquier otra escritura, y una Cerrada que no se vinculó no es una absorbida.
/// </param>
public sealed record AnclaGuardadaConversacion(
    Guid? ClienteEmpresarialId, Guid? EmpresaId, Guid? ConexionIntegracionId, Guid Version,
    EstadoConversacion Estado, DateTime EstadoDesdeUtc, bool Absorbida);
