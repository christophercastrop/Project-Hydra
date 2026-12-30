using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Si el Tenant TCE ha confirmado la asignación (asignaciones confirmables, DECISION_LOG 2026-12-05). La asignación nace
/// <see cref="PendienteDeConfirmar"/>; solo una <see cref="Confirmada"/> da lectura al Tenant TCE (C4). El Tenant TEC no la
/// decide: el runtime no tiene UPDATE sobre la columna y un disparador rechaza cualquier alta que no nazca pendiente.
/// </summary>
public enum EstadoAsignacionTrabajadorContrato { PendienteDeConfirmar, Confirmada, Rechazada }

/// <summary>
/// Asignación de un Trabajador del Tenant TEC a un contrato de acceso de un Tenant TCE y a su Centro (CA-22, condición C4;
/// B-09a2). Es del Tenant TEC, su Tenant propietario. La crea él, o el Tenant TCE desde su lista de Trabajadores
/// (<see cref="AsignadaPorTenantTce"/>), que la confirma en el mismo acto; retirarla es solo del Tenant TEC. La RLS la oculta
/// al Tenant TCE, que solo la lee por dos funciones con testigo de una reserva confirmada:
/// <c>app_inbound_tce_asignaciones_del_contrato_v2</c> (gate C1 a C3, nombre y apellidos del Trabajador en los tres estados y
/// el DNI en pendientes y confirmadas sin retirar, DL 4792–4796) y <c>app_inbound_tce_trabajadores_del_contrato</c>, la de su lista de Trabajadores, que
/// da el DNI también con la asignación pendiente (Chris, 2026-12-24, R2). Con el consentimiento vigente
/// (<see cref="ConsentimientoLecturaDocumental"/>), sin revocación para ese Tenant TCE (<see cref="RevocacionLecturaTenantTce"/>)
/// y con el contrato aceptado (contrato Activo o Finalizado más la <see cref="ConfirmacionTenantTce"/> vigente en estado
/// Confirmado), el Tenant TCE lee los Documentos de este Trabajador por ese contrato solo si la asignación está vigente y
/// <see cref="EstadoAsignacionTrabajadorContrato.Confirmada"/> (C4); pendiente o rechazada, no le da lectura. Sin asignación
/// Confirmada, solo los de la Empresa propia. Estando pendiente o Confirmada, sin retirar y sin superar el día de cierre, el Tenant TEC ve los
/// requerimientos del contrato y sube (D5); rechazada, ya no (C-1, DECISION_LOG 2026-12-12).
/// <para>
/// <see cref="TenantTceId"/>, <see cref="ContratoAccesoId"/> y <see cref="CentroId"/> son de otro Tenant: sin FK posible, y la
/// asignación no comprueba que existan. Una fila inventada nunca da lectura: las funciones de lectura exigen que el contrato
/// sea del Tenant TCE que lee y que <see cref="CentroId"/> sea el Centro actual del contrato. <see cref="TrabajadorId"/> sí es
/// de este Tenant (FK compuesta).
/// </para>
/// <para>
/// Solo añade. El Tenant TEC tiene una única transición, <see cref="Retirar"/>, una vez; volver a asignar es otra fila. El
/// <see cref="Estado"/> lo cambia solo el Tenant TCE (PendienteDeConfirmar → Confirmada o Rechazada, y Confirmada →
/// Rechazada: puede rechazar después de confirmar, y la lectura C4 se corta en el acto), nunca de vuelta a pendiente, y una
/// Rechazada no pasa a Confirmada: para reabrir la lectura hay que asignar otra vez. Lo escribe la función
/// <c>app_inbound_tce_decidir_asignacion</c> (migración <c>AnadeDecisionAsignacionesTce</c>), que además comprueba el cupo
/// de Trabajadores del contrato. Al finalizarlo, la base fija el último día incluido sin atribuir una retirada al Tenant TEC.
/// El contrato no se reabre. Un índice único filtrado (una sin retirar y no Rechazada por contrato y Trabajador, así que
/// una Rechazada no impide volver a asignar) y un disparador repiten las reglas en la base.
/// </para>
/// </summary>
public class AsignacionTrabajadorContratoAcceso : EntidadConTenant
{
    /// <summary>El Tenant TCE dueño del contrato de acceso. Nunca el propio Tenant.</summary>
    public Guid TenantTceId { get; private set; }

    /// <summary>El contrato de acceso, en el Tenant TCE.</summary>
    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El Centro del contrato en el momento de asignar, en el Tenant TCE. Si el contrato cambia de Centro, deja de valer.</summary>
    public Guid CentroId { get; private set; }

    /// <summary>El Trabajador asignado, de este Tenant.</summary>
    public Guid TrabajadorId { get; private set; }

    /// <summary>
    /// Quien asignó: el actor real, Guid suelto hacia <c>ApplicationUser</c>. <see cref="Guid.Empty"/> si asignó el Tenant TCE
    /// (<see cref="AsignadaPorTenantTce"/>): ninguna persona del Tenant TCE se identifica ante el Tenant TEC (P-4).
    /// </summary>
    public Guid AsignadaPorUsuarioId { get; private set; }

    /// <summary>
    /// Si asignó el Tenant TCE y no el Tenant TEC (Chris, 2026-12-24, R1). Solo lo escriben las funciones
    /// <c>app_inbound_tce_alta_trabajador</c> y <c>app_inbound_tce_corregir_trabajador</c>; <see cref="Asignar"/>, la vía del
    /// Tenant TEC, nunca la marca, y una política de la base impide al runtime insertarla a true.
    /// </summary>
    public bool AsignadaPorTenantTce { get; private set; }

    public DateTime AsignadaEnUtc { get; private set; }

    /// <summary>Quien la retiró. Se escribe una sola vez, junto con <see cref="RetiradaEnUtc"/>.</summary>
    public Guid? RetiradaPorUsuarioId { get; private set; }

    public DateTime? RetiradaEnUtc { get; private set; }

    /// <summary>
    /// La decisión del Tenant TCE sobre la asignación. Nace <see cref="EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar"/>;
    /// la transición la escribe el Tenant TCE por su función de la base, nunca el Tenant TEC. Quién del Tenant TCE decidió no
    /// se guarda aquí (P-4): va a la auditoría del Tenant TCE.
    /// </summary>
    public EstadoAsignacionTrabajadorContrato Estado { get; private set; } = EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar;

    /// <summary>Cuándo decidió el Tenant TCE; null mientras está pendiente (CHECK <c>CK_AsignacionesTrabajadorContrato_DecisionEntera</c>).</summary>
    public DateTime? DecididaEnUtc { get; private set; }

    public bool EstaVigente => VigenteEn(DiaDeNegocio.Hoy());

    /// <summary>Último día incluido por cierre del contrato. No es una retirada de la Empresa contratista.</summary>
    public DateOnly? FinPorCierre { get; private set; }

    public bool VigenteEn(DateOnly dia) => RetiradaEnUtc is null && (FinPorCierre is null || dia <= FinPorCierre);

    private AsignacionTrabajadorContratoAcceso()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Asigna un Trabajador a un contrato de acceso y a su Centro. Que el Tenant TCE no sea el propio Tenant no se puede
    /// comprobar aquí (el interceptor sella <see cref="EntidadConTenant.TenantId"/> al guardar): lo repite el CHECK
    /// <c>CK_AsignacionesTrabajadorContrato_TceAjeno</c>.
    /// </summary>
    public static AsignacionTrabajadorContratoAcceso Asignar(
        Guid tenantTceId, Guid contratoAccesoId, Guid centroId, Guid trabajadorId, Guid asignadaPorUsuarioId, DateTime ahoraUtc)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("La asignación debe nombrar al Tenant TCE.", nameof(tenantTceId));
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("La asignación debe nombrar el contrato de acceso.", nameof(contratoAccesoId));
        if (centroId == Guid.Empty)
            throw new ArgumentException("La asignación debe nombrar el Centro del contrato.", nameof(centroId));
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("La asignación debe nombrar al Trabajador.", nameof(trabajadorId));
        if (asignadaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La asignación debe tener un autor.", nameof(asignadaPorUsuarioId));

        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));

        return new AsignacionTrabajadorContratoAcceso
        {
            TenantTceId = tenantTceId,
            ContratoAccesoId = contratoAccesoId,
            CentroId = centroId,
            TrabajadorId = trabajadorId,
            AsignadaPorUsuarioId = asignadaPorUsuarioId,
            AsignadaEnUtc = ahoraUtc,
        };
    }

    /// <summary>Retira la asignación: si estaba Confirmada, el Tenant TCE deja de leer los Documentos de ese Trabajador por ese contrato. Una sola vez.</summary>
    public void Retirar(Guid retiradaPorUsuarioId, DateTime ahoraUtc)
    {
        if (retiradaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La retirada debe tener un autor.", nameof(retiradaPorUsuarioId));
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));
        if (!VigenteEn(DiaDeNegocio.De(ahoraUtc)))
            throw new InvalidOperationException("La asignación ya no está vigente.");
        if (ahoraUtc < AsignadaEnUtc)
            throw new ArgumentException("La retirada no puede ser anterior a la asignación.", nameof(ahoraUtc));

        RetiradaPorUsuarioId = retiradaPorUsuarioId;
        RetiradaEnUtc = ahoraUtc;
    }
}
