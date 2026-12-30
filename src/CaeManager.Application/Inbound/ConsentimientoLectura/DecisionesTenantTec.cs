using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>Lo que respondió la base al decidir un contrato de acceso Pendiente de confirmar.</summary>
public enum ResultadoDecisionContratoTec
{
    /// <summary>Pendiente de confirmar → Activo.</summary>
    Aceptado,

    /// <summary>Pendiente de confirmar → Rechazado. Es final: ni la base ni la aplicación lo deshacen.</summary>
    Rechazado,

    /// <summary>
    /// La función devolvió NULL. El contrato no existe o ya no está Pendiente de confirmar, el Tenant TEC del contexto
    /// no tiene una Participación visible, el Tenant TCE no tiene la línea Inbound vigente (DN-7) o, al aceptar,
    /// el par Tenant TEC–Tenant TCE está rechazado (regla n.º 2, R1-05). No cambió nada.
    /// Además de la Participación visible, se sigue exigiendo que <c>TenantContratistaId</c> del contrato identifique
    /// al Tenant TEC del contexto. El disparador <c>TR_ParticipacionesContratoAcceso_TenantContratista</c> impide que
    /// ese identificador difiera entre el contrato y la Participación de la Empresa contratista.
    /// </summary>
    NadaQueDecidir,

    /// <summary>
    /// La base respondió 42501: el usuario del contexto firmado no es Administrador con cuenta del propio Tenant TEC (por
    /// ejemplo, quien lo administra por encargo o un Operador CAE externo). Falla cerrado; no se «arregla» aquí.
    /// </summary>
    DenegadoPorLaBase,

    /// <summary>El contrato visible sigue pendiente de aclarar la propia actividad. No se ha modificado.</summary>
    PropiaActividadPendiente,
}

/// <summary>
/// Lo que el Administrador del Tenant TEC decide sobre un contrato de acceso. <see cref="SinDecidir"/> es el valor por
/// defecto a propósito: rechazar es final, así que ninguna petición incompleta puede acabar en un rechazo.
/// </summary>
public enum DecisionContratoTec
{
    SinDecidir = 0,
    Aceptar = 1,
    Rechazar = 2,
}

/// <summary>
/// Acepta o rechaza un contrato de acceso del Tenant TCE que está Pendiente de confirmar, por la función
/// <c>SECURITY DEFINER</c> <c>app_inbound_tec_decidir_contrato(uuid, boolean)</c> (migración
/// <c>AnadeAsignacionYCorteLecturaInbound</c>): el contrato vive en el Tenant TCE y RLS lo oculta, como debe, a la conexión
/// del Tenant TEC. La función toma el Tenant TEC y el usuario del contexto firmado y repite la autoridad (Administrador del
/// Tenant TEC). No escribe auditoría: la escribe quien llama, en la misma transacción.
/// </summary>
public interface IDecisorContratoAccesoTec
{
    Task<ResultadoDecisionContratoTec> DecidirAsync(Guid contratoAccesoId, bool aceptar, CancellationToken cancellationToken = default);
}

/// <summary>
/// Errores de negocio de lo que decide el Tenant TEC sobre los contratos de acceso, la confirmación del par y las
/// asignaciones de sus Trabajadores (B-09b, PR 2). Los ve el Administrador del Tenant TEC: sin jerga interna. Deuda
/// terminológica: «cliente» a secas es aquí el Tenant TCE (el Cliente empresarial de la Relación Empresarial), como en
/// <see cref="ConsentimientoLecturaErrores"/>.
/// </summary>
public static class DecisionesTenantTecErrores
{
    /// <summary>Bajo impersonación o con una Sesión Privilegiada de plataforma no se decide nada en nombre del Tenant TEC.</summary>
    public static readonly Error SinActuarEnNombreDeOtro = Error.Crear(
        "DecisionesTenantTec.SinActuarEnNombreDeOtro",
        "Esta decisión solo la puede tomar el Administrador de la organización con su propia cuenta, no en nombre de otra persona ni desde un acceso de soporte.");

    /// <summary>
    /// Application y la base exigen una cuenta Administrador del propio Tenant TEC (B9-2): ni la Asignación de Operación
    /// de un Operador CAE externo ni el encargo de administración bastan, tampoco el pleno.
    /// </summary>
    public static readonly Error SoloAdministradorConCuentaPropia = Error.Crear(
        "DecisionesTenantTec.SoloAdministradorConCuentaPropia",
        "Solo un Administrador con cuenta en esta organización puede decidir sobre los contratos de acceso y sus trabajadores.");

    /// <summary>El límite de Trabajadores impide asignar al Centro; el alta del Trabajador no depende de él.</summary>
    public static Error LimiteAlcanzado(bool deSubcontratista) => Error.Crear(
        deSubcontratista ? "DecisionesTenantTec.LimiteDeSubcontratistaAlcanzado" : "DecisionesTenantTec.LimiteAlcanzado",
        (deSubcontratista
            ? "Se supera el límite de Trabajadores de esa subcontratista en este contrato de acceso."
            : "Se supera el límite de Trabajadores de tu empresa en este contrato de acceso, que cuenta también a los de una subcontratista que no figura en él.")
        + " No se puede asignar a nadie más a ese Centro hasta que quede una plaza.");

    /// <summary>Un único error para «no existe», «no está vinculado contigo» y «es de otro»: la respuesta no sirve de oráculo.</summary>
    public static readonly Error ContratoNoEncontrado = Error.Crear(
        "DecisionesTenantTec.ContratoNoEncontrado", "No encontramos este contrato de acceso entre los tuyos.");

    public static readonly Error PropiaActividadPendiente = Error.Crear(
        "DecisionesTenantTec.PropiaActividadPendiente",
        "El Cliente debe aclarar la propia actividad antes de que puedas aceptar el contrato.");

    public static readonly Error ContratoNoPendiente = Error.Crear(
        "DecisionesTenantTec.ContratoNoPendiente",
        "Este contrato de acceso ya no espera tu respuesta: ya se aceptó, se rechazó (un rechazo no se puede deshacer) o se dio de baja.");

    /// <summary>
    /// Regla n.º 2 (R1-05): con el par Tenant TEC–Tenant TCE rechazado no se acepta un contrato suelto; antes se confirma el
    /// par. El texto es el de la pantalla («McConfirmaAntes»), que es la que lo muestra; «Cliente» es su etiqueta heredada para
    /// el Tenant TCE (deuda terminológica, como el resto de esta clase).
    /// </summary>
    public static readonly Error ConfirmaAntesAlCliente = Error.Crear(
        "DecisionesTenantTec.ConfirmaAntesAlCliente", "Confirma antes al Cliente.");

    public static readonly Error YaDecidido = Error.Crear(
        "DecisionesTenantTec.YaDecidido", "Ya tomaste esta misma decisión sobre este cliente.");

    /// <summary>La carrera de dos decisiones sobre el mismo par: la que pierde no sabe cuál quedó, así que no afirma ninguna.</summary>
    public static readonly Error DecididoALaVez = Error.Crear(
        "DecisionesTenantTec.DecididoALaVez", "Alguien de tu organización decidió sobre este cliente a la vez: vuelve a cargar la página.");

    public static readonly Error DecisionSinIndicar = Error.Crear(
        "DecisionesTenantTec.DecisionSinIndicar", "Indica si aceptas o rechazas el contrato de acceso.");

    /// <summary>
    /// El contrato está vinculado, pero hoy no admite asignaciones: está en un estado terminal (Finalizado, Cancelado,
    /// Rechazado o con cierre real) o el Tenant TEC ya no tiene en él una Participación Activa (<see cref="AsignacionTrabajadoresTec"/>).
    /// </summary>
    public static readonly Error ContratoNoAdmiteAsignaciones = Error.Crear(
        "DecisionesTenantTec.ContratoNoAdmiteAsignaciones",
        "Este contrato de acceso no admite asignaciones ahora: vuelve a cargar la página.");
    public static readonly Error CentroNoEsDelContrato = Error.Crear(
        "DecisionesTenantTec.CentroNoEsDelContrato",
        "El centro de trabajo ya no es el de este contrato de acceso: vuelve a cargar la página.");

    public static readonly Error YaAsignado = Error.Crear(
        "DecisionesTenantTec.YaAsignado", "Este trabajador ya está asignado a este contrato de acceso.");

    /// <summary>Un único error para «no existe» y «es de otro Tenant».</summary>
    public static readonly Error AsignacionNoEncontrada = Error.Crear(
        "DecisionesTenantTec.AsignacionNoEncontrada", "No encontramos esta asignación.");

    public static readonly Error YaRetirada = Error.Crear(
        "DecisionesTenantTec.YaRetirada", "Esta asignación ya estaba retirada.");

    public static Error Invalido(string mensaje) => Error.Crear("DecisionesTenantTec.Invalido", mensaje);
}

/// <summary>
/// La autoridad de los Commands del Tenant TEC de B-09b, PR 2, en este orden y antes de leer nada. Asignar, retirar y decidir
/// (el par o un contrato) la repiten al final, antes de confirmar:
/// <list type="number">
/// <item>la capacidad ParticipanteTec de <see cref="IAutorizacionInbound"/> (DN-2);</item>
/// <item>ninguna Sesión Privilegiada de plataforma, revalidada (<see cref="ISesionPrivilegiadaActual.RevalidarAsync"/>, que
/// es la que vale en un punto de mutación), y ninguna impersonación (Usuario simulado distinto del Actor real). Ya las niega
/// <c>AutorizacionEscrituraBehavior</c> y el rol efectivo nulo del plano 3; aquí se repite porque decidir por el Tenant TEC
/// no se hace nunca en nombre de otro;</item>
/// <item>el rol efectivo Administrador (<see cref="AutorizacionLecturaAutoridad"/>) con usuario resuelto;</item>
/// <item>una cuenta Administrador del propio Tenant TEC
/// (<see cref="AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync"/>; decisión de Chris del 2026-12-03,
/// B9-2): ni el Administrador de un Operador CAE externo que opera el Tenant por Asignación de Operación, ni quien lo
/// administra por encargo, ni con encargo pleno. Vale para los cuatro Commands, también para rechazar el par y para
/// asignar y retirar Trabajadores, que la base no puede negar por sí sola.</item>
/// </list>
/// La base repite la parte que puede (la función de decidir exige Administrador con cuenta del propio Tenant TEC; las
/// tablas, RLS por Tenant).
/// </summary>
internal static class AutoridadDecisionTenantTec
{
    public static async Task<Result<Guid>> ComprobarAsync(
        IAutorizacionInbound autorizacionInbound,
        ISesionPrivilegiadaActual sesionPrivilegiada,
        IActorAuditoria actorAuditoria,
        ICurrentUserService currentUserService,
        ITenantActual tenantActual,
        IAdministradorDelTenantPropietario administradorDelTenant,
        CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (await sesionPrivilegiada.RevalidarAsync(cancellationToken) is not null)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro);

        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.UsuarioSimuladoId is { } simulado && simulado != actor.ActorRealUsuarioId)
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<Guid>(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo<Guid>(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia);

        return Result.Exito(usuarioId);
    }
}

/// <summary>
/// La fila de auditoría de una decisión sobre un contrato de acceso (<see cref="RegistroAuditoria.AccionContratoAceptado"/>
/// y <see cref="RegistroAuditoria.AccionContratoRechazado"/>), en el Tenant TEC que decide. Mismo criterio dual que
/// <c>RegistroExportacionService</c>: autor (el simulado si lo hubiera) y Actor real por separado. El repositorio lanza si
/// el guardado falla, y quien llama lo hace dentro de <see cref="ITransaccionDeComando"/>: sin fila no hay transición.
/// </summary>
internal static class AuditoriaDecisionContratoTec
{
    private const string EntidadContratoAcceso = "ContratoAcceso";

    public static async Task RegistrarAsync(
        IRegistroAccesoDatoSensibleRepository repositorio, IActorAuditoria actorAuditoria, Guid contratoAccesoId,
        Guid tenantTceId, ResultadoDecisionContratoTec resultado, CancellationToken cancellationToken)
    {
        var actor = await actorAuditoria.ObtenerAsync();
        var (accion, estado) = resultado == ResultadoDecisionContratoTec.Aceptado
            ? (RegistroAuditoria.AccionContratoAceptado, "Activo")
            : (RegistroAuditoria.AccionContratoRechazado, "Rechazado");

        await repositorio.GuardarAsync(new RegistroAuditoria(
            EntidadContratoAcceso,
            contratoAccesoId,
            accion,
            datosAntes: JsonSerializer.Serialize(new { Estado = "PendienteDeConfirmar", TenantTceId = tenantTceId }),
            datosDespues: JsonSerializer.Serialize(new { Estado = estado, TenantTceId = tenantTceId }),
            usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
            actorRealUsuarioId: actor.ActorRealUsuarioId,
            viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
            viaAccesoId: actor.ViaAccesoId), cancellationToken);
    }
}
