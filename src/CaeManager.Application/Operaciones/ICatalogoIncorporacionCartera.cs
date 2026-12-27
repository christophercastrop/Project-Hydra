using CaeManager.Domain.Operaciones;

namespace CaeManager.Application.Operaciones;

/// <summary>
/// Un Tenant propietario al que un Gestor CAE puede pedir incorporarse: lo
/// opera su Operador CAE y él todavía no lo tiene en su cartera. Solo el
/// nombre del Tenant: la lista no puede enseñar ni un dato de dentro.
/// </summary>
public record TenantCandidatoIncorporacion(Guid PropietarioTenantId, string Nombre, Guid AsignacionOperacionId);

/// <summary>Un Tenant propietario que un Gestor CAE tiene entero en su cartera. Solo el nombre.</summary>
public record TenantEnCarteraDeGestor(Guid PropietarioTenantId, string Nombre);

/// <summary>
/// Una persona con Asignación de Cartera viva bajo una Asignación de Operación externa del
/// Operador CAE: cartera vigente hoy, del Tenant entero y de rol Gestor CAE o Coordinador CAE
/// (una cartera de Consulta no es ni principal ni de apoyo). <paramref name="EsPrincipal"/>
/// dice si lleva la marca de principal; sin ella es una cartera de apoyo.
/// </summary>
public record CarteraVivaDeOperacion(
    Guid AsignacionOperacionId, Guid PropietarioTenantId, string NombreTenant,
    Guid UsuarioId, string Rol, bool EsPrincipal, DateTime? VigenciaHasta);

/// <summary>
/// Una Asignación de Operación externa viva sobre un Tenant propietario, vista desde él: qué
/// Operador CAE externo (organización) lo gestiona y qué carteras vivas cuelgan de ella.
/// <paramref name="Carteras"/> puede venir vacía: una operación sin nadie asignado existe y no
/// tiene Gestor CAE principal.
/// </summary>
public record OperacionExternaSobreTenant(
    Guid AsignacionOperacionId, Guid OperadorTenantId, string NombreOperador,
    IReadOnlyList<CarteraVivaDeOperacion> Carteras);

/// <summary>Una Asignación de Operación en la que un usuario lleva la marca de principal en una cartera no cerrada.</summary>
public record OperacionConPrincipal(Guid PropietarioTenantId, Guid AsignacionOperacionId);

/// <summary>Qué hizo <see cref="ICatalogoIncorporacionCartera.RelevarPrincipalAsync"/>.</summary>
public enum ResultadoRelevoPrincipal
{
    /// <summary>No se tocó nada: la operación ya tiene principal, o ya no se puede emitir cartera sobre ella.</summary>
    SinRelevo,

    /// <summary>El Coordinador CAE ya tenía cartera viva bajo la operación y ahora lleva la marca.</summary>
    CarteraExistenteMarcada,

    /// <summary>Se le emitió una cartera del Tenant entero, rol Coordinador CAE, que nace principal.</summary>
    CarteraEmitida,
}

/// <summary>
/// Lo que hizo <see cref="ICatalogoIncorporacionCartera.IncorporarAsync"/>: o
/// la cartera creada (y la fila heredada que la acompaña), o por qué la
/// solicitud ya no tenía sentido.
/// </summary>
public record ResultadoIncorporacionCartera(
    AsignacionCartera? Cartera, Guid? AsignacionOperadorDelegadoId, MotivoAnulacionSolicitudCartera? MotivoAnulacion)
{
    public static ResultadoIncorporacionCartera Anulada(MotivoAnulacionSolicitudCartera motivo) => new(null, null, motivo);
}

/// <summary>
/// Lo que hizo <see cref="ICatalogoIncorporacionCartera.IncorporarApoyoAsync"/>: o la cartera
/// de apoyo emitida (y la fila heredada que la acompaña), o por qué la propuesta de apoyo ya
/// no se sostenía.
/// </summary>
public record ResultadoApoyoCartera(
    AsignacionCartera? Cartera, Guid? AsignacionOperadorDelegadoId, MotivoAnulacionPropuestaApoyo? MotivoAnulacion)
{
    public static ResultadoApoyoCartera Anulada(MotivoAnulacionPropuestaApoyo motivo) => new(null, null, motivo);
}

/// <summary>
/// Un apoyo vivo: la Asignación de Cartera <b>de apoyo</b> que nació de una propuesta de apoyo
/// aceptada y sigue vigente, del Tenant entero, con rol Gestor CAE y <b>sin la marca de
/// principal</b>. Si esa cartera recibió después la marca, deja de aparecer aquí: ya no es de
/// apoyo. <paramref name="ProponenteUsuarioId"/> es quien la propuso, que puede no ser ya el
/// principal de la operación.
/// </summary>
public record ApoyoVivoDeCartera(
    Guid PropuestaId, Guid AsignacionOperacionId, Guid PropietarioTenantId, string NombreTenant,
    Guid ApoyoUsuarioId, Guid ProponenteUsuarioId, DateTime? VigenciaHasta);

/// <summary>Qué hizo <see cref="ICatalogoIncorporacionCartera.RetirarCarteraDeApoyoAsync"/>.</summary>
public enum ResultadoRetiradaApoyo
{
    /// <summary>La cartera de apoyo se cerró y la propuesta que la emitió quedó terminada.</summary>
    Retirada,

    /// <summary>La cartera ya estaba cerrada (caducó, cayó con la operación u otro la retiró): solo se termina la propuesta.</summary>
    YaEstabaCerrada,

    /// <summary>La cartera lleva hoy la marca de principal: ya no es de apoyo y no se toca.</summary>
    YaNoEsDeApoyo,

    /// <summary>Se exigía que quien la propuso siguiera siendo el principal de la operación, y ya no lo es. No se toca nada.</summary>
    ProponenteYaNoEsPrincipal,
}

/// <summary>
/// La parte de la solicitud de incorporación a cartera que toca los
/// catálogos de asignación. Vive detrás de un puerto por la misma razón que
/// <see cref="IAsignacionesOperativasWriter"/>: esos catálogos están fuera del
/// filtro de tenant, y su acceso se concentra en pocos ficheros revisados
/// (ratchet <c>AccesoRestringidoACatalogosDeAsignacionTests</c>).
///
/// <para>
/// <b>«En su cartera»</b> significa que el Tenant ya le aparece al Gestor CAE:
/// tiene una Asignación de Cartera vigente sobre ese Tenant propietario, de
/// cualquier ámbito, o una fila heredada de Operador Delegado en una
/// delegación viva hacia él. Con cualquiera de las dos no es candidato: pedir
/// entrar donde ya se está solo ensancharía en silencio el alcance que otro
/// decidió.
/// </para>
///
/// <para>
/// <b>Solo Outbound</b> (B-02a): todo lo que este puerto lee, emite, retira o expira se acota a
/// Asignaciones de Operación de <c>TenantsBeneficiariosAutorizados.ServicioDelContexto</c>. Una
/// cartera bajo una operación de otro servicio no cuenta «en su cartera», no es cartera viva del
/// Operador CAE (ni para la guarda de revocación de <c>EquipoDelOperadorCaeExterno</c>), no
/// lleva una marca de principal que se apague, se encienda o se releve, no sostiene la fila
/// heredada y no se retira desde aquí (<see cref="RetirarAsync"/> y
/// <see cref="RetirarCarteraDeApoyoAsync"/> lanzan <see cref="InvalidOperationException"/> antes de
/// tocar nada); una operación de otro servicio no es vigente para emitir.
/// </para>
///
/// <para>
/// Las escrituras (<see cref="IncorporarAsync"/>, <see cref="RetirarAsync"/>)
/// tienen que ejecutarse con el Tenant propietario como Tenant activo
/// (<c>AmbitoTenantExplicito</c>): la política RLS de las carteras solo deja
/// escribir sobre el propietario contextual. Es responsabilidad del Command.
/// </para>
///
/// <para>
/// <c>IncorporarAsync</c>, <c>IncorporarApoyoAsync</c> y <c>RelevarPrincipalAsync</c> se llaman dentro de la
/// transacción del Command (<c>ITransaccionDeComando</c>) que después guarda lo emitido: antes de decidir por el
/// amparo de origen bloquean con <c>FOR SHARE</c> las DelegacionesTenant del par, y ese bloqueo dura lo que la
/// transacción. Fuera de ella no bloquean, y una revocación confirmada entre la decisión y el guardado dejaría una
/// fila heredada que nadie retira. También es responsabilidad del Command.
/// </para>
/// </summary>
public interface ICatalogoIncorporacionCartera
{
    /// <summary>
    /// Tenants propietarios con una Asignación de Operación externa, universal
    /// y vigente a <paramref name="operadorTenantId"/>, con su delegación de
    /// Operador CAE externo viva, que <paramref name="usuarioId"/> no tiene en
    /// su cartera. Ordenados por nombre.
    /// </summary>
    Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerCandidatosAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los mismos Tenants propietarios que <see cref="ObtenerCandidatosAsync"/>
    /// sin descontar los que alguien ya tenga en su cartera: todos los que el
    /// Operador CAE puede poner en una cartera. Es el predicado del que sale la
    /// lista de candidatos, no una segunda regla: lo usa el alta de un Gestor
    /// CAE, cuya cuenta todavía no tiene cartera que descontar.
    /// </summary>
    Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default);

    /// <summary>La operación Outbound, si sigue vigente hoy; <c>null</c> si no existe, es de otro servicio, se cerró o caducó.</summary>
    Task<AsignacionOperacion?> ObtenerOperacionVigenteAsync(
        Guid asignacionOperacionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Crea la Asignación de Cartera universal del solicitante (rol Gestor CAE,
    /// sin caducidad) y su fila heredada de Operador Delegado, sin guardar.
    /// Devuelve un motivo de anulación, sin crear nada, si la operación ya no
    /// está vigente o el solicitante ya tiene el Tenant en su cartera.
    ///
    /// <b>Marca de principal</b> (ADR-011 § 2.7, enmienda 2026-10-08): si la
    /// Asignación de Operación no tiene ninguna cartera principal viva (no
    /// cerrada), la que se crea nace principal; si ya la tiene, nace sin marca.
    /// Dos emisiones simultáneas las separa el índice único de la base de datos:
    /// la que pierde hace fallar el guardado (<see cref="GuardarDetectandoCarreraAsync"/>).
    /// </summary>
    Task<ResultadoIncorporacionCartera> IncorporarAsync(
        SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default);

    /// <summary>
    /// La misma incorporación sin solicitud detrás: la usa el alta de un Gestor
    /// CAE con su cartera ya elegida (<c>CrearUsuarioCommand</c>). Mismas
    /// comprobaciones y misma escritura que la de una solicitud aceptada; además
    /// anula si la operación no es la externa de <paramref name="operadorTenantId"/>
    /// sobre <paramref name="propietarioTenantId"/>.
    /// </summary>
    Task<ResultadoIncorporacionCartera> IncorporarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Emite la Asignación de Cartera <b>de apoyo</b> del destinatario de una propuesta de apoyo
    /// (ADR-011 § 2.7, enmienda 2026-10-08) y su fila heredada de Operador Delegado, sin guardar:
    /// del Tenant entero, con rol Gestor CAE y <b>nunca con la marca de principal</b>. Ni el
    /// rol, ni el ámbito, ni la marca son parámetros: salen de aquí. Caduca en la fecha de fin
    /// de la propuesta (<see cref="PropuestaApoyoCartera.VigenciaHastaPropuesta"/>) si la
    /// lleva; sin ella, no caduca.
    ///
    /// <para>
    /// Devuelve un motivo de anulación, sin emitir nada, si la operación ya no es la externa
    /// vigente de ese Operador CAE sobre ese Tenant propietario o no queda delegación viva; si
    /// <b>quien propuso ya no lleva la marca de principal en una cartera vigente</b> de esa
    /// operación; si el destinatario ya tiene el Tenant en su cartera; o si la fecha de fin
    /// propuesta ya pasó. No lee Identity: que
    /// las dos cuentas sigan activas y con su rol lo comprueba el Command.
    /// </para>
    ///
    /// <para>
    /// Al emitir <b>escribe también la cartera del principal</b> (renueva su versión, sin
    /// cambiarle nada): toda designación, relevo o cierre empieza escribiendo esa misma fila,
    /// así que si la marca cambia de manos entre esta lectura y el guardado, el guardado
    /// pierde la carrera (<see cref="GuardarDetectandoCarreraAsync"/> devuelve <c>false</c>) en
    /// vez de confirmar un apoyo que ya nadie con la marca propuso. Mismas exigencias de
    /// Tenant activo que <see cref="IncorporarAsync(Guid, Guid, Guid, Guid, CancellationToken)"/>.
    /// </para>
    /// </summary>
    Task<ResultadoApoyoCartera> IncorporarApoyoAsync(
        PropuestaApoyoCartera propuesta, CancellationToken cancellationToken = default);

    /// <summary>
    /// Los Tenants propietarios que <paramref name="usuarioId"/> tiene <b>enteros</b> en su
    /// cartera por una Asignación de Operación no raíz de <paramref name="operadorTenantId"/>:
    /// Asignación de Cartera universal, vigente y con rol Gestor CAE. No exige que la
    /// operación siga vigente: una cartera cuya operación caducó se puede retirar aunque ya
    /// no se pueda asignar. Ordenados por nombre.
    /// </summary>
    Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerCarteraUniversalAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retira el Tenant entero de la cartera de <paramref name="usuarioId"/> sin pasar por una
    /// solicitud: cierra sus Asignaciones de Cartera universales vigentes sobre ese Tenant
    /// (las del Operador CAE indicado, con rol Gestor CAE), marca como revocadas —por
    /// <paramref name="actorUsuarioId"/>— las solicitudes de incorporación aceptadas que las
    /// crearon, da por terminadas las propuestas de apoyo aceptadas que las emitieron y borra
    /// la fila heredada de Operador Delegado <b>solo si no le queda otra
    /// cartera vigente de Outbound del mismo Operador CAE externo</b> sobre el mismo Tenant (por
    /// ejemplo, una de otro rol o bajo otra operación Outbound suya acotada por Cliente
    /// empresarial); una de otro servicio o de otro Operador CAE no la sostiene (B-02a), ni una cuya
    /// Asignación de Operación esté caducada, suspendida, programada o cerrada (falla cerrada). Sin guardar. Devuelve <c>false</c> sin tocar nada si no
    /// tenía ese Tenant entero en su cartera. Como
    /// <see cref="IncorporarAsync(Guid, Guid, Guid, Guid, CancellationToken)"/>, exige el
    /// Tenant propietario como Tenant activo (<c>AmbitoTenantExplicito</c>).
    /// </summary>
    Task<bool> RetirarCarteraUniversalAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid usuarioId, Guid actorUsuarioId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Los apoyos vivos de <paramref name="operadorTenantId"/>: ver <see cref="ApoyoVivoDeCartera"/>.
    /// Ordenados por nombre del Tenant propietario. Acotados al Operador CAE por el filtro y
    /// por las políticas RLS de las carteras y de las propuestas de apoyo.
    /// </summary>
    Task<IReadOnlyList<ApoyoVivoDeCartera>> ObtenerApoyosVivosAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fin de un apoyo (ADR-011 § 2.7, enmienda 2026-10-08, punto 6): cierra <b>solo</b> la
    /// Asignación de Cartera que emitió <paramref name="propuesta"/> y da la propuesta por
    /// terminada, por el mismo camino que <see cref="RetirarCarteraUniversalAsync"/> (mismo
    /// motivo de cierre y misma regla para la fila heredada de Operador Delegado: se borra
    /// solo si al usuario no le queda otra cartera vigente de Outbound del mismo Operador CAE
    /// externo sobre ese Tenant). Sin guardar.
    ///
    /// <para>
    /// <b>No toca la marca de principal ni releva a nadie</b>: si la cartera lleva hoy la
    /// marca, ya no es de apoyo y devuelve <see cref="ResultadoRetiradaApoyo.YaNoEsDeApoyo"/>
    /// sin cambiar nada (retirar a un principal es otra operación, con su relevo). La cartera
    /// se lee seguida por el contexto, así que una designación que le ponga la marca a la vez
    /// hace perder el guardado por su versión.
    /// </para>
    ///
    /// <para>
    /// Con <paramref name="exigirProponentePrincipal"/> —la retirada por quien concedió el
    /// apoyo— comprueba además que quien propuso sigue llevando la marca en una cartera que
    /// autoriza: la cartera y su operación Outbound vigentes en estado y en fechas, y la operación
    /// amparada por su origen, como al proponerlo. Bajo una operación caducada, suspendida,
    /// programada o cerrada devuelve <see cref="ResultadoRetiradaApoyo.ProponenteYaNoEsPrincipal"/>
    /// sin tocar nada (falla cerrado). Sin ese parámetro no se exige la operación vigente: quitar
    /// lo que ya no autoriza no se bloquea. Escribe esa cartera (renueva su versión) para que una pérdida
    /// simultánea de la marca haga perder el guardado, igual que <see cref="IncorporarApoyoAsync"/>.
    /// </para>
    ///
    /// Quién puede pedirlo lo decide el Command. Exige el Tenant propietario como Tenant activo
    /// (<c>AmbitoTenantExplicito</c>).
    /// </summary>
    Task<ResultadoRetiradaApoyo> RetirarCarteraDeApoyoAsync(
        PropuestaApoyoCartera propuesta, Guid actorUsuarioId, bool exigirProponentePrincipal,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Las carteras vivas de Gestor CAE y de Coordinador CAE bajo las Asignaciones de Operación
    /// externas, no raíz, de <paramref name="operadorTenantId"/>; todas, o solo las del Tenant
    /// propietario indicado. Es la lectura de «quién es el principal y quiénes son de apoyo»
    /// (ADR-011 § 2.7, enmienda 2026-10-08). Acotada al Operador CAE por el filtro y por la
    /// política RLS de las carteras, que solo deja leer las del operador de la sesión.
    ///
    /// <para>
    /// Es una lectura <b>que autoriza</b> (proponer un apoyo, designar principal, la guarda de
    /// revocación de <c>EquipoDelOperadorCaeExterno</c>), así que solo devuelve carteras cuya
    /// Asignación de Operación Outbound sigue vigente en estado y en fechas (B-02a, sexta revisión
    /// de Codex): una cartera que figura vigente bajo una operación caducada, suspendida,
    /// programada o cerrada no aparece. Para retirar lo que ya no autoriza están
    /// <see cref="ObtenerCarteraUniversalAsync"/> y <see cref="ObtenerApoyosVivosAsync"/>, que no
    /// exigen la operación vigente.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<CarteraVivaDeOperacion>> ObtenerCarterasVivasAsync(
        Guid operadorTenantId, Guid? propietarioTenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// La misma lectura desde el otro lado: las Asignaciones de Operación externas vivas, no
    /// raíz, que cualquier Operador CAE externo tiene sobre <paramref name="propietarioTenantId"/>,
    /// cada una con sus carteras vivas de Gestor CAE y de Coordinador CAE (ninguna, si nadie la
    /// lleva). Es una lectura del plano de Operación hecha desde el plano de Propiedad: no
    /// concede nada sobre la cartera. Quién puede pedirla lo decide la Query. Exige el Tenant
    /// propietario como Tenant activo: la política RLS de operaciones y carteras solo deja leer
    /// desde ahí las que son sobre él.
    /// </summary>
    Task<IReadOnlyList<OperacionExternaSobreTenant>> ObtenerOperacionesExternasSobreTenantAsync(
        Guid propietarioTenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OperacionExternaSobreTenant>>([]);

    /// <summary>
    /// Las operaciones externas de <paramref name="operadorTenantId"/> en las que
    /// <paramref name="usuarioId"/> lleva la marca de principal en una cartera no cerrada
    /// (mismo predicado que el índice único: incluye Suspendida y Programada).
    /// </summary>
    Task<IReadOnlyList<OperacionConPrincipal>> ObtenerOperacionesDondeEsPrincipalAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Apaga la marca de principal de la operación, <b>solo si la lleva
    /// <paramref name="usuarioEsperadoId"/></b>. Sin guardar. Devuelve <c>false</c> sin tocar
    /// nada si el principal ya es otro o no hay ninguno: quien llama decidió con un dato que
    /// cambió. El índice único de principal no es diferible, así que quien pasa la marca a
    /// otra cartera <b>guarda entre apagar y encender</b>, dentro de una transacción. Exige
    /// el Tenant propietario como Tenant activo (<c>AmbitoTenantExplicito</c>).
    /// </summary>
    Task<bool> ApagarPrincipalAsync(
        Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioEsperadoId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enciende la marca de principal en la cartera viva de <paramref name="usuarioId"/> bajo
    /// la operación (vigente, del Tenant entero, <b>sin fecha de fin</b>, rol Gestor CAE o Coordinador CAE). Sin
    /// guardar. Devuelve <c>false</c> sin tocar nada si no tiene esa cartera o si la operación
    /// ya tiene otro principal vivo. Mismas exigencias que <see cref="ApagarPrincipalAsync"/>.
    /// </summary>
    Task<bool> EncenderPrincipalAsync(
        Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Relevo automático del principal (ADR-011 § 2.7, enmienda 2026-10-08, punto 3): si la
    /// operación se ha quedado sin principal vivo, la marca pasa a
    /// <paramref name="coordinadorUsuarioId"/>. Si ya tiene cartera viva bajo la operación
    /// (Gestor CAE o Coordinador CAE) se marca esa; si no, se le emite una del Tenant entero
    /// <b>con rol Coordinador CAE, que no es parámetro</b>, y su fila heredada. Sin guardar.
    /// Si la que tiene lleva fecha de fin devuelve <see cref="ResultadoRelevoPrincipal.SinRelevo"/>: ni se marca ni
    /// se le alarga el acceso, y la operación queda sin principal y en la alerta.
    /// No toca ninguna otra cartera. Es también la escritura del escalado y de «Asumir» (punto 4):
    /// quien recibe puede ser Dirección CAE o Administrador en su organización y la cartera
    /// sigue siendo de rol Coordinador CAE. Quien llama responde de que esa cuenta sea una cuenta
    /// activa del Operador CAE con uno de esos tres perfiles: aquí no se lee Identity. Mismas exigencias de Tenant
    /// activo que <see cref="ApagarPrincipalAsync"/>; se llama <b>después de guardar</b> el
    /// cierre o el apagado que dejó la operación sin principal.
    /// </summary>
    Task<ResultadoRelevoPrincipal> RelevarPrincipalAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid coordinadorUsuarioId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cierra la cartera que creó la solicitud, si sigue vigente, y borra la
    /// fila heredada que creó, si sigue existiendo, <b>solo si al Gestor CAE no
    /// le queda otra cartera que la sostenga</b>: la misma regla que
    /// <see cref="RetirarCarteraUniversalAsync"/> (otra cartera Outbound vigente
    /// del mismo Operador CAE externo sobre ese Tenant, con su Asignación de
    /// Operación vigente; B-02a). Nada más: ni otras carteras del Gestor CAE ni
    /// filas que ya tuviera antes.
    /// </summary>
    Task RetirarAsync(SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default);

    /// <summary>
    /// Guarda el contexto. Devuelve <c>false</c>, y descarta lo pendiente,
    /// solo si perdió una carrera conocida: otra persona resolvió o revocó la
    /// misma solicitud a la vez (versión), el Gestor CAE ya tenía una
    /// pendiente igual, o la cartera universal o la fila heredada ya existían.
    /// Cualquier otro fallo de base de datos —incluida una violación de RLS—
    /// se propaga: disfrazarlo de «ya estaba resuelta» escondería un defecto.
    /// </summary>
    Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Descarta lo que quedó en el contexto sin guardar tras un fallo que el
    /// Command decide no propagar (el aviso al Gestor CAE). Sin esto, lo que
    /// falló se colaría en el siguiente guardado del mismo contexto.
    /// </summary>
    void DescartarPendientes();

    /// <summary>
    /// Ids de las carteras de la lista que siguen vigentes hoy, con su Asignación de
    /// Operación también vigente: sin operación, la cartera no da acceso.
    /// </summary>
    Task<IReadOnlySet<Guid>> FiltrarCarterasVigentesAsync(
        IReadOnlyCollection<Guid> asignacionCarteraIds, CancellationToken cancellationToken = default);
}
