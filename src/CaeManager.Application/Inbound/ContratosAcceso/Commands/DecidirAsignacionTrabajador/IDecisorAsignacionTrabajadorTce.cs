namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;

/// <summary>
/// La decisión del Tenant TCE sobre la asignación de un Trabajador del Tenant TEC a uno de sus contratos de acceso
/// (asignaciones confirmables, PR 2), por la función <c>app_inbound_tce_decidir_asignacion</c> de la migración
/// <c>AnadeDecisionAsignacionesTce</c>: la asignación es una fila del Tenant TEC y la RLS la oculta a la conexión del Tenant
/// TCE. La función toma el Tenant TCE del contexto firmado, exige la línea Inbound, bloquea el contrato, comprueba que la
/// asignación es de ese contrato y cuenta el cupo. Para confirmar una asignación nueva exige además que el contrato esté
/// por confirmar, Activo o Suspendido sin cierre real (A-6 ampliada: Cancelado, Finalizado y Rechazado quedan fuera), que la
/// Participación siga Activa y que el par Tenant TEC–Tenant TCE no esté rechazado. Rechazar no pasa por esa comprobación.
/// La auditoría la escribe quien llama, en la misma transacción.
/// <para>
/// No comprueba la capacidad, el lado de gestión, el ámbito efectivo ni la impersonación: eso lo hace el único consumidor,
/// <see cref="DecidirAsignacionTrabajadorCommandHandler"/>, antes de llamar.
/// </para>
/// </summary>
public interface IDecisorAsignacionTrabajadorTce
{
    /// <summary>
    /// Toma el bloqueo compartido de cartera de la cuenta indicada y de las cuentas de su equipo
    /// identificadas antes de bloquear. Devuelve las cuentas bloqueadas hasta el final de la transacción.
    /// Quien llama debe limitar a ellas el equipo en cada relectura del ámbito efectivo.
    /// </summary>
    Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <param name="contratoAccesoId">El contrato cuya visibilidad ya comprobó quien llama: la asignación tiene que ser suya.</param>
    /// <param name="superarCupo">La confirmación explícita de superar el cupo (D4); sin ella, superarlo no escribe.</param>
    Task<RespuestaDecisionAsignacion> DecidirAsync(
        Guid contratoAccesoId, Guid asignacionId, bool confirmar, bool superarCupo, CancellationToken cancellationToken = default);
}

/// <summary>Qué respondió la función, sin más detalle del que ella misma da. Nunca datos del Tenant TEC.</summary>
public enum RespuestaDecisionAsignacion
{
    /// <summary>Pendiente de confirmar → Confirmada, dentro del cupo o sin cupo.</summary>
    Confirmada,

    /// <summary>Pendiente de confirmar → Confirmada superando el cupo, con la confirmación explícita.</summary>
    ConfirmadaSuperandoCupo,

    /// <summary>Pendiente de confirmar → Rechazada.</summary>
    Rechazada,

    /// <summary>Confirmada → Rechazada: el Tenant TCE deja de leer los Documentos de ese Trabajador por ese contrato.</summary>
    RechazadaTrasConfirmar,

    /// <summary>Ya estaba en el estado pedido: no escribe ni fecha de nuevo.</summary>
    SinCambios,

    /// <summary>Confirmarla supera el cupo y no venía la confirmación explícita: no escribe.</summary>
    SuperaCupo,

    /// <summary>Está Rechazada y se pidió confirmarla: el rechazo no se deshace, el Tenant TEC asigna otra vez.</summary>
    YaRechazada,

    /// <summary>El Tenant TEC la retiró: ya no se decide.</summary>
    Retirada,

    /// <summary>
    /// Una sola forma para «no existe», «no es de ese contrato», «el contrato no es de este Tenant o no está vinculado»,
    /// «es de un Centro anterior del contrato» y, al confirmar, «su Trabajador está eliminado o anonimizado».
    /// La misma respuesta impide confirmar una asignación nueva con el contrato fuera de por confirmar, Activo o Suspendido
    /// sin cierre real (Cancelado, Finalizado, Rechazado), sin Participación Activa o con el par Tenant TEC–Tenant TCE rechazado.
    /// </summary>
    NoEncontrada,

    /// <summary>La función lo negó (42501): sin contexto firmado o sin la línea Inbound vigente.</summary>
    Denegado,
}
