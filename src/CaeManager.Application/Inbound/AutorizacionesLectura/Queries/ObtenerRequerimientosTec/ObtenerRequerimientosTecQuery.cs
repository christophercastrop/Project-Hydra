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
/// Los niveles que cubre, ya sin los que un «No aplica» quita a ese sujeto, ordenados como la
/// resolución por capas (<c>ResolucionRequisitosPorCapas</c>): por capa y, al final, los incluidos en el contrato.
/// </param>
/// <param name="BloqueaAcceso">Si lo bloquea cualquiera de los niveles: manda el más exigente (Q13 y R-2).</param>
/// <param name="EmpresaNombre">La Empresa a la que toca: la Empresa propia del Tenant TEC o la empleadora del Trabajador,
/// sea su Empresa o una Empresa subcontratista.</param>
/// <param name="SujetoNombre">El nombre del Trabajador asignado o la razón social de la Empresa propia.</param>
/// <param name="DocumentoVencimiento">El vencimiento del requerimiento con las evidencias Aceptadas, o el del documento vigente propio.</param>
/// <param name="DocumentosVigentes">
/// Cuántos documentos vigentes propios tiene el sujeto del tipo que describe la fila: el pedido o <see cref="TipoQueCubreNombre"/>.
/// </param>
/// <param name="TiposEquivalentesNombres">
/// Los tipos que «también valen» para todos los niveles a la vez (<see cref="RequisitoTecDto.TiposEquivalentesNombres"/>): una
/// equivalencia solo cubre el nivel al que apunta. Vacío si no se cuentan. Son los que se pueden anunciar;
/// el documento que ya cubre la fila va en <see cref="TipoQueCubreNombre"/>, y puede no estar aquí si solo vale para los niveles
/// exigidos.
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
    /// <summary>
    /// El nombre del tipo del documento propio que cubre el requerimiento, si no es el pedido sino uno que ese Tenant TCE declara
    /// equivalente. Entonces el estado, las fechas y los originales de la fila son los de ese documento. Nulo en los demás casos.
    /// </summary>
    public string? TipoQueCubreNombre { get; init; }
    /// <summary>
    /// Con <see cref="TipoQueCubreNombre"/>, la fila que habría solo con los documentos del tipo pedido: la acción aparte de
    /// subir ese tipo sale de ella, sin tocar el equivalente. No es otro requerimiento: tiene el mismo <see cref="Id"/>.
    /// </summary>
    public RequerimientoTecDto? SubidaDelTipoPedido { get; init; }

    /// <summary>Con qué originales trabaja una subida: los del tipo pedido o, con su nombre, los del equivalente que cubre la fila.</summary>
    internal RequerimientoTecDto? ParaSubir(string? tipoEquivalenteNombre) =>
        tipoEquivalenteNombre is null ? SubidaDelTipoPedido ?? this
        : string.Equals(TipoQueCubreNombre, tipoEquivalenteNombre, StringComparison.Ordinal) ? this : null;

    /// <summary>Los niveles y el catálogo admiten la subida directa. Con veredictos se exige además que el original sea inequívoco.</summary>
    public bool AdmiteSubida { get; init; }
    // Solo para comprobar en el servidor las filas de la misma instantánea de X-2.
    internal Guid TenantDeDestino { get; init; }

    /// <summary>Destino que se muestra antes de subir. El servidor lo vuelve a calcular al guardar.</summary>
    public DestinatarioDocumento? DestinoPropuesto { get; init; }

    /// <summary>
    /// Los niveles admiten la subida directa, pero el catálogo propio no da un tipo con el que subirlo: la fila dice cuál y por
    /// qué en vez de quedarse sin acción. También si el original que habría que sustituir es de un tipo archivado, aunque haya
    /// otro activo; entonces la fila sigue nombrando ese original, sin referencia que enviar. Nulo si no hay ningún problema de catálogo.
    /// </summary>
    public ProblemaTipoPropioTec? ProblemaTipoPropio { get; init; }
    /// <summary>
    /// El Tenant TCE ha dado de baja el Centro: no se pide ni se admite nada nuevo. La fila solo sale si hay algo entregado o
    /// decidido, para consultarlo.
    /// </summary>
    public bool CentroEliminado { get; init; }
    /// <summary>Con el Centro de Trabajo de baja se conserva el historial del tipo utilizable para el destinatario resuelto.</summary>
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

    /// <summary>La preparación local no implica que el consentimiento exponga esta Empresa propia.</summary>
    public bool EmpresaSinEleccion { get; init; }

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
/// agrupación y el orden de <c>ResolucionRequisitosPorCapas</c>. El Perfil y el «No aplica» se aplican a cada
/// nivel antes de fusionar. Al fusionar no se rebaja nada (R-2, gana lo más exigente): bloquea si bloquea un nivel; si un nivel
/// pide un documento específico, un documento general no cubre el requerimiento; y solo «también vale» el tipo equivalente
/// en todos los niveles. La vigencia de cada nivel se aplica al documento con veredicto Aceptado, sea del tipo pedido o equivalente.
/// <b>A quién.</b> Solo a sujetos asignados (D8): los Trabajadores con una asignación sin retirar
/// (<see cref="AsignacionTrabajadorContratoAcceso"/>) al mismo Tenant TCE, contrato de acceso y Centro actual,
/// Pendiente de confirmar o Confirmada (C-1). Mientras está pendiente, el Tenant TEC ya ve los requerimientos y sube
/// documentos (D5), aunque el Tenant TCE no los lea hasta confirmar (C4). El
/// Centro es el que devuelve X-2, y los Trabajadores, no eliminados ni anonimizados; y la Empresa propia en cada contrato que devuelve X-2, si el Tenant TEC tiene
/// exactamente una Empresa propia no eliminada (EP-6; CA-22: los documentos generales van siempre, ya no hay
/// <c>IncluyeDocumentosEmpresa</c>). Un contrato sin asignaciones solo da los requerimientos de la Empresa. La autorización M1
/// (<c>AutorizacionesLecturaDocumental</c>) ya no decide nada aquí (B-09b). El consentimiento único (C1), la revocación del
/// par (C2) y la confirmación del par (C3) condicionan las capas individuales de Perfil. Las comunes se siguen
/// pidiendo sin consentimiento si X-2 acredita la participación. No hay asignaciones de vehículos.
/// B15b-8: hasta el piloto ambos Tenants piden todos los niveles sin discriminar por modalidad de contratación.
/// Se mantienen los «No aplica» de cada Trabajador y el filtro por país del contrato para la Empresa.
/// <b>Con qué documento.</b> El documento vigente propio de un tipo del catálogo del Tenant TEC con el nombre correspondiente
/// (<see cref="NombreTipoDocumento"/>), no eliminado, no anonimizado, no sustituido, no vencido y que la lectura del Tenant TCE podría ver (fuera de la
/// categoría especial de salud salvo el tipo de solo conclusión de aptitud). Si el requisito pide un documento específico
/// del Tenant TCE o del Centro, solo lo cubre el ámbito pedido, salvo las aceptaciones transitorias de CA-17.
/// <b>Equivalentes.</b> Solo se cuentan con el interruptor habilitado y una lectura de veredictos con cobertura por nivel.
/// En otro caso no se anuncia ninguno y se pide el tipo original. Cuando se cuentan, cada equivalencia se aplica nivel a
/// nivel como en la aptitud: si queda sin cubrir un nivel exigido (los que bloquean o, si ninguno bloquea, todos), falta. Sin
/// veredicto vale por el nombre del tipo y queda pendiente de validar; con él, solo si la base dice qué niveles cubre
/// (<see cref="VeredictoConEnlaceTec.RequisitosPorEquivalencia"/>). La tolerancia no se le aplica, para no enseñar la configuración del
/// tipo, y de una aceptación de salud no se dice nada: sigue pendiente de validar. Los originales se cuentan por tipo propio,
/// así que un equivalente y un documento del tipo pedido no compiten.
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
/// Tenant TCE (el tipo adjudicado por el validador, el pedido o uno equivalente) y Documento de origen. La aceptación de una versión anterior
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

// Solo para el plan de un contrato. Las filas por sujeto se generan después de filtrar por
// asignación y Perfil, por lo que su ausencia no dice qué pide el contrato.
internal sealed class RequerimientosDelPlanTec(Guid contratoId, bool sinDocumentosDeTrabajador, List<RequerimientoTecDto> filas)
    : System.Collections.ObjectModel.ReadOnlyCollection<RequerimientoTecDto>(filas)
{
    internal Guid ContratoId { get; } = contratoId;
    internal bool SinDocumentosDeTrabajador { get; } = sinDocumentosDeTrabajador;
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
    ReferenciasCorreccionTec? referencias = null,
    EquivalenciasRequerimientosTec? opcionesEquivalencias = null)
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
        var (requisitos, asignados, destinos, elegida) = await lector.ConRequisitosEnInstantaneaAsync(consentimientoContext, async (filas, tenantTcePorContrato, contexto, ct) =>
        {
            // Una capa individual nunca se reparte entre todos los Trabajadores del contrato.
            var delContrato = filas.Where(r => (r.AsignacionPerfilId is null
                    ? r.CapaPlantilla != nameof(TipoPlantillaRequisitos.PorPuesto)
                    : r.Entidad == EntidadTrabajador && r.CapaPlantilla is nameof(TipoPlantillaRequisitos.PorPuesto)
                        or nameof(TipoPlantillaRequisitos.PorActividad) or nameof(TipoPlantillaRequisitos.PorRiesgo))
                && (request.ContratoDelPlanId is null || r.ContratoAccesoId == request.ContratoDelPlanId)).ToList();
            var contratoYCentro = delContrato.Select(r => (r.ContratoAccesoId, r.CentroId)).ToHashSet();
            var contratos = contratoYCentro.Select(c => c.ContratoAccesoId).Distinct().ToList();
            var asignaciones = contratos.Count == 0 ? [] : await contexto.AsignacionesTrabajadorContratoAcceso.SinCierreEfectivo()
                .Where(a => contratos.Contains(a.ContratoAccesoId) && a.RetiradaEnUtc == null
                    && (a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                        || a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada))
                .Select(a => new { a.Id, a.TenantTceId, a.ContratoAccesoId, a.CentroId, a.TrabajadorId, a.Estado })
                .ToListAsync(ct);
            var empresaId = await contexto.ConsentimientosLecturaDocumental
                .Where(c => c.RevocadoEnUtc == null).Select(c => c.EmpresaPropiaElegidaId).SingleOrDefaultAsync(ct);
            return (delContrato, asignaciones
                .Where(a => contratoYCentro.Contains((a.ContratoAccesoId, a.CentroId))
                    && tenantTcePorContrato.TryGetValue(a.ContratoAccesoId, out var tenantTceId)
                    && a.TenantTceId == tenantTceId)
                .ToList(), tenantTcePorContrato, empresaId);
        }, cancellationToken);
        IReadOnlyList<RequerimientoTecDto> ParaLaConsulta(List<RequerimientoTecDto> filas) =>
            request.ContratoDelPlanId is { } contratoId
                ? new RequerimientosDelPlanTec(contratoId,
                    !requisitos.Any(r => r.Entidad == EntidadTrabajador || r.CentroEliminado), filas)
                : filas;

        if (requisitos.Count == 0)
            return ParaLaConsulta([]);

        var hoy = DiaDeNegocio.Hoy();

        // Sin recorte por cartera, como el resto de AutorizacionesLectura: solo lee el Administrador del Tenant TEC
        // (AutorizacionLecturaAutoridad), cuyo alcance de datos es el Tenant entero. Si la autoridad se abre a otro rol,
        // esta Query tiene que recortar por IAlcanceDatosService (lo recuerdan las redes de cartera de lectura y escritura).
        var trabajadorIds = asignados.Select(a => a.TrabajadorId).Distinct().ToList();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Dni, EmpleadoraId = t.EmpresaId ?? t.SubcontrataId })
            .ToListAsync(cancellationToken);
        var trabajadoresPorId = trabajadores.ToDictionary(t => t.Id);

        // EP-6: en la preparación local sin elección solo se puede identificar a la única Empresa propia.
        // La entrega entre Tenants exige siempre la elección explícita en el consentimiento vigente.
        var propias = await empresasContext.Empresas
            .Where(e => e.EsPropia && !e.EstaEliminado && (elegida == null || e.Id == elegida))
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
            .ToDictionary(g => g.Key, g => g.Single());
        var conConfirmacion = asignados.Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .Select(a => (a.ContratoAccesoId, a.TrabajadorId)).ToHashSet();
        var trabajadoresPorContrato = asignados
            .Where(a => trabajadoresPorId.ContainsKey(a.TrabajadorId))
            .GroupBy(a => a.ContratoAccesoId)
            .ToDictionary(g => g.Key, g => g.Select(a => a.TrabajadorId).Distinct().ToList());

        var contarEquivalentes = request.ConVeredictos && opcionesEquivalencias is { Habilitadas: true }
            && lectorVeredictos.DevuelveCoberturaPorEquivalencia;
        // El catálogo propio se lee entero y se empareja en memoria, con la misma regla que el Tenant TCE.
        var nombresTipo = requisitos.Select(r => r.TipoDocumentoNombre)
            .Concat(contarEquivalentes ? requisitos.SelectMany(r => r.TiposEquivalentesNombres ?? []) : [])
            .ToHashSet(NombreTipoDocumento.Comparador);
        var tiposPropios = (await tiposDocumentoContext.TiposDocumento
            .Select(TipoPropioParaRequerimientoTec.Proyeccion)
            .ToListAsync(cancellationToken))
            .Where(t => nombresTipo.Contains(t.Nombre)).ToList();
        var tipoIds = tiposPropios.Select(t => t.Id).ToList();
        var tiposPorNombre = tiposPropios.ToLookup(t => t.Nombre, NombreTipoDocumento.Comparador);

        var sujetoTrabajadorIds = trabajadoresPorId.Keys.ToList();
        var empresaPropiaId = empresaPropia?.Id;
        var tenants = destinos.Values.Distinct().ToArray();
        var centros = requisitos.Select(r => r.CentroId).Distinct().ToArray();
        var historial = SustitucionesInbound.Versiones(documentosContext);
        var operativos = historial.DeContratosInbound(tenants, centros, incluirHistorial: false);
        var versiones = request.ConVeredictos ? historial.DeContratosInbound(tenants, centros, incluirHistorial: true) : operativos;
        var documentos = tipoIds.Count == 0
            ? []
            : await versiones
                .Where(d => tipoIds.Contains(d.TipoDocumentoId)
                            && d.AnonimizadoEnUtc == null
                            && ((d.TrabajadorId != null && sujetoTrabajadorIds.Contains(d.TrabajadorId.Value))
                                || (empresaPropiaId != null && d.EmpresaId == empresaPropiaId)))
                .Select(d => new DocumentoPropio
                {
                    Id = d.Id,
                    Destino = d.DestinatarioTenantTceId,
                    CentroDestino = d.DestinatarioCentroTceId,
                    Operativo = !request.ConVeredictos || operativos.Any(o => o.Id == d.Id),
                    Version = d.Version,
                    TipoDocumentoId = d.TipoDocumentoId,
                    TrabajadorId = d.TrabajadorId,
                    EmpresaId = d.EmpresaId,
                    EstadoVigencia = d.EstadoVigencia,
                    FechaVencimiento = d.FechaVencimiento,
                    FechaEmision = d.FechaEmision,
                    CreadoEnUtc = d.CreadoEnUtc,
                    TieneArchivo = d.ArchivoUrl != null,
                    EsRenuncia = d.EsRenuncia,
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
            documentos.Add(new DocumentoPropio
            {
                Id = v.DocumentoOrigenId,
                Operativo = false,
                Version = Guid.Empty,
                TipoDocumentoId = baja.TipoDocumentoId,
                TrabajadorId = baja.TrabajadorId,
                EmpresaId = baja.EmpresaId,
                EstadoVigencia = VigenciaDocumento.DesdeFechaOpcional(v.FechaVencimiento).Estado,
                FechaVencimiento = v.FechaVencimiento,
                FechaEmision = emision,
                CreadoEnUtc = baja.CreadoEnUtc,
                TieneArchivo = true,
                EsRenuncia = false,
                Sucesor = null
            });
        }

        // Cada requerimiento consulta solo los documentos de su sujeto y de su tipo, no los de todo el Tenant TEC.
        var documentosPorId = documentos.ToDictionary(d => d.Id);
        var documentosDeTrabajador = documentos.Where(d => d.TrabajadorId is not null).ToLookup(d => (d.TrabajadorId!.Value, d.TipoDocumentoId));
        var documentosDeEmpresa = documentos.Where(d => d.EmpresaId is not null).ToLookup(d => (d.EmpresaId!.Value, d.TipoDocumentoId));

        var tiposArchivados = tiposPropios.Where(t => t.Archivado).Select(t => t.Id).ToHashSet();
        bool EsDeTipoArchivado(Guid documentoId) =>
            documentosPorId.TryGetValue(documentoId, out var d) && tiposArchivados.Contains(d.TipoDocumentoId);

        // La única forma de crear una referencia: versión y fechas salen siempre de la fila de ese mismo documento.
        OriginalParaCorreccionTec ReferenciaDe(Guid documentoId)
        {
            var d = documentosPorId[documentoId];
            return new(d.Id, d.Version) { Fechas = new(d.CreadoEnUtc, d.FechaEmision) { SinArchivo = !d.TieneArchivo } };
        }

        // La equivalencia la declara cada Tenant TCE: el veredicto se cruza siempre dentro de su contrato.
        var veredictos = filasVisibles.ToLookup(f => (f.Veredicto.ContratoAccesoId, f.Veredicto.DocumentoOrigenId));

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

        // El veredicto que cuenta para estos niveles: el del tipo pedido o, si no lo hay, el de un tipo que los cubre por
        // equivalencia en este mismo contrato. Un original del tipo pedido clasificado en otro tipo que no cubre todo lo exigido
        // sigue a la espera, como siempre; uno de un tipo equivalente, en cambio, deja de valer.
        (VeredictoConEnlaceTec? Fila, bool Ajeno) VeredictoPara(
            Guid documentoId, IReadOnlyList<RequisitoTecDto> niveles, IReadOnlyList<RequisitoTecDto> exigidos, string? equivalente)
        {
            var filas = veredictos[(niveles[0].ContratoAccesoId, documentoId)].ToList();
            if (filas.FirstOrDefault(f => EsDelTipoPedido(f.Veredicto, niveles[0])) is { } directo)
                return (directo, false);
            if (!contarEquivalentes)
                return (null, false);

            var porEquivalencia = filas
                .Where(f => equivalente is null
                    ? exigidos.All(n => CubrePorEquivalencia(f, documentoId, n))
                    : niveles.Any(n => CubrePorEquivalencia(f, documentoId, n)))
                .OrderByDescending(f => f.Veredicto.FechaVeredictoUtc).ThenBy(f => f.Veredicto.TipoDocumentoId)
                .FirstOrDefault();
            // Una aceptación de salud no se distingue de lo que espera validación.
            return (porEquivalencia, porEquivalencia is null && equivalente is not null
                && filas.Count > 0 && !filas.Exists(f => f.EquivalenciaReservada));
        }

        OriginalesDelTipo OriginalesDe(IReadOnlyList<RequisitoTecDto> niveles, IReadOnlyList<RequisitoTecDto> exigidos,
            string? equivalente, SujetoRequerimientoTec sujeto, Guid sujetoId)
        {
            var nombre = equivalente ?? niveles[0].TipoDocumentoNombre;
            var idsDelTipo = tiposPorNombre[nombre].Where(t => t.EsLegiblePara(nombre))
                .Select(t => t.Id).ToHashSet();
            // IN-48: el corte afecta también a lo que esperaba validación, antes de elegir el documento efectivo.
            var participacion = niveles[0];
            var tenant = destinos.GetValueOrDefault(participacion.ContratoAccesoId);
            var pedidos = niveles.Select(n => AmbitoOriginalInbound.Pedido(n.AmbitoDocumento)).ToArray();
            bool GeneralAceptado(DocumentoPropio d)
            {
                if (d.Destino is not null || d.CentroDestino is not null || tenant == Guid.Empty
                    || !request.ConVeredictos || paraOtro.Contains(new(participacion.ContratoAccesoId, d.Id)))
                    return false;
                var (fila, _) = VeredictoPara(d.Id, niveles, exigidos, equivalente);
                return fila is { EquivalenciaReservada: false, Veredicto.Estado: EstadoVeredictoTec.Aceptada }
                    && niveles.All(n => n.AmbitoDocumento == nameof(AmbitoDocumentoRequisito.GeneralTec)
                        || fila.GeneralesAdmitidos.Contains(n.RequisitoId));
            }
            bool ParaEstaFila(DocumentoPropio d)
            {
                var original = AmbitoOriginalInbound.DelContrato(d.Destino, d.CentroDestino, tenant, participacion.CentroId);
                return pedidos.All(p => AmbitoOriginalInbound.Cubre(original, p));
            }
            var candidatos = idsDelTipo
                .SelectMany(tipo => sujeto == SujetoRequerimientoTec.Trabajador ? documentosDeTrabajador[(sujetoId, tipo)] : documentosDeEmpresa[(sujetoId, tipo)])
                .Where(d => ParaEstaFila(d) || GeneralAceptado(d))
                .Where(d => ParticipacionContratoAcceso.AdmiteSubida(
                    participacion.TratamientoReingreso, participacion.ReingresoEnUtc, d.CreadoEnUtc));

            // El documento efectivo representa al par (tipo, sujeto); el orden es el único de DocumentoEfectivo.
            var todos = DocumentoEfectivo.Ordenar(
                candidatos, d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id,
                d => d.EsRenuncia, hoy).Select(d =>
                {
                    var (fila, ajeno) = VeredictoPara(d.Id, niveles, exigidos, equivalente);
                    var paraOtroContrato = paraOtro.Contains(new(participacion.ContratoAccesoId, d.Id));
                    // La aceptación transitoria puede acreditar, pero el siguiente específico no sustituye al general.
                    return new OriginalEvaluado(d with { Operativo = d.Operativo && !paraOtroContrato && ParaEstaFila(d) }, equivalente, fila, ajeno);
                }).ToList();
            var validos = todos.Where(d => d.Documento.Operativo &&
                DocumentoEfectivo.ValidoHoy(d.Documento.EstadoVigencia, d.Documento.FechaVencimiento, hoy, d.Documento.EsRenuncia)).ToList();
            var descartados = new Descartados(
                validos.Where(d => !d.Documento.TieneArchivo).Select(d => d.Documento.Id).ToList(),
                todos.Select(d => d.Documento.Id).Where(id => paraOtro.Contains(new(participacion.ContratoAccesoId, id))).ToList());
            return new(equivalente, todos, validos, descartados);
        }

        // Lo que mejor acredita cada nivel. Un nivel que ningún original aceptado cubre no sale.
        List<NivelValorado> ValorarNiveles(IReadOnlyList<RequisitoTecDto> niveles, IReadOnlyList<OriginalEvaluado> aceptados) =>
            niveles.Select(nivel => (Nivel: nivel, Originales: aceptados.Where(d => d.Cubre(nivel)).ToList()))
                .Where(n => n.Originales.Count > 0)
                .Select(n =>
                {
                    var plazos = VigenciasDe(n.Nivel).ToList();
                    var opciones = n.Originales.Select(d =>
                    {
                        var v = d.Veredicto!;
                        var revision = v.Revisiones?.SingleOrDefault(r => r.RequisitoId == n.Nivel.RequisitoId);
                        // La tolerancia del catálogo del Tenant TCE permite el acceso sin prorrogar el vencimiento que ve el Tenant
                        // TEC. A un equivalente no se le aplica: diría cómo tiene configurado ese tipo.
                        var tolerancia = v.TipoTceAdmiteTolerancia && EsDelTipoPedido(v, n.Nivel) ? n.Nivel.ToleranciaDias ?? 0 : 0;
                        return new NivelValorado(n.Nivel, d, revision, ValoradorRequisitoInbound.ValorarVigencias(
                            plazos, tolerancia, v.FechaEmision!.Value, v.FechaVencimiento, hoy));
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
                    return ValoradorRequisitoInbound.MejorEvidencia(candidatas, o => o.Resultado).Evidencia;
                }).ToList();

        // Qué cubre el requerimiento. Como en la aptitud, cada nivel lo acredita su mejor evidencia, del tipo pedido o de uno
        // equivalente, y si queda un nivel exigido sin cubrir, falta el documento.
        Cobertura Evaluar(IReadOnlyList<RequisitoTecDto> niveles, SujetoRequerimientoTec sujeto, Guid sujetoId)
        {
            // Ni siquiera el historial de otro destinatario puede participar en las cadenas de esta fila.
            if (niveles.Count == 0 || niveles.Any(n => n.CentroId != niveles[0].CentroId
                || n.ContratoAccesoId != niveles[0].ContratoAccesoId || AmbitoOriginalInbound.Pedido(n.AmbitoDocumento) == default))
                return new(null, null, null, Descartados.Ninguno, Descartados.Ninguno);

            var exigidos = Exigidos(niveles);
            var pedidos = OriginalesDe(niveles, exigidos, null, sujeto, sujetoId);
            var delTipoPedido = Valorar(niveles, exigidos, pedidos, null);
            var soloElPedido = new Cobertura(delTipoPedido, null, delTipoPedido, pedidos.Descartados, pedidos.Descartados);
            if (!contarEquivalentes)
                return soloElPedido;
            var equivalentes = niveles.SelectMany(n => n.TiposEquivalentesNombres ?? [])
                .Where(nombre => !NombreTipoDocumento.Corresponden(nombre, niveles[0].TipoDocumentoNombre))
                .Distinct(NombreTipoDocumento.Comparador).Order(StringComparer.Ordinal)
                .Select(nombre => OriginalesDe(niveles, exigidos, nombre, sujeto, sujetoId))
                .Where(o => o.Todos.Count > 0).ToList();
            if (equivalentes.Count == 0)
                return soloElPedido;

            // A igualdad de estado y vencimiento queda el del tipo pedido, que va primero.
            var entreTodos = ValorarNiveles(niveles, [.. pedidos.Aceptados, .. equivalentes.SelectMany(e => e.Aceptados)]);
            if (CubrenLoExigido(entreTodos, exigidos))
            {
                var deLoExigido = entreTodos.Where(n => exigidos.Contains(n.Nivel)).ToList();
                var peor = ValoradorRequisitoInbound.PeorNivel(deLoExigido, n => n.Resultado);
                if (peor.Resultado.Estado != EstadoAptitudInbound.NoApto
                    && deLoExigido.All(n => n.Revision is null or { Estado: EstadoRevisionNivelTec.Validada }))
                {
                    var suyos = equivalentes.FirstOrDefault(e => string.Equals(e.Equivalente, peor.Original.Equivalente, StringComparison.Ordinal)) ?? pedidos;
                    return new(Valorar(niveles, exigidos, suyos, entreTodos), suyos.Equivalente, delTipoPedido, suyos.Descartados, pedidos.Descartados);
                }
            }

            // Nada lo acredita hoy. Manda lo que haya del tipo pedido, salvo un rechazo si hay un equivalente a la espera.
            if (delTipoPedido is { SinArchivo: false } && delTipoPedido.Veredicto is not { Estado: EstadoVeredictoTec.Rechazada })
                return soloElPedido;
            var valorados = equivalentes.Select(e => new Cobertura(Valorar(niveles, exigidos, e, null), e.Equivalente, delTipoPedido, e.Descartados, pedidos.Descartados))
                .Where(c => c.Documento is not null).ToList();
            if (valorados.FirstOrDefault(c => c.Documento!.EsperaValidacion) is { } aLaEspera)
                return aLaEspera;
            return delTipoPedido is { SinArchivo: false } ? soloElPedido
                : valorados.OrderBy(c => c.Documento!.Veredicto?.Estado == EstadoVeredictoTec.Rechazada).FirstOrDefault() ?? soloElPedido;
        }

        // La situación con los originales de un solo tipo. «entreTodos» llega cuando lo exigido se acredita con lo aceptado de varios.
        Documental? Valorar(IReadOnlyList<RequisitoTecDto> niveles, IReadOnlyList<RequisitoTecDto> exigidosDeLaFila,
            OriginalesDelTipo originales, List<NivelValorado>? entreTodos)
        {
            var contrato = niveles[0].ContratoAccesoId;
            var tipoTce = niveles[0].TipoDocumentoId;
            var validos = originales.Validos;
            var vigentes = validos.Where(d => d.Documento.TieneArchivo || d.Veredicto is not null).ToList();
            var registro = vigentes.Count == 0 ? validos.FirstOrDefault()?.Documento : null;
            var porNivel = entreTodos ?? ValorarNiveles(niveles, [.. originales.Aceptados]);
            if (CubrenLoExigido(porNivel, exigidosDeLaFila))
            {
                var algunoBloquea = niveles.Any(nivel => nivel.BloqueaAcceso);
                var revisiones = porNivel.Where(n => n.Revision is not null).ToDictionary(n => n.Nivel.RequisitoId, n => n.Revision!);
                var exigidos = porNivel.Where(n => !algunoBloquea || n.Nivel.BloqueaAcceso).ToList();
                var impedimento = exigidos.Where(n => n.Revision is { Estado: not EstadoRevisionNivelTec.Validada })
                    .OrderBy(n => n.Revision!.Estado == EstadoRevisionNivelTec.Pendiente)
                    .ThenByDescending(n => n.Revision!.FechaUtc).FirstOrDefault();
                var peor = ValoradorRequisitoInbound.PeorNivel(exigidos, n => n.Resultado);
                var evidencia = peor.Original;
                var valoracion = peor.Resultado;

                var sustitutas = originales.Todos.Where(d => d.Documento.Operativo
                    && d.Veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    && originales.SustituyeAceptacion(d)).Take(2).ToArray();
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
                        var nuevo = vigentes.FirstOrDefault(d => d.SinDecidir
                            && (valoracion.Vencimiento < hoy || SucedeA(referencia.Id, d.Documento.Id)) &&
                            (d.Documento.CreadoEnUtc > referencia.CreadoEnUtc
                            || d.Documento.CreadoEnUtc == referencia.CreadoEnUtc && d.Documento.FechaEmision > referencia.FechaEmision))?.Documento;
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
                    if (posterior is { Veredicto: { } decidido })
                        return DocumentalDe(VigenciaDocumento.Rehidratar(posterior.Documento.EstadoVigencia, posterior.Documento.FechaVencimiento),
                            vigentes.Count, decidido) with
                        {
                            Rechazado = ParaSubsanar(posterior.Documento.Id, decidido.FechaVeredictoUtc,
                                decidido.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null),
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
                    : validos.FirstOrDefault(d => SucedeA(evidencia.Documento.Id, d.Documento.Id))?.Documento ?? registro;
                var completar = porCompletar is null ? null : ReferenciaDe(porCompletar.Id);
                var paraRenovar = vigentes.Count == 1
                    ? ReferenciaDe(vigentes[0].Documento.Id) with { EsRenovacion = true }
                    : vigentes.Count == 0 && evidencia.Documento.Operativo
                      && evidencia.Veredicto is { Estado: EstadoVeredictoTec.Aceptada }
                        ? ReferenciaDe(evidencia.Documento.Id) with { EsRenovacion = true }
                        : completar is null ? null : completar with { EsRenovacion = true };
                var pendienteNuevo = vigentes.Count == 1 && vigentes[0].SinDecidir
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

            // El efectivo es el primero que vale para todo lo exigido: un equivalente parcial no cubre el requerimiento.
            if (registro is not null && originales.Equivalente is null)
                return DocumentalDe(VigenciaDocumento.Rehidratar(registro.EstadoVigencia, registro.FechaVencimiento), 1, null) with
                {
                    SinArchivo = true,
                    OriginalUnicoParaHistorial = registro.Id,
                    Registro = request.ConVeredictos ? ReferenciaDe(registro.Id) : null
                };

            if (vigentes.FirstOrDefault(d => exigidosDeLaFila.All(d.Cubre)) is not { } efectivo)
                return null;

            var (documento, veredicto) = (efectivo.Documento, efectivo.Veredicto);
            return DocumentalDe(VigenciaDocumento.Rehidratar(documento.EstadoVigencia, documento.FechaVencimiento),
                vigentes.Count, veredicto) with
            {
                Rechazado = veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    ? ParaSubsanar(documento.Id, veredicto.FechaVeredictoUtc,
                        veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null)
                    : null,
                OriginalUnicoParaHistorial = vigentes.Count == 1 ? documento.Id : null,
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

            RequerimientoTecDto FilaDe(IReadOnlyList<RequisitoTecDto> niveles, SujetoRequerimientoTec sujeto, Guid sujetoId, string sujetoNombre, string empresaNombre)
            {
                var cobertura = Evaluar(niveles, sujeto, sujetoId);
                if (cobertura.Equivalente is not { } equivalente)
                    return FilaCon(cobertura.Documento, null);

                return CubiertaPorEquivalente(FilaCon(cobertura.Documento, equivalente), FilaCon(cobertura.DelTipoPedido, null));

                RequerimientoTecDto FilaCon(Documental? documento, string? tipoEquivalente)
                {
                    var descartados = tipoEquivalente is null ? cobertura.DescartadosPedido : cobertura.Descartados;
                    var fila = Fila(
                        niveles, sujeto, sujetoId, sujetoNombre, empresaNombre, documento, contarEquivalentes, tipoEquivalente,
                        tiposPorNombre[tipoEquivalente ?? niveles[0].TipoDocumentoNombre], request.ConVeredictos,
                        documentoId => VeredictoPara(documentoId, niveles, Exigidos(niveles), tipoEquivalente).Fila?.Veredicto,
                        EsDeTipoArchivado, destinos.GetValueOrDefault(contrato)) with
                    {
                        TenantDeDestino = destinos.GetValueOrDefault(contrato),
                        EmpresaSinEleccion = sujeto == SujetoRequerimientoTec.Empresa && elegida != sujetoId,
                        RegistrosSinArchivo = descartados.SinArchivo,
                        DocumentosParaOtro = descartados.ParaOtro,
                    };

                    // Un original del Centro puede cubrir una petición más amplia. La renovación
                    // conserva el destinatario del original concreto, incluso si ahora basta un general.
                    // El historial se lee sin veredictos y no genera una referencia de corrección.
                    var original = request.ConVeredictos ? fila.OriginalParaCotejo?.DocumentoId : documento?.OriginalUnicoParaHistorial;
                    if (original is { } id && documentosPorId.TryGetValue(id, out var anterior)
                        && anterior.Destino is { } tenantAnterior)
                        return fila with { DestinoPropuesto = new DestinatarioDocumento(tenantAnterior, anterior.CentroDestino) };
                    return fila;
                }
            }

            // SePideA ya lo aplicó la lectura X-2 con el país de la Empresa contratista del contrato (sin país, se pide todo),
            // y el «No aplica» de la Empresa solo puede ser para todos, que la base ya quitó.
            var deEmpresa = porTipo.Where(r => string.Equals(r.Entidad, EntidadEmpresa, StringComparison.Ordinal)).ToList();
            if (deEmpresa.Count > 0 && empresaPropia is not null)
            {
                resultado.Add(FilaDe(deEmpresa, SujetoRequerimientoTec.Empresa, empresaPropia.Id, empresaPropia.RazonSocial,
                    empresaPropia.RazonSocial));
            }

            var deTrabajador = porTipo.Where(r => string.Equals(r.Entidad, EntidadTrabajador, StringComparison.Ordinal)).ToList();
            if (deTrabajador.Count == 0)
                continue;

            foreach (var trabajadorId in trabajadoresPorContrato.GetValueOrDefault(contrato) ?? [])
            {
                var trabajador = trabajadoresPorId[trabajadorId];
                // B15b-8: la aptitud tampoco conoce la modalidad. Perfil y «No aplica» siguen siendo individuales.
                var niveles = deTrabajador
                    .Where(r => r.AsignacionPerfilId is null || (confirmados.TryGetValue((contrato, trabajadorId), out var asignacion)
                        && asignacion.Id == r.AsignacionPerfilId && r.CentroId == asignacion.CentroId))
                    .Where(r => !r.NoAplicaA(trabajadorId))
                    .DistinctBy(r => r.RequisitoId)
                    .ToList();
                if (niveles.Count == 0)
                    continue;

                var empresa = trabajador.EmpleadoraId is { } id ? nombresEmpresa.GetValueOrDefault(id) ?? string.Empty : string.Empty;
                var fila = FilaDe(niveles, SujetoRequerimientoTec.Trabajador, trabajadorId,
                    $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), empresa);
                resultado.Add(Identificar(fila) with
                {
                    SubidaDelTipoPedido = fila.SubidaDelTipoPedido is { } pedido ? Identificar(pedido) : null
                });

                RequerimientoTecDto Identificar(RequerimientoTecDto origen) => origen with
                {
                    SujetoDocumento = DniParcialAptosHoy.Enmascarar(trabajador.Dni),
                    AsignacionSinConfirmar = !conConfirmacion.Contains((contrato, trabajadorId)),
                    AsignacionConfirmada = request.ContratoDelPlanId.HasValue && confirmados.ContainsKey((contrato, trabajadorId)),
                    AsignacionId = request.ContratoDelPlanId.HasValue && confirmados.TryGetValue((contrato, trabajadorId), out var asignacionId)
                        ? asignacionId.Id : null,
                    AdmiteFormulario = conFormulario.Contains(trabajadorId),
                };
            }
            // VehiculoOMaquina u otro valor: no hay sujeto asignado (D8), no sale.
        }

        // Con el Centro de baja, lo que falta por entregar deja de pedirse. Sin veredictos solo se consulta a quién se aplica el tipo.
        if (request.ConVeredictos)
            resultado.RemoveAll(f => f.CentroEliminado && f.Veredicto is null
                && f.Estado != EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);

        if (request.AvisarSinPermiso && request.ConVeredictos && referencias is not null)
            referencias.Recordar(await currentUserService.ObtenerUsuarioActualIdAsync(), resultado);
        return ParaLaConsulta(resultado);
    }

    /// <summary>Los niveles que deciden si falta el documento: los que bloquean o, si ninguno bloquea, todos.</summary>
    private static IReadOnlyList<RequisitoTecDto> Exigidos(IReadOnlyList<RequisitoTecDto> niveles) =>
        niveles.Any(n => n.BloqueaAcceso) ? niveles.Where(n => n.BloqueaAcceso).ToList() : niveles;

    private static bool CubrenLoExigido(IReadOnlyList<NivelValorado> valorados, IReadOnlyList<RequisitoTecDto> exigidos) =>
        exigidos.All(e => valorados.Any(n => n.Nivel.RequisitoId == e.RequisitoId));

    private static IEnumerable<VigenciaNivel> VigenciasDe(RequisitoTecDto nivel)
    {
        yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(nivel.ModoVigencia), nivel.VigenciaMeses);
        if (nivel.ModoVigenciaAdicional is { } adicional)
            yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(adicional), nivel.VigenciaMesesAdicional);
    }

    /// <summary>
    /// El requerimiento que fusiona los niveles de un tipo para un sujeto, sin rebajar nada (R-2): bloquea si bloquea uno
    /// (como <c>RequisitoEfectivo.BloqueaAcceso</c>), lleva todos los criterios y solo los equivalentes comunes a todos.
    /// <paramref name="tiposPropios"/> son los del tipo que se subiría: el pedido o, si no es nulo, <paramref name="equivalente"/>.
    /// </summary>
    private static RequerimientoTecDto Fila(
        IReadOnlyList<RequisitoTecDto> niveles, SujetoRequerimientoTec sujeto, Guid sujetoId, string sujetoNombre, string empresaNombre,
        Documental? documento, bool contarEquivalentes, string? equivalente, IEnumerable<TipoPropioParaRequerimientoTec> tiposPropios, bool conVeredictos,
        Func<Guid, VeredictoTecDto?> veredictoSobre, Func<Guid, bool> esDeTipoArchivado, Guid tenantDestino)
    {
        var ordenados = niveles.OrderBy(n => OrdenDeCapa(n.CapaPlantilla)).ThenBy(n => n.RequisitoId).ToList();
        var primero = ordenados[0];
        var centroEliminado = primero.CentroEliminado;
        // Nada que renovar en un Centro de baja: la fila enseña el documento que haya, no uno por subir.
        if (centroEliminado && documento is not null)
            documento = documento with { RequiereRenovacion = false };
        // Sin veredictos el historial consulta la aplicabilidad del tipo, incluso con varios originales.
        var admiteDestino = CriterioSubidaRequerimientoTec.ResolverDestinatario(
            niveles.Select(n => n.AmbitoDocumento), tenantDestino, primero.CentroId, out var destino);
        var problemaDelTipo = admiteDestino
            ? CriterioSubidaRequerimientoTec.ProblemaDelTipo(tiposPropios, equivalente ?? primero.TipoDocumentoNombre, sujeto) : null;
        var historialSinSubida = centroEliminado && admiteDestino && problemaDelTipo is null;
        if (centroEliminado)
            problemaDelTipo = null;
        var tipoAdmitido = !centroEliminado && admiteDestino && problemaDelTipo is null;
        var varios = conVeredictos && documento is { Cuantos: > 1 };
        var admiteSubida = tipoAdmitido && !varios && (documento?.RechazoSustituta is not { } sustituta
            || documento.Rechazado?.DocumentoId == sustituta.DocumentoOrigenId);
        var criterios = ordenados.Select(n => n.Criterio).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        // Anunciar uno que no se cuenta haría aportar un documento que no cubre nada.
        IReadOnlyList<string> equivalentes = !contarEquivalentes ? [] : ordenados.Skip(1).Aggregate(
            (IEnumerable<string>)(primero.TiposEquivalentesNombres ?? []),
            (comunes, n) => comunes.Intersect(n.TiposEquivalentesNombres ?? [], NombreTipoDocumento.Comparador)).ToList();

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
            tiposPropios.Any(t => t.SoloConclusionAptitud), equivalentes, documento?.Veredicto)
        {
            CentroEliminado = centroEliminado,
            HistorialSinSubida = historialSinSubida,
            TipoQueCubreNombre = equivalente,
            AdmiteSubida = admiteSubida,
            DestinoPropuesto = destino,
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
    /// El único sitio que decide qué se ofrece en una fila cubierta por un equivalente (decisión del 2026-12-24): su acción
    /// actualiza el documento que la cubre, por otro de su mismo tipo, y subir el tipo pedido queda como acción aparte, que no
    /// sustituye al equivalente. La pantalla, el plan y las referencias leen lo que sale de aquí.
    /// </summary>
    private static RequerimientoTecDto CubiertaPorEquivalente(RequerimientoTecDto delEquivalente, RequerimientoTecDto delTipoPedido) =>
        delEquivalente with
        {
            EsAptitudMedica = delEquivalente.EsAptitudMedica || delTipoPedido.EsAptitudMedica,
            SubidaDelTipoPedido = delTipoPedido,
        };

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
        public Guid? OriginalUnicoParaHistorial { get; init; }
        public bool RequiereRenovacion { get; init; }
        /// <summary>Solo hay un registro con fechas: falta subir el archivo, que lo sustituye.</summary>
        public bool SinArchivo { get; init; }
        public IReadOnlyDictionary<Guid, RevisionNivelTecDto>? Revisiones { get; init; }

        public bool EsperaValidacion => Cuantos > 0 && !SinArchivo && Veredicto is null && !RequiereRenovacion;
    }

    /// <summary>
    /// Lo que cubre un requerimiento. <paramref name="Equivalente"/> es el nombre del tipo equivalente cuyo documento lo cubre, o
    /// nulo si lo cubre el tipo pedido o no lo cubre nada. <paramref name="DelTipoPedido"/> mira solo los originales de ese tipo.
    /// </summary>
    private sealed record Cobertura(Documental? Documento, string? Equivalente, Documental? DelTipoPedido,
        Descartados Descartados, Descartados DescartadosPedido);

    private sealed record DocumentoPropio
    {
        public required Guid Id { get; init; }
        public Guid? Destino { get; init; }
        public Guid? CentroDestino { get; init; }
        public required bool Operativo { get; init; }
        public required Guid Version { get; init; }
        public required Guid TipoDocumentoId { get; init; }
        public required Guid? TrabajadorId { get; init; }
        public required Guid? EmpresaId { get; init; }
        public required EstadoVigenciaDocumento EstadoVigencia { get; init; }
        public required DateOnly? FechaVencimiento { get; init; }
        public required DateOnly FechaEmision { get; init; }
        public required DateTime CreadoEnUtc { get; init; }
        public required bool TieneArchivo { get; init; }
        public required bool EsRenuncia { get; init; }
        public required Guid? Sucesor { get; init; }
    }

    /// <summary>
    /// Un original propio y lo que el Tenant TCE ha decidido sobre él para estos niveles. <paramref name="Equivalente"/> es nulo
    /// si su tipo es el pedido. <paramref name="Ajeno"/>: el Tenant TCE ya lo clasificó en un tipo que no vale para ellos.
    /// </summary>
    private sealed record OriginalEvaluado(DocumentoPropio Documento, string? Equivalente, VeredictoConEnlaceTec? Fila, bool Ajeno)
    {
        public VeredictoTecDto? Veredicto => Fila?.Veredicto;
        public bool SinDecidir => Fila is null && !Ajeno;

        /// <summary>
        /// Con veredicto manda el tipo que adjudicó el validador, como en la aptitud. Sin él, el nombre del tipo propio (D1): el
        /// pedido vale para todos los niveles, y el equivalente, solo para los que lo declaran.
        /// </summary>
        public bool Cubre(RequisitoTecDto nivel) => Veredicto is { } veredicto
            ? EsDelTipoPedido(veredicto, nivel) || CubrePorEquivalencia(Fila!, Documento.Id, nivel)
            : !Ajeno && (Equivalente is null || nivel.TiposEquivalentesNombres?.Contains(Equivalente, NombreTipoDocumento.Comparador) == true);
    }

    private static bool EsDelTipoPedido(VeredictoTecDto veredicto, RequisitoTecDto nivel) =>
        veredicto.TipoDocumentoId == nivel.TipoDocumentoId;

    // Sin el dato de la base, o con una aceptación de salud o sin fechas, nunca se da por cubierto.
    private static bool CubrePorEquivalencia(VeredictoConEnlaceTec fila, Guid documentoId, RequisitoTecDto nivel) =>
        fila.CubrePorEquivalencia(nivel.ContratoAccesoId, documentoId, nivel.RequisitoId)
        && (fila.Veredicto.Estado != EstadoVeredictoTec.Aceptada || fila.Veredicto.FechaEmision is not null);

    /// <summary>
    /// Los originales de un solo tipo propio. Un equivalente y un documento del tipo pedido no compiten: cada uno se
    /// sustituye solo por otro de su mismo tipo.
    /// </summary>
    private sealed record OriginalesDelTipo(
        string? Equivalente, IReadOnlyList<OriginalEvaluado> Todos, IReadOnlyList<OriginalEvaluado> Validos, Descartados Descartados)
    {
        // Como en la aptitud, una cadena por tipo adjudicado.
        private readonly IReadOnlyDictionary<Guid, SustitucionesInbound> _cadenas = Todos.Select(d => d.Fila).OfType<VeredictoConEnlaceTec>()
            .GroupBy(f => f.Veredicto.TipoDocumentoId).ToDictionary(g => g.Key, g => SustitucionesInbound.DelRequerimiento(g));

        public IEnumerable<OriginalEvaluado> Aceptados => Todos.Where(d => CadenaDe(d)?.Cuenta(d.Documento.Id) == true);
        public bool SustituyeAceptacion(OriginalEvaluado original) => CadenaDe(original)?.SustituyeAceptacion(original.Documento.Id) == true;

        private SustitucionesInbound? CadenaDe(OriginalEvaluado original) =>
            original.Veredicto is { } veredicto ? _cadenas.GetValueOrDefault(veredicto.TipoDocumentoId) : null;
    }

    private readonly record struct NivelValorado(
        RequisitoTecDto Nivel, OriginalEvaluado Original, RevisionNivelTecDto? Revision, ResultadoRequisito Resultado);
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
