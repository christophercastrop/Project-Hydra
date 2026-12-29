using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;
using EstadoVigenciaTec = CaeManager.Domain.Documentos.EstadoDocumento;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

public enum SujetoRequerimientoTec
{
    Empresa,
    Trabajador,
}

/// <summary>
/// Estado del requerimiento sin contar el veredicto: <see cref="PendienteDeValidar"/> solo dice que el Tenant TEC tiene un
/// documento vigente propio del tipo, con su archivo. Uno registrado solo con sus fechas sigue <see cref="PendienteDeSubir"/>. El veredicto del Tenant TCE, si lo hay, va aparte en
/// <see cref="RequerimientoTecDto.Veredicto"/> y manda sobre este estado al enseñarlo.
/// </summary>
public enum EstadoRequerimientoTecSinVeredicto
{
    PendienteDeSubir,
    PendienteDeValidar,
    // La decisión de la Participación no crea un veredicto ni una versión de Documento.
    RechazadoPorReingreso,
}

/// <summary>
/// Un nivel que cubre un requerimiento: una fila de la lectura X-2 que pide ese tipo de documento a ese sujeto.
/// </summary>
/// <param name="RequisitoId">
/// El requisito de plantilla o, en un requisito incluido en el contrato (<see cref="RequisitoTecDto.CapaExigenciaContrato"/>),
/// el ajuste «Incluir»: lo que identifica el nivel en la lectura X-2 (<see cref="RequisitoTecDto.RequisitoId"/>).
/// </param>
/// <param name="CapaPlantilla">La capa del nivel, como la devuelve la lectura X-2 (<see cref="RequisitoTecDto.CapaPlantilla"/>).</param>
/// <param name="AmbitoDocumento">GeneralTec, EspecificoTce o EspecificoCentro (<see cref="RequisitoTecDto.AmbitoDocumento"/>).</param>
public sealed record NivelRequerimientoTecDto(Guid RequisitoId, string CapaPlantilla, string AmbitoDocumento)
{
    public RevisionNivelTecDto? Revision { get; init; }
}

/// <summary>
/// Un requerimiento: la clave (contrato de acceso, tipo de documento del Tenant TCE, sujeto asignado), que se calcula al leer
/// y no se guarda (decisión del 2026-12-03, «Por tipo de documento»). Agrupa en <see cref="Niveles"/> todos los niveles de la
/// lectura X-2 que piden ese tipo a ese sujeto («Cubre N niveles»): un documento se pide una sola vez.
/// <see cref="Id"/> es un UUID v5 de la clave (<see cref="IdRequerimientoTec"/>), estable entre lecturas. La subida (P2)
/// recibe la clave explícita y la revalida en el servidor; el <see cref="Id"/> solo sirve a la pantalla.
/// Ningún campo identifica a un Gestor CAE (P-4): del Tenant TCE solo salen su nombre visible, el Centro, la razón social
/// del Cliente empresarial y los niveles.
/// </summary>
/// <param name="TipoDocumentoId">El tipo de documento del catálogo del Tenant TCE (<see cref="RequisitoTecDto.TipoDocumentoId"/>).</param>
/// <param name="TipoDocumentoNombre">El nombre exacto del tipo en el catálogo del Tenant TCE (D1).</param>
/// <param name="Criterio">Los criterios distintos de los niveles, en el orden de <see cref="Niveles"/>: el documento cumple todos.</param>
/// <param name="Niveles">
/// Los niveles que cubre, ya sin los que la máscara de contratación o un «No aplica» quitan a ese sujeto, ordenados como la
/// resolución por capas (<c>ResolucionRequisitosPorCapas</c>): por capa y, al final, los incluidos en el contrato.
/// </param>
/// <param name="BloqueaAcceso">Si lo bloquea cualquiera de los niveles: manda el más exigente (Q13 y R-2).</param>
/// <param name="EmpresaNombre">La Empresa a la que toca: la Empresa propia del Tenant TEC o la empleadora del Trabajador,
/// sea su Empresa o una Empresa subcontratista.</param>
/// <param name="SujetoNombre">El nombre del Trabajador asignado o la razón social de la Empresa propia.</param>
/// <param name="DocumentoVencimiento">El vencimiento del requerimiento con las evidencias Aceptadas, o el del documento vigente propio.</param>
/// <param name="DocumentosVigentes">
/// Cuántos documentos vigentes propios del tipo tiene el sujeto, con archivo o ya decididos por el Tenant TCE. Si no hay ninguno
/// ni aceptación, 1 cuando existe un registro vigente sin archivo: es el que sustituye la subida. Con aceptación, ese registro no
/// se cuenta, pero también se sustituye (<see cref="RegistroSinArchivo"/>).
/// </param>
/// <param name="TiposEquivalentesNombres">
/// Los tipos que «también valen» para todos los niveles a la vez (<see cref="RequisitoTecDto.TiposEquivalentesNombres"/>): una
/// equivalencia solo cubre el nivel al que apunta, así que un tipo que no vale para todos no cubre el requerimiento. Solo
/// texto, no cuentan para <paramref name="Estado"/> ni para <paramref name="DocumentosVigentes"/>.
/// </param>
/// <param name="Veredicto">
/// El veredicto del Tenant TCE. Cuando hay evidencias Aceptadas, identifica la que fija el nivel más restrictivo y
/// <paramref name="EstadoDocumento"/> y <paramref name="DocumentoVencimiento"/> recogen la vigencia del requerimiento.
/// Si no hay evidencias Aceptadas, solo puede llevar el rechazo del documento vigente efectivo.
/// </param>
public sealed record RequerimientoTecDto(
    Guid Id,
    Guid ContratoAccesoId,
    Guid TipoDocumentoId,
    SujetoRequerimientoTec Sujeto,
    Guid SujetoId,
    string TenantTceNombre,
    string ClienteEmpresarialNombre,
    string CentroNombre,
    string TipoDocumentoNombre,
    string? Criterio,
    IReadOnlyList<NivelRequerimientoTecDto> Niveles,
    bool BloqueaAcceso,
    string EmpresaNombre,
    string SujetoNombre,
    EstadoRequerimientoTecSinVeredicto Estado,
    EstadoDocumento? EstadoDocumento,
    DateOnly? DocumentoVencimiento,
    int DocumentosVigentes,
    bool EsAptitudMedica,
    IReadOnlyList<string>? TiposEquivalentesNombres = null,
    VeredictoRequerimientoTecDto? Veredicto = null)
{
    /// <summary>
    /// El documento de identidad del Trabajador enmascarado (<see cref="DniParcialAptosHoy"/>), para no confundir a dos con el
    /// mismo nombre; vacío en la Empresa.
    /// </summary>
    public string SujetoDocumento { get; init; } = string.Empty;
    /// <summary>Los niveles y el catálogo admiten la subida directa. Con veredictos se exige además que el original sea inequívoco.</summary>
    public bool AdmiteSubida { get; init; }
    /// <summary>
    /// Los niveles admiten la subida directa, pero el catálogo propio no da un tipo con el que subirlo: la fila dice cuál y por
    /// qué en vez de quedarse sin acción. También si el original que habría que sustituir es de un tipo archivado, aunque haya
    /// otro activo; entonces la fila sigue nombrando ese original, sin referencia que enviar. Nulo si no hay nada de esto o si el
    /// nivel pide un documento específico.
    /// </summary>
    public ProblemaTipoPropioTec? ProblemaTipoPropio { get; init; }
    /// <summary>
    /// El Tenant TCE ha dado de baja el Centro: no se pide ni se admite nada nuevo. La fila solo sale si hay algo entregado o
    /// decidido, para consultarlo.
    /// </summary>
    public bool CentroEliminado { get; init; }
    /// <summary>Con el Centro de baja no se sube, pero el historial del tipo se sigue consultando.</summary>
    internal bool HistorialSinSubida { get; init; }
    internal bool BloqueadoPorVariosOriginales { get; init; }
    internal bool BloqueadoPorSustitutaRechazada { get; init; }
    /// <summary>
    /// Hay un original vigente que la fila ni enseña ni nombra, así que la subida sustituiría un documento sin decirlo. No se admite
    /// ni hay referencia que enviar. No dice nada de lo que el Tenant TCE ha decidido. La decide <see cref="SustituiriaOtroOriginal"/>.
    /// </summary>
    public bool OtroOriginalVigente { get; init; }

    /// <summary>Original que se puede corregir sin elegir entre varios documentos ni pisar un cambio posterior.</summary>
    public OriginalParaCorreccionTec? PendienteDeValidacion { get; init; }
    public OriginalParaCorreccionTec? OriginalRechazado { get; init; }
    /// <summary>El registro vigente con fechas y sin archivo que sustituye la subida. No está entregado ni espera validación.</summary>
    public OriginalParaCorreccionTec? RegistroSinArchivo { get; init; }
    /// <summary>Todos los registros vigentes sin archivo que vio esta lectura. Quien sube coteja con ellos los que haya al guardar.</summary>
    internal IReadOnlyCollection<Guid> RegistrosSinArchivo { get; init; } = [];
    /// <summary>
    /// Los documentos en uso que este contrato no recibe porque se hicieron para otro: ni cubren el requerimiento ni los sustituye
    /// la subida. Quien sube coteja con ellos, como con <see cref="RegistrosSinArchivo"/>.
    /// </summary>
    internal IReadOnlyCollection<Guid> DocumentosParaOtro { get; init; } = [];
    // El rechazo de la sustituta no cambia el veredicto ni el vencimiento que aún aporta la anterior.
    public VeredictoRequerimientoTecDto? RechazoSustituta { get; init; }
    /// <summary>El rechazo del único original vigente cuando no sustituye a la aceptada: tampoco cambia su veredicto.</summary>
    public VeredictoRequerimientoTecDto? RechazoIndependiente { get; init; }
    public bool RequiereRenovacion { get; init; }
    public RevisionNivelTecDto? SubsanacionPago { get; init; }
    /// <summary>
    /// Solo con <see cref="ObtenerRequerimientosTecQuery.ContratoDelPlanId"/>: se le puede generar un formulario del Centro
    /// (<see cref="TrabajadoresDeFormularioCentro"/>).
    /// </summary>
    internal bool AdmiteFormulario { get; init; }

    internal bool DebeRenovar => RequiereRenovacion || Veredicto?.Estado == EstadoVeredictoTec.Aceptada
        && EstadoDocumento is EstadoVigenciaTec.Vencido or EstadoVigenciaTec.SinConfirmar
            or EstadoVigenciaTec.Faltante or EstadoVigenciaTec.EnTolerancia;
    internal OriginalParaCorreccionTec? OriginalParaRenovacion { get; init; }

    // Sin originales vigentes, el original de una aceptación vencida solo se ofrece cuando toca renovar: plan,
    // cotejo y comando leen este mismo valor para no ofrecer un alta y exigir después una sustitución.
    internal OriginalParaCorreccionTec? RenovacionOfrecida =>
        DocumentosVigentes == 0 && !DebeRenovar ? null : OriginalParaRenovacion;

    // La referencia de la acción que ofrece el plan: corregir la sustituta rechazada o renovar.
    internal Guid? OriginalDeLaAccion => RechazoSustituta?.DocumentoOrigenId ?? RenovacionOfrecida?.DocumentoId;

    internal OriginalParaCorreccionTec? OriginalParaSustituir => DebeRenovar && RechazoSustituta is null
        ? RenovacionOfrecida
        : OriginalRechazado ?? PendienteDeValidacion;

    /// <summary>
    /// La referencia que la pantalla captura al abrir la subida y devuelve en <c>Corregir</c>. No da autoridad: el comando
    /// la coteja con el estado del momento y rechaza la subida si el Tenant TCE decidió algo después.
    /// La evidencia aceptada y el único original sustituible pueden ser versiones distintas.
    /// Es el único punto que pone la decisión observada: toda acción (validar, corregir, renovar o subsanar el pago) pasa por él.
    /// </summary>
    public OriginalParaCorreccionTec? OriginalParaCotejo =>
        OtroOriginalVigente || ProblemaTipoPropio is not null || OriginalSustituible?.SinConservada() is not { } original ? null
        : Veredicto is { Estado: EstadoVeredictoTec.Aceptada } aceptacion
            ? original with
            {
                Decision = DecisionDelOriginal,
                AceptacionObservada = (aceptacion.DocumentoOrigenId, aceptacion.FechaVeredictoUtc),
                EsRenovacion = DebeRenovar && RechazoSustituta is null,
                SubsanacionPago = this.SubsanacionPago is { } pago ? pago with { Conservada = false } : null
            }
            : original with { Decision = DecisionDelOriginal };

    internal OriginalParaCorreccionTec? OriginalSustituible =>
        OriginalParaSustituir ?? (Veredicto is { Estado: EstadoVeredictoTec.Aceptada } ? RenovacionOfrecida : null) ?? RegistroSinArchivo;

    /// <summary>
    /// En una fila validada, el original que pasaría al historial es el que enseña la fila o el otro documento que ella nombra.
    /// Vale igual para sustituir, renovar, corregir y subsanar el pago. La evalúa la lectura; la pantalla, el plan y el comando
    /// solo consumen su resultado en <see cref="OtroOriginalVigente"/> y <see cref="OriginalParaCotejo"/>.
    /// </summary>
    internal bool SustituiriaOtroOriginal => DocumentosVigentes > 0 && (OriginalSustituible is not { } original
        || Veredicto is { Estado: EstadoVeredictoTec.Aceptada } validado && original.DocumentoId != validado.DocumentoOrigenId
            && original.DocumentoId != OtroDocumentoNombrado);

    // El documento que la pantalla nombra junto al validado, rechazado o a la espera.
    private Guid? OtroDocumentoNombrado =>
        (RechazoSustituta ?? RechazoIndependiente)?.DocumentoOrigenId ?? PendienteDeValidacion?.DocumentoId;

    // Lo que el Tenant TCE ha decidido sobre OriginalSustituible, aunque la fila enseñe el veredicto de otro documento.
    internal DecisionObservadaTec? DecisionDelOriginal { get; init; }

    /// <summary>
    /// La asignación del Trabajador al contrato está pendiente de que el Tenant TCE la confirme: se puede preparar el
    /// documento, pero el Tenant TCE no lo lee. En una fila de Empresa siempre es false.
    /// </summary>
    public bool AsignacionSinConfirmar { get; init; }

    // Solo en el plan del contrato. Una asignación pendiente permite preparar documentos,
    // pero nunca basta para afirmar que el Tenant TCE puede leerlos.
    internal bool AsignacionConfirmada { get; init; }
    internal Guid? AsignacionId { get; init; }
    internal Guid CentroDelContratoId { get; init; }
    internal TratamientoRequisitosReingreso? TratamientoReingreso { get; init; }
    internal DateTime? ReingresoEnUtc { get; init; }
}

public sealed record OriginalParaCorreccionTec(Guid DocumentoId, Guid Version)
{
    /// <summary>Si desaparece la aceptación vencida, el mismo PDF pendiente ya no admite esta renovación.</summary>
    public bool EsRenovacion { get; init; }
    internal (Guid DocumentoId, DateTime FechaUtc)? AceptacionObservada { get; init; }
    /// <summary>La decisión sobre este mismo original; nula, sin veredicto visible. La pone <see cref="RequerimientoTecDto.OriginalParaCotejo"/>.</summary>
    internal DecisionObservadaTec? Decision { get; init; }
    internal RevisionNivelTecDto? SubsanacionPago { get; init; }
    public RechazoParaSubsanarTec? Rechazo { get; init; }
    /// <summary>Una nueva versión durante la revalidación conserva la evidencia anterior. Se vuelve a cotejar la revisión al subir.</summary>
    public RevisionNivelTecDto? RevisionPendiente { get; init; }
    /// <summary>Para que la pantalla identifique el documento que se sustituye. No participan en el cotejo.</summary>
    public FechasDelOriginalTec Fechas { get; init; }

    /// <summary>La referencia se compara por igualdad, y <c>Conservada</c> cambia con un reingreso sin decisión del Tenant TCE.</summary>
    internal OriginalParaCorreccionTec SinConservada() => this with
    {
        RevisionPendiente = RevisionPendiente is { } pendiente ? pendiente with { Conservada = false } : null,
        Rechazo = Rechazo is { Revision: { } revision } rechazo ? rechazo with { Revision = revision with { Conservada = false } } : Rechazo
    };
}

/// <summary>
/// Cuándo se subió y se emitió un original. Solo se enseña: todas son iguales entre sí para que <see cref="OriginalParaCorreccionTec"/>
/// se siga comparando por el documento, su versión y lo que el Tenant TCE ha decidido.
/// </summary>
public readonly record struct FechasDelOriginalTec(DateTime SubidoEnUtc, DateOnly Emision)
{
    /// <summary>Solo tenía sus fechas: se creó, pero no se subió ningún archivo.</summary>
    public bool SinArchivo { get; init; }

    public bool Equals(FechasDelOriginalTec other) => true;
    public override int GetHashCode() => 0;
}

/// <summary>
/// La decisión del Tenant TCE sobre un original, para saber si ha cambiado desde que se vio: el veredicto, su fecha y las
/// revisiones de los niveles que cubre el requerimiento. Sale de la lectura ya filtrada y no lleva causa ni motivo. Tampoco
/// lleva <c>Conservada</c>: describe la Participación y cambia con un reingreso sin que el Tenant TCE decida nada.
/// </summary>
internal sealed record DecisionObservadaTec
{
    private DecisionObservadaTec(EstadoVeredictoTec estado, DateTime fechaUtc, string revisiones) =>
        (Estado, FechaUtc, Revisiones) = (estado, fechaUtc, revisiones);

    public EstadoVeredictoTec Estado { get; }
    public DateTime FechaUtc { get; }
    // Texto y no lista: la igualdad de un record compara las listas por referencia.
    public string Revisiones { get; }

    public static DecisionObservadaTec? De(VeredictoTecDto? veredicto, IEnumerable<Guid> niveles) =>
        veredicto is null ? null : new(veredicto.Estado, veredicto.FechaVeredictoUtc, string.Join(';',
            (veredicto.Revisiones ?? []).Where(r => niveles.Contains(r.RequisitoId)).OrderBy(r => r.RequisitoId)
                .Select(r => $"{r.RequisitoId:N}|{r.Estado}|{r.FechaUtc.Ticks}")));
}

/// <summary>Referencia al rechazo visible. No reproduce el motivo ni la identidad del Gestor CAE.</summary>
public sealed record RechazoParaSubsanarTec(
    Guid ContratoAccesoId, Guid TipoDocumentoId, DateTime FechaUtc, bool EsIncompleto, RevisionNivelTecDto? Revision);

/// <summary>
/// El veredicto del Tenant TCE que vale para un requerimiento (P-4: sin identidad de quién validó o rechazó).
/// <see cref="MotivoRechazo"/> solo llega con <see cref="EstadoVeredictoTec.Rechazada"/> y nunca en un documento de salud,
/// porque la función ya lo calla (<see cref="VeredictoTecDto"/>). Solo la causa visible permite distinguir Incompleto.
/// </summary>
public sealed record VeredictoRequerimientoTecDto(
    EstadoVeredictoTec Estado, string? MotivoRechazo, DateTime FechaVeredictoUtc, Guid DocumentoOrigenId, bool EsIncompleto = false);

/// <summary>
/// Lo que cada Tenant TCE pide al Tenant TEC activo por contrato de acceso: tipo de documento × sujeto asignado × documento
/// vigente propio (demo Inbound, P1).
///
/// <para>
/// <b>Qué requisitos.</b> Los niveles de la lectura inversa X-2 (<see cref="ILectorRequerimientosTec"/>), que ya aplica D10 y
/// las capas y reglas de la aptitud del Tenant TCE (B-15b y segundo corte de X-2): Actividades y riesgos Validados del contrato,
/// país de la Empresa contratista, «No aplica» para todos, «Modificar» e «Incluir» (un requisito incluido en el contrato, que
/// la pantalla enseña como «Exigencia del contrato»).
/// <b>Una fila por tipo («Cubre N niveles»).</b> Los niveles que piden el mismo tipo de documento del Tenant TCE al mismo sujeto
/// en el mismo contrato de acceso forman un solo requerimiento (clave por tipo, decisión del 2026-12-03), con la clave de
/// agrupación y el orden de <c>ResolucionRequisitosPorCapas</c>. La máscara de contratación y el «No aplica» se aplican a cada
/// nivel antes de fusionar. Al fusionar no se rebaja nada (R-2, gana lo más exigente): bloquea si bloquea un nivel; si un nivel
/// pide un documento específico, un documento general no cubre el requerimiento; y solo «también vale» el tipo equivalente
/// en todos los niveles. La vigencia de cada nivel se aplica al documento con veredicto Aceptado.
/// <b>A quién.</b> Solo a sujetos asignados (D8): los Trabajadores con una asignación sin retirar
/// (<see cref="AsignacionTrabajadorContratoAcceso"/>) al mismo Tenant TCE, contrato de acceso y Centro actual,
/// Pendiente de confirmar o Confirmada (C-1). Mientras está pendiente, el Tenant TEC ya ve los requerimientos y sube
/// documentos (D5), aunque el Tenant TCE no los lea hasta confirmar (C4). El
/// Centro es el que devuelve X-2, y los Trabajadores, no eliminados ni anonimizados; y la Empresa propia en cada contrato que devuelve X-2, si el Tenant TEC tiene
/// exactamente una Empresa propia no eliminada (EP-6; CA-22: los documentos generales van siempre, ya no hay
/// <c>IncluyeDocumentosEmpresa</c>). Un contrato sin asignaciones solo da los requerimientos de la Empresa. La autorización M1
/// (<c>AutorizacionesLecturaDocumental</c>) ya no decide nada aquí (B-09b). El consentimiento único (C1), la revocación del
/// par (C2) y la confirmación del par (C3) tampoco acotan esta lista: deciden si el Tenant TCE lee lo que se sube, no qué se
/// le pide al Tenant TEC (D10; B9-3: sin consentimiento la Empresa contratista sigue subiendo a sus requerimientos y el Tenant
/// TCE no lo lee). La participación vigente del Tenant TEC en el contrato la exige la propia lectura X-2: una asignación a un
/// contrato que X-2 no devuelve no da nada. Los requisitos de vehículo o máquina no salen: no hay asignación de
/// vehículos. A cada Trabajador asignado solo se le aplica el requisito si su máscara <c>TiposContratacion</c> incluye el
/// <c>TipoContratacion</c> del Trabajador (#2338: la máscara es el único criterio para el Trabajador, también para el
/// Trabajador extranjero) y si un «No aplica» vigente no le quita ese nivel (<see cref="RequisitoTecDto.NoAplicaA"/>).
/// <c>SePideA</c> no se lee en el Trabajador. En los requisitos de Empresa la máscara no acota (llega como 7 o 15) y
/// <c>SePideA</c> ya lo aplicó la base con el país del contrato.
/// <b>Con qué documento.</b> El documento vigente propio de un tipo del catálogo del Tenant TEC cuyo nombre corresponde
/// (<see cref="NombreTipoDocumento"/>; puede haber varios), no eliminado, no anonimizado, no sustituido, no vencido y que la lectura del Tenant TCE podría ver (fuera de la
/// categoría especial de salud salvo el tipo de solo conclusión de aptitud, y sin los PDF generados con datos de otro Cliente
/// empresarial: <see cref="ILectorRequerimientosTec.DocumentosParaOtroAsync"/>). Si el requisito pide un documento específico
/// del Tenant TCE o del Centro, un documento propio general no lo cubre: todavía no hay cómo marcar uno específico. Un
/// documento de un tipo equivalente no cuenta: los equivalentes solo se nombran («Solo texto "también vale"», decisión del
/// 2026-12-03, mientras la lectura X-1 del Tenant TCE no cuente equivalencias).
/// </para>
///
/// <para>
/// Solo para quien tiene la capacidad ParticipanteTec (Administrador del Tenant TEC, en su propio Tenant o con papel
/// Outbound), cuyo alcance de datos es el Tenant entero. Sin permiso devuelve una lista vacía salvo que
/// la pantalla pida distinguir la denegación de una lista legítimamente vacía.
/// </para>
///
/// <para>
/// <b>Veredicto.</b> Con <see cref="ConVeredictos"/>, el requerimiento puede llevar el veredicto del
/// Tenant TCE (<see cref="ILectorVeredictosTec"/>, que ya solo da los de Trabajadores vivos con asignación Confirmada y los de la
/// Empresa, por un contrato con participación vigente). El veredicto se cruza por contrato de acceso, tipo de documento del
/// Tenant TCE (el tipo adjudicado por el validador) y Documento de origen. La aceptación de una versión anterior
/// sigue contando hasta que se acepte la sustituta. Puede coexistir con una subsanación de pago. Se elige la mejor
/// evidencia por nivel con sus fechas transcritas y se muestra la vigencia del nivel más restrictivo.
/// Sin evidencias Aceptadas, manda el documento vigente efectivo. Un rechazo con causa visible
/// Incompleto se distingue del resto. En salud la base oculta tanto la causa como el motivo.
/// Una aptitud médica con conclusión no llega, ni Aceptada ni Rechazada (la función la calla: puede ser «No apto»), así que sigue
/// pendiente de validar. La subida relee los veredictos para detectar aceptaciones incluso sin referencia previa.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerRequerimientosTecQuery(bool ConVeredictos = true, bool AvisarSinPermiso = false) : IRequest<IReadOnlyList<RequerimientoTecDto>>
{
    internal Guid? ContratoDelPlanId { get; init; }
}

public class ObtenerRequerimientosTecQueryHandler(
    ILectorRequerimientosTec lector,
    IConsentimientoLecturaQueryContext consentimientoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IDocumentosQueryContext documentosContext,
    IConfiguracionQueryContext configuracionContext,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound,
    ILectorVeredictosTec lectorVeredictos,
    ReferenciasCorreccionTec? referencias = null)
    : IRequestHandler<ObtenerRequerimientosTecQuery, IReadOnlyList<RequerimientoTecDto>>
{
    private const string EntidadEmpresa = "Empresa";
    private const string EntidadTrabajador = "Trabajador";

    public async Task<IReadOnlyList<RequerimientoTecDto>> Handle(ObtenerRequerimientosTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];

        // C-1: una reasignación entre X-2 y EF no puede separar el «No aplica» de la asignación que se evalúa.
        var (requisitos, asignados) = await lector.ConRequisitosEnInstantaneaAsync(consentimientoContext, async (filas, tenantTcePorContrato, contexto, ct) =>
        {
            // Una capa individual nunca se reparte entre todos los Trabajadores del contrato.
            var delContrato = filas.Where(r => r.CapaPlantilla != nameof(TipoPlantillaRequisitos.PorPuesto)
                && (request.ContratoDelPlanId is null || r.ContratoAccesoId == request.ContratoDelPlanId)).ToList();
            var contratoYCentro = delContrato.Select(r => (r.ContratoAccesoId, r.CentroId)).ToHashSet();
            var contratos = contratoYCentro.Select(c => c.ContratoAccesoId).Distinct().ToList();
            var asignaciones = contratos.Count == 0 ? [] : await contexto.AsignacionesTrabajadorContratoAcceso
                .Where(a => contratos.Contains(a.ContratoAccesoId) && a.RetiradaEnUtc == null
                    && (a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                        || a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada))
                .Select(a => new { a.Id, a.TenantTceId, a.ContratoAccesoId, a.CentroId, a.TrabajadorId, a.Estado })
                .ToListAsync(ct);
            return (delContrato, asignaciones
                .Where(a => contratoYCentro.Contains((a.ContratoAccesoId, a.CentroId))
                    && tenantTcePorContrato.TryGetValue(a.ContratoAccesoId, out var tenantTceId)
                    && a.TenantTceId == tenantTceId)
                .ToList());
        }, cancellationToken);
        if (requisitos.Count == 0)
            return [];

        var hoy = DiaDeNegocio.Hoy();

        // Sin recorte por cartera, como el resto de AutorizacionesLectura: solo lee el Administrador del Tenant TEC
        // (AutorizacionLecturaAutoridad), cuyo alcance de datos es el Tenant entero. Si la autoridad se abre a otro rol,
        // esta Query tiene que recortar por IAlcanceDatosService (lo recuerdan las redes de cartera de lectura y escritura).
        var trabajadorIds = asignados.Select(a => a.TrabajadorId).Distinct().ToList();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Dni, EmpleadoraId = t.EmpresaId ?? t.SubcontrataId, t.TipoContratacion })
            .ToListAsync(cancellationToken);
        var trabajadoresPorId = trabajadores.ToDictionary(t => t.Id);

        // EP-6: la Empresa propia solo es sujeto si es la única Empresa propia no eliminada del Tenant TEC.
        var propias = await empresasContext.Empresas
            .Where(e => e.EsPropia && !e.EstaEliminado)
            .Select(e => new { e.Id, e.RazonSocial })
            .Take(2)
            .ToListAsync(cancellationToken);
        var empresaPropia = propias.Count == 1 ? propias[0] : null;
        var conFormulario = request.ContratoDelPlanId is null || empresaPropia is null
            ? []
            : await trabajadoresContext.Trabajadores.Where(t => trabajadorIds.Contains(t.Id))
                .ConFormularioDelCentro(empresaPropia.Id, hoy).Select(t => t.Id).ToHashSetAsync(cancellationToken);

        var empresaIds = trabajadoresPorId.Values.Where(t => t.EmpleadoraId is not null).Select(t => t.EmpleadoraId!.Value).Distinct().ToList();
        var nombresEmpresa = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var confirmados = asignados.Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .GroupBy(a => (a.ContratoAccesoId, a.TrabajadorId)).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Id);
        var conConfirmacion = asignados.Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .Select(a => (a.ContratoAccesoId, a.TrabajadorId)).ToHashSet();
        var trabajadoresPorContrato = asignados
            .Where(a => trabajadoresPorId.ContainsKey(a.TrabajadorId))
            .GroupBy(a => a.ContratoAccesoId)
            .ToDictionary(g => g.Key, g => g.Select(a => a.TrabajadorId).Distinct().ToList());

        // El catálogo propio se lee entero y se empareja en memoria, con la misma regla que el Tenant TCE.
        var nombresTipo = requisitos.Select(r => r.TipoDocumentoNombre).ToHashSet(NombreTipoDocumento.Comparador);
        var tiposPropios = (await tiposDocumentoContext.TiposDocumento
            .Select(TipoPropioParaRequerimientoTec.Proyeccion)
            .ToListAsync(cancellationToken))
            .Where(t => nombresTipo.Contains(t.Nombre)).ToList();
        var tipoIds = tiposPropios.Select(t => t.Id).ToList();
        var tiposPorNombre = tiposPropios.ToLookup(t => t.Nombre, NombreTipoDocumento.Comparador);

        var sujetoTrabajadorIds = trabajadoresPorId.Keys.ToList();
        var empresaPropiaId = empresaPropia?.Id;
        var operativos = documentosContext.Documentos.Operativos();
        var versiones = request.ConVeredictos ? SustitucionesInbound.Versiones(documentosContext) : operativos;
        var documentos = tipoIds.Count == 0
            ? []
            : await versiones
                .Where(d => tipoIds.Contains(d.TipoDocumentoId)
                            && d.AnonimizadoEnUtc == null
                            && ((d.TrabajadorId != null && sujetoTrabajadorIds.Contains(d.TrabajadorId.Value))
                                || (empresaPropiaId != null && d.EmpresaId == empresaPropiaId)))
                .Select(d => new
                {
                    d.Id,
                    Operativo = !request.ConVeredictos || operativos.Any(o => o.Id == d.Id),
                    d.Version,
                    d.TipoDocumentoId,
                    d.TrabajadorId,
                    d.EmpresaId,
                    d.EstadoVigencia,
                    d.FechaVencimiento,
                    d.FechaEmision,
                    d.CreadoEnUtc,
                    d.EsRenuncia,
                    TieneArchivo = d.ArchivoUrl != null,
                    Sucesor = d.SustituidoPorDocumentoId,
                })
                .ToListAsync(cancellationToken);

        var paraOtro = documentos.Any(d => d.Operativo)
            ? await lector.DocumentosParaOtroAsync(cancellationToken)
            : new HashSet<DocumentoParaOtroTec>();

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);

        // La última aceptación puede ser de un documento de baja que el filtro operativo ya no devuelve.
        IReadOnlyList<VeredictoConEnlaceTec> filasVisibles = request.ConVeredictos
            ? await lectorVeredictos.VeredictosConEnlacesAsync(cancellationToken) : [];
        var conocidos = documentos.Select(d => d.Id).ToHashSet();
        foreach (var fila in filasVisibles)
        {
            var v = fila.Veredicto;
            if (fila.Baja is not { } baja || v.FechaEmision is not { } emision || !conocidos.Add(v.DocumentoOrigenId))
                continue;

            // Una baja puede acreditar o unir dos aceptaciones si luego se rechazó. Nunca
            // figura entre los originales operativos que se pueden editar o sustituir.
            documentos.Add(new
            {
                Id = v.DocumentoOrigenId,
                Operativo = false,
                Version = Guid.Empty,
                baja.TipoDocumentoId,
                baja.TrabajadorId,
                baja.EmpresaId,
                EstadoVigencia = VigenciaDocumento.DesdeFechaOpcional(v.FechaVencimiento).Estado,
                v.FechaVencimiento,
                FechaEmision = emision,
                baja.CreadoEnUtc,
                EsRenuncia = false,
                TieneArchivo = true,
                Sucesor = (Guid?)null
            });
        }

        // Cada requerimiento consulta solo los documentos de su sujeto y de su tipo, no los de todo el Tenant TEC.
        var documentosPorId = documentos.ToDictionary(d => d.Id);
        var documentosDeTrabajador = documentos.ToLookup(d => (d.TrabajadorId, d.TipoDocumentoId));
        var documentosDeEmpresa = documentos.ToLookup(d => (d.EmpresaId, d.TipoDocumentoId));

        var tiposArchivados = tiposPropios.Where(t => t.Archivado).Select(t => t.Id).ToHashSet();
        bool EsDeTipoArchivado(Guid documentoId) =>
            documentosPorId.TryGetValue(documentoId, out var d) && tiposArchivados.Contains(d.TipoDocumentoId);

        // La única forma de crear una referencia: versión y fechas salen siempre de la fila de ese mismo documento.
        OriginalParaCorreccionTec ReferenciaDe(Guid documentoId)
        {
            var d = documentosPorId[documentoId];
            return new(d.Id, d.Version) { Fechas = new(d.CreadoEnUtc, d.FechaEmision) { SinArchivo = !d.TieneArchivo } };
        }

        var veredictos = filasVisibles.ToDictionary(f =>
            (f.Veredicto.ContratoAccesoId, f.Veredicto.TipoDocumentoId, f.Veredicto.DocumentoOrigenId));

        // Decisión del 2026-12-18: solo la cadena explícita de sustituciones enlaza un documento
        // nuevo con el original aceptado; un alta independiente nunca lo releva.
        var sucesores = documentos.Where(d => d.Sucesor is { })
            .ToDictionary(d => d.Id, d => d.Sucesor!.Value);
        bool SucedeA(Guid origen, Guid id)
        {
            var vistos = new HashSet<Guid> { origen };
            for (var actual = origen; sucesores.TryGetValue(actual, out var siguiente) && vistos.Add(siguiente); actual = siguiente)
                if (siguiente == id)
                    return true;
            return false;
        }

        Documental? Evaluar(IReadOnlyList<RequisitoTecDto> niveles, Guid? trabajadorId, Guid? empresaId, out Descartados descartados)
        {
            descartados = Descartados.Ninguno;
            // Un documento general no cubre un nivel que pide uno específico, así que tampoco el requerimiento que lo fusiona.
            if (!CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(niveles.Select(n => n.AmbitoDocumento)))
                return null;

            var idsDelTipo = tiposPorNombre[niveles[0].TipoDocumentoNombre].Where(t => t.EsLegiblePara(niveles[0].TipoDocumentoNombre))
                .Select(t => t.Id).ToHashSet();
            // IN-48: el corte afecta también a lo que esperaba validación, antes de elegir el documento efectivo.
            var participacion = niveles[0];
            var candidatos = idsDelTipo
                .SelectMany(tipo => trabajadorId is not null ? documentosDeTrabajador[(trabajadorId, tipo)] : documentosDeEmpresa[(empresaId, tipo)])
                .Where(d => ParticipacionContratoAcceso.AdmiteSubida(
                    participacion.TratamientoReingreso, participacion.ReingresoEnUtc, d.CreadoEnUtc));

            // El documento efectivo representa al par (tipo, sujeto); el orden es el único de DocumentoEfectivo.
            var ordenados = DocumentoEfectivo.Ordenar(
                candidatos, d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id,
                d => d.EsRenuncia, hoy);
            var contrato = niveles[0].ContratoAccesoId;
            var tipoTce = niveles[0].TipoDocumentoId;
            // Lo que se hizo para otro no llega a este Tenant TCE: aquí es como uno que ya no está en uso. No está entregado y la
            // subida no lo retira, pero una aceptación anterior sigue contando.
            var evaluables = ordenados.Select(original =>
            {
                var d = original with { Operativo = original.Operativo && !paraOtro.Contains(new(contrato, original.Id)) };
                var fila = veredictos.GetValueOrDefault((contrato, tipoTce, d.Id));
                return (Documento: d, Veredicto: fila?.Veredicto, Fila: fila);
            }).ToList();
            var cadena = SustitucionesInbound.DelRequerimiento(evaluables.Select(d => d.Fila).OfType<VeredictoConEnlaceTec>());
            var validos = evaluables.Where(d => d.Documento.Operativo &&
                DocumentoEfectivo.ValidoHoy(d.Documento.EstadoVigencia, d.Documento.FechaVencimiento, hoy, d.Documento.EsRenuncia)).ToList();
            // Sin archivo no hay nada entregado: es un dato propio del Tenant TEC. Lo que el Tenant TCE ya decidió sigue contando.
            var vigentes = validos.Where(d => d.Documento.TieneArchivo || d.Veredicto is not null).ToList();
            descartados = new(
                validos.Where(d => !d.Documento.TieneArchivo).Select(d => d.Documento.Id).ToList(),
                evaluables.Select(d => d.Documento.Id).Where(id => paraOtro.Contains(new(contrato, id))).ToList());
            var registro = vigentes.Count == 0 ? validos.FirstOrDefault().Documento : null;
            var aceptados = evaluables.Where(d => cadena.Cuenta(d.Documento.Id)).ToList();
            if (aceptados.Count > 0)
            {
                var bloqueantes = niveles.Where(nivel => nivel.BloqueaAcceso).ToList();
                // La tolerancia del catálogo del Tenant TCE permite el acceso sin prorrogar el vencimiento que ve el Tenant TEC.
                var porNivel = niveles.Select(nivel =>
                {
                    var plazos = VigenciasDe(nivel).ToList();
                    var opciones = aceptados.Select(d =>
                    {
                        var v = d.Veredicto!;
                        var revision = v.Revisiones?.SingleOrDefault(r => r.RequisitoId == nivel.RequisitoId);
                        var resultado = ValoradorRequisitoInbound.ValorarVigencias(plazos,
                            v.TipoTceAdmiteTolerancia ? nivel.ToleranciaDias ?? 0 : 0, v.FechaEmision!.Value, v.FechaVencimiento, hoy);
                        return (Original: d, Revision: revision, Resultado: resultado);
                    }).ToList();
                    // Si dos originales acreditan el mismo nivel, una revisión pendiente del primero
                    // no debe ocultar la aprobación vigente del segundo.
                    var disponibles = opciones.Where(o => o.Revision is null or { Estado: EstadoRevisionNivelTec.Validada }).ToList();
                    var pendientes = opciones.Where(o => o.Revision?.Estado == EstadoRevisionNivelTec.Pendiente
                        && o.Resultado.Estado != EstadoAptitudInbound.NoApto).ToList();
                    // Si la aceptación anterior venció, la tarea corresponde a la revisión del original
                    // todavía vigente. ParaSubsanar exige además que sea único antes de ofrecer su versión.
                    var subsanables = opciones.Where(o => o.Revision?.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta
                        && o.Resultado.Estado != EstadoAptitudInbound.NoApto).ToList();
                    var candidatas = disponibles.Any(o => o.Resultado.Estado != EstadoAptitudInbound.NoApto) ? disponibles
                        : pendientes.Count > 0 ? pendientes
                        : subsanables.Count > 0 ? subsanables
                        : disponibles.Count > 0 ? disponibles : opciones;
                    var mejor = ValoradorRequisitoInbound.MejorEvidencia(candidatas, o => o.Resultado).Evidencia;
                    return (Nivel: nivel, mejor.Original, mejor.Revision, mejor.Resultado);
                }).ToList();
                var revisiones = porNivel.Where(n => n.Revision is not null).ToDictionary(n => n.Nivel.RequisitoId, n => n.Revision!);
                var exigidos = porNivel.Where(n => bloqueantes.Count == 0 || n.Nivel.BloqueaAcceso).ToList();
                var impedimento = exigidos.Where(n => n.Revision is { Estado: not EstadoRevisionNivelTec.Validada })
                    .OrderBy(n => n.Revision!.Estado == EstadoRevisionNivelTec.Pendiente)
                    .ThenByDescending(n => n.Revision!.FechaUtc).FirstOrDefault();
                var peor = ValoradorRequisitoInbound.PeorNivel(exigidos, n => n.Resultado);
                var evidencia = peor.Original;
                var valoracion = peor.Resultado;

                var sustitutas = evaluables.Where(d => d.Documento.Operativo
                    && d.Veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    && cadena.SustituyeAceptacion(d.Documento.Id)).Take(2).ToArray();
                if (sustitutas.Length == 0 && evidencia.Documento.Operativo
                    && (valoracion.Vencimiento < hoy || impedimento.Revision is not null))
                {
                    var referencia = impedimento.Revision is null ? evidencia.Documento : impedimento.Original.Documento;
                    // Una subida pendiente no desplaza la aceptación vencida. La revisión de un
                    // nivel sí puede exigir subsanar específicamente el original posterior.
                    if (impedimento.Revision is not null)
                    {
                        // Decisión del 2026-12-18: mientras la aceptación siga en vigor, un alta
                        // independiente no desplaza el veredicto que aplica el Tenant TCE; solo su sustituta.
                        var nuevo = vigentes.FirstOrDefault(d => d.Veredicto is null
                            && (valoracion.Vencimiento < hoy || SucedeA(referencia.Id, d.Documento.Id)) &&
                            (d.Documento.CreadoEnUtc > referencia.CreadoEnUtc
                            || d.Documento.CreadoEnUtc == referencia.CreadoEnUtc && d.Documento.FechaEmision > referencia.FechaEmision)).Documento;
                        if (nuevo is not null)
                            return DocumentalDe(VigenciaDocumento.Rehidratar(nuevo.EstadoVigencia, nuevo.FechaVencimiento), vigentes.Count, null) with
                            {
                                Revisiones = revisiones,
                                Pendiente = vigentes.Count == 1 ? ReferenciaDe(nuevo.Id) : null
                            };
                    }
                    var posterior = vigentes.FirstOrDefault(d =>
                        d.Veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                        && (valoracion.Vencimiento < hoy || SucedeA(referencia.Id, d.Documento.Id))
                        && (d.Documento.CreadoEnUtc > referencia.CreadoEnUtc
                            || d.Documento.CreadoEnUtc == referencia.CreadoEnUtc
                            && d.Documento.FechaEmision > referencia.FechaEmision));
                    if (posterior.Veredicto is not null)
                        return DocumentalDe(VigenciaDocumento.Rehidratar(posterior.Documento!.EstadoVigencia, posterior.Documento.FechaVencimiento),
                            vigentes.Count, posterior.Veredicto) with
                        {
                            Rechazado = ParaSubsanar(posterior.Documento.Id, posterior.Veredicto.FechaVeredictoUtc,
                                posterior.Veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null),
                            Revisiones = revisiones
                        };
                }

                var vigencia = valoracion.Vencimiento is { } vence
                    ? VigenciaDocumento.VenceEl(vence)
                    : valoracion.Estado == EstadoAptitudInbound.Apto ? VigenciaDocumento.NoCaduca : VigenciaDocumento.SinConfirmar;
                // Decisión del 2026-12-18: renovar es sustituir. Si la aceptación venció y su original
                // sigue operativo y sin competidor, se renueva ese original en vez de dar de alta otro.
                // Un registro sin archivo que queda sin la aceptada también se sustituye: antes el que la sucede, que conserva la cadena.
                var porCompletar = vigentes.Count > 0 || evidencia.Documento.Operativo ? null
                    : validos.FirstOrDefault(d => SucedeA(evidencia.Documento.Id, d.Documento.Id)).Documento ?? registro;
                var completar = porCompletar is null ? null : ReferenciaDe(porCompletar.Id);
                var paraRenovar = vigentes.Count == 1
                    ? ReferenciaDe(vigentes[0].Documento.Id) with { EsRenovacion = true }
                    : vigentes.Count == 0 && evidencia.Documento.Operativo
                      && evidencia.Veredicto is { Estado: EstadoVeredictoTec.Aceptada }
                        ? ReferenciaDe(evidencia.Documento.Id) with { EsRenovacion = true }
                        : completar is null ? null : completar with { EsRenovacion = true };
                var pendienteNuevo = vigentes.Count == 1 && vigentes[0].Veredicto is null
                    ? ReferenciaDe(vigentes[0].Documento.Id) : null;
                var rechazoNuevo = vigentes.Count == 1 && vigentes[0].Veredicto is { Estado: EstadoVeredictoTec.Rechazada } rechazo
                    ? ParaSubsanar(vigentes[0].Documento.Id, rechazo.FechaVeredictoUtc,
                        rechazo.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null) : null;
                // El motivo sigue visible aunque otro original impida elegir automáticamente.
                // También se puede corregir la sustituta vencida si no compite con otro vigente.
                var rechazoSustituta = sustitutas is [var candidata] ? VeredictoDe(candidata.Veredicto) : null;
                if (vigentes.Count == 0 && rechazoSustituta is { } vencida)
                    rechazoNuevo = ReferenciaDe(vencida.DocumentoOrigenId) with
                    {
                        Rechazo = new(contrato, tipoTce, vencida.FechaVeredictoUtc, vencida.EsIncompleto, null)
                    };
                if (impedimento.Revision is { } revision)
                {
                    // La tolerancia del Tenant TCE no proporciona al Tenant TEC un original vigente que subsanar.
                    var renovar = vigentes.Count == 0 || valoracion.Estado == EstadoAptitudInbound.NoApto;
                    return DocumentalDe(vigencia, vigentes.Count, null) with
                    {
                        Revisiones = revisiones,
                        RequiereRenovacion = renovar,
                        RechazoSustituta = rechazoSustituta,
                        Renovacion = renovar ? paraRenovar : null,
                        Registro = completar,
                        Rechazado = rechazoNuevo ?? (!renovar && revision.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta
                            ? ParaSubsanar(impedimento.Original.Documento.Id, revision.FechaUtc,
                                revision.Estado == EstadoRevisionNivelTec.Incompleta, revision)
                            : null),
                        Pendiente = pendienteNuevo ?? (!renovar && revision.Estado == EstadoRevisionNivelTec.Pendiente
                            && vigentes.Count == 1 && vigentes[0].Documento.Id == impedimento.Original.Documento.Id
                            ? ReferenciaDe(vigentes[0].Documento.Id) with { RevisionPendiente = revision }
                            : null),
                        Vencimiento = valoracion.Vencimiento,
                        Veredicto = renovar || revision.Estado == EstadoRevisionNivelTec.Pendiente ? null
                            : new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, null, revision.FechaUtc,
                                impedimento.Original.Documento.Id, revision.Estado == EstadoRevisionNivelTec.Incompleta)
                    };
                }
                // La revisión de pago sigue las fechas del Tenant TCE. Solo ParaSubsanar exige
                // que el mismo original siga vigente y sea único en el Tenant TEC.
                var subsanacion = porNivel.Where(n => !n.Nivel.BloqueaAcceso
                        && n.Revision?.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta)
                    .OrderByDescending(n => n.Revision!.FechaUtc).ThenBy(n => n.Nivel.RequisitoId)
                    .FirstOrDefault();
                var rechazado = subsanacion.Revision is { } pago
                    ? ParaSubsanar(subsanacion.Original.Documento.Id, pago.FechaUtc, pago.Estado == EstadoRevisionNivelTec.Incompleta, pago)
                    : null;
                var rechazoIndependiente = sustitutas.Length == 0 && vigentes is [{ Veredicto: { Estado: EstadoVeredictoTec.Rechazada } ajeno }]
                    ? VeredictoDe(ajeno) : null;
                return DocumentalDe(vigencia, vigentes.Count, evidencia.Veredicto) with
                {
                    Revisiones = revisiones,
                    Renovacion = rechazado is null ? paraRenovar : rechazado with { EsRenovacion = true },
                    Registro = completar,
                    SubsanacionPago = subsanacion.Revision,
                    Rechazado = rechazoSustituta is not null ? rechazoNuevo : rechazado ?? rechazoNuevo,
                    RechazoSustituta = rechazoSustituta,
                    RechazoIndependiente = rechazoIndependiente,
                    Pendiente = pendienteNuevo
                };
            }

            if (registro is not null)
                return DocumentalDe(VigenciaDocumento.Rehidratar(registro.EstadoVigencia, registro.FechaVencimiento), 1, null) with
                {
                    SinArchivo = true,
                    Registro = request.ConVeredictos ? ReferenciaDe(registro.Id) : null
                };

            if (vigentes.Count == 0)
                return null;

            var (documento, veredicto, _) = vigentes[0];
            return DocumentalDe(VigenciaDocumento.Rehidratar(documento.EstadoVigencia, documento.FechaVencimiento),
                vigentes.Count, veredicto) with
            {
                Rechazado = veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    ? ParaSubsanar(documento.Id, veredicto.FechaVeredictoUtc,
                        veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null)
                    : null,
                Pendiente = request.ConVeredictos && vigentes.Count == 1 && veredicto is null
                    ? ReferenciaDe(documento.Id)
                    : null
            };

            OriginalParaCorreccionTec? ParaSubsanar(Guid id, DateTime fecha, bool incompleto, RevisionNivelTecDto? revision)
            {
                if (vigentes.Count != 1 || vigentes[0].Documento.Id != id)
                    return null;
                return ReferenciaDe(id) with
                {
                    Rechazo = new(contrato, tipoTce, fecha, incompleto, revision)
                };
            }
        }

        Documental DocumentalDe(VigenciaDocumento vigencia, int cuantos, VeredictoTecDto? veredicto) =>
            new(
                CalculadoraEstadoDocumento.Calcular(vigencia, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias),
                vigencia.FechaVencimiento,
                cuantos,
                VeredictoDe(veredicto));

        static VeredictoRequerimientoTecDto? VeredictoDe(VeredictoTecDto? veredicto) =>
                veredicto is null
                    ? null
                    : new VeredictoRequerimientoTecDto(
                        veredicto.Estado,
                        veredicto.Estado == EstadoVeredictoTec.Rechazada ? veredicto.MotivoRechazo : null,
                        veredicto.FechaVeredictoUtc,
                        veredicto.DocumentoOrigenId,
                        EsIncompleto: veredicto.Estado == EstadoVeredictoTec.Rechazada
                            && veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto);

        // «Cubre N niveles»: un requerimiento por (contrato de acceso, tipo de documento del Tenant TCE, sujeto). Cada nivel
        // se filtra por sujeto antes de fusionar, para que un nivel que no se le pide no endurezca ni quite nada.
        var resultado = new List<RequerimientoTecDto>();
        foreach (var porTipo in requisitos.GroupBy(r => (r.ContratoAccesoId, r.TipoDocumentoId)))
        {
            var contrato = porTipo.Key.ContratoAccesoId;
            var tiposDelNombre = tiposPorNombre[porTipo.First().TipoDocumentoNombre];
            VeredictoTecDto? VeredictoSobre(Guid documentoId) =>
                veredictos.GetValueOrDefault((porTipo.Key.ContratoAccesoId, porTipo.Key.TipoDocumentoId, documentoId))?.Veredicto;

            // SePideA ya lo aplicó la lectura X-2 con el país de la Empresa contratista del contrato (sin país, se pide todo),
            // y el «No aplica» de la Empresa solo puede ser para todos, que la base ya quitó.
            var deEmpresa = porTipo.Where(r => string.Equals(r.Entidad, EntidadEmpresa, StringComparison.Ordinal)).ToList();
            if (deEmpresa.Count > 0 && empresaPropia is not null)
            {
                resultado.Add(Fila(deEmpresa, SujetoRequerimientoTec.Empresa, empresaPropia.Id, empresaPropia.RazonSocial,
                    empresaPropia.RazonSocial, Evaluar(deEmpresa, null, empresaPropia.Id, out var descartados), tiposDelNombre, request.ConVeredictos, VeredictoSobre, EsDeTipoArchivado) with
                {
                    RegistrosSinArchivo = descartados.SinArchivo,
                    DocumentosParaOtro = descartados.ParaOtro,
                });
            }

            var deTrabajador = porTipo.Where(r => string.Equals(r.Entidad, EntidadTrabajador, StringComparison.Ordinal)).ToList();
            if (deTrabajador.Count == 0)
                continue;

            foreach (var trabajadorId in trabajadoresPorContrato.GetValueOrDefault(contrato) ?? [])
            {
                var trabajador = trabajadoresPorId[trabajadorId];
                // La máscara de contratación es el único criterio para pedir algo a un Trabajador (#2338): un requisito
                // solo de Extranjero no se pide a un Trabajador por cuenta ajena. «Se pide a» no se lee en el Trabajador.
                // El Tenant TEC aplica la modalidad. Un requisito que aquí no se pide puede bloquear la aptitud en el Tenant TCE.
                // shortcut: el Tenant TCE exige todas las modalidades, revisar en el piloto o ante un caso real de ETT o Trabajador extranjero (B15b-8)
                // «No aplica» de ese Trabajador en el contrato (B-15b): el Tenant TCE no le exige ese nivel.
                var niveles = deTrabajador
                    .Where(r => ((TiposContratacion)r.TiposContratacion).Incluye(trabajador.TipoContratacion) && !r.NoAplicaA(trabajadorId))
                    .ToList();
                if (niveles.Count == 0)
                    continue;

                var empresa = trabajador.EmpleadoraId is { } id ? nombresEmpresa.GetValueOrDefault(id) ?? string.Empty : string.Empty;
                resultado.Add(Fila(niveles, SujetoRequerimientoTec.Trabajador, trabajadorId,
                    $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), empresa, Evaluar(niveles, trabajadorId, null, out var descartados), tiposDelNombre,
                    request.ConVeredictos, VeredictoSobre, EsDeTipoArchivado) with
                {
                    RegistrosSinArchivo = descartados.SinArchivo,
                    DocumentosParaOtro = descartados.ParaOtro,
                    SujetoDocumento = DniParcialAptosHoy.Enmascarar(trabajador.Dni),
                    AsignacionSinConfirmar = !conConfirmacion.Contains((contrato, trabajadorId)),
                    AsignacionConfirmada = request.ContratoDelPlanId.HasValue && confirmados.ContainsKey((contrato, trabajadorId)),
                    AsignacionId = request.ContratoDelPlanId.HasValue && confirmados.TryGetValue((contrato, trabajadorId), out var asignacionId)
                        ? asignacionId : null,
                    AdmiteFormulario = conFormulario.Contains(trabajadorId),
                });
            }
            // VehiculoOMaquina u otro valor: no hay sujeto asignado (D8), no sale.
        }

        // Con el Centro de baja, lo que falta por entregar deja de pedirse. Sin veredictos solo se consulta a quién se aplica el tipo.
        if (request.ConVeredictos)
            resultado.RemoveAll(f => f.CentroEliminado && f.Veredicto is null
                && f.Estado != EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);

        if (request.AvisarSinPermiso && request.ConVeredictos && referencias is not null)
            referencias.Recordar(await currentUserService.ObtenerUsuarioActualIdAsync(), resultado);
        return resultado;
    }

    private static IEnumerable<VigenciaNivel> VigenciasDe(RequisitoTecDto nivel)
    {
        yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(nivel.ModoVigencia), nivel.VigenciaMeses);
        if (nivel.ModoVigenciaAdicional is { } adicional)
            yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(adicional), nivel.VigenciaMesesAdicional);
    }

    /// <summary>
    /// El requerimiento que fusiona los niveles de un tipo para un sujeto, sin rebajar nada (R-2): bloquea si bloquea uno
    /// (como <c>RequisitoEfectivo.BloqueaAcceso</c>), lleva todos los criterios y solo los equivalentes comunes a todos.
    /// </summary>
    private static RequerimientoTecDto Fila(
        IReadOnlyList<RequisitoTecDto> niveles, SujetoRequerimientoTec sujeto, Guid sujetoId, string sujetoNombre, string empresaNombre,
        Documental? documento, IEnumerable<TipoPropioParaRequerimientoTec> tiposDelNombre, bool conVeredictos,
        Func<Guid, VeredictoTecDto?> veredictoSobre, Func<Guid, bool> esDeTipoArchivado)
    {
        var ordenados = niveles.OrderBy(n => OrdenDeCapa(n.CapaPlantilla)).ThenBy(n => n.RequisitoId).ToList();
        var primero = ordenados[0];
        var centroEliminado = primero.CentroEliminado;
        // Nada que renovar en un Centro de baja: la fila enseña el documento que haya, no uno por subir.
        if (centroEliminado && documento is not null)
            documento = documento with { RequiereRenovacion = false };
        // Sin veredictos el historial consulta la aplicabilidad del tipo, incluso con varios originales.
        var admiteGeneral = CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(niveles.Select(n => n.AmbitoDocumento));
        var problemaDelTipo = admiteGeneral
            ? CriterioSubidaRequerimientoTec.ProblemaDelTipo(tiposDelNombre, primero.TipoDocumentoNombre, sujeto) : null;
        var historialSinSubida = centroEliminado && admiteGeneral && problemaDelTipo is null;
        if (centroEliminado)
            problemaDelTipo = null;
        var tipoAdmitido = !centroEliminado && admiteGeneral && problemaDelTipo is null;
        var varios = conVeredictos && documento is { Cuantos: > 1 };
        var admiteSubida = tipoAdmitido && !varios && (documento?.RechazoSustituta is not { } sustituta
            || documento.Rechazado?.DocumentoId == sustituta.DocumentoOrigenId);
        var criterios = ordenados.Select(n => n.Criterio).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        var equivalentes = ordenados.Skip(1).Aggregate(
            (IEnumerable<string>)(primero.TiposEquivalentesNombres ?? []),
            (comunes, n) => comunes.Intersect(n.TiposEquivalentesNombres ?? [], StringComparer.Ordinal)).ToList();

        var fila = new RequerimientoTecDto(
            IdRequerimientoTec.De(primero.ContratoAccesoId, primero.TipoDocumentoId, sujeto, sujetoId),
            primero.ContratoAccesoId, primero.TipoDocumentoId, sujeto, sujetoId,
            primero.TenantTceNombre, primero.ClienteEmpresarialNombre, primero.CentroNombre, primero.TipoDocumentoNombre,
            criterios.Count == 0 ? null : string.Join(" · ", criterios),
            ordenados.Select(n => new NivelRequerimientoTecDto(n.RequisitoId, n.CapaPlantilla, n.AmbitoDocumento)
            {
                Revision = documento?.Revisiones?.GetValueOrDefault(n.RequisitoId)
            }).ToList(),
            ordenados.Any(n => n.BloqueaAcceso), empresaNombre, sujetoNombre,
            documento switch
            {
                { RequiereRenovacion: true } => EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
                { Cuantos: > 0, SinArchivo: false } => EstadoRequerimientoTecSinVeredicto.PendienteDeValidar,
                null or { SinArchivo: true } when primero.TratamientoReingreso == TratamientoRequisitosReingreso.Rechazar =>
                    EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso,
                _ => EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            },
            documento?.Estado, documento?.Vencimiento, documento?.Cuantos ?? 0,
            tiposDelNombre.Any(t => t.SoloConclusionAptitud), equivalentes, documento?.Veredicto)
        {
            CentroEliminado = centroEliminado,
            HistorialSinSubida = historialSinSubida,
            AdmiteSubida = admiteSubida,
            ProblemaTipoPropio = problemaDelTipo,
            BloqueadoPorVariosOriginales = tipoAdmitido && varios,
            BloqueadoPorSustitutaRechazada = tipoAdmitido && !varios && !admiteSubida && documento?.RechazoSustituta is not null,
            RequiereRenovacion = documento?.RequiereRenovacion == true,
            SubsanacionPago = documento?.SubsanacionPago,
            OriginalParaRenovacion = admiteSubida ? documento?.Renovacion : null,
            CentroDelContratoId = primero.CentroId,
            TratamientoReingreso = primero.TratamientoReingreso,
            ReingresoEnUtc = primero.ReingresoEnUtc,
            PendienteDeValidacion = admiteSubida ? documento?.Pendiente : null,
            OriginalRechazado = admiteSubida ? documento?.Rechazado : null,
            RegistroSinArchivo = admiteSubida ? documento?.Registro : null,
            RechazoSustituta = documento?.RechazoSustituta,
            RechazoIndependiente = documento?.RechazoIndependiente,
        };
        if (fila.OriginalSustituible is { } original)
            fila = fila with { DecisionDelOriginal = DecisionObservadaTec.De(veredictoSobre(original.DocumentoId), niveles.Select(n => n.RequisitoId)) };
        if (!conVeredictos || !fila.AdmiteSubida)
            return fila;
        if (fila.SustituiriaOtroOriginal)
            return fila with { AdmiteSubida = false, OtroOriginalVigente = true };
        // Un tipo archivado no admite versiones nuevas y un alta con el activo dejaría dos originales. Se dice antes de subir.
        return fila.OriginalSustituible is { } sustituible && esDeTipoArchivado(sustituible.DocumentoId)
            ? fila with
            {
                AdmiteSubida = false,
                ProblemaTipoPropio = ProblemaTipoPropioTec.NoUtilizable,
            }
            : fila;
    }

    /// <summary>
    /// El orden de <c>ResolucionRequisitosPorCapas</c>: las capas de plantilla por <see cref="TipoPlantillaRequisitos"/> y, después,
    /// los niveles incluidos en el contrato y cualquier capa que no se conozca.
    /// </summary>
    private static int OrdenDeCapa(string capa) =>
        Enum.TryParse<TipoPlantillaRequisitos>(capa, ignoreCase: false, out var tipo) && Enum.IsDefined(tipo) ? (int)tipo : int.MaxValue;

    /// <summary>Documentos del sujeto y del tipo que no cuentan como entregados.</summary>
    private sealed record Descartados(IReadOnlyCollection<Guid> SinArchivo, IReadOnlyCollection<Guid> ParaOtro)
    {
        public static readonly Descartados Ninguno = new([], []);
    }

    private sealed record Documental(EstadoDocumento Estado, DateOnly? Vencimiento, int Cuantos, VeredictoRequerimientoTecDto? Veredicto)
    {
        public VeredictoRequerimientoTecDto? RechazoSustituta { get; init; }
        public VeredictoRequerimientoTecDto? RechazoIndependiente { get; init; }
        public OriginalParaCorreccionTec? Pendiente { get; init; }
        public OriginalParaCorreccionTec? Rechazado { get; init; }
        public OriginalParaCorreccionTec? Renovacion { get; init; }
        public OriginalParaCorreccionTec? Registro { get; init; }
        public RevisionNivelTecDto? SubsanacionPago { get; init; }
        public bool RequiereRenovacion { get; init; }
        /// <summary>Solo hay un registro con fechas: falta subir el archivo, que lo sustituye.</summary>
        public bool SinArchivo { get; init; }
        public IReadOnlyDictionary<Guid, RevisionNivelTecDto>? Revisiones { get; init; }
    }
}

/// <summary>
/// El identificador de un requerimiento: UUID v5 (RFC 9562, SHA-1 con espacio de nombres) de la clave contrato de acceso,
/// tipo de documento del Tenant TCE y sujeto. Determinista para que la pantalla pueda volver a encontrar la fila (la ruta de
/// subida lo lleva), sin guardar nada. No es secreto ni autoridad: la subida recibe la clave y la revalida en el servidor.
/// El nombre lleva la marca <c>tipo</c> para que nunca coincida con el de un requerimiento de la clave anterior por nivel.
/// </summary>
public static class IdRequerimientoTec
{
    private static readonly Guid EspacioDeNombres = Guid.Parse("3f6b1d0e-8c2a-4e57-9b41-5a7c2e9d8f13");

    public static Guid De(Guid contratoAccesoId, Guid tipoDocumentoId, SujetoRequerimientoTec sujeto, Guid sujetoId) =>
        V5(EspacioDeNombres, $"{contratoAccesoId:D}/tipo/{tipoDocumentoId:D}/{sujeto}/{sujetoId:D}");

    /// <summary>UUID v5 de <paramref name="nombre"/> (UTF-8) en <paramref name="espacio"/>, con los bytes en orden de red.</summary>
    public static Guid V5(Guid espacio, string nombre)
    {
        var bytesNombre = Encoding.UTF8.GetBytes(nombre);
        var datos = new byte[16 + bytesNombre.Length];
        espacio.TryWriteBytes(datos, bigEndian: true, out _);
        bytesNombre.CopyTo(datos, 16);

        // SHA-1 lo fija la RFC para la versión 5: aquí no protege nada, solo deriva un identificador estable.
#pragma warning disable CA5350
        var hash = SHA1.HashData(datos);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
