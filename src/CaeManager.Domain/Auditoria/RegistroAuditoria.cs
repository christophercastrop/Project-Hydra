using CaeManager.Domain.Common;

namespace CaeManager.Domain.Auditoria;

/// <summary>
/// Registro de un cambio sobre una entidad de dominio. Lo escribe el
/// interceptor de EF Core en Infrastructure en cada SaveChanges — nunca se
/// crea manualmente desde Application (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Auditoría y
/// soft delete").
/// </summary>
public class RegistroAuditoria : EntidadConTenant
{
    /// <summary>
    /// Acción de una <b>lectura</b> de un dato cifrado en reposo (credenciales de
    /// plataformas externas), no de un cambio: Project-Hydra-Negocio/tecnico/ARCHITECTURE.md § Datos sensibles
    /// — «queda registrado en auditoría como acceso a dato sensible». La fila
    /// nunca lleva el dato: <see cref="DatosAntes"/> va vacío y <see cref="DatosDespues"/>
    /// también, salvo cuando una misma fila guarda más de un dato sensible y hay que
    /// distinguir cuál se leyó: entonces lleva solo su nombre, <c>{"DatoLeido":"Usuario"}</c>
    /// o <c>{"DatoLeido":"Contrasena"}</c>, nunca su valor. La escribe
    /// <c>IRegistroAccesoDatoSensibleService</c>, no el interceptor, que solo ve cambios.
    /// </summary>
    public const string AccionAccesoDatoSensible = "AccesoDatoSensible";

    /// <summary>
    /// Acción de una <b>exportación</b> a Excel de un listado con datos personales
    /// (hoy, el de Trabajadores, que lleva el DNI): una fila por descarga, no por
    /// Trabajador. <see cref="EntidadId"/> va vacío —no hay una fila concreta— y
    /// <see cref="DatosDespues"/> lleva cuántas filas salieron y con qué criterios,
    /// nunca los datos exportados. La escribe <c>IRegistroExportacionService</c>.
    /// Con <see cref="EntidadTipo"/> <c>Mensaje</c> es la salida de un correo: una fila por
    /// envío, con los adjuntos como filas y los destinatarios enmascarados.
    /// </summary>
    public const string AccionExportacion = "Exportacion";

    /// <summary>
    /// Acción de una <b>restauración</b>: deshacer una acción reciente devolviendo los
    /// valores exactos previos. La escribe el interceptor (no un servicio aparte) a
    /// petición de la entidad, vía <see cref="IAccionAuditoriaPropia"/>, así que es
    /// atómica con el cambio. <see cref="DatosAntes"/> y <see cref="DatosDespues"/>
    /// llevan lo que se sobrescribió y lo que se devolvió.
    /// </summary>
    public const string AccionRestaurado = "Restaurado";

    /// <summary>
    /// Acción del <b>cambio de contexto con éxito</b> a un Tenant (D-6 b, R-2): se registra solo en el Tenant de
    /// destino y nunca nombra el Tenant seleccionado antes. <see cref="EntidadId"/> es el Tenant de destino.
    /// </summary>
    public const string AccionCambioDeContexto = "CambioDeContexto";

    /// <summary>
    /// Acción del <b>comando rechazado por pestaña obsoleta</b> (D-6 b, R-2): la selección con la que pintó la
    /// pestaña ya no era la vigente. <see cref="DatosDespues"/> lleva el comando y el motivo, nunca su contenido.
    /// El valor cabe en la columna <c>Accion</c> (varchar(20)).
    /// </summary>
    public const string AccionComandoRechazadoPorContextoObsoleto = "ComandoObsoleto";

    /// <summary>
    /// Acción de la <b>emisión de un enlace de activación</b> para una cuenta que sigue
    /// pendiente de activación, sea el del alta o un reenvío. El enlace es una credencial
    /// al portador, así que cada emisión deja fila propia sobre la cuenta afectada. La
    /// escribe el interceptor a petición de la cuenta, vía <see cref="IAccionAuditoriaPropia"/>,
    /// en la misma escritura que cambia su sello de seguridad —lo que deja sin valor los
    /// enlaces anteriores—. La fila nunca lleva el enlace ni el sello.
    /// </summary>
    public const string AccionActivacionEmitida = "ActivacionEmitida";

    /// <summary>
    /// Acción de la <b>corrección del correo</b> de una cuenta que sigue pendiente de
    /// activación (un alta con la dirección mal escrita). <see cref="DatosAntes"/> y
    /// <see cref="DatosDespues"/> llevan el correo anterior y el nuevo. La misma
    /// escritura cambia el sello de seguridad —los enlaces enviados a la dirección
    /// anterior dejan de valer— y va seguida de la emisión de un enlace nuevo a la
    /// dirección corregida, así que esta fila es también el rastro de esa emisión.
    /// La escribe el interceptor a petición de la cuenta, vía <see cref="IAccionAuditoriaPropia"/>.
    /// </summary>
    public const string AccionCorreoCorregido = "CorreoCorregido";

    /// <summary>
    /// Acciones de negocio del <b>contrato de acceso Inbound</b> (plan backend Inbound § 7, tarjeta 45): la ampliación de
    /// su vigencia, su baja antes de empezar (D-21), su finalización y el cambio de sus condiciones (tipo, propia
    /// actividad, nivel máximo de subcontrata y cupos con su motivo). Las escribe el interceptor a petición del contrato,
    /// vía <see cref="IAccionAuditoriaPropia"/>, con los valores de antes y de después como cualquier modificación.
    /// </summary>
    public const string AccionRenovado = "Renovado";

    /// <inheritdoc cref="AccionRenovado"/>
    public const string AccionCancelado = "Cancelado";

    /// <inheritdoc cref="AccionRenovado"/>
    public const string AccionFinalizado = "Finalizado";

    /// <inheritdoc cref="AccionRenovado"/>
    public const string AccionCondicionesFijadas = "CondicionesFijadas";

    /// <summary>
    /// Revocación de una capacidad del Tenant (<c>ConcesionCapacidadTenant</c>, decisión D-3 del 2026-11-15). La
    /// concesión queda como «Creado»; la revocación, con esta acción. Las escribe el interceptor a petición de la
    /// concesión, vía <see cref="IAccionAuditoriaPropia"/>.
    /// </summary>
    public const string AccionCapacidadRevocada = "CapacidadRevocada";

    /// <summary>
    /// Transiciones de una <c>SolicitudDerechoInteresado</c> (#2002): el registro queda como «Creado» y cada paso
    /// posterior con su propia acción, escrita por el interceptor a petición de la solicitud, vía
    /// <see cref="IAccionAuditoriaPropia"/>, con el actor real del guardado.
    /// </summary>
    public const string AccionIdentidadVerificada = "IdentidadVerificada";

    /// <inheritdoc cref="AccionIdentidadVerificada"/>
    public const string AccionTramitacionIniciada = "TramitacionIniciada";

    /// <inheritdoc cref="AccionIdentidadVerificada"/>
    public const string AccionPlazoProrrogado = "PlazoProrrogado";

    /// <inheritdoc cref="AccionIdentidadVerificada"/>
    public const string AccionSolicitudResuelta = "SolicitudResuelta";

    /// <inheritdoc cref="AccionIdentidadVerificada"/>
    public const string AccionSolicitudDenegada = "SolicitudDenegada";

    /// <summary>
    /// Acción de la <b>confirmación del aviso de posible correo no recuperado</b> de un buzón de Microsoft 365 (issue
    /// #2124): un usuario autorizado da el aviso por revisado y la marca del hueco se limpia sin recuperar el correo. La
    /// escribe el interceptor a petición de la conexión, vía <see cref="IAccionAuditoriaPropia"/>, con el Actor real, el
    /// Usuario simulado si lo hay y la fecha; <see cref="DatosAntes"/> lleva la marca reconocida.
    /// </summary>
    public const string AccionHuecoReconocido = "HuecoReconocido";

    /// <summary>
    /// Acciones de negocio de una <c>CredencialAcceso</c> de Inbound (plan de control de acceso físico, AF-09): la emisión
    /// queda como «Creado»; regenerar (la serie anterior deja de valer) y revocar, con su acción propia, escrita por el
    /// interceptor a petición de la credencial vía <see cref="IAccionAuditoriaPropia"/>. Seguimiento
    /// declarado del plan: la emisión y el registro de una entrada con acción propia, y la traza agregada de comprobar; el
    /// registro de una entrada es hoy una fila de la bitácora de ingresos, no una modificación de la credencial.
    /// </summary>
    public const string AccionCredencialRegenerada = "CredencialRegenerada";

    /// <inheritdoc cref="AccionCredencialRegenerada"/>
    public const string AccionCredencialRevocada = "CredencialRevocada";

    /// <summary>
    /// El Administrador del Tenant TEC acepta un contrato de acceso que un Tenant TCE le dejó Pendiente de confirmar
    /// (B-09b). La transición la hace la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_decidir_contrato</c>, que
    /// no escribe auditoría ni la puede escribir el interceptor (el contrato es del Tenant TCE y no pasa por EF): la fila
    /// la escribe la Application en el Tenant TEC, en la misma transacción que la transición, con el Actor real, el
    /// Usuario simulado si lo hubiera y la vía. <see cref="EntidadId"/> es el contrato de acceso, de otro Tenant.
    /// </summary>
    public const string AccionContratoAceptado = "ContratoAceptado";

    /// <summary>Como <see cref="AccionContratoAceptado"/>, para el rechazo, que es final (<c>TR_ContratosAcceso_RechazoFinal</c>).</summary>
    public const string AccionContratoRechazado = "ContratoRechazado";

    public string EntidadTipo { get; private set; } = string.Empty;
    public Guid EntidadId { get; private set; }
    public string Accion { get; private set; } = string.Empty;
    public string? DatosAntes { get; private set; }
    public string? DatosDespues { get; private set; }

    /// <summary>
    /// Quien figura como autor del cambio. Durante una impersonación es el
    /// usuario <b>simulado</b>: es lo que hay que mirar para responder "¿qué
    /// se hizo en nombre de Juan?".
    /// </summary>
    public Guid? UsuarioId { get; private set; }

    /// <summary>
    /// Quien estaba realmente detrás del teclado. Coincide con
    /// <see cref="UsuarioId"/> salvo durante una impersonación, y es lo que
    /// hace que una acción hecha simulando a alguien sea distinguible a
    /// posteriori de una que hizo esa persona (ADR-011 § 8.4).
    ///
    /// Nulo en las filas anteriores a esta columna y en los guardados sin
    /// identidad resuelta (jobs de fondo, seeders). Ese nulo no dice si detrás
    /// había una persona sin identificar o una máquina: eso lo responde
    /// <see cref="TipoActor"/>.
    /// </summary>
    public Guid? ActorRealUsuarioId { get; private set; }

    /// <summary>
    /// Desde dónde se operaba. Nulo solo en las filas históricas, que se leen
    /// como <c>Normal</c>.
    /// </summary>
    public TipoViaAccesoAuditoria? ViaAcceso { get; private set; }

    /// <summary>La fila que ampara la vía: la operación delegada o la sesión privilegiada.</summary>
    public Guid? ViaAccesoId { get; private set; }

    /// <summary>
    /// Qué clase de actor provocó el cambio: una persona, la propia plataforma o
    /// un tercero con clave de API. Eje <b>ortogonal</b> a
    /// <see cref="ViaAcceso"/> — ver <see cref="TipoActorAuditoria"/>.
    ///
    /// No anulable, con <c>Desconocido</c> en las filas anteriores a esta
    /// columna: para ellas no se infiere nada retroactivamente. Lo fija el
    /// interceptor a partir de <c>ActorAuditoria.ResolverTipoActor()</c>, que es
    /// la única regla que lo decide.
    /// </summary>
    public TipoActorAuditoria TipoActor { get; private set; }

    public DateTime FechaUtc { get; private set; }

    private RegistroAuditoria()
    {
    }

    public RegistroAuditoria(
        string entidadTipo,
        Guid entidadId,
        string accion,
        string? datosAntes,
        string? datosDespues,
        Guid? usuarioId,
        // OBLIGATORIO, y por eso va antes de los opcionales (C# no admite un
        // parámetro requerido detrás de uno con valor por defecto). Con un
        // defecto, un llamador nuevo que olvidara pasarlo escribiría
        // `Desconocido` sin que nada lo señalara — justo el hueco que este eje
        // existe para cerrar. Una fila sintética de test que de verdad no sabe
        // quién actuó lo dice de forma explícita con `TipoActorAuditoria.Desconocido`.
        TipoActorAuditoria tipoActor,
        Guid? actorRealUsuarioId = null,
        TipoViaAccesoAuditoria? viaAcceso = null,
        Guid? viaAccesoId = null)
    {
        EntidadTipo = entidadTipo;
        EntidadId = entidadId;
        Accion = accion;
        DatosAntes = datosAntes;
        DatosDespues = datosDespues;
        UsuarioId = usuarioId;
        ActorRealUsuarioId = actorRealUsuarioId;
        ViaAcceso = viaAcceso;
        ViaAccesoId = viaAccesoId;
        TipoActor = tipoActor;
        FechaUtc = DateTime.UtcNow;
    }
}
