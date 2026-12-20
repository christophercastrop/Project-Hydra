using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// La participación de una Empresa contratista en un contrato de acceso (IN-44, DECISION_LOG 2026-11-25): un Tenant TCE
/// da de alta un solo contrato y mete en él a varias Empresas contratistas. Dentro del contrato, cada una conserva su propio
/// estado de cumplimiento, sus Trabajadores, su historial y sus Usuarios del portal, y esa unidad es esta fila. Vive en el
/// Tenant propietario del contrato, con la RLS estándar. Como en el contrato, <see cref="EmpresaContratistaId"/> es la
/// Empresa contraparte local de ese Tenant, nunca el Tenant de la contratista.
///
/// <para>
/// Solo la crea y la cambia <see cref="ContratoAcceso"/>: el alta del contrato crea la primera participación y
/// <see cref="ContratoAcceso.AnadirParticipacion"/> añade las siguientes. Una Empresa contratista que sale del contrato se
/// retira (<see cref="ContratoAcceso.RetirarParticipacion"/>) y no se borra, para conservar su historial; si sale antes de
/// su fecha de alta, se anula (<see cref="ContratoAcceso.AnularParticipacion"/>). En los dos casos puede volver a entrar
/// con una participación nueva.
/// </para>
///
/// <para>
/// La base solo respalda una parte de estas reglas: un índice único admite una sola participación activa y no eliminada
/// por Empresa contratista y contrato; una FK compuesta exige que la Empresa contratista sea del mismo Tenant; otra fija
/// <see cref="ClienteEmpresarialId"/> contra el contrato para que un CHECK pueda impedir que la contratista sea el
/// Cliente empresarial; y otros CHECK exigen un estado conocido y una salida coherente (fecha solo en la Retirada, no
/// anterior al alta, y quién y cuándo en toda salida). El disparador <c>TR_ParticipacionesContratoAcceso_SalidaIrreversible</c>
/// hace terminales la Retirada y la Anulada (ni su estado ni los datos de su salida cambian) y solo deja anular una
/// participación que aún no ha empezado (alta posterior al día de negocio de hoy). Solo comprueba el dominio el estado
/// abierto del contrato, los topes del alta (dentro del periodo contratado), el no solapamiento de las participaciones de
/// una misma Empresa, los topes de la retirada (no posterior a hoy ni al fin contratado), que solo se retira una
/// participación ya empezada, la última participación activa y que la retirada no deje ningún día sin Empresa contratista
/// (otra participación tiene que estar vigente el propio día de la retirada, que para <see cref="VigenteEn"/> ya no
/// cuenta: <see cref="ContratoAcceso.RetirarParticipacion"/>).
/// </para>
///
/// <para>
/// Desde la parte 2a de IN-44 llegan por ella el alcance de Empresas contratistas del papel Inbound y el listado de
/// contratos de acceso, y desde la parte 2b3 la lectura entre Tenants de la base (las funciones <c>app_inbound_*</c>), que
/// solo cuenta una participación vigente: empezada y Activa, o Retirada con hoy anterior a su retirada. Desde la parte 2c1
/// deciden con el mismo criterio (<see cref="VigenteEn"/>) la aptitud («Aptos hoy») y la comprobación de credencial en la
/// portería, que citan la Empresa contratista de la participación. El registro de accesos escribe la que le da esa
/// comprobación. El informe de cumplimiento y la reclamación de requisitos valoran cada Participación vigente con
/// vínculo único en el contrato para su Tenant TEC. La reclamación cuenta además las que quedan sin valorar por
/// vínculo ausente o ambiguo. Las reglas del vínculo están en <see cref="TenantContratistaId"/>.
/// </para>
/// </summary>
public class ParticipacionContratoAcceso : EntidadBase
{
    public Guid ContratoAccesoId { get; private set; }
    public Guid? ParticipacionPadreId { get; private set; }

    /// <summary>
    /// Es una copia del <see cref="ContratoAcceso.ClienteEmpresarialId"/> de su contrato, y la FK compuesta
    /// (TenantId, ContratoAccesoId, ClienteEmpresarialId) obliga a que coincida. Solo sirve para que el CHECK de la tabla
    /// compruebe en la base que la contratista no es el Cliente empresarial.
    /// </summary>
    public Guid ClienteEmpresarialId { get; private set; }

    public Guid EmpresaContratistaId { get; private set; }
    public EstadoParticipacionContrato Estado { get; private set; }

    /// <summary>El día desde el que la Empresa contratista está en el contrato. Para la primera participación, el inicio del contrato.</summary>
    public DateOnly FechaAlta { get; private set; }

    // IN-48. La decisión pertenece solo a esta Participación. Un alta inicial o anterior a IN-48 no tiene decisión.
    public TratamientoRequisitosReingreso? TratamientoReingreso { get; private set; }
    public Guid? ReingresoPorUsuarioId { get; private set; }
    public DateTime? ReingresoEnUtc { get; private set; }

    // El corte efectivo conserva también la causa que se muestra hasta validar una nueva subida.
    public DateTime? CorteRequisitosEnUtc { get; private set; }
    public TratamientoRequisitosReingreso? TratamientoCorte { get; private set; }

    public bool AdmiteSubida(DateTime? subidaEnUtc) =>
        AdmiteSubida(TratamientoCorte, CorteRequisitosEnUtc, subidaEnUtc);

    // La validación puede ser posterior aunque el original ya estuviera en cola al reincorporarse.
    // Una evidencia anterior a IN-48 carece de fecha de subida y no supera un corte.
    public static bool AdmiteSubida(TratamientoRequisitosReingreso? tratamiento, DateTime? reingresoEnUtc, DateTime? subidaEnUtc) =>
        tratamiento is null or TratamientoRequisitosReingreso.Conservar || subidaEnUtc > reingresoEnUtc;

    /// <summary>
    /// El día de la retirada: la Empresa contratista deja de contar ese mismo día (D3, <see cref="VigenteEn"/>), así que el
    /// último día que cuenta es el anterior. Solo lo tiene una Retirada: es null en una Activa y también en una Anulada, que
    /// no llegó a estar ningún día. Por eso un null no significa presencia: la presencia la da <see cref="Estado"/>
    /// (<see cref="EstaActiva"/>), no la ausencia de fecha de retirada.
    /// </summary>
    public DateOnly? FechaRetirada { get; private set; }

    /// <summary>Quién sacó a la Empresa contratista del contrato, al retirarla o al anularla. Null mientras está activa.</summary>
    public Guid? RetiradaPorUsuarioId { get; private set; }

    /// <summary>Cuándo se registró la retirada o la anulación. Null mientras está activa.</summary>
    public DateTime? RetiradaEnUtc { get; private set; }

    /// <summary>
    /// El Tenant de esta Empresa contratista (Tenant TEC), el otro extremo de su participación (IN-44, parte 2b,
    /// DECISION_LOG 2026-12-02, D1): con varias Empresas contratistas, el vínculo es de cada participación y no del contrato.
    /// Null mientras no se haya vinculado. Nunca es el Tenant propietario del contrato
    /// (<c>CK_ParticipacionesContratoAcceso_TenantContratistaAjeno</c>) y se escribe una sola vez, como
    /// <see cref="ContratoAcceso.TenantContratistaId"/> (disparador <c>TR_ParticipacionesContratoAcceso_TenantContratista</c>).
    ///
    /// <para>
    /// Lo lee la lectura entre Tenants de la base desde la parte 2b3 (migración <c>LecturaInboundPorParticipacion</c>) y,
    /// desde la parte 2c1, la aptitud y la comprobación de credencial. También lo usan el informe de cumplimiento y la
    /// reclamación de requisitos para separar las evidencias por Tenant TEC. Mientras exista la columna de compatibilidad
    /// del contrato, la base lo copia de <see cref="ContratoAcceso.TenantContratistaId"/> a las participaciones de la Empresa contratista
    /// del contrato (<see cref="ContratoAcceso.EmpresaContratistaId"/>), al vincular el contrato
    /// (<c>TR_ContratosAcceso_CopiaTenantContratista</c>) y al dar de alta una participación de esa Empresa, y rechaza
    /// cualquier otro valor. Así vale también para la ranura anterior del relevo azul/verde, que solo conoce la columna del
    /// contrato. Las participaciones de otras Empresas contratistas no admiten vínculo hasta que exista su comando, que
    /// traerá su propia migración.
    /// </para>
    ///
    /// <para>
    /// El dominio solo refleja esa misma regla en las participaciones que tiene cargadas
    /// (<see cref="ContratoAcceso.VincularTenantContratista"/> y <see cref="ContratoAcceso.AnadirParticipacion"/>), para que
    /// el agregado en memoria diga lo mismo que la fila. EF lo envía al insertar una participación, donde el disparador
    /// comprueba que coincide, y nunca en una actualización (<c>PropertySaveBehavior.Ignore</c> tras guardar): ahí lo copia
    /// la base, sin depender del orden en que lleguen la orden del contrato y la de la participación.
    /// </para>
    /// </summary>
    public Guid? TenantContratistaId { get; private set; }

    /// <summary>
    /// Activa y no eliminada: el mismo criterio que el índice único <c>UX_ParticipacionesContratoAcceso_ContratistaActiva</c>
    /// y que el filtro global de eliminadas, que ya deja fuera esas filas al cargar el contrato. La aplicación no puede
    /// eliminar una participación (el runtime no tiene UPDATE de <c>EstaEliminado</c>); una fila eliminada solo saldría de
    /// SQL con el rol propietario, y tampoco cuenta como otra activa para la guarda de la última participación activa ni
    /// impide un alta nueva de la misma Empresa contratista (<see cref="ContratoAcceso.AnadirParticipacion"/>).
    /// </summary>
    public bool EstaActiva => !EstaEliminado && Estado == EstadoParticipacionContrato.Activa;

    /// <summary>
    /// Una participación no se da de baja con la baja lógica heredada de <see cref="EntidadBase"/>: saltaría la guarda de
    /// que el contrato conserva al menos una participación activa (DECISION_LOG 2026-11-25, «Se mantiene la guarda de que
    /// no se retira la última participación activa») y dejaría de contar una participación sin el estado, la fecha ni el
    /// autor de su salida. La base ya lo impedía al guardar (el runtime no tiene UPDATE de <c>EstaEliminado</c>); aquí se
    /// cierra también en el agregado en memoria. Sale del contrato solo por
    /// <see cref="ContratoAcceso.RetirarParticipacion"/> o <see cref="ContratoAcceso.AnularParticipacion"/>. Sellado para
    /// que ninguna subclase reabra la vía.
    /// </summary>
    public sealed override void MarcarComoEliminado(Guid usuarioId) =>
        throw new InvalidOperationException("La participación se retira o se anula desde el contrato de acceso.");

    /// <summary>
    /// ¿Cuenta esta participación en <paramref name="dia"/>? (IN-44, DECISION_LOG 2026-12-02, D3). No eliminada, ya
    /// empezada (<see cref="FechaAlta"/> no posterior al día) y Activa, o Retirada con el día anterior a
    /// <see cref="FechaRetirada"/>: el día de la retirada ya no cuenta. Una Anulada no cuenta nunca. Es el mismo criterio que
    /// aplica la base en la lectura entre Tenants (migración <c>LecturaInboundPorParticipacion</c>); no mira el contrato, cuya
    /// vigencia es <see cref="ContratoAcceso.VigenteEn"/>.
    /// </summary>
    public bool VigenteEn(DateOnly dia) =>
        !EstaEliminado
        && FechaAlta <= dia
        && (Estado == EstadoParticipacionContrato.Activa
            || (Estado == EstadoParticipacionContrato.Retirada && dia < FechaRetirada));

    /// <summary>
    /// Refleja en memoria el vínculo que la base copia del contrato. Solo lo llama <see cref="ContratoAcceso"/>, para las
    /// participaciones de su <see cref="ContratoAcceso.EmpresaContratistaId"/>. No cambia un vínculo ya escrito.
    /// </summary>
    internal void ReflejarTenantContratista(Guid tenantContratistaId) => TenantContratistaId ??= tenantContratistaId;

    private ParticipacionContratoAcceso()
    {
    }

    internal ParticipacionContratoAcceso(Guid contratoAccesoId, Guid clienteEmpresarialId, Guid empresaContratistaId, DateOnly fechaAlta,
        TratamientoRequisitosReingreso? tratamiento = null, Guid? usuarioId = null, DateTime? ahoraUtc = null,
        ParticipacionContratoAcceso? corteAnterior = null, Guid? participacionPadreId = null)
    {
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("La participación debe pertenecer a un contrato de acceso.", nameof(contratoAccesoId));
        ExigirContratistaValida(empresaContratistaId, clienteEmpresarialId);

        ContratoAccesoId = contratoAccesoId;
        ParticipacionPadreId = participacionPadreId;
        ClienteEmpresarialId = clienteEmpresarialId;
        EmpresaContratistaId = empresaContratistaId;
        FechaAlta = fechaAlta;
        TratamientoReingreso = tratamiento;
        ReingresoPorUsuarioId = tratamiento is null ? null : usuarioId;
        ReingresoEnUtc = tratamiento is null ? null : ahoraUtc;
        var corta = tratamiento is TratamientoRequisitosReingreso.Rechazar or TratamientoRequisitosReingreso.Limpiar;
        CorteRequisitosEnUtc = corta ? ahoraUtc : corteAnterior?.CorteRequisitosEnUtc;
        TratamientoCorte = corta ? tratamiento : corteAnterior?.TratamientoCorte;
        Estado = EstadoParticipacionContrato.Activa;
    }

    internal void Retirar(DateOnly fechaRetirada, Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirRetirable(fechaRetirada, usuarioId);

        Estado = EstadoParticipacionContrato.Retirada;
        FechaRetirada = fechaRetirada;
        RetiradaPorUsuarioId = usuarioId;
        RetiradaEnUtc = ahoraUtc;
    }

    /// <summary>
    /// Las guardas propias de la retirada de esta participación. <see cref="ContratoAcceso.RetirarParticipacion"/> las llama
    /// antes de su guarda de continuidad, para que un argumento inválido se rechace como tal y no lo tape esa guarda.
    /// </summary>
    internal void ExigirRetirable(DateOnly fechaRetirada, Guid usuarioId)
    {
        if (!EstaActiva)
            throw new InvalidOperationException("La Empresa contratista ya está retirada del contrato de acceso.");
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("La retirada debe registrar quién la hizo.", nameof(usuarioId));
        if (fechaRetirada < FechaAlta)
            throw new ArgumentException("La fecha de retirada no puede ser anterior a la de alta en el contrato.", nameof(fechaRetirada));
    }

    /// <summary>Sale antes de su alta: sin fecha de retirada, porque no llegó a estar ningún día en el contrato.</summary>
    internal void Anular(Guid usuarioId, DateTime ahoraUtc)
    {
        if (!EstaActiva)
            throw new InvalidOperationException("La Empresa contratista ya no está activa en el contrato de acceso.");
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("La anulación debe registrar quién la hizo.", nameof(usuarioId));

        Estado = EstadoParticipacionContrato.Anulada;
        RetiradaPorUsuarioId = usuarioId;
        RetiradaEnUtc = ahoraUtc;
    }

    /// <summary>
    /// La invariante que ya tenía el alta del contrato: hay Empresa contratista y no es el Cliente empresarial titular del
    /// Centro. Vale para la primera participación y para las siguientes.
    /// </summary>
    internal static void ExigirContratistaValida(Guid empresaContratistaId, Guid clienteEmpresarialId)
    {
        if (empresaContratistaId == Guid.Empty)
            throw new ArgumentException("El contrato de acceso debe tener una Empresa contratista.", nameof(empresaContratistaId));
        if (empresaContratistaId == clienteEmpresarialId)
            throw new ArgumentException(
                "La Empresa contratista no puede ser el propio Cliente empresarial titular del Centro.", nameof(empresaContratistaId));
    }
}
