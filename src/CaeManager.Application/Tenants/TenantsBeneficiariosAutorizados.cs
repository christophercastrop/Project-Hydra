using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants;

/// <summary>
/// Un par (Asignación de Cartera, Asignación de Operación) que autoriza a un
/// Gestor CAE a abrir el Tenant beneficiario <see cref="AsignacionOperacion.PropietarioTenantId"/>.
/// Se proyecta con inicializador de miembros (no constructor) para que EF pueda
/// seguir componiendo <c>where</c>/<c>orderby</c> sobre sus miembros.
/// </summary>
public sealed class CarteraBajoOperacionVigente
{
    public required AsignacionCartera Cartera { get; init; }
    public required AsignacionOperacion Operacion { get; init; }
}

/// <summary>
/// Un par (Asignación de Operador Delegado, Delegación) de la vía heredada.
/// </summary>
public sealed class AsignacionHeredadaVigente
{
    public required AsignacionOperadorDelegado Asignacion { get; init; }
    public required DelegacionTenant Concesion { get; init; }
}

/// <summary>
/// El predicado ÚNICO que decide qué Tenants beneficiarios puede activar un
/// usuario como contexto (contrato del selector de Tenant beneficiario, § 4.2.2
/// e invariante I2). Lo usan la lista (<c>ObtenerClientesAutorizadosQuery</c>),
/// el POST <c>/cuenta/cliente-activo</c>, la revalidación del middleware y del
/// circuito, y la resolución del rol efectivo en <c>CurrentUserService</c>.
/// Antes cada uno llevaba su copia y divergían: la revalidación no volvía a
/// exigir operación no raíz ni el Operador CAE de origen (Codex C5), y la lista
/// no incluía los Tenants alcanzados por Operación que el POST sí aceptaba.
///
/// <para>
/// Tres vías, y solo tres:
/// <list type="number">
/// <item><b>Tenant de origen</b>: siempre autorizado sobre sí mismo (lo decide
/// cada llamante comparando con el Tenant de origen; no necesita consulta).</item>
/// <item><b>Operación</b> (<see cref="OperacionesQueAutorizan"/>): una Asignación de
/// Operación vigente, no raíz, cuyo Operador CAE es el Tenant de origen del usuario y
/// cuyo Tenant propietario es otro. Qué más hace falta lo decide el perfil del usuario
/// en su Tenant de origen (decisión Chris 2026-10-20): Administrador, Dirección CAE,
/// Coordinador CAE y Consulta entran por la operación de su organización, sin
/// Asignación de Cartera, si la operación es del Tenant entero; el Gestor CAE sigue
/// necesitando su Asignación de Cartera vigente bajo ella
/// (<see cref="CarterasPorOperacion"/>). Cualquier otro perfil, o ninguno, no entra.</item>
/// <item><b>Delegación heredada</b> (<see cref="AsignacionesHeredadasVigentes"/>): la del
/// acceso de soporte, hasta que se retire.</item>
/// </list>
/// </para>
///
/// <para>
/// La vía de Operación de Outbound solo cuenta Asignaciones de Operación de <see cref="ServicioDelContexto"/>
/// (Outbound): el contexto que se elige por defecto, y el de las etiquetas y el alcance, es el de Outbound. Una
/// Asignación de Operación Inbound del mismo Operador CAE externo sobre el mismo Tenant beneficiario
/// no cambia la operación elegida, no da entrada por esta vía y no amplía el alcance de Outbound. El filtro
/// vive en las primitivas de las que parten el acceso, el alcance y sus etiquetas
/// (<see cref="CarterasPorOperacionDeLaOrganizacion"/>, <see cref="OperacionesDelTenantEntero"/>,
/// <see cref="AmbitosEfectivosDeCarteraAsync"/> y <see cref="OrigenGestionadoAsync"/>), y lo repiten las
/// consultas de Infrastructure que no parten de ellas (<c>AlcanceDatosService.ObtenerCarteraAsync</c>,
/// <c>DirectorioUsuariosTenant.ObtenerCarterasVigentesAsync</c>, <c>VistaDemoActual</c>): una Asignación de
/// Operación o de Cartera de otro servicio no cuenta en ninguna. La vía heredada no distingue servicio porque
/// <c>DelegacionTenant</c> no lo tiene, y no se extiende a Inbound (decisión de la coordinadora del 2026-11-14,
/// confirmada por Chris el 2026-11-16): es una vía de Outbound.
/// </para>
///
/// <para>
/// <b>Vía de Operación Inbound</b> (B-02b; DN-21; decisión de Chris del 2026-11-16, opción A): aparte, con sus propias
/// primitivas (<see cref="OperacionesInboundQueAutorizan"/>), para que el papel lo elija la persona y no la fecha. Una
/// Asignación de Operación Inbound externa se ampara sola, sin DelegacionTenant: vigente, no raíz, del Operador CAE de
/// origen sobre otro Tenant, y con la línea Inbound del Producto Contratado de ese Tenant vigente
/// (<see cref="IOperacionesQueryContext.OperacionesInboundAmparadas"/>). Se revoca cerrando la operación. Solo autoriza
/// una operación del Tenant entero, a todos los perfiles y sin Asignación de Cartera (Q25, opción B): los de
/// <see cref="RolesConAccesoPorOperacion"/> y también el Gestor CAE. En Inbound la Asignación de Cartera marca la
/// responsabilidad y la cola por defecto, no un límite de autorización; en Outbound el Gestor CAE sigue acotado por su
/// cartera (<see cref="OperacionesQueAutorizan"/>, «Solo Inbound», Chris 2026-11-30). La selección por defecto, la lista por Tenant
/// (menú y migas) y las etiquetas siguen siendo de Outbound; los lectores del Tenant activo añaden el Tenant activo que
/// la persona alcanza solo por Inbound (<c>ObtenerClientesAutorizadosQuery.ParaTenantActivo</c>); el selector de la cabecera,
/// además, ofrece una entrada por Asignación de Operación con su papel a cualquiera de esos perfiles (D-4 y O-2 (b),
/// <c>ObtenerClientesAutorizadosQuery.PorPapel</c>); la revalidación (<see cref="SigueAutorizadoPorOperacionAsync"/>)
/// acepta una operación de cualquiera de los dos servicios, cada una por su propio predicado.
/// </para>
///
/// <para>
/// Cada método recibe el instante <c>ahora</c> del llamante: una sola lectura
/// del reloj por decisión, para que dos condiciones de la misma comprobación no
/// se evalúen en instantes distintos.
/// </para>
///
/// <para>
/// Acceso a los catálogos de asignación acotado a la posición del llamante
/// (<see cref="IOperacionesQueryContext"/>): usuario del Operador CAE →
/// <c>OperadorTenantId</c> = su Tenant de origen, nunca el Tenant actual.
/// </para>
/// </summary>
public static class TenantsBeneficiariosAutorizados
{
    /// <summary>
    /// El servicio de la vía de Operación por defecto: el que eligen, revalidan y autorizan
    /// <see cref="OperacionesQueAutorizan"/>, <see cref="OperaElTenantEnteroAsync"/> y <see cref="OrigenGestionadoAsync"/>,
    /// y el de las etiquetas y el alcance que parten de ellas. El papel Inbound tiene su propia vía
    /// (<see cref="OperacionesInboundQueAutorizan"/>), que se elige explícitamente en el selector (DN-21, punto 1).
    /// </summary>
    public const ServicioCae ServicioDelContexto = ServicioCae.Outbound;

    /// <summary>
    /// Vía de Operación: carteras vigentes del usuario bajo operaciones vigentes
    /// externas de su Operador CAE de origen, de <see cref="ServicioDelContexto"/>.
    /// </summary>
    public static IQueryable<CarteraBajoOperacionVigente> CarterasPorOperacion(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId,
        DateTime ahora) =>
        CarterasPorOperacionDeLaOrganizacion(operaciones, tenants, tenantOrigenId, ahora)
            .Where(v => v.Cartera.UsuarioId == usuarioId);

    /// <summary>
    /// <see cref="CarterasPorOperacion"/> para todas las personas a la vez: las carteras
    /// vigentes bajo operaciones vigentes externas del Operador CAE
    /// <paramref name="tenantOrigenId"/>. Es la posición de operador de
    /// <see cref="IOperacionesQueryContext"/>, así que solo la debe llamar quien tenga ese
    /// Tenant como origen. La usa la columna «Ámbito efectivo» de <c>/usuarios</c> para
    /// contar las Empresas gestionadas de cada Gestor CAE con el mismo predicado que
    /// «Mi cartera · N empresas». Solo cuenta operaciones de <see cref="ServicioDelContexto"/>: una
    /// Asignación de Cartera bajo una Asignación de Operación Inbound no da acceso, rol ni alcance de Outbound,
    /// y como todos sus consumidores parten de aquí, ninguno tiene que repetir el filtro.
    /// </summary>
    public static IQueryable<CarteraBajoOperacionVigente> CarterasPorOperacionDeLaOrganizacion(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid tenantOrigenId, DateTime ahora) =>
        from cartera in operaciones.AsignacionesCartera
        // Una operación externa solo autoriza mientras la DelegacionTenant concreta de la que nació siga activa,
        // sin caducar y sin revocaciones desde entonces (AmparoDeOrigen): otra delegación vigente del par no la
        // sostiene, y una que sobrevivió a una revocación no vuelve al reactivarse. Sin origen, falla cerrada.
        join operacion in operaciones.AsignacionesOperacion.AmparadasPorSuOrigen(operaciones.DelegacionesTenant, ahora)
            on cartera.AsignacionOperacionId equals operacion.Id
        where cartera.Estado == EstadoAsignacion.Vigente
              && cartera.VigenciaDesde <= ahora
              && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
              // La raíz es el fallback del propietario sobre sí mismo, no un
              // contexto que se seleccione. Con las dos condiciones siguientes
              // una raíz bien formada ya queda fuera; esta la excluye aunque la
              // fila estuviera mal formada.
              && !operacion.EsRaiz
              && operacion.OperadorTenantId == tenantOrigenId
              // El Tenant de origen no se alcanza «por Operación»: una operación
              // interna (propietario = operador) lo devolvería otra vez, ya no
              // como origen.
              && operacion.PropietarioTenantId != tenantOrigenId
              && operacion.Servicio == ServicioDelContexto
              && operacion.Estado == EstadoAsignacion.Vigente
              && operacion.VigenciaDesde <= ahora
              && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta)
        select new CarteraBajoOperacionVigente { Cartera = cartera, Operacion = operacion };

    /// <summary>
    /// Los ámbitos efectivos de las Asignaciones de Cartera vigentes de <paramref name="usuarioIds"/>, en el
    /// Tenant propietario activo y bajo una Asignación de Operación vigente de
    /// <paramref name="operadorTenantId"/>: <c>null</c> es el Tenant entero y un valor, el Cliente empresarial
    /// al que se acota la operación. Son los que calcula <c>AlcanceDatosService</c>, vistos desde la posición de
    /// propietario para preguntar por una cuenta que no es quien mira: una dimensión diferida no concede nada y
    /// una cartera vigente acotada por Cliente empresarial tampoco (D-7 y su CHECK la impiden). Sin ninguno,
    /// alcance cero. Admite operaciones internas y raíz, a diferencia de
    /// <see cref="CarterasPorOperacionDeLaOrganizacion"/>: la cartera de un Gestor CAE propio del Tenant cuelga
    /// de ellas. Como el alcance de Outbound, solo cuenta operaciones de <see cref="ServicioDelContexto"/>: una
    /// Asignación de Operación Inbound del Tenant entero no convierte en entero el ámbito de una Outbound acotada.
    /// </summary>
    public static Task<List<Guid?>> AmbitosEfectivosDeCarteraAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, IReadOnlyCollection<Guid> usuarioIds,
        Guid propietarioTenantId, Guid operadorTenantId, DateTime ahora, CancellationToken cancellationToken) =>
        // Una operación externa solo cuenta amparada por su DelegacionTenant de origen (sin origen, no cuenta);
        // la raíz y las internas pasan siempre (AmparoDeOrigen).
        (from cartera in operaciones.AsignacionesCartera
         join operacion in operaciones.AsignacionesOperacion.AmparadasPorSuOrigen(operaciones.DelegacionesTenant, ahora)
             on cartera.AsignacionOperacionId equals operacion.Id
         where usuarioIds.Contains(cartera.UsuarioId)
               && cartera.PropietarioTenantId == propietarioTenantId
               && cartera.Estado == EstadoAsignacion.Vigente
               && cartera.AmbitoRelacionClienteId == null
               && cartera.AmbitoCentroId == null && cartera.AmbitoTrabajadorId == null && cartera.AmbitoProyectoId == null
               && cartera.VigenciaDesde <= ahora
               && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
               && operacion.PropietarioTenantId == propietarioTenantId
               && operacion.OperadorTenantId == operadorTenantId
               && operacion.Servicio == ServicioDelContexto
               && operacion.Estado == EstadoAsignacion.Vigente
               && operacion.AmbitoCentroId == null && operacion.AmbitoTrabajadorId == null && operacion.AmbitoProyectoId == null
               && operacion.VigenciaDesde <= ahora
               && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta)
         select operacion.AmbitoRelacionClienteId)
        .Distinct()
        .ToListAsync(cancellationToken);

    /// <summary>
    /// Las asignaciones de Operador Delegado que rigen en su delegación, sin mirar todavía si esta sigue vigente. En
    /// una de Soporte TALVEG solo rige la fila nacida con la última ventana abierta: la ventana es de quien la abre, y
    /// una fila anterior a <c>ActivadaEnUtc</c> no es de ella. Sin apertura registrada no rige ninguna. Una sola
    /// definición para el acceso, el rol, <c>/usuarios</c> y <c>/delegaciones</c>.
    /// </summary>
    public static IQueryable<AsignacionHeredadaVigente> AsignacionesHeredadasQueRigen(ITenantsQueryContext tenants) =>
        from asignacion in tenants.AsignacionesOperadorDelegado
        join delegacion in tenants.DelegacionesTenant on asignacion.DelegacionTenantId equals delegacion.Id
        where delegacion.Proposito != PropositoDelegacion.Soporte || asignacion.CreadoEnUtc >= delegacion.ActivadaEnUtc
        select new AsignacionHeredadaVigente { Asignacion = asignacion, Concesion = delegacion };

    /// <summary>
    /// Vía heredada: asignaciones de Operador Delegado del usuario que rigen
    /// (<see cref="AsignacionesHeredadasQueRigen"/>) sobre delegaciones activas y no
    /// caducadas (ver <c>DelegacionTenant.EstaVigente</c>, escrito aquí a mano porque
    /// el método de dominio no se traduce a SQL).
    /// </summary>
    public static IQueryable<AsignacionHeredadaVigente> AsignacionesHeredadasVigentes(
        ITenantsQueryContext tenants, Guid usuarioId, DateTime ahora) =>
        from fila in AsignacionesHeredadasQueRigen(tenants)
        where fila.Asignacion.UsuarioId == usuarioId
              && fila.Concesion.Activa
              && (fila.Concesion.ExpiraEnUtc == null || fila.Concesion.ExpiraEnUtc > ahora)
              && !tenants.Tenants.Any(t => t.Estado == EstadoTenant.Suspendido
                                           && (t.Id == fila.Concesion.TenantClienteId || t.Id == fila.Concesion.TenantConsultoraId))
        select fila;

    /// <summary>
    /// Perfiles que, en su Tenant de origen, abren los Tenants beneficiarios que su
    /// organización opera <b>sin Asignación de Cartera</b> (decisión Chris 2026-10-20):
    /// basta la Asignación de Operación vigente del Tenant entero. Códigos de
    /// <c>Roles</c> repetidos a propósito: Application no referencia Infrastructure.Identity.
    /// </summary>
    public static readonly IReadOnlyList<string> RolesConAccesoPorOperacion =
        ["Administrador", "DireccionCae", "CoordinadorCae", "Consulta"];

    /// <summary>
    /// El único perfil que sigue acotado por su Asignación de Cartera, y solo en la vía de Outbound
    /// (<see cref="OperacionesQueAutorizan"/>). En la vía Inbound entra por la operación del Tenant entero, sin cartera
    /// (<see cref="OperacionesInboundQueAutorizan"/>, Q25 opción B).
    /// </summary>
    public const string RolAcotadoPorCartera = "GestorCae";

    /// <summary>
    /// Las Asignaciones de Operación vigentes, externas, no raíz y de <see cref="ServicioDelContexto"/> de la
    /// organización del usuario (Operador CAE = su Tenant de origen) sobre otro Tenant, <b>del Tenant
    /// entero</b>: sin ninguna dimensión de ámbito. Una operación acotada no se abre sin
    /// cartera, porque los perfiles que entran por aquí tienen alcance de Tenant entero y
    /// ese alcance excedería el de la operación: fallo cerrado.
    /// </summary>
    public static IQueryable<AsignacionOperacion> OperacionesDelTenantEnteroDeLaOrganizacion(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid tenantOrigenId, DateTime ahora) =>
        OperacionesDelTenantEntero(operaciones, tenants, ahora).Where(operacion => operacion.OperadorTenantId == tenantOrigenId);

    /// <summary>
    /// ¿Opera <paramref name="tenantOrigenId"/> entero, y vigente, el Tenant propietario indicado en
    /// <see cref="ServicioDelContexto"/>? Es la vía sin cartera de <see cref="OperacionesQueAutorizan"/>,
    /// vista desde el propietario (<c>ResponsableBuzonElegible</c>), con el mismo filtro de servicio, que
    /// aplica <see cref="OperacionesDelTenantEntero"/>.
    /// </summary>
    public static Task<bool> OperaElTenantEnteroAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid tenantOrigenId, Guid propietarioTenantId,
        DateTime ahora, CancellationToken cancellationToken) =>
        OperacionesDelTenantEnteroDeLaOrganizacion(operaciones, tenants, tenantOrigenId, ahora)
            .AnyAsync(operacion => operacion.PropietarioTenantId == propietarioTenantId, cancellationToken);

    /// <summary>
    /// El predicado de <see cref="OperacionesDelTenantEnteroDeLaOrganizacion"/> sin fijar la
    /// organización: vigentes, externas, no raíz, de <see cref="ServicioDelContexto"/> y sin ninguna
    /// dimensión de ámbito. Lo usa también <c>ObtenerDelegacionesQuery</c> para rotular el rol que se
    /// ejerce, en los dos sentidos de la delegación, y
    /// <c>DirectorioUsuariosTenant.ObtenerRolesDeOperadoresDelegadosAsync</c> y
    /// <c>DirectorioUsuariosTenant.ObtenerEmpresasGestionadasAsync</c> para las columnas Rol y Ámbito efectivo
    /// de <c>/usuarios</c>; una sola definición, con el filtro de servicio dentro, para que la etiqueta y el
    /// acceso no diverjan: una Asignación de Operación Inbound del Tenant entero no rotula un rol ni una
    /// Empresa gestionada entera que en Outbound no se ejercen.
    /// <para>
    /// La vía sin cartera exige también la DelegacionTenant de origen de la operación, activa, sin caducar y sin
    /// revocaciones desde que nació (<see cref="AmparoDeOrigen"/>): una operación del Tenant entero que
    /// sobreviviera a la revocación no vuelve a autorizar al activarse, y una sin origen falla cerrada.
    /// </para>
    /// </summary>
    public static IQueryable<AsignacionOperacion> OperacionesDelTenantEntero(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, DateTime ahora) =>
        operaciones.AsignacionesOperacion.AmparadasPorSuOrigen(operaciones.DelegacionesTenant, ahora).Where(operacion =>
            !operacion.EsRaiz
            && operacion.PropietarioTenantId != operacion.OperadorTenantId
            && operacion.Servicio == ServicioDelContexto
            && operacion.Estado == EstadoAsignacion.Vigente
            && operacion.VigenciaDesde <= ahora
            && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta))
            .Where(SinDimensionDeAmbito);

    /// <summary>
    /// Operación del Tenant entero: sin ninguna dimensión de ámbito. Una sola definición para la vía sin cartera de
    /// Outbound (<see cref="OperacionesDelTenantEntero"/>) y para toda la vía de Inbound, que no pide cartera
    /// (<see cref="OperacionesInboundQueAutorizan"/>, Q25).
    /// </summary>
    private static readonly System.Linq.Expressions.Expression<Func<AsignacionOperacion, bool>> SinDimensionDeAmbito =
        operacion => operacion.AmbitoRelacionClienteId == null
                     && operacion.AmbitoCentroId == null
                     && operacion.AmbitoTrabajadorId == null
                     && operacion.AmbitoProyectoId == null;

    /// <summary>
    /// Las Asignaciones de Operación por las que este usuario puede abrir un Tenant
    /// beneficiario, según su perfil en el Tenant de origen (<paramref name="rolDeOrigen"/>,
    /// el rol de la sesión en origen, nunca el ya sustituido por el del Tenant operado):
    /// <list type="bullet">
    /// <item><see cref="RolesConAccesoPorOperacion"/>: las del Tenant entero de su
    /// organización, sin cartera.</item>
    /// <item><see cref="RolAcotadoPorCartera"/>: solo aquellas bajo las que tiene
    /// Asignación de Cartera vigente.</item>
    /// <item>Cualquier otro perfil, o ninguno: ninguna (fallo cerrado).</item>
    /// </list>
    /// Un Tenant propietario en suspensión operativa no se abre por ninguna, ni ninguna se abre
    /// desde un Operador CAE suspendido (decisión D-3). Solo cuentan las de
    /// <see cref="ServicioDelContexto"/>: una Asignación de Operación Inbound no autoriza un contexto
    /// de Outbound, ni con cartera ni sin ella. El filtro lo ponen las dos primitivas de las que parte
    /// cada perfil (<see cref="OperacionesDelTenantEntero"/> y <see cref="CarterasPorOperacionDeLaOrganizacion"/>).
    /// </summary>
    public static IQueryable<AsignacionOperacion> OperacionesQueAutorizan(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, string? rolDeOrigen,
        DateTime ahora) =>
        OperacionesPorPerfil(operaciones, tenants, usuarioId, tenantOrigenId, rolDeOrigen, ahora)
            .Where(operacion => !operaciones.TenantsSuspendidosIds.Contains(operacion.PropietarioTenantId)
                                && !operaciones.TenantsSuspendidosIds.Contains(tenantOrigenId));

    private static IQueryable<AsignacionOperacion> OperacionesPorPerfil(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, string? rolDeOrigen,
        DateTime ahora)
    {
        if (rolDeOrigen is not null && RolesConAccesoPorOperacion.Contains(rolDeOrigen))
            return OperacionesDelTenantEnteroDeLaOrganizacion(operaciones, tenants, tenantOrigenId, ahora);

        if (rolDeOrigen == RolAcotadoPorCartera)
            return CarterasPorOperacion(operaciones, tenants, usuarioId, tenantOrigenId, ahora).Select(v => v.Operacion);

        return operaciones.AsignacionesOperacion.Where(_ => false);
    }

    /// <summary>
    /// La Asignación de Operación por la que el usuario puede abrir
    /// <paramref name="tenantId"/>, o <c>null</c>. Determinista (REC-136): si
    /// varias autorizan, la vigente más reciente y, a igualdad, la de menor Id. Todas son de
    /// <see cref="ServicioDelContexto"/> (<see cref="OperacionesQueAutorizan"/>): una Inbound más
    /// reciente no desplaza a la Outbound.
    /// </summary>
    public static Task<Guid?> OperacionQueAutorizaAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        string? rolDeOrigen, DateTime ahora, CancellationToken cancellationToken) =>
        OperacionesQueAutorizan(operaciones, tenants, usuarioId, tenantOrigenId, rolDeOrigen, ahora)
            .Where(o => o.PropietarioTenantId == tenantId)
            .OrderByDescending(o => o.VigenciaDesde)
            .ThenBy(o => o.Id)
            .Select(o => (Guid?)o.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Vía de Operación Inbound (B-02b; DN-21; decisión de Chris del 2026-11-16, opción A): las Asignaciones de Operación
    /// Inbound por las que este usuario puede abrir un Tenant TCE con papel Inbound, según su perfil de origen:
    /// <list type="bullet">
    /// <item><see cref="RolesConAccesoPorOperacion"/> y <see cref="RolAcotadoPorCartera"/>: las del Tenant entero de su
    /// organización, sin Asignación de Cartera (Q25, opción B: cada Gestor CAE del Operador CAE tiene capacidad completa sobre
    /// los Tenants TCE que su organización opera en Inbound; la cartera es la cola por defecto, no un límite).</item>
    /// <item>Cualquier otro perfil, o ninguno: ninguna (fallo cerrado).</item>
    /// </list>
    /// Solo operaciones del Tenant entero (<see cref="SinDimensionDeAmbito"/>, Q25): una Asignación de Operación Inbound con
    /// dimensión de ámbito no autoriza a nadie; una operación acotada nunca se amplía. La vía no lee
    /// <see cref="IOperacionesQueryContext.AsignacionesCartera"/> (lo fija <c>CarteraInboundNoAutorizaTests</c>). En Outbound
    /// nada cambia: el Gestor CAE sigue necesitando su cartera (<see cref="OperacionesQueAutorizan"/>).
    /// Sin DelegacionTenant: la ampara la línea Inbound vigente del Tenant propietario
    /// (<see cref="IOperacionesQueryContext.OperacionesInboundAmparadas"/>), y se revoca cerrando la operación. Tampoco
    /// abre un Tenant en suspensión operativa ni se abre desde un Operador CAE suspendido (decisión D-3).
    /// </summary>
    public static IQueryable<AsignacionOperacion> OperacionesInboundQueAutorizan(
        IOperacionesQueryContext operaciones, Guid usuarioId, Guid tenantOrigenId, string? rolDeOrigen, DateTime ahora) =>
        // usuarioId no filtra: la Asignación de Operación Inbound es de la organización, no de la persona (Q25, opción B).
        // Se queda en la firma para que la vía Inbound y la de Outbound se llamen igual.
        OperacionesInboundPorPerfil(operaciones, tenantOrigenId, rolDeOrigen, ahora)
            .Where(operacion => !operaciones.TenantsSuspendidosIds.Contains(operacion.PropietarioTenantId)
                                && !operaciones.TenantsSuspendidosIds.Contains(tenantOrigenId));

    private static IQueryable<AsignacionOperacion> OperacionesInboundPorPerfil(
        IOperacionesQueryContext operaciones, Guid tenantOrigenId, string? rolDeOrigen, DateTime ahora)
    {
        // Q25: una Asignación de Operación Inbound externa es siempre del Tenant entero (AsignacionOperacion.Externa no la
        // construye acotada). Una fila Inbound con dimensión de ámbito que llegue a la base por otra vía no abre el Tenant TCE a
        // ningún perfil: fallo cerrado.
        var vigentes = OperacionesInboundVigentesDeLaOrganizacion(operaciones, tenantOrigenId, ahora).Where(SinDimensionDeAmbito);

        // Q25, opción B: el Gestor CAE entra como los perfiles de organización, por la Asignación de Operación Inbound del
        // Tenant entero de su Operador CAE, sin Asignación de Cartera.
        return rolDeOrigen is not null && (RolesConAccesoPorOperacion.Contains(rolDeOrigen) || rolDeOrigen == RolAcotadoPorCartera)
            ? vigentes
            : vigentes.Where(_ => false);
    }

    /// <summary>
    /// Las Asignaciones de Operación Inbound vigentes, externas y no raíz de la organización <paramref name="tenantOrigenId"/>
    /// (su Operador CAE) sobre otro Tenant, amparadas por la línea Inbound vigente de ese Tenant.
    /// </summary>
    private static IQueryable<AsignacionOperacion> OperacionesInboundVigentesDeLaOrganizacion(
        IOperacionesQueryContext operaciones, Guid tenantOrigenId, DateTime ahora) =>
        operaciones.OperacionesInboundAmparadas.Where(operacion =>
            operacion.Servicio == ServicioCae.Inbound
            && !operacion.EsRaiz
            && operacion.OperadorTenantId == tenantOrigenId
            && operacion.PropietarioTenantId != tenantOrigenId
            && operacion.Estado == EstadoAsignacion.Vigente
            && operacion.VigenciaDesde <= ahora
            && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta));

    /// <summary>
    /// La Asignación de Operación Inbound por la que el usuario puede abrir <paramref name="tenantId"/> con papel
    /// Inbound, o <c>null</c>. La elige la persona al pedir el papel Inbound (DN-21, punto 1): nunca la fecha frente a
    /// una Outbound. Entre varias Inbound, determinista como <see cref="OperacionQueAutorizaAsync"/>.
    /// </summary>
    public static Task<Guid?> OperacionInboundQueAutorizaAsync(
        IOperacionesQueryContext operaciones, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        string? rolDeOrigen, DateTime ahora, CancellationToken cancellationToken) =>
        OperacionesInboundQueAutorizan(operaciones, usuarioId, tenantOrigenId, rolDeOrigen, ahora)
            .Where(o => o.PropietarioTenantId == tenantId)
            .OrderByDescending(o => o.VigenciaDesde)
            .ThenBy(o => o.Id)
            .Select(o => (Guid?)o.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// El servicio por el que <paramref name="asignacionOperacionId"/> sigue autorizando <paramref name="tenantId"/> a
    /// este usuario, cada uno por su propio predicado (<see cref="OperacionesQueAutorizan"/> para Outbound,
    /// <see cref="OperacionesInboundQueAutorizan"/> para Inbound), o <c>null</c> si ya no lo autoriza ninguno. Es el
    /// papel activo de la selección (<c>PapelActivo</c>): sale de la operación revalidada, nunca del cliente.
    /// </summary>
    public static async Task<ServicioCae?> ServicioQueAutorizaLaOperacionAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        Guid asignacionOperacionId, string? rolDeOrigen, DateTime ahora, CancellationToken cancellationToken)
    {
        if (await OperacionesQueAutorizan(operaciones, tenants, usuarioId, tenantOrigenId, rolDeOrigen, ahora)
                .AnyAsync(o => o.Id == asignacionOperacionId && o.PropietarioTenantId == tenantId, cancellationToken))
            return ServicioDelContexto;

        if (await OperacionesInboundQueAutorizan(operaciones, usuarioId, tenantOrigenId, rolDeOrigen, ahora)
                .AnyAsync(o => o.Id == asignacionOperacionId && o.PropietarioTenantId == tenantId, cancellationToken))
            return ServicioCae.Inbound;

        return null;
    }

    /// <summary>
    /// <b>El rol efectivo en un Tenant beneficiario delegado</b> por la vía de Operación
    /// (decisión Chris 2026-10-20): es el perfil del usuario en su Tenant de origen
    /// (<paramref name="rolDeOrigen"/>), con todos sus poderes —también los de Propiedad—,
    /// siempre que <paramref name="asignacionOperacionId"/> le siga autorizando ese Tenant
    /// por la vía de su servicio (<see cref="SigueAutorizadoPorOperacionAsync"/>: <see cref="OperacionesQueAutorizan"/>
    /// en Outbound, <see cref="OperacionesInboundQueAutorizan"/> en Inbound). Si no, <c>null</c> (fallo cerrado). Con una
    /// operación Inbound el rol solo trae alcance de datos dentro de una petición de Inbound (<c>AlcanceDatosService</c> con
    /// <c>AmbitoPeticionInbound</c>, B-03). Las páginas de Outbound, aunque se autoricen solo por rol, no se abren con papel
    /// Inbound: las niega <c>PaginaDeOutboundPorPapelAuthorizationHandler</c> con el criterio de
    /// <see cref="Common.CriterioDePapel"/> (cierre del hueco declarado de B-02b). Las del Núcleo y de Facturación (Auditoría,
    /// Usuarios, Configuración, Facturación…) tampoco: con papel Inbound las cierra por defecto
    /// <c>NucleoCerradoConPapelInboundAuthorizationHandler</c> (decisión O-1 (b)), salvo las abiertas de forma explícita.
    ///
    /// <para>
    /// El rol guardado en la Asignación de Cartera ya no decide: la cartera solo da acceso en Outbound
    /// (al Gestor CAE) y alcance (<c>AlcanceDatosService</c>). Deroga la regla del
    /// 2026-09-23 («la Operación nunca concede roles de Propiedad») y el techo por Encargo
    /// de administración de ADR-011 § 2.7.7; el encargo queda sin efecto práctico en el
    /// rol (deuda: sus tablas, comandos y políticas siguen, sin consumidor en el rol).
    /// </para>
    ///
    /// <para>
    /// El alcance lo decide <paramref name="rolDeOrigen"/> (el perfil de origen) y el rol
    /// devuelto es <paramref name="rolDeSesionEnOrigen"/>. Coinciden salvo en una sesión
    /// limitada a Consulta por login local: ahí el perfil anterior a la restricción decide el
    /// alcance (un Gestor CAE sigue acotado por cartera en Outbound) y el rol sigue siendo Consulta.
    /// </para>
    /// </summary>
    public static async Task<string?> RolEnTenantDelegadoAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        Guid asignacionOperacionId, string? rolDeOrigen, string? rolDeSesionEnOrigen, DateTime ahora,
        CancellationToken cancellationToken) =>
        await SigueAutorizadoPorOperacionAsync(
            operaciones, tenants, usuarioId, tenantOrigenId, tenantId, asignacionOperacionId, rolDeOrigen, ahora,
            cancellationToken)
            ? rolDeSesionEnOrigen
            : null;

    /// <summary>
    /// El rol que una persona del Operador CAE externo <b>ejerce</b> en el Tenant beneficiario de
    /// una delegación, para enseñarlo en la lista de personas de <c>/delegaciones</c> y en la
    /// columna Rol de <c>/usuarios</c> (<c>DirectorioUsuariosTenant</c>), que no pueden discrepar: el mismo
    /// criterio que <see cref="RolEnTenantDelegadoAsync"/> (decisión Chris 2026-10-20), también en el servicio:
    /// <paramref name="operacionDelTenantEntero"/> sale de <see cref="OperacionesDelTenantEntero"/>, que como el
    /// rol efectivo solo cuenta las de <see cref="ServicioDelContexto"/>:
    /// <list type="bullet">
    /// <item>Perfil de origen en <see cref="RolesConAccesoPorOperacion"/> y operación vigente del
    /// Tenant entero (<paramref name="operacionDelTenantEntero"/>,
    /// <see cref="OperacionesDelTenantEnteroDeLaOrganizacion"/>): ese perfil. Un Administrador
    /// del Operador CAE externo es Administrador en la Empresa gestionada aunque su cartera
    /// guarde «GestorCae».</item>
    /// <item>Perfil de origen <see cref="RolAcotadoPorCartera"/>: Gestor CAE (la fila listada
    /// nace de su cartera).</item>
    /// <item>Soporte TALVEG: siempre <see cref="RolesSoporte.SoloLectura"/>, diga lo que diga la fila,
    /// igual que el rol efectivo (<c>CurrentUserService.ResolverRolViaHeredadaAsync</c>).</item>
    /// <item>Si no, el rol guardado (<paramref name="rolGuardado"/>), que es el que decide por la
    /// vía heredada: con una operación acotada, caducada o ausente, o con el perfil de origen
    /// desconocido.</item>
    /// </list>
    /// La etiqueta se usa para presentar el rol. La autoridad se resuelve por la vía de acceso vigente.
    /// </summary>
    public static string RolEjercidoEnTenantBeneficiario(
        bool esSoporte, bool operacionDelTenantEntero, string rolGuardado, string? rolDeOrigen) =>
        esSoporte
            ? RolesSoporte.SoloLectura
            : rolDeOrigen is null
                ? rolGuardado
                : rolDeOrigen == RolAcotadoPorCartera
                    ? rolDeOrigen
                    : operacionDelTenantEntero && RolesConAccesoPorOperacion.Contains(rolDeOrigen)
                        ? rolDeOrigen
                        : rolGuardado;

    /// <summary>Roles que una cartera EXTERNA puede guardar (ya no deciden el rol efectivo).</summary>
    public static readonly IReadOnlyList<string> RolesDelegablesPorOperacion = ["CoordinadorCae", "GestorCae", "Consulta"];

    /// <summary>
    /// <b>Deuda (decisión Chris 2026-10-20):</b> el rol guardado en la cartera ya no es el rol
    /// efectivo (ver <see cref="RolEnTenantDelegadoAsync"/>); solo lo usa
    /// <see cref="TechoDeRolPorEncargo"/>, que se quedó sin consumidor en producción.
    ///
    /// UNA sola definición del <b>rol de cartera</b> por la vía de Operación, para la
    /// operación ya elegida (<see cref="OperacionQueAutorizaAsync"/> o la del token):
    /// el par (operación, usuario) NO es único (los índices solo garantizan una universal
    /// vigente), así que entre las carteras vigentes con rol delegable manda la de menor
    /// Id: determinista. Lo usan <see cref="TechoDeRolPorEncargo"/> (de donde
    /// <c>CurrentUserService</c> saca el rol efectivo) y <c>ObtenerClientesAutorizadosQuery</c>
    /// (Tenant por defecto, decisión 7 quater): los dos parten de la misma cartera.
    ///
    /// <para>
    /// El rol de cartera ya no es siempre el rol efectivo (decisión D-8, 2026-10-08): con
    /// Encargo de administración vigente, <see cref="TechoDeRolPorEncargo"/> puede subirlo
    /// al perfil de Propiedad que la persona tiene en su Tenant de origen. Sin cartera no
    /// hay nada que subir: lo que devuelve este método sigue siendo la condición de acceso.
    /// El Tenant por defecto se decide con el rol de cartera, no con el elevado.
    /// </para>
    /// </summary>
    public static Task<string?> RolPorOperacionAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        Guid asignacionOperacionId, DateTime ahora, CancellationToken cancellationToken) =>
        CarterasPorOperacion(operaciones, tenants, usuarioId, tenantOrigenId, ahora)
            .Where(v => v.Operacion.Id == asignacionOperacionId
                        && v.Operacion.PropietarioTenantId == tenantId
                        && v.Cartera.Rol != null && RolesDelegablesPorOperacion.Contains(v.Cartera.Rol))
            .OrderBy(v => v.Cartera.Id)
            .Select(v => v.Cartera.Rol)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// El usuario tiene, bajo esa operación, una Asignación de Cartera vigente <b>del Tenant
    /// entero</b> con uno de <paramref name="roles"/>: cartera universal bajo una operación
    /// universal, es decir, ámbito efectivo sin ninguna dimensión concreta.
    ///
    /// <para>
    /// Es la condición que <see cref="TechoDeRolPorEncargo"/> exige antes de subir el rol: un rol
    /// de Propiedad tiene alcance total sin consultar carteras, así que elevar a quien solo tiene
    /// una cartera parcial convertiría un ámbito acotado en el Tenant entero. Se pregunta por la
    /// cartera que da el ámbito, no por la que da el rol (<see cref="RolPorOperacionAsync"/>
    /// elige la de menor Id): con una cartera parcial de gestión y otra universal de Consulta no
    /// hay ninguna que dé a la vez gestión y Tenant entero, y no se eleva.
    /// </para>
    ///
    /// <para>
    /// La universalidad se decide en memoria con <see cref="AmbitoAsignacion.EsUniversal"/>, la
    /// única definición del dominio, y no repitiendo aquí sus cuatro columnas: son las carteras
    /// de UNA persona bajo UNA operación (un puñado de filas) y así una dimensión nueva del
    /// ámbito no deja esta comprobación atrás.
    /// </para>
    /// </summary>
    public static async Task<bool> TieneCarteraDelTenantEnteroAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        Guid asignacionOperacionId, IReadOnlyList<string> roles, DateTime ahora,
        CancellationToken cancellationToken)
    {
        var carteras = await CarterasPorOperacion(operaciones, tenants, usuarioId, tenantOrigenId, ahora)
            .Where(v => v.Operacion.Id == asignacionOperacionId
                        && v.Operacion.PropietarioTenantId == tenantId
                        && v.Cartera.Rol != null && roles.Contains(v.Cartera.Rol))
            .ToListAsync(cancellationToken);

        return carteras.Any(v => v.Cartera.Ambito.EsUniversal && v.Operacion.Ambito.EsUniversal);
    }

    /// <summary>
    /// Revalidación de una selección que nombra una Asignación de Operación
    /// concreta: la operación sigue autorizando <paramref name="tenantId"/> a este
    /// usuario por el mismo predicado que la concedió, incluida la coherencia
    /// entre el Tenant y la operación del token. Vale para los dos papeles
    /// (<see cref="ServicioQueAutorizaLaOperacionAsync"/>): una Outbound por la vía de Outbound y una Inbound por la
    /// suya, nunca una por el predicado de la otra.
    /// </summary>
    public static async Task<bool> SigueAutorizadoPorOperacionAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId, Guid tenantOrigenId, Guid tenantId,
        Guid asignacionOperacionId, string? rolDeOrigen, DateTime ahora, CancellationToken cancellationToken) =>
        await ServicioQueAutorizaLaOperacionAsync(
            operaciones, tenants, usuarioId, tenantOrigenId, tenantId, asignacionOperacionId, rolDeOrigen, ahora,
            cancellationToken) is not null;

    /// <summary>La vía heredada autoriza <paramref name="tenantId"/> a este usuario.</summary>
    public static Task<bool> AutorizadoPorViaHeredadaAsync(
        ITenantsQueryContext tenants, Guid usuarioId, Guid tenantId, DateTime ahora,
        CancellationToken cancellationToken) =>
        AsignacionesHeredadasVigentes(tenants, usuarioId, ahora)
            .AnyAsync(v => v.Concesion.TenantClienteId == tenantId, cancellationToken);

    /// <summary>
    /// Las tres vías juntas —origen, Operación y heredada—, las mismas y en el mismo orden que
    /// <c>ClienteActivoEndpoints.CambiarAsync</c>, para quien solo necesita el sí o el no (el
    /// endpoint del logo del Tenant, invariante I2). De <c>Tenants</c> solo mira la suspensión
    /// operativa: se puede evaluar antes de leer nada más de la fila del Tenant pedido.
    /// </summary>
    public static async Task<bool> EstaAutorizadoAsync(
        IOperacionesQueryContext operaciones, ITenantsQueryContext tenants, Guid usuarioId,
        Guid tenantOrigenId, Guid tenantId, string? rolDeOrigen, DateTime ahora, CancellationToken cancellationToken) =>
        tenantId == tenantOrigenId
        || await OperacionQueAutorizaAsync(
            operaciones, tenants, usuarioId, tenantOrigenId, tenantId, rolDeOrigen, ahora, cancellationToken) is not null
        || await AutorizadoPorViaHeredadaAsync(tenants, usuarioId, tenantId, ahora, cancellationToken);

    /// <summary>
    /// El Tenant de origen está gestionado por el usuario: tiene Asignación de
    /// Cartera vigente bajo una operación vigente del propio Tenant de origen
    /// sobre sí mismo (raíz o interna). Es lo que decide si el origen cuenta como
    /// Tenant de la cartera (contrato del selector, § 4.2.3 y decisión 5).
    /// No autoriza nada: el origen siempre está autorizado sobre sí mismo. Solo cuenta una operación
    /// de <see cref="ServicioDelContexto"/>, como en la vía de Operación.
    /// </summary>
    public static Task<bool> OrigenGestionadoAsync(
        IOperacionesQueryContext operaciones, Guid usuarioId, Guid tenantOrigenId, DateTime ahora,
        CancellationToken cancellationToken) =>
        (from cartera in operaciones.AsignacionesCartera
         join operacion in operaciones.AsignacionesOperacion
             on cartera.AsignacionOperacionId equals operacion.Id
         where cartera.UsuarioId == usuarioId
               && cartera.Estado == EstadoAsignacion.Vigente
               && cartera.VigenciaDesde <= ahora
               && (cartera.VigenciaHasta == null || ahora < cartera.VigenciaHasta)
               && operacion.PropietarioTenantId == tenantOrigenId
               && operacion.OperadorTenantId == tenantOrigenId
               && operacion.Servicio == ServicioDelContexto
               && operacion.Estado == EstadoAsignacion.Vigente
               && operacion.VigenciaDesde <= ahora
               && (operacion.VigenciaHasta == null || ahora < operacion.VigenciaHasta)
         select cartera.Id)
        .AnyAsync(cancellationToken);
}
