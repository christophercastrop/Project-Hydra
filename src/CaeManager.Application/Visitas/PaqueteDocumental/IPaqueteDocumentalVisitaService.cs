using CaeManager.Application.Documentos.PaqueteDocumental;

namespace CaeManager.Application.Visitas.PaqueteDocumental;

/// <summary>
/// Genera un zip con la documentación vigente de la Empresa del Centro, de los Trabajadores
/// asistentes y de sus Empresas subcontratistas con Relación Empresarial vigente con la
/// Empresa del Centro. Lo deja adjunto en un mensaje saliente
/// automático dentro de la conversación de correo que originó la solicitud
/// — cierra "cuando se programe una visita que no es por plataforma sino
/// por correo se cree un ticket que adjunte automáticamente en un zip los
/// documentos" del pedido del usuario. El "ticket" es el propio hilo de
/// <c>Conversacion</c>, ya el registro auditable de la gestión — no se
/// introduce una entidad Ticket nueva para esto (YAGNI): <c>Visita.Origen</c>
/// ya deja constancia de que la visita nació de un correo, y este mensaje
/// automático es la respuesta operativa dentro de ese mismo hilo.
///
/// <para>
/// El zip sale hacia el Cliente empresarial, así que solo lleva documentos
/// <b>vigentes</b> y <b>uno por titular y tipo</b> (primero cobertura hasta el fin y luego emisión): ni vencidos
/// ni copias repetidas. «Vencido» es para el Centro de la Visita: si exige renovar un tipo
/// antes, manda su plazo. Un tipo del que solo hay copias vencidas no se envía y
/// queda registrado en el log. Tampoco viaja un tipo que ese Centro excluye, sea del titular que sea, ni un documento generado para
/// otro Cliente empresarial o sin firma cuando es obligatoria. Cuando hay dudas se exige confirmación
/// y se omite el adjunto automático. Detalle en <c>PaqueteDocumentalVisitaService</c>.
/// </para>
/// </summary>
public interface IPaqueteDocumentalVisitaService
{
    /// <summary>
    /// Construye el zip (<see cref="ConstruirAsync"/>), registra el acceso a cada documento sensible
    /// que contiene (DEC-36, S-B-3), lo adjunta a la conversación y guarda. El registro va antes de adjuntar y
    /// falla en cerrado: sin constancia, el paquete no sale.
    ///
    /// <para>
    /// Se decide antes de armar el zip y otra vez justo antes de cada intento de adjuntarlo, siempre con lo guardado en la
    /// base y con el alcance recalculado. La conversación tiene que existir, no haberse vinculado a otra (aunque después se
    /// reabriera), conservar el mensaje del que nació la sugerencia, estar al alcance de quien crea la Visita y conservar el Cliente empresarial, la Empresa y la conexión de <paramref name="destino"/>, aunque
    /// quien crea la Visita alcance también los nuevos. Si no, no se arma o no se adjunta, no se sigue a la conversación a la
    /// que se vinculó, se elimina el zip si ya existía y queda un aviso en el log. Que mientras tanto entrara otro correo no
    /// impide adjuntar.
    /// </para>
    ///
    /// <para>
    /// Guarda aquí, y no quien llama, para poder eliminar el zip si el guardado falla. Un choque con otra escritura en ese
    /// guardado se detecta por la versión, que se compara siempre, sea cual sea la fecha del último mensaje
    /// (<c>Conversacion.AgregarMensaje</c> la renueva): se vuelve a decidir y se reintenta una vez. Si choca de nuevo sale
    /// como excepción, y quien llama decide que no deshaga la Visita. Lo que no cambia la versión de la conversación (que se
    /// cierre la Asignación de Cartera) no se detecta entre la última decisión y el guardado.
    /// </para>
    /// </summary>
    /// <param name="visitaId">La Visita, ya guardada.</param>
    /// <param name="destino">
    /// El destino que quien llama autorizó al crear la Visita, tomado de la misma lectura con la que lo autorizó. Leerlo de
    /// nuevo para llamar aquí anularía la comparación: una reasignación hecha entre medias pasaría por autorizada.
    /// </param>
    /// <param name="cancellationToken">El de la petición.</param>
    Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default);

    /// <summary>
    /// ¿Sigue siendo <paramref name="destino"/> la Conversación que se autorizó? La misma comprobación con la que
    /// <see cref="GenerarYEnviarAsync"/> decide si adjunta, para lo demás que <c>CrearVisitaCommand</c> escribe por esa
    /// Conversación: resolver la sugerencia y publicar <c>VisitaCreadaEvent</c>. Se decide con lo guardado en la base y con el
    /// alcance recalculado, no con lo que el circuito tenía cargado: existe, no se vinculó a otra, la alcanza quien crea la
    /// Visita y conserva el Cliente empresarial, la Empresa y la conexión autorizados, aunque alcance también los nuevos.
    /// Devuelve el motivo para no usarlo, apto para el log (sin datos personales), o null si se puede usar. Antes de resolver
    /// la sugerencia, un motivo impide crear la Visita, salvo que quien la crea no alcance la Conversación ni antes ni después:
    /// entonces la Visita nace sin sugerencia. Con la Visita ya guardada, solo impide que se escriba en la Conversación. Lo que
    /// cambie después de esta respuesta lo detecta quien escribe, comparando la versión al guardar
    /// (<c>VisitaCreadaEvent.VersionConversacion</c>), con los mismos límites que <see cref="GenerarYEnviarAsync"/>.
    ///
    /// <para>
    /// Si lo guardado difiere de <paramref name="destino"/>, deja cargada en el contexto la Conversación que hoy tiene el mensaje
    /// de origen, tal como está guardada: un intento posterior del mismo circuito decide con lo actual en vez de volver a
    /// rechazar. No toca una Conversación con cambios sin guardar, que se sigue rechazando mientras los tenga, ni el resto del
    /// contexto.
    /// </para>
    /// </summary>
    Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default);

    /// <summary>
    /// Construye el zip con la misma selección que <see cref="GenerarYEnviarAsync"/>
    /// (vigentes, uno por titular y tipo, nunca vencidos) sin adjuntarlo a ninguna
    /// conversación. Lo usa la descarga manual de un Centro gestionado por correo (P1-X1).
    /// Decisión del 2026-12-07: la documentación de Trabajadores se limita a los vinculados a la Visita
    /// que cumplen la comprobación de Empresa del Centro (<see cref="TrabajadoresAdmisiblesEnVisita.DeLaEmpresa"/>),
    /// con independencia de la Asignación de Cartera, y la de Empresa, a la Empresa del Centro y a las Subcontratas de esos
    /// Trabajadores. Quien lo llame comprueba antes la autorización
    /// sobre la Visita, incluido el acceso de gestión al Centro. Registra el acceso a cada
    /// documento de <see cref="PaqueteDocumentalZip.Documentos"/> que sea sensible antes de devolver el paquete;
    /// si el registro falla, no lo devuelve. Null si no hay nada que empaquetar o el Centro no requiere
    /// gestión CAE.
    /// <para>
    /// Aplica los mismos topes que el paquete de una Empresa. Por encima no registra ningún acceso ni entrega nada: lanza
    /// <c>PaqueteDocumentalDemasiadoGrandeException</c> por número de archivos, antes de abrir ninguno, o
    /// <c>PaqueteDocumentalDemasiadoPesadoException</c> por el tamaño del zip. La descarga y «Enviar por correo» lo responden
    /// como un error explicado; en el envío automático sale de <see cref="GenerarYEnviarAsync"/> como cualquier otro fallo de
    /// armado, y quien llama conserva la Visita y lo deja en el log.
    /// </para>
    /// <para>
    /// Un documento cuyo archivo no se puede abrir no impide el paquete: sale con los demás y <see cref="PaqueteDocumentalZip.Fuera"/>
    /// dice cuál es (decisión de Chris, 2026-12-26). Si no se abre ninguno, lanza <c>PaqueteDocumentalSinArchivosException</c>.
    /// </para>
    /// </summary>
    /// <param name="visitaId">La Visita.</param>
    /// <param name="conIndiceDeNoIncluidos">
    /// La descarga incluye los avisos de archivos ilegibles y de cobertura insuficiente dentro del ZIP.
    /// </param>
    /// <param name="cancellationToken">El de la petición.</param>
    /// <param name="confirmarFirmasAsync">En descarga HTTP se verifica la revisión antes de contar aperturas.
    /// Si no se acepta, devuelve null sin entregar el ZIP.</param>
    Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
        Func<RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default);

    // Solo para comparar dentro del comando de envío. La entrega exige registrar después el lote aceptado.
    internal Task<PaqueteDocumentalZip?> RearmarParaCompararAsync(Guid visitaId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("El servicio no admite la comparación interna de paquetes.");

    /// <summary>
    /// Lo que <see cref="ConstruirAsync"/> deja fuera por tener solo copias vencidas, también para el plazo del Centro de la
    /// Visita, o solo copias hechas para otro Cliente empresarial, con la misma selección: quien envía el paquete lo ve antes (decisión de
    /// Chris, 2026-12-26: «dejar fuera y señalar como vencido»). También anticipa qué copias no acreditan cobertura hasta el fin.
    /// No enumera personas ni archivos ilegibles. No abre archivos ni registra accesos. Quien lo llame comprueba antes la autorización sobre la
    /// Visita, como en <see cref="ConstruirAsync"/>.
    /// </summary>
    Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default);
}

/// <summary>Un documento de un titular que no viaja: vencido, hecho para otro Cliente empresarial o con un archivo que no se puede abrir.</summary>
public record DocumentoFueraDelPaquete(string TipoDocumento, string Titular);

/// <summary>Un documento que entró de verdad en el zip (su archivo se pudo abrir).</summary>
public record DocumentoEnPaquete(Guid DocumentoId, Guid TipoDocumentoId);

public record PaqueteDocumentalZip(
    string NombreArchivo,
    byte[] Contenido,
    IReadOnlyList<DocumentoEnPaquete> Documentos,
    string CentroNombre,
    DateOnly FechaInicio,
    DateOnly FechaFin,
    LoQueNoViaja Fuera)
{
    public RevisionFirmas? Revision { get; init; }
}

/// <summary>Qué dejó fuera un paquete al armarlo, para decírselo a quien lo envía.</summary>
/// <param name="Personas">Vinculados a la Visita que no son de la Empresa del Centro ni de una Subcontrata suya con relación vigente.</param>
/// <param name="Vencidos">Lo que solo tiene copias vencidas.</param>
/// <param name="SinArchivo">Lo que está vigente y cuyo archivo no se pudo abrir.</param>
/// <param name="HechosParaOtroCliente">Lo que solo tiene copias generadas para otro Cliente empresarial: falta la del Centro de la Visita.</param>
public sealed record LoQueNoViaja(
    IReadOnlyList<string> Personas, IReadOnlyList<DocumentoFueraDelPaquete> Vencidos, IReadOnlyList<DocumentoFueraDelPaquete> SinArchivo,
    IReadOnlyList<DocumentoFueraDelPaquete> HechosParaOtroCliente)
{
    /// <summary>Estas copias sí viajan, pero no consta que cubran hasta el último día.</summary>
    public IReadOnlyList<DocumentoFueraDelPaquete> SinCoberturaHastaElFin { get; init; } = [];
}
