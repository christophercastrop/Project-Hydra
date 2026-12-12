namespace CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;

/// <summary>
/// IN-43b: lo que el Tenant TCE del contexto firmado lee, por un contrato de acceso suyo, del perfil de los Trabajadores del
/// Tenant TEC asignados a ese contrato. La implementación llama a la función <c>SECURITY DEFINER</c>
/// <c>app_inbound_perfiles_del_contrato</c> (migración <c>AnadeLecturaPerfilesDelContratoInbound</c>), que exige la misma
/// condición que la lectura X-1 de <see cref="ILectorDocumentosInbound"/> (consentimiento, par sin revocar, contrato aceptado
/// y confirmación vigente), la asignación vigente y Confirmada al contrato y a su Centro actual, el Trabajador sin baja ni
/// anonimización y un perfil declarado en el Tenant TEC. El Tenant lector y el usuario salen del contexto firmado, nunca de
/// un parámetro.
///
/// <para>
/// <b>Solo suma (D-3).</b> Devuelve el puesto, las Actividades y los riesgos de la versión del perfil vigente hoy (P-6: un
/// cambio vale desde mañana; migración <c>AnadeVigenciaPerfilTrabajador</c>), una por Trabajador; nunca el convenio (D-7). Sin consentimiento
/// (D-6) o sin ninguna de las otras condiciones devuelve vacío, sin decir el motivo: quien lo use para calcular requisitos lo
/// trata como «el perfil no añade nada», nunca como un motivo para pedir menos ni para dar de baja algo por ausencia. Sin
/// contexto firmado la base responde 42501 (excepción), que es distinto de vacío.
/// </para>
///
/// <para>
/// <b>Traza (DN-c).</b> Cada llamada que da lectura deja una fila <c>Perfiles</c> en <c>AccesosLecturaInbound</c> del Tenant
/// TEC, escrita por la propia función. Por eso <see cref="PerfilesDelContratoAsync"/> lanza
/// <see cref="InvalidOperationException"/> si se llama dentro de una transacción (de EF o ambiental): un rollback del llamante
/// borraría la traza de una lectura que sí se dio. La base, además, solo la ejecuta en READ COMMITTED (25000).
/// </para>
///
/// <para>
/// <b>La función no sustituye a la cartera.</b> Garantiza el Tenant, el contrato y la condición de X-1, pero no sabe qué
/// Clientes empresariales tiene asignados el Gestor CAE: quien llame decide antes la autoridad del usuario, como los
/// consumidores de <see cref="ILectorDocumentosInbound"/>. Hoy no lo consume ningún handler y <c>cae_app_runtime</c> todavía
/// no ejecuta la función (sin consumidor, sin <c>EXECUTE</c>; decisión del 2026-12-08): bajo el runtime la base responde
/// 42501. El primer consumidor llega con el cálculo de requisitos de IN-43b (PR 2b), junto con el <c>GRANT</c>, y entra por la
/// lista de <c>ConsumidoresDelLectorInboundAcotadosTests</c>.
/// </para>
/// </summary>
public interface ILectorPerfilesInbound
{
    /// <summary>
    /// Los perfiles legibles por el contrato, ordenados por Trabajador. Vacío si no se cumple alguna condición de la lectura
    /// o ningún Trabajador asignado tiene perfil. Devuelve el perfil que hay en la base en el momento de la sentencia, sin
    /// fecha de efecto: que un cambio de perfil valga desde mañana (P-6) no lo resuelve esta lectura.
    /// </summary>
    Task<IReadOnlyList<PerfilInboundDto>> PerfilesDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default);
}

/// <summary>El perfil de un Trabajador del Tenant TEC, tal como lo da la lectura: sin convenio ni versión (D-7).</summary>
public record PerfilInboundDto(
    Guid TrabajadorId,
    string CodigoPuesto,
    IReadOnlyList<string> CodigosActividades,
    IReadOnlyList<string> CodigosRiesgos);
