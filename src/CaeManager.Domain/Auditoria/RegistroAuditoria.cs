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

    /// <summary>El buzón ha aceptado una prioridad o una reclamación tras la autorización de salida.</summary>
    public const string AccionSalidaAceptada = "SalidaAceptada";

    /// <summary>El proveedor pudo aceptar el correo, pero no confirmó la entrega.</summary>
    public const string AccionSalidaSinConfirmar = "SalidaSinConfirmar";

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
    /// Acción de <b>levantar el bloqueo temporal</b> por intentos fallidos de una cuenta antes de que venza solo.
    /// <see cref="DatosAntes"/> lleva hasta cuándo duraba. Distinta de reactivar una cuenta desactivada, que queda como
    /// «Modificado». La escribe el interceptor a petición de la cuenta, vía <see cref="IAccionAuditoriaPropia"/>.
    /// </summary>
    public const string AccionCuentaDesbloqueada = "CuentaDesbloqueada";

    /// <summary>
    /// Acciones de negocio del <b>contrato de acceso Inbound</b> (plan backend Inbound § 7, tarjeta 45): la ampliación de
    /// su vigencia, su suspensión y reanudación, su baja antes de empezar (D-21), su finalización y el cambio de sus condiciones (tipo, propia
    /// actividad, nivel máximo de subcontrata y cupos con su motivo). Las escribe el interceptor a petición del contrato,
    /// vía <see cref="IAccionAuditoriaPropia"/>, con los valores de antes y de después como cualquier modificación.
    /// </summary>
    public const string AccionRenovado = "Renovado";

    /// <summary>
    /// La Plataforma CAE de un acceso ha cambiado: va en el acceso y en cada acreditación que vuelve a Pendiente de
    /// subir, con el estado anterior.
    /// </summary>
    public const string AccionPlataformaCambiada = "PlataformaCambiada";

    /// <summary>La Plataforma CAE de un acceso estaba mal puesta y se ha corregido: lo anotado se conserva.</summary>
    public const string AccionPlataformaCorregida = "PlataformaCorregida";

    /// <inheritdoc cref="AccionRenovado"/>
    public const string AccionSuspendido = "Suspendido";

    /// <inheritdoc cref="AccionRenovado"/>
    public const string AccionReanudado = "Reanudado";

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
    /// Acciones de negocio de una <c>CredencialAcceso</c> de Inbound (plan de control de acceso físico, AF-09; plan backend
    /// Inbound completo, O0-1): la emisión, con <see cref="AccionCredencialEmitida"/> en lugar de «Creado», vía
    /// <see cref="IAccionAuditoriaAlta"/>. Regenerar y revocar dejan cada una su acción propia vía
    /// <see cref="IAccionAuditoriaPropia"/>. Las escribe el interceptor, con la instantánea del Trabajador enmascarada.
    /// </summary>
    public const string AccionCredencialEmitida = "CredencialEmitida";

    /// <inheritdoc cref="AccionCredencialEmitida"/>
    public const string AccionCredencialRegenerada = "CredencialRegenerada";

    /// <inheritdoc cref="AccionCredencialEmitida"/>
    public const string AccionCredencialRevocada = "CredencialRevocada";

    /// <summary>
    /// El registro de una entrada o de una salida en la bitácora de control de acceso físico (<c>RegistroAcceso</c>, O0-1):
    /// el alta de la fila lleva esta acción en lugar de «Creado», vía <see cref="IAccionAuditoriaAlta"/>, con el nombre del
    /// Trabajador enmascarado. La escribe el interceptor, con el Actor real de quien registra en la portería.
    /// </summary>
    public const string AccionEntradaRegistrada = "EntradaRegistrada";

    /// <inheritdoc cref="AccionEntradaRegistrada"/>
    public const string AccionSalidaRegistrada = "SalidaRegistrada";

    /// <summary>Rectificación de una entrada en la bitácora de control de acceso físico.</summary>
    public const string AccionEntradaRectificada = "EntradaRectificada";

    /// <summary>
    /// La <b>comprobación</b> de una credencial de acceso físico en un Centro (<c>ComprobarCredencialQuery</c>, O0-1): una
    /// lectura, así que no la escribe el interceptor sino el propio handler, una fila por comprobación admitida (con
    /// capacidad y en un Centro que se puede operar), sea cual sea su resultado; la denegación no escribe fila.
    /// <see cref="EntidadTipo"/> es <see cref="EntidadTipoComprobacionCredencial"/> (no el de la credencial ni el del Centro:
    /// la fila no es del historial de ninguno de los dos), <see cref="EntidadId"/> el Centro y <see cref="DatosDespues"/> solo
    /// el resultado, <c>{"Resultado":"Autorizado"}</c>, más la marca <c>"SoloSalida":true</c> cuando la comprobación no vale
    /// para entrar pero ofrece la salida de una entrada abierta (O0-3b): esa comprobación mostró el nombre y el DNI
    /// parcial, y la que no vale sin más no muestra nada, así que la fila tiene que distinguirlas. Nunca el token, la credencial, el Trabajador ni su
    /// nombre o documento.
    /// Es una fila por comprobación, con el actor y la hora (decisión del 2026-11-25, que sustituye a la traza agregada que
    /// pedía AF-09); por la hora y el Centro se puede cruzar con la entrada que registre la portería, y así se avisa al DPD.
    /// </summary>
    public const string AccionCredencialComprobada = "CredencialComprobada";

    /// <inheritdoc cref="AccionCredencialComprobada"/>
    public const string EntidadTipoComprobacionCredencial = "ComprobacionCredencialAcceso";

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

    /// <summary>
    /// El Gestor CAE del Tenant TCE confirma la asignación de un Trabajador del Tenant TEC a su contrato de acceso
    /// (asignaciones confirmables, PR 2). La transición la hace la función <c>SECURITY DEFINER</c>
    /// <c>app_inbound_tce_decidir_asignacion</c> sobre una fila del Tenant TEC, que no guarda quién decidió (P-4): la fila de
    /// auditoría la escribe la Application en el Tenant TCE, en la misma transacción, con el Actor real y la vía.
    /// <see cref="EntidadId"/> es la asignación, de otro Tenant.
    /// </summary>
    public const string AccionAsignacionConfirmada = "AsignacionConfirmada";

    /// <summary>Como <see cref="AccionAsignacionConfirmada"/>, para el rechazo, también después de confirmar.</summary>
    public const string AccionAsignacionRechazada = "AsignacionRechazada";

    /// <summary>
    /// El Tenant TCE da de alta un Trabajador en el Tenant TEC de un contrato de acceso suyo (Chris, 2026-12-24). La escribe
    /// <c>app_inbound_tce_alta_trabajador</c> en la misma transacción y en los dos Tenants: con los valores y sin usuario en el
    /// Tenant TEC, y con la persona y solo los nombres de los campos en el Tenant TCE.
    /// </summary>
    public const string AccionAltaPorCliente = "AltaPorCliente";

    /// <summary>Como <see cref="AccionAltaPorCliente"/>, para la corrección (<c>app_inbound_tce_corregir_trabajador</c>).</summary>
    public const string AccionCorreccionPorCliente = "CorreccionPorCliente";

    /// <summary>
    /// El Tenant TCE envió un documento de identidad y la ficha no se guardó. Sin el documento ni el Trabajador. Las filas
    /// del Tenant TCE son también el contador del límite de intentos.
    /// </summary>
    public const string AccionTrabajadorNoGuardado = "TrabajadorNoGuardado";

    /// <summary>
    /// Un Gestor CAE cerró a mano una decisión de validación que ya no podía aplicarse nunca. El descarte automático de la misma
    /// decisión es «Modificado». Las dos siguientes son el mismo cierre por otra causa: la acción es lo que la guarda.
    /// </summary>
    public const string AccionDecisionCerrada = "DecisionCerrada";

    /// <summary>Como <see cref="AccionDecisionCerrada"/>, porque la autorización de lectura no estaba vigente.</summary>
    public const string AccionDecisionCerradaSinLectura = "CerradaSinLectura";

    /// <summary>Como <see cref="AccionDecisionCerrada"/>, porque el archivo no se pudo leer o copiar.</summary>
    public const string AccionDecisionCerradaSinArchivo = "CerradaSinArchivo";

    /// <summary>Aceptación de la salida de una copia cuya firma no se puede comprobar por completo.</summary>
    public const string AccionSalidaConfirmada = "SalidaConfirmada";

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

    /// <summary>La salida se fecha justo antes de entregar el correo, aunque el proveedor responda tras una baja.</summary>
    public static RegistroAuditoria SalidaMensaje(
        DateTime salidaUtc, bool confirmada, string datos, Guid? usuarioId, TipoActorAuditoria tipoActor,
        Guid? actorRealUsuarioId, TipoViaAccesoAuditoria viaAcceso, Guid? viaAccesoId) =>
        new(nameof(Comunicaciones.Mensaje), Guid.Empty, confirmada ? AccionSalidaAceptada : AccionSalidaSinConfirmar,
            null, datos, usuarioId, tipoActor, actorRealUsuarioId, viaAcceso, viaAccesoId)
        {
            FechaUtc = salidaUtc,
        };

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
