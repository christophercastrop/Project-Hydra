namespace CaeManager.Application.Operaciones;

/// <summary>Cómo termina abrir la responsabilidad Inbound de un Gestor CAE sobre un Tenant TCE.</summary>
public enum ResultadoAsignacionResponsabilidadInbound
{
    /// <summary>Se abrió la Asignación de Cartera Inbound (queda en el contexto, sin guardar).</summary>
    Asignada,

    /// <summary>El Gestor CAE ya tenía una viva bajo esa Asignación de Operación Inbound: no se abre otra.</summary>
    YaAsignada,

    /// <summary>El Operador CAE no tiene Asignación de Operación Inbound vigente y amparada sobre ese Tenant TCE.</summary>
    SinOperacionVigente,
}

/// <summary>
/// Escritor y lector de la <b>responsabilidad Inbound</b> (Q25, opción B del módulo Outbound, diseño Q25 § 4 y § 5
/// punto 6): la Asignación de Cartera de un Gestor CAE bajo la Asignación de Operación Inbound externa de su Operador
/// CAE sobre un Tenant TCE. Esa cartera marca de quién es la responsabilidad y la cola por defecto; <b>no es un límite
/// de autorización</b> (DECISION_LOG, Q25 e IN-D6). Q25 vale solo para la línea Inbound (DECISION_LOG 2026-11-30): las
/// carteras Outbound siguen en <see cref="ICatalogoIncorporacionCartera"/>, que está fijado a Outbound y no ve estas.
///
/// <para>
/// Toda consulta filtra por una Asignación de Operación de servicio Inbound, externa, no raíz y de este Operador CAE.
/// Sin fila heredada, sin solicitud de incorporación y sin marca de principal: ninguna de las tres tiene sentido aquí
/// (la fila heredada abre Outbound). Varios Gestores CAE pueden ser responsables del mismo Tenant TCE a la vez (Q25:
/// un Tenant TCE grande puede tener dos Gestores CAE); el índice único
/// <c>IX_AsignacionesCartera_UsuarioUniversalVigente</c> impide dos vigentes del mismo Gestor CAE bajo una operación.
/// </para>
///
/// <para>
/// <b>Ningún método decide autoridad</b>: la deciden los Commands de Application. Ningún método guarda salvo
/// <see cref="GuardarDetectandoCarreraAsync"/>. Las escrituras se llaman con el Tenant TCE como
/// <c>AmbitoTenantExplicito</c> (la política RLS de las carteras solo deja escribir sobre el Tenant propietario
/// contextual); las lecturas por Gestor CAE, desde el Tenant de origen del Operador CAE.
/// </para>
/// </summary>
public interface IResponsabilidadInbound
{
    /// <summary>Tenants propietarios con una operación que admite asignar responsabilidad desde el Operador CAE de origen.</summary>
    Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si <paramref name="operadorTenantId"/> tiene hoy una Asignación de Operación Inbound externa, vigente, del Tenant
    /// entero y amparada por la línea Inbound del Tenant TCE <paramref name="propietarioTenantId"/>. Se llama desde el
    /// Tenant de origen del Operador CAE, antes de abrir el Tenant TCE como ámbito: valida el Guid que llega de fuera.
    /// </summary>
    Task<bool> TieneOperacionVigenteAsync(
        Guid operadorTenantId, Guid propietarioTenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Abre la Asignación de Cartera Inbound de <paramref name="gestorUsuarioId"/> sobre el Tenant TCE entero, bajo la
    /// Asignación de Operación Inbound vigente y amparada de <paramref name="operadorTenantId"/>. La operación la elige
    /// el servidor; de quien llama solo salen los dos Tenants, el Gestor CAE y el actor.
    /// </summary>
    Task<ResultadoAsignacionResponsabilidadInbound> AsignarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, Guid actorUsuarioId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cierra, con <c>RetiradaPorElOperador</c>, las Asignaciones de Cartera Inbound no cerradas de
    /// <paramref name="gestorUsuarioId"/> sobre ese Tenant TCE bajo operaciones de <paramref name="operadorTenantId"/>.
    /// No exige que la operación siga vigente: quitar lo que ya no autoriza no se bloquea. Devuelve cuántas cerró.
    /// </summary>
    Task<int> RetirarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los Tenants TCE de los que <paramref name="gestorUsuarioId"/> tiene alguna Asignación de Cartera Inbound no
    /// cerrada bajo operaciones de <paramref name="operadorTenantId"/>, uno por Tenant, ordenados por nombre.
    /// </summary>
    Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerDelGestorAsync(
        Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si a ese Tenant TCE le queda algún Gestor CAE responsable distinto de <paramref name="excluidoUsuarioId"/>: una
    /// Asignación de Cartera Inbound Vigente, de rol Gestor CAE y sin fecha de fin, bajo una operación de este Operador CAE.
    /// </summary>
    Task<bool> TieneOtroResponsableAsync(
        Guid operadorTenantId, Guid propietarioTenantId, Guid excluidoUsuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Guarda. Devuelve <c>false</c> si perdió una carrera esperada (dos altas a la vez del mismo Gestor CAE bajo la
    /// misma operación, o un conflicto de versión), con el contexto ya vacío.
    /// </summary>
    Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default);
}
