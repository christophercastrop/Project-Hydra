using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

public delegate Task<T> LecturaRequerimientosTec<T>(
    IReadOnlyList<RequisitoTecDto> requisitos,
    IReadOnlyDictionary<Guid, Guid> tenantTcePorContrato,
    IConsentimientoLecturaQueryContext contexto,
    CancellationToken cancellationToken);

/// <summary>
/// Lectura inversa X-2 de la demo Inbound: los requisitos que los Tenants TCE piden al Tenant TEC activo por sus contratos de
/// acceso. La implementación llama a <c>app_inbound_tec_requerimientos()</c> (migraciones <c>AnadeLecturaRequerimientosTec</c>,
/// <c>LecturaInboundPorParticipacion</c>, <c>AlineaLecturaRequerimientosTecConCapas</c> y
/// <c>LecturaRequerimientosTecConInclusionesYEquivalencias</c>), que toma el Tenant TEC del contexto firmado, nunca de un
/// parámetro, y solo devuelve contratos Activos, con una participación vigente de ese Tenant TEC (IN-44, parte 2b3), dentro de
/// sus fechas y con la línea Inbound vigente del Tenant TCE (D10). Sin contexto firmado la base lanza 42501: «sin contexto» no
/// es «sin requisitos».
/// <para>
/// <b>Qué niveles.</b> Una fila por nivel con las capas y reglas que la aptitud del Tenant TCE aplica a nivel de requisito
/// (<c>ResolucionRequisitosPorCapas</c>, que usa <c>ValoradorRequisitoInbound</c>, B-15b y segundo corte de X-2): por cada
/// requisito de plantilla de las capas Centro, exigencias del Cliente empresarial, Actividades del contrato y sus riesgos
/// Validados, con <c>SePideA</c> de la Empresa leído con el país del contrato (sin país, todo), sin los niveles con un «No
/// aplica» vigente para todos (nunca en N1) y con los valores que fija un «Modificar» vigente (en N1, solo lo que endurece); y
/// por cada «Incluir» vigente del contrato, un nivel N3 con sus propios valores (<see cref="RequisitoTecDto.CapaPlantilla"/>
/// <see cref="RequisitoTecDto.CapaExigenciaContrato"/>).
/// </para>
/// <para>
/// <b>Dónde no hay paridad.</b> (1) El modelo de contratación del Trabajador: la aptitud del Tenant TCE no lo conoce y exige
/// todo a todos, mientras que <see cref="ObtenerRequerimientosTecQueryHandler"/> no enseña al Trabajador un requisito cuya
/// máscara no incluye su <c>TipoContratacion</c> (decisión pendiente de Chris del 2026-12-03 sobre cómo lo conoce el Tenant
/// TCE). (2) La tolerancia de un equivalente: la aptitud la aplica, y <see cref="ObtenerRequerimientosTecQueryHandler"/> no, para
/// no enseñar cómo configura el Tenant TCE ese tipo. La consulta solo cuenta equivalentes si se habilitan y el lector de
/// veredictos aporta la cobertura por nivel. Mientras tanto solo anuncia sus nombres.
/// La función devuelve una fila por nivel a propósito, para compararla nivel a nivel con la resolución
/// por capas; la fusión «Cubre N niveles» (clave por tipo de documento decidida el 2026-12-03) la hace
/// <see cref="ObtenerRequerimientosTecQueryHandler"/> en C#, después de aplicar a cada nivel la máscara y el «No aplica».
/// </para>
///
/// <para>
/// <b>No dice a quién se aplica cada requisito.</b> Eso lo decide quien llama con los datos propios del Tenant TEC (los
/// Trabajadores con una asignación sin retirar al contrato de acceso y a su Centro, Pendiente de confirmar o Confirmada, a
/// diferencia de C4, que para la lectura del Tenant TCE exige la Confirmada). Solo lo consumen
/// <see cref="ObtenerRequerimientosTecQueryHandler"/> y la subida a un requerimiento (demo P2,
/// <c>SubirDocumentoRequerimientoTecCommandHandler</c>), que revalida el tipo y el sujeto con esa Query
/// (<c>ConsumidoresDelLectorInboundAcotadosTests</c>).
/// </para>
/// </summary>
public interface ILectorRequerimientosTec
{
    Task<IReadOnlyList<RequisitoTecDto>> RequisitosAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lee X-2, el Tenant TCE de cada contrato vinculado y las asignaciones del Tenant TEC en una sola
    /// instantánea REPEATABLE READ o superior. La consulta materializa las asignaciones con el contexto que
    /// recibe en la llamada, que durante la subida puede ser distinto del que mantiene el bloqueo.
    /// </summary>
    Task<T> ConRequisitosEnInstantaneaAsync<T>(
        IConsentimientoLecturaQueryContext contexto,
        LecturaRequerimientosTec<T> lectura,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Los documentos en uso del Tenant TEC que el Tenant TCE de un contrato no recibe porque se hicieron para otro: los PDF generados
    /// que pueden llevar los datos de otro Cliente empresarial. La base lo decide con el mismo filtro con el que entrega los originales. Solo devuelve identificadores propios, nunca con qué se han comparado.
    /// </summary>
    Task<IReadOnlySet<DocumentoParaOtroTec>> DocumentosParaOtroAsync(CancellationToken cancellationToken = default);
}

/// <summary>Un documento propio que ese contrato de acceso no recibe.</summary>
public readonly record struct DocumentoParaOtroTec(Guid ContratoAccesoId, Guid DocumentoId);

/// <summary>
/// Una fila de <c>app_inbound_tec_requerimientos()</c>. Ningún campo identifica a un Gestor CAE ni a una persona del Tenant
/// TCE (P-4): ni usuario, ni nombre, ni correo; <c>NoAplicaSujetoIds</c> solo lleva ids de Trabajadores del propio Tenant TEC.
/// Los textos de los enumerados viajan como en la base (<c>Entidad</c>: Empresa, Trabajador o
/// VehiculoOMaquina; <c>AmbitoDocumento</c>: GeneralTec, EspecificoTce o EspecificoCentro; <c>CapaPlantilla</c>: DeCentro,
/// ExigenciasClienteEmpresarial, PorActividad o PorRiesgo, sin decir qué Actividad o qué riesgo, o
/// <see cref="CapaExigenciaContrato"/> en el nivel de un «Incluir»).
/// </summary>
/// <param name="RequisitoId">
/// El requisito de plantilla del nivel o, en el nivel de un «Incluir» (<see cref="CapaExigenciaContrato"/>), el ajuste que lo
/// incluye: identifica el nivel dentro del contrato de acceso, nunca dice quién hizo el ajuste ni por qué.
/// </param>
/// <param name="TipoDocumentoNombre">El nombre exacto del tipo en el catálogo del Tenant TCE (D1).</param>
/// <param name="ModoVigencia">La vigencia del nivel en el contrato: la del requisito o la que fija un «Modificar» vigente.</param>
/// <param name="ToleranciaDias">La tolerancia fijada en el contrato, nula si no tiene; R-6 la aplica quien conoce el tipo.</param>
/// <param name="BloqueaAcceso">Si el nivel bloquea el acceso en el contrato, con el «Modificar» vigente si lo hay.</param>
/// <param name="SePideA">
/// Todos, Nacionales o Extranjeros. No se lee en el Trabajador (#2338, decisión 2026-11-17: lo sustituye la máscara
/// <paramref name="TiposContratacion"/>). En la Empresa contratista ya lo aplica la base con el país del contrato: la fila de
/// un requisito que no se pide a ese país no sale.
/// </param>
/// <param name="TiposContratacion">
/// Máscara de bits de <c>TiposContratacion</c>: el único criterio para pedir el requisito a un Trabajador asignado, que
/// <see cref="ObtenerRequerimientosTecQueryHandler"/> compara con su <c>TipoContratacion</c>.
/// </param>
/// <param name="ModoVigenciaAdicional">
/// Solo en un N1 con un «Modificar» cuya vigencia endurece o no es comparable con la del requisito: la del ajuste, que se suma a
/// <paramref name="ModoVigencia"/> (la del requisito); cada evidencia se valora con la que peor la deja. Nulo en los demás.
/// </param>
/// <param name="NoAplicaSujetoIds">
/// Trabajadores no eliminados ni anonimizados del Tenant TEC a los que un «No aplica» vigente quita este nivel
/// en el contrato. Solo se incluyen si su asignación al contrato y a su Centro está pendiente de confirmar o confirmada
/// y no se ha retirado. Vacío en los requisitos que no son de Trabajador, en los N1 y en los niveles incluidos.
/// Nunca trae el motivo ni quién lo autorizó.
/// </param>
/// <param name="TiposEquivalentesNombres">
/// Los nombres, en el catálogo del Tenant TCE, de los tipos de las equivalencias activas del requisito además del suyo,
/// ordenados. Los nombres por sí solos no activan el cómputo de equivalencias. Vacío en un nivel incluido.
/// </param>
/// <param name="TratamientoReingreso">Tratamiento efectivo, incluido el corte heredado al conservar. Nulo equivale a conservar.</param>
/// <param name="ReingresoEnUtc">Instante del corte efectivo o, si no hay corte, de la elección de conservar.</param>
public sealed record RequisitoTecDto(
    Guid ContratoAccesoId,
    string TenantTceNombre,
    Guid CentroId,
    string CentroNombre,
    string ClienteEmpresarialNombre,
    Guid RequisitoId,
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    string Entidad,
    string? Criterio,
    string ModoVigencia,
    int? VigenciaMeses,
    int? ToleranciaDias,
    bool BloqueaAcceso,
    string AmbitoDocumento,
    string CapaPlantilla,
    string SePideA,
    int TiposContratacion,
    string? ModoVigenciaAdicional = null,
    int? VigenciaMesesAdicional = null,
    IReadOnlyList<Guid>? NoAplicaSujetoIds = null,
    IReadOnlyList<string>? TiposEquivalentesNombres = null,
    TratamientoRequisitosReingreso? TratamientoReingreso = null,
    DateTime? ReingresoEnUtc = null)
{
    /// <summary>
    /// La capa con que la base marca el nivel que añade un ajuste «Incluir» del contrato de acceso: la pantalla lo enseña como
    /// «Exigencia del contrato» (decisión del 2026-12-03).
    /// </summary>
    public const string CapaExigenciaContrato = "ExigenciaContrato";

    /// <summary>Solo en niveles individuales derivados del Perfil. El contrato y el Centro se comprueban
    /// contra la asignación confirmada en la misma instantánea. Una reasignación no hereda estos niveles.</summary>
    public Guid? AsignacionPerfilId { get; init; }

    /// <summary>
    /// El Tenant TCE ha dado de baja el Centro del contrato (<c>app_inbound_tec_estado_centros()</c>). El requisito se sigue
    /// leyendo para poder consultar lo entregado, pero ya no se pide ni admite una subida.
    /// </summary>
    public bool CentroEliminado { get; init; }

    /// <summary>Si un «No aplica» vigente quita este nivel a ese Trabajador en el contrato.</summary>
    public bool NoAplicaA(Guid trabajadorId) => NoAplicaSujetoIds?.Contains(trabajadorId) == true;
}
