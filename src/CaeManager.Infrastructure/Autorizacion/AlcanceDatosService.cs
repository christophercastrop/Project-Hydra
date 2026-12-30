using CaeManager.Application.Common;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.VistaDemo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Autorizacion;

/// <summary>
/// Implementación real de IAlcanceDatosService — vive en Infrastructure
/// porque necesita leer ApplicationUser (CoordinadorUsuarioId/ClienteId),
/// que Application no puede referenciar (ver Roles.cs).
///
/// <para>
/// Resuelve el alcance del usuario que MIRA, y es el único punto que lo hace:
/// toda restricción de datos por cartera pasa por aquí. No confundir con
/// <c>DirectorioUsuariosTenant.ObtenerCarterasVigentesAsync</c>, que responde
/// la pregunta simétrica —qué alcanzan OTROS— y es puramente informativa: pinta
/// una columna en /usuarios y no restringe nada. Si algún día hay que
/// restringir datos según el alcance de un tercero, se hace desde aquí, no
/// desde allí.
/// </para> Cachea el resultado
/// de cada método en la propia instancia (scoped por request/circuito) para
/// no repetir la misma resolución de cartera varias veces en la misma
/// petición cuando varios filtros de una Query la necesitan. En Blazor Server
/// esa instancia dura lo que el circuito: por eso la memoización caduca
/// (<see cref="CaducidadAlcanceOptions"/>, cota de lectura de una revocación
/// hecha desde otro circuito) y se descarta antes y después de cada Command.
///
/// La memoización cubre los seis alcances, no solo el de Cliente. Antes solo
/// estaba el de Cliente y el resto se recalculaba cada vez, con el agravante
/// de que se llaman en cascada: Trabajador pide Centro, Vehículo pide Empresa
/// y Subcontrata, y Subcontrata vuelve a pedir Empresa. Una sola carga del
/// listado de Documentos —que pide cuatro alcances— repetía la consulta de
/// Empresas tres veces.
///
/// <para>
/// El caché está indexado por <see cref="ITenantActual.TenantId"/>, no es un
/// único valor por instancia. El fan-out multi-tenant de
/// <c>ObtenerKpisGlobalesQuery</c>/<c>ObtenerDashboardEjecutivoQuery</c>
/// reutiliza esta MISMA instancia (scoped) para varios tenants dentro de la
/// misma petición, cambiando <c>AmbitoTenantExplicito</c> en cada vuelta del
/// bucle: un único valor por instancia habría memoizado el acceso total (y la
/// cartera) del PRIMER tenant visitado y lo habría servido, sin volver a
/// resolverlo, a cada tenant siguiente — un Administrador de la consultora
/// habría calculado acceso total también para sus Clientes Delegantes
/// (hallazgo Codex 2026-09-11). Indexar por tenant hace que cada clave del
/// diccionario se resuelva una sola vez —conservando la memoización dentro de
/// un mismo tenant— sin que ninguna se sirva de otra.
/// </para>
/// </summary>
public class AlcanceDatosService(
    CaeManagerDbContext dbContext,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    IVistaDemoActual? vistaDemo = null,
    TimeProvider? reloj = null,
    Microsoft.Extensions.Options.IOptions<CaducidadAlcanceOptions>? caducidad = null,
    ICriterioDeOutbound? criterioDeOutbound = null)
    : IAlcanceDatosService, IInvalidadorAlcance
{
    // Dictionary<TKey,TValue> exige TKey : notnull, y tenantActual.TenantId es
    // Guid? (null cuando no hay tenant resuelto) — Guid.Empty es la clave
    // centinela para ese caso: ningún Tenant real usa ese Id (se generan con
    // Guid.NewGuid()), así que no puede colisionar con uno de verdad. Es una
    // clave más, no un caso especial, y TryGetValue ya distingue de forma
    // nativa "no está la clave" de "está con valor null", así que no hace
    // falta un flag "resuelto" aparte por alcance como antes de indexar por
    // tenant.
    private readonly Dictionary<Guid, bool> _accesoTotal = new();
    private readonly Dictionary<Guid, ServicioCae?> _servicioDeAlcance = new();
    private readonly Dictionary<Guid, AlcanceCartera> _alcanceCartera = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _clienteIds = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _centroIds = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _empresaIds = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _subcontrataIds = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _trabajadorIds = new();
    private readonly Dictionary<Guid, IReadOnlyList<Guid>?> _vehiculoIds = new();

    // Marca de tiempo MONOTÓNICA (TimeProvider.GetTimestamp) del inicio de la generación memoizada
    // de cada Tenant: un ajuste del reloj de pared no puede alargar la cota. Ver ClaveTenantVigente.
    private readonly Dictionary<Guid, long> _inicioGeneracion = new();

    // Cambia cada vez que se descarta una generación (caducidad o Invalidar). Un alcance cuya
    // resolución empezó en una generación anterior se devuelve, pero no se memoiza: ver Memoizar.
    private long _generacion;

    private readonly TimeProvider _reloj = reloj ?? TimeProvider.System;
    // El techo se aplica aquí, no solo al leer la configuración: una sustitución de las opciones
    // (otro registro, un test) tampoco puede alargar la cota más allá de 60 s.
    private readonly TimeSpan _caducidad = CaducidadAlcanceOptions.Acotar(
        caducidad?.Value.Caducidad ?? CaducidadAlcanceOptions.CaducidadPorDefecto);

    /// <summary>
    /// La clave de las memorias: el Tenant y si se calcula dentro de un ámbito explícito (el fan-out de lecturas sobre la
    /// lista del selector, siempre con papel Outbound). Con la misma clave para los dos, el fan-out que recorre el Tenant
    /// TCE seleccionado con papel Inbound dejaba memoizado su acceso total de Outbound, y la lectura siguiente con papel
    /// Inbound lo reutilizaba durante la caducidad (Codex, ronda 2 de la PR #2293); y al revés. Un ámbito explícito usa
    /// una clave derivada que nunca coincide con la del contexto seleccionado. Lo mismo dentro y fuera de una petición de
    /// Inbound (<see cref="AmbitoPeticionInbound"/>, B-03): con papel Inbound, el alcance de dentro no vale fuera. Y lo
    /// mismo dentro y fuera de una petición de Outbound (<see cref="AmbitoPeticionOutbound"/>, «Inbound sin Outbound»): a
    /// un Tenant solo Inbound con el papel de Tenant de origen, el alcance de una petición del Núcleo no vale para una de
    /// Outbound, que no tiene ninguno. Y lo mismo dentro y fuera de la marca «sin vía heredada»
    /// (<see cref="AmbitoSinViaHeredada"/>, D-6 b): un alcance calculado con el rol heredado en el fan-out de Mi trabajo no
    /// vale dentro del ámbito de la vista unificada, que nunca lo usa. 0x0F no está en el espacio que generan A5, 5A y 3C,
    /// así que las dieciséis combinaciones dan máscaras distintas (las ocho de antes y sus ocho XOR 0F).
    /// </summary>
    private static Guid ClaveTenant(Guid? tenantId)
    {
        var tenant = tenantId ?? Guid.Empty;
        var explicito = AmbitoTenantExplicito.TenantIdActual is not null;
        var inbound = AmbitoPeticionInbound.Activo;
        var outbound = AmbitoPeticionOutbound.Activo;
        var sinHeredada = AmbitoSinViaHeredada.Activo;
        if (!explicito && !inbound && !outbound && !sinHeredada) return tenant;

        var mascara = (byte)((explicito ? 0xA5 : 0) ^ (inbound ? 0x5A : 0) ^ (outbound ? 0x3C : 0) ^ (sinHeredada ? 0x0F : 0));
        var bytes = tenant.ToByteArray();
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= mascara;
        return new Guid(bytes);
    }

    /// <summary>
    /// El servicio con el que esta petición tiene alcance de datos, leído una sola vez por clave y generación (revisor-puente
    /// Opus, ronda 1 de B-03), o <c>null</c> si no tiene ninguno:
    /// <list type="bullet">
    /// <item>una selección cuya operación ya no autoriza: ninguno, para que una caducidad entre resolver el rol y el papel
    /// no conceda el alcance del rol (Codex, ronda 2 de la PR #2293);</item>
    /// <item>papel Inbound: Inbound solo dentro de una petición de Inbound (<see cref="AmbitoPeticionInbound"/>); fuera,
    /// ninguno, para que el papel Inbound no abra los lectores de Outbound del Tenant TCE (B-03);</item>
    /// <item>papel de Tenant de origen en un Tenant solo Inbound, dentro de una petición del módulo Outbound
    /// (<see cref="AmbitoPeticionOutbound"/>): ninguno (decisión del 2026-11-18, «Inbound sin Outbound»,
    /// <see cref="ICriterioDeOutbound"/>). Fuera de esas peticiones (Núcleo, Inbound) el alcance es el de siempre, para que
    /// ese Tenant siga administrando sus usuarios y operando Inbound;</item>
    /// <item>cualquier otro papel: Outbound, como antes.</item>
    /// </list>
    /// Fuera del caso Inbound dentro de una petición de Inbound, el alcance de Outbound lo decide el mismo criterio que las
    /// páginas de Outbound y la guarda de comandos (<see cref="CriterioDePapel"/> e <see cref="ICriterioDeOutbound"/>), sin
    /// repetirlo aquí. Una composición sin <see cref="ICriterioDeOutbound"/> (construcciones a mano de los tests) no aplica
    /// el cierre por Producto Contratado; la aplicación lo registra siempre (<c>AddApplication</c>).
    /// </summary>
    private async Task<ServicioCae?> ServicioDeAlcanceAsync()
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_servicioDeAlcance.TryGetValue(tenant, out var cacheado)) return cacheado;

        var papel = await currentUserService.ObtenerPapelActivoAsync();
        ServicioCae? servicio = papel == PapelActivo.Inbound && AmbitoPeticionInbound.Activo
            ? ServicioCae.Inbound
            : CriterioDePapel.AdmiteLoQueNoEsInbound(papel) ? ServicioCae.Outbound : null;

        if (servicio == ServicioCae.Outbound && AmbitoPeticionOutbound.Activo && criterioDeOutbound is not null
            && await criterioDeOutbound.CierraPorSoloInboundAsync(papel))
            servicio = null;

        Memoizar(_servicioDeAlcance, tenant, generacion, servicio);
        return servicio;
    }

    private async Task<bool> PapelSinAlcanceDeDatosAsync() => await ServicioDeAlcanceAsync() is null;

    /// <summary>
    /// Clave del Tenant actual, tras descartar su memoización si ya caducó. Es la cota de cuánto
    /// tarda un circuito vivo en dejar de LEER con un alcance revocado desde FUERA de él —un
    /// Coordinador CAE que cierra la Asignación de Cartera de un Gestor CAE, o una Asignación que
    /// llega a su <c>VigenciaHasta</c> sin que nadie escriba nada—: ninguna de las dos pasa por un
    /// Command de ese circuito. Sin caducidad, en Blazor Server la visión se conservaba mientras
    /// viviera el circuito (medido sobre PostgreSQL real, 2026-09-20 y 2026-09-23).
    ///
    /// <para>
    /// La caducidad es por generación y por Tenant, no por diccionario: al caducar se descartan a
    /// la vez todos los alcances del Tenant, así que cada valor memoizado se calculó después de
    /// que empezara su generación, y una revocación deja de servirse, como mucho,
    /// <see cref="CaducidadAlcanceOptions.Caducidad"/> después de producirse (60 s por defecto,
    /// decisión del propietario 2026-09-23). Las escrituras no esperan a esa cota:
    /// <see cref="InvalidacionAlcanceBehavior{TRequest,TResponse}"/> invalida ANTES de cada Command.
    /// </para>
    /// </summary>
    private Guid ClaveTenantVigente()
    {
        var tenant = ClaveTenant(tenantActual.TenantId);
        if (_inicioGeneracion.TryGetValue(tenant, out var inicio) && _reloj.GetElapsedTime(inicio) < _caducidad)
            return tenant;

        if (_inicioGeneracion.ContainsKey(tenant)) _generacion++;
        _accesoTotal.Remove(tenant);
        _servicioDeAlcance.Remove(tenant);
        _alcanceCartera.Remove(tenant);
        _clienteIds.Remove(tenant);
        _centroIds.Remove(tenant);
        _empresaIds.Remove(tenant);
        _subcontrataIds.Remove(tenant);
        _trabajadorIds.Remove(tenant);
        _vehiculoIds.Remove(tenant);
        _inicioGeneracion[tenant] = _reloj.GetTimestamp();
        return tenant;
    }

    /// <summary>
    /// Memoiza solo si ninguna generación se descartó mientras se resolvía. Los alcances se piden
    /// en cascada (Trabajador pide Centro, Vehículo pide Empresa y Subcontrata): si la caducidad
    /// salta a mitad, el resultado puede mezclar listas de dos generaciones. Se devuelve igual
    /// —ninguna parte es más vieja que la cota—, pero no se guarda en la generación nueva, que
    /// solo contiene lo resuelto entero dentro de ella.
    /// </summary>
    private void Memoizar<T>(Dictionary<Guid, T> memo, Guid tenant, long generacionAlEmpezar, T valor)
    {
        if (generacionAlEmpezar == _generacion) memo[tenant] = valor;
    }

    /// <summary>
    /// Descarta todos los diccionarios (todos los Tenants de esta instancia: el fan-out reutiliza la
    /// misma). Lo invoca <see cref="InvalidacionAlcanceBehavior{TRequest,TResponse}"/> antes y
    /// después de cada Command. La memoización sigue siendo por instancia y por Tenant; esto evita
    /// que un Command se autorice, o que la lectura siguiente se sirva, con una visión anterior. Lo
    /// que se revoca desde otro circuito lo acota la caducidad (<see cref="ClaveTenantVigente"/>).
    /// </summary>
    public void Invalidar()
    {
        _generacion++;
        _inicioGeneracion.Clear();
        _accesoTotal.Clear();
        _servicioDeAlcance.Clear();
        _alcanceCartera.Clear();
        _clienteIds.Clear();
        _centroIds.Clear();
        _empresaIds.Clear();
        _subcontrataIds.Clear();
        _trabajadorIds.Clear();
        _vehiculoIds.Clear();
    }

    /// <summary>
    /// La lente de demo Gestor que aplica AHORA, o null. Es solo una coordenada de contexto que
    /// ESTRECHA: todo lo que la usa intersecta con el resultado real, nunca lo sustituye, así
    /// que ni una lente equivocada puede ampliar un alcance. Sin <c>IVistaDemoActual</c>
    /// registrado (producción normal) no hay lente.
    /// </summary>
    private async Task<Guid?> ObtenerGestorDeLenteAsync(CancellationToken cancellationToken) =>
        vistaDemo is not null
        && await vistaDemo.ObtenerEfectivaAsync(cancellationToken) is { Vista: VistaDemo.GestorCae, GestorUsuarioId: { } gestorId }
            ? gestorId
            : null;

    /// <summary>
    /// Acceso total EFECTIVO: el real, salvo que la lente de demo Gestor lo retire. La lente solo
    /// puede pasar de true a false, nunca al revés.
    /// </summary>
    public async Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) =>
        await TieneAccesoTotalRealAsync(cancellationToken)
        && await ObtenerGestorDeLenteAsync(cancellationToken) is null;

    /// <summary>
    /// El alcance de Clientes efectivo (ya estrechado por la lente de demo) es sin restricción o el Tenant
    /// entero por cartera universal. Mismo memo por Tenant que el resto de alcances.
    /// </summary>
    public async Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) =>
        await ObtenerAlcanceDeCarteraAsync(cancellationToken) is { SinRestriccion: true } or { TenantEntero: true };

    /// <summary>
    /// Lista blanca de la rama de triaje de <see cref="TriajeVisibleAsync"/> fuera del acceso total: los roles de gestión
    /// de Comunicaciones. Cerrada: un rol nuevo queda fuera hasta que alguien lo decida. Es el mismo conjunto que
    /// <c>RolesComunicaciones.Gestion</c> (Web), <c>AccesoATriage.Roles</c> y la puerta de lectura de
    /// <c>AccesoAlertaCritica</c> (Application); <c>RolesDeTriajeParidadTests</c> fija que no se separen.
    /// </summary>
    public static readonly IReadOnlySet<string> RolesQueVenTriaje = new HashSet<string>(StringComparer.Ordinal)
    {
        Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta
    };

    /// <summary>
    /// La cola de triaje de Comunicaciones (D-6 b, R-3a; contrato en <see cref="IAlcanceDatosService.TriajeVisibleAsync"/>).
    /// <list type="number">
    /// <item>Con acceso total en el Tenant, sí. Es el acceso total EFECTIVO: el real
    /// (<see cref="TieneAccesoTotalRealAsync"/>, que ata la Sesión Privilegiada a su Tenant objetivo) salvo que la lente de
    /// demo Gestor lo retire; con la lente, decide la regla de abajo con la cartera de ese Gestor, igual que para un
    /// Gestor CAE real. La lente solo estrecha.</item>
    /// <item>Con una Sesión Privilegiada sin acceso total aquí (otro Tenant u otra capacidad), no, tenga el rol que tenga.</item>
    /// <item>Fuera de eso, solo un rol efectivo de <see cref="RolesQueVenTriaje"/> con un ámbito efectivo del Tenant entero
    /// (<see cref="AlcanzaElTenantEnteroAsync"/>): un ámbito acotado (cartera ∩ operación, ADR-011) o ninguno no ve un
    /// hilo que no tiene cartera que lo acote. Rol nulo o desconocido, no.</item>
    /// </list>
    /// Se pregunta antes el rol que la cartera, así que un rol que no puede ver triaje no lee la base.
    /// </summary>
    public async Task<bool> TriajeVisibleAsync(CancellationToken cancellationToken = default)
    {
        if (await TieneAccesoTotalAsync(cancellationToken)) return true;
        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null) return false;

        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        if (rol is null || !RolesQueVenTriaje.Contains(rol)) return false;

        return await AlcanzaElTenantEnteroAsync(cancellationToken);
    }

    /// <summary>
    /// El buzón personal propio (D-6 b, R-3a; contrato en <see cref="IAlcanceDatosService.BuzonesPersonalesPropiosAsync"/>):
    /// la segunda condición de la rama sin ancla de <see cref="VisibilidadConversacion"/>. Falla cerrado antes de leer la
    /// base, por este orden:
    /// <list type="number">
    /// <item>Con cualquier Sesión Privilegiada, Impersonación incluida: el usuario de la sesión es el Actor real (el claim
    /// de identidad no cambia al simular), un Actor de Plataforma TALVEG que no es Gestor CAE del Tenant; y el buzón
    /// personal del Usuario simulado no se abre por esta vía.</item>
    /// <item>Con la lente de demo Gestor (la única que cambia la autorización, como en <see cref="TieneAccesoTotalAsync"/>):
    /// la lente solo estrecha, y abrir el buzón del Gestor CAE de la lente sería ampliar. Las vistas de Dirección y de
    /// Coordinación usan la autorización real, y con ella el buzón propio de la cuenta.</item>
    /// <item>Sin un rol efectivo de <see cref="RolesQueVenTriaje"/> en este Tenant (por ejemplo, el rol Cliente).</item>
    /// <item>Con un papel sin alcance de datos (<see cref="PapelSinAlcanceDeDatosAsync"/>): una selección cuya Asignación de
    /// Operación dejó de autorizar con el circuito abierto, o el papel Inbound fuera de una petición de Inbound. Es el mismo
    /// corte que cierra la cartera y el acceso total, para que el papel Inbound no abra por esta vía lo que no abre por
    /// las demás.</item>
    /// <item>Con un ámbito efectivo que no concede nada (<see cref="AlcanceCartera.NoConcedeNada"/>): ADR-011, cartera ∩
    /// operación. Sin una Asignación de Cartera vigente bajo una Asignación de Operación vigente que la ampare, o con
    /// ámbito ninguno, el mismo criterio que deja vacías las listas de Clientes, Centros y Empresas cierra también el buzón
    /// personal: si Marta, Gestora CAE del Operador CAE externo, pierde su Asignación de Cartera en el Tenant beneficiario,
    /// deja de ver allí los hilos sin ancla de su buzón aunque la conexión siga Habilitada. Lee la cartera ya memoizada
    /// por <see cref="TriajeVisibleAsync"/>, que la lista y el detalle piden antes.</item>
    /// <item>Sin usuario o sin Tenant actual.</item>
    /// </list>
    /// La consulta va por el contexto con filtro de Tenant y de borrado lógico (y RLS), y además compara el Tenant de la
    /// fila con el actual: una conexión de otro Tenant, eliminada, deshabilitada o con error, o un buzón compartido, no
    /// entra. Sin memoización: la lista y el bloqueo por buzón la piden una vez, y el detalle solo con un hilo sin ancla.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> BuzonesPersonalesPropiosAsync(CancellationToken cancellationToken = default)
    {
        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null) return [];
        if (await ObtenerGestorDeLenteAsync(cancellationToken) is not null) return [];

        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        if (rol is null || !RolesQueVenTriaje.Contains(rol)) return [];
        if (await PapelSinAlcanceDeDatosAsync()) return [];
        if ((await ObtenerAlcanceDeCarteraAsync(cancellationToken)).NoConcedeNada) return [];

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId) return [];
        if (tenantActual.TenantId is not { } tenant) return [];

        return await dbContext.ConexionesIntegracion
            .Where(c => c.TenantId == tenant
                        && c.GestorPropietarioId == usuarioId
                        && !c.EsBuzonCompartido
                        && c.Estado == CaeManager.Domain.Integraciones.EstadoConexionIntegracion.Habilitada)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// El rol con el que se calcula el alcance de datos: el rol efectivo, salvo cuando la sesión
    /// está limitada a Consulta por login local. Entonces el alcance sigue siendo el del rol real
    /// (decisión Chris 2026-10-20: la restricción nunca amplía el alcance) y Consulta solo quita
    /// escritura:
    /// <list type="bullet">
    /// <item>en un Tenant beneficiario delegado al que se entra por Asignación de Operación con
    /// perfil de origen Gestor CAE, en Outbound el de su Asignación de Cartera y con papel Inbound el
    /// Tenant entero de la operación (Q25, opción B);</item>
    /// <item>un Gestor CAE o Coordinador CAE conserva el alcance de su rol real en vez del acceso
    /// total de Consulta (defecto corregido el 2026-10-22): en su Tenant de origen, su cartera o la
    /// de su equipo; por la vía de Operación, el Coordinador CAE alcanza el Tenant entero por
    /// cartera universal (los mismos datos que Consulta, sin acceso total).</item>
    /// </list>
    /// Por la vía heredada (acceso de soporte), decide el rol de su asignación vigente antes
    /// del techo, nunca el perfil del Tenant de origen: Gestor CAE conserva su cartera,
    /// Coordinador CAE la de su equipo y Consulta el acceso total. Sin asignación, falla cerrado.
    /// Dentro de la marca <see cref="AmbitoSinViaHeredada"/> (vista unificada de Comunicaciones, D-6 b) no hay vía
    /// heredada: <c>ObtenerRolDeAsignacionHeredadaAsync</c> devuelve <c>null</c> y el alcance queda cerrado.
    /// </summary>
    private async Task<string?> RolQueDecideAlcanceAsync()
    {
        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        if (rol == Roles.GestorCae) return rol;

        var porOperacion = currentUserService is IEncargoDeAdministracionActual senal
                           && await senal.OperaPorAsignacionDeOperacionAsync();
        if (porOperacion && await currentUserService.ObtenerPerfilQueDecideAlcanceAsync() == Roles.GestorCae)
            return Roles.GestorCae;

        if (rol == Roles.Consulta
            && await currentUserService.ObtenerPerfilAntesDeRestringirAsync() is { } antes)
        {
            if (!porOperacion && !await OperaEnSuTenantDeOrigenAsync())
                return await currentUserService.ObtenerRolDeAsignacionHeredadaAsync();

            if (antes is Roles.GestorCae or Roles.CoordinadorCae)
                return antes;
        }

        return rol;
    }

    private async Task<bool> OperaEnSuTenantDeOrigenAsync() =>
        tenantActual.TenantId is { } actual && await currentUserService.ObtenerTenantOrigenIdAsync() == actual;

    private async Task<bool> TieneAccesoTotalRealAsync(CancellationToken cancellationToken)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_accesoTotal.TryGetValue(tenant, out var cacheado)) return cacheado;

        bool accesoTotal;

        // Plano 3 antes que el rol, porque una sesión privilegiada NO tiene rol
        // de negocio: <c>ObtenerRolEfectivoAsync</c> devuelve null a propósito
        // (ADR-011 § 4bis.3 — el técnico de soporte no es miembro del workspace
        // que visita). Sin esta rama, SoporteLectura abriría el contexto del
        // tenant y no vería ni una fila, que es la inspección de soporte
        // convertida en pantalla vacía.
        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is { } sesion)
        {
            // "Total" es total DENTRO del tenant objetivo, nunca más allá: el
            // filtro global de tenant sigue puesto y es el que acota (§ 4bis.3
            // — el privilegio cambia por qué se autoriza abrir el contexto,
            // nunca si los filtros aplican).
            //
            // Y solo estas tres capacidades. AdminPlataforma queda fuera a
            // propósito: administrar tenants, facturación y configuración
            // global no incluye leer el contenido documental de nadie, y
            // meterlo aquí reintroduciría el rol monolítico que la matriz por
            // capacidades elimina (§ 4bis.2). Impersonacion también queda
            // fuera: su alcance es el del usuario simulado, no un alcance
            // total, y resolverlo es trabajo de su propia fase.
            //
            // Aprovisionamiento (PD-A3) entra junto a SoporteLectura y
            // BreakGlass: sin acceso total al catálogo del tenant objetivo, el
            // alta de contenido CAE no vería las Empresas/Centros/Trabajadores
            // ya creados en la misma operación para deduplicar contra ellos.
            //
            // Las dos acaban igual: sin acceso total, y con el alcance por
            // cartera saliendo de la rama de rol, que sin rol devuelve lista
            // vacía. Fallo cerrado.
            //
            // Y solo DENTRO del tenant que la sesión abrió: sesion.Capacidad es
            // un dato de la concesión, fijo mientras dure la sesión, y no varía
            // con el tenant que esté de visita. Sin comparar TenantObjetivoId
            // aquí, un fan-out multi-tenant que reutilizara esta misma
            // instancia (scoped) para varios tenants —cambiando solo
            // AmbitoTenantExplicito en cada vuelta, igual que el defecto de
            // #571 con el rol— heredaría "acceso total" en cada tenant
            // visitado a partir de una sesión abierta para uno solo.
            accesoTotal = sesion.TenantObjetivoId == tenantActual.TenantId
                          && (sesion.Capacidad is CapacidadPrivilegio.SoporteLectura
                              or CapacidadPrivilegio.BreakGlass
                              or CapacidadPrivilegio.Aprovisionamiento);
        }
        else
        {
            // Con papel Inbound y dentro de una petición de Inbound, los perfiles de organización del Operador CAE externo
            // alcanzan el Tenant TCE entero, como en Outbound (decisión de Chris del 2026-11-16 para B-03): la vía de
            // Operación Inbound solo les da papel con una operación del Tenant entero. Fuera de una petición de Inbound, o con
            // una operación que ya no autoriza, nadie (fallo cerrado): el papel Inbound no abre los lectores de Outbound.
            // Solo cierra lo que pasa por este servicio. Las páginas de Outbound (las del módulo Outbound del registro de
            // ADR-013) las cierra por papel, con el mismo CriterioDePapel, PaginaDeOutboundPorPapelAuthorizationHandler,
            // aunque se autoricen solo por rol. Las del Núcleo y de Facturación que se autorizan solo por rol (Auditoría,
            // Usuarios, Configuración, Facturación) siguen abiertas al rol de origen con papel Inbound: decidir qué ve ahí
            // el papel Inbound queda pendiente.
            accesoTotal = Roles.AlcanzaTodaLaOrganizacion(await RolQueDecideAlcanceAsync())
                          && !await PapelSinAlcanceDeDatosAsync();
        }

        Memoizar(_accesoTotal, tenant, generacion, accesoTotal);
        return accesoTotal;
    }

    public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        ObtenerClientesEmpresarialesAsync(null, cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
        EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
        ObtenerClientesEmpresarialesAsync(equipo, cancellationToken);

    private async Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesAsync(EquipoBloqueado? equipo, CancellationToken cancellationToken)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (equipo is null && _clienteIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        var alcance = await ObtenerAlcanceDeCarteraAsync(cancellationToken, equipo);
        var resultado = alcance switch
        {
            { SinRestriccion: true } => null,
            { TenantEntero: true } => await TitularesDelTenantEnteroAsync(cancellationToken),
            _ => alcance.ClienteIds
        };

        if (equipo is null) Memoizar(_clienteIds, tenant, generacion, resultado);
        return resultado;
    }

    private async Task<List<Guid>> TitularesDelTenantEnteroAsync(CancellationToken cancellationToken)
    {
        var titulares = dbContext.Empresas.Where(e => e.EsCritico != null).Select(e => e.Id);
        if (await ServicioDeAlcanceAsync() == ServicioCae.Inbound)
        {
            // La Empresa propia titular no necesita la marca de Cliente empresarial de Outbound.
            var conContrato = dbContext.TitularesConContratoDeAcceso;
            var propias = dbContext.Empresas.Where(e => e.EsPropia
                && (dbContext.Centros.Any(c => c.ClienteId == e.Id) || conContrato.Contains(e.Id)));
            titulares = titulares.Union(propias.Select(e => e.Id));
        }

        return await titulares.ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Decisión del propietario 2026-09-23: una Asignación de Cartera de ámbito universal vigente
    /// da al Gestor CAE —y al Coordinador CAE de ese Gestor— TODAS las ramas operativas del Tenant
    /// actual, estén o no unidas a un Cliente empresarial por un Centro, una Relación Empresarial o
    /// una Asignación: un Centro cuyo cliente no es Cliente empresarial, una Subcontrata sin
    /// Relación, un Trabajador de Subcontrata sin Asignación, un Vehículo de Subcontrata...
    ///
    /// <para>
    /// Es autoridad de Operación, nunca de Propiedad: <see cref="TieneAccesoTotalAsync"/> sigue en
    /// false —usuarios, configuración, delegaciones y la autorización de Operadores CAE externos no
    /// dependen de estas listas y quedan fuera— y las listas son EXPLÍCITAS, no null, porque varios
    /// consumidores leen null sin acceso total como denegación (p. ej. EnviarReclamacionCommand).
    /// La lista de Clientes empresariales incluye los del Tenant (<c>EsCritico != null</c>) y,
    /// solo con papel Inbound en una petición Inbound, a la Empresa propia titular de Centros.
    /// Empresas: toda Empresa. Subcontratas: toda Empresa con
    /// <c>NivelServicio</c>, tenga o no Relación —no un superconjunto, porque los Commands de
    /// Subcontrata no comprueban el tipo y confían en esta lista—. Centros, Trabajadores y
    /// Vehículos: la tabla entera. Todo ello aunque el Tenant no tenga ningún Cliente empresarial:
    /// cada rama mira el Tenant entero antes de cortar por lista de Clientes vacía. El dbContext ya
    /// está acotado al Tenant actual (RLS + filtro global), así que no cruza Tenants.
    /// </para>
    /// </summary>
    private async Task<bool> AlcanzaTenantEnteroPorCarteraAsync(CancellationToken cancellationToken) =>
        (await ObtenerAlcanceDeCarteraAsync(cancellationToken)).TenantEntero;

    private async Task<IReadOnlyList<Guid>> TodasLasEmpresasDelTenantAsync(CancellationToken cancellationToken) =>
        await dbContext.Empresas.Select(e => e.Id).ToListAsync(cancellationToken);

    /// <summary>
    /// Alcance de Clientes efectivo: el real, estrechado por la lente de demo Gestor si la hay.
    /// Memoizado por Tenant junto a los demás alcances.
    /// </summary>
    private async Task<AlcanceCartera> ObtenerAlcanceDeCarteraAsync(CancellationToken cancellationToken, EquipoBloqueado? equipo = null)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (equipo is null && _alcanceCartera.TryGetValue(tenant, out var cacheado)) return cacheado;

        var real = await ObtenerAlcanceRealAsync(equipo, cancellationToken);

        // Lente de demo Gestor: la Asignación de Cartera de ESE Gestor CAE, calculada con el mismo
        // camino que su propia sesión (ObtenerCarteraAsync), e INTERSECADA con lo que la cuenta ya
        // alcanzaba. Sin restricción ∩ cartera = cartera; nunca sale nada que el resultado real no
        // contuviera. Con papel Inbound (Q25, opción B) ese Gestor CAE alcanzaría el Tenant TCE entero por la Asignación de
        // Operación Inbound de su Operador CAE, sin cartera (ObtenerAlcanceRealAsync): la lente da el Tenant entero, que solo
        // retira el acceso total, y no lee ninguna Asignación de Cartera Inbound; nunca su cartera de Outbound sobre el
        // mismo Tenant (Codex, ronda 1 de B-03). En cualquier otro papel, su cartera de Outbound, como antes.
        var resultado = real;
        if (await ObtenerGestorDeLenteAsync(cancellationToken) is { } gestorLente)
            resultado = real.Intersecar(await ServicioDeAlcanceAsync() == ServicioCae.Inbound
                ? AlcanceCartera.Universal
                : await ObtenerCarteraAsync([gestorLente], cancellationToken));

        if (equipo is null) Memoizar(_alcanceCartera, tenant, generacion, resultado);
        return resultado;
    }

    private async Task<AlcanceCartera> ObtenerAlcanceRealAsync(EquipoBloqueado? equipo, CancellationToken cancellationToken)
    {
        if (await TieneAccesoTotalRealAsync(cancellationToken)) return AlcanceCartera.Total;

        var rol = await RolQueDecideAlcanceAsync();
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();

        // Sin alcance (operación que ya no autoriza, o papel Inbound fuera de una petición de Inbound), ninguno.
        if (await PapelSinAlcanceDeDatosAsync())
            return AlcanceCartera.Ninguno;

        // Con papel Inbound dentro de una petición de Inbound (Q25, opción B; DECISION_LOG Q25, «Solo Inbound» de Chris del
        // 2026-11-30): el Gestor CAE y el Coordinador CAE alcanzan el Tenant TCE entero por la Asignación de Operación Inbound
        // de su Operador CAE, sin Asignación de Cartera. El papel Inbound solo existe con una operación Inbound del Tenant
        // entero que sigue autorizando (TenantsBeneficiariosAutorizados.OperacionesInboundQueAutorizan), así que el Tenant
        // entero no excede el de la operación. La señal la da la misma clase que resolvió el rol efectivo; sin ella, o con
        // cualquier otro rol sin acceso total, ninguno (fallo cerrado). Aquí no se lee ninguna Asignación de Cartera: en
        // Inbound la cartera es la cola por defecto, no un límite (lo fija CarteraInboundNoAutorizaTests). En Outbound nada
        // cambia: el Gestor CAE sigue acotado por su cartera.
        if (await ServicioDeAlcanceAsync() == ServicioCae.Inbound)
            return rol is Roles.GestorCae or Roles.CoordinadorCae
                   && currentUserService is IEncargoDeAdministracionActual senalInbound
                   && await senalInbound.OperaPorAsignacionDeOperacionAsync()
                ? AlcanceCartera.Universal
                : AlcanceCartera.Ninguno;

        // Decisión Chris 2026-10-20: en un Tenant beneficiario delegado al que entra por la
        // Asignación de Operación de su organización (que cubre el Tenant entero), el Coordinador
        // CAE alcanza ese Tenant entero sin Asignación de Cartera. Solo el Gestor CAE sigue acotado
        // por cartera. La señal la da la misma clase que resolvió el rol efectivo; un doble que no
        // la dé cae en la rama de equipo de abajo (fallo cerrado). En su Tenant de origen, y por la
        // vía heredada de soporte, el Coordinador CAE conserva el alcance de las carteras de su equipo.
        if (rol == Roles.CoordinadorCae
            && currentUserService is IEncargoDeAdministracionActual senal
            && await senal.OperaPorAsignacionDeOperacionAsync())
            return AlcanceCartera.Universal;

        return (rol, usuarioId) switch
        {
            (Roles.Cliente, { } id) => AlcanceCartera.DeLista(await ObtenerClienteIdsParaRolClienteAsync(id, cancellationToken)),
            (Roles.GestorCae, { } id) => await ObtenerCarteraAsync([id], cancellationToken),
            (Roles.CoordinadorCae, { } id) => await ObtenerCarteraParaCoordinadorAsync(id, equipo, cancellationToken),
            _ => AlcanceCartera.Ninguno
        };
    }

    /// <summary>
    /// Alcance de Clientes resuelto: sin restricción (acceso total real), el Tenant entero por
    /// cartera universal, o una lista explícita de Clientes empresariales (vacía = nada).
    /// </summary>
    private sealed record AlcanceCartera(bool SinRestriccion, bool TenantEntero, IReadOnlyList<Guid> ClienteIds)
    {
        public static readonly AlcanceCartera Total = new(true, false, []);
        public static readonly AlcanceCartera Universal = new(false, true, []);
        public static readonly AlcanceCartera Ninguno = new(false, false, []);
        public static AlcanceCartera DeLista(IReadOnlyList<Guid> clienteIds) => new(false, false, clienteIds);

        /// <summary>
        /// Ni sin restricción, ni el Tenant entero, ni ningún Cliente empresarial: <see cref="Ninguno"/> o una lista vacía
        /// (sin Asignación de Cartera efectiva). Es el estado en que las listas de alcance salen vacías.
        /// </summary>
        public bool NoConcedeNada => !SinRestriccion && !TenantEntero && ClienteIds.Count == 0;

        /// <summary>Intersección: solo puede estrechar. Sin restricción ⊇ Tenant entero ⊇ lista.</summary>
        public AlcanceCartera Intersecar(AlcanceCartera otro) =>
            SinRestriccion ? otro
            : otro.SinRestriccion ? this
            : TenantEntero ? otro
            : otro.TenantEntero ? this
            : DeLista(ClienteIds.Intersect(otro.ClienteIds).ToList());
    }

    /// <summary>
    /// ApplicationUser.ClienteId es, desde F4.2a, un Empresa.Id (ver su
    /// doc-comment) — comparable directamente contra RelacionEmpresarial.ClienteId
    /// en ObtenerEmpresaIdsVisiblesAsync/ObtenerSubcontrataIdsVisiblesAsync.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> ObtenerClienteIdsParaRolClienteAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        var clienteId = await dbContext.Users
            .Where(u => u.Id == usuarioId)
            .Select(u => u.ClienteId)
            .FirstOrDefaultAsync(cancellationToken);

        return clienteId is { } id ? [id] : [];
    }

    private async Task<AlcanceCartera> ObtenerCarteraParaCoordinadorAsync(
        Guid coordinadorUsuarioId, EquipoBloqueado? equipo, CancellationToken cancellationToken)
    {
        // Sin filtro de cuenta activa, a propósito. Desde la decisión de Chris del 2026-11-14, desactivar a
        // un Gestor CAE retira sus Asignaciones de Cartera externas de Tenants beneficiarios enteros
        // (CambiarActivacionUsuarioCommand); lo que un Gestor CAE desactivado aún conserva —su cartera
        // interna de la operación raíz (decisión del 2026-11-16) y las de cuentas desactivadas antes de
        // esa regla— lo sigue heredando su Coordinador CAE (con una universal, el Tenant entero) para que
        // el servicio continúe.
        var gestorIds = await dbContext.Users
            .Where(u => u.CoordinadorUsuarioId == coordinadorUsuarioId)
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);

        // Más su cartera propia (ADR-011 § 2.7, enmienda 2026-10-08, punto 2): un Coordinador CAE
        // puede gestionar directamente un Tenant con una Asignación de Cartera suya —por decisión
        // o por relevo automático del principal—, sin que nadie de su equipo la tenga. Sigue
        // haciendo falta una cartera vigente: sin la suya ni la de su equipo, alcance cero.
        // Dentro de una escritura que retiene el acceso de este Coordinador CAE, solo el equipo que quedó retenido
        // (AmbitoEquipoBloqueado). El equipo pasado de forma explícita acota siempre.
        var retenido = equipo ?? (AmbitoEquipoBloqueado.Actual is { } marco && marco.LoTomo(coordinadorUsuarioId) ? marco : null);
        var miembros = retenido?.Acotar(gestorIds) ?? gestorIds;
        return await ObtenerCarteraAsync([coordinadorUsuarioId, .. miembros], cancellationToken);
    }

    /// <summary>
    /// La cartera de uno o varios usuarios, leída de las asignaciones
    /// operativas (F1 del plan de migración). <c>Empresa.EjecutivoUsuarioId</c>
    /// es solo la referencia del Gestor CAE de un Cliente empresarial (enrutado,
    /// avisos, columna de la lista): <b>no concede alcance</b> y no se lee aquí
    /// (D-7, 2026-10-02: la cartera es siempre el Tenant entero).
    ///
    /// Tres condiciones que no estaban en el modelo anterior y que ahora hay que
    /// imponer explícitamente:
    /// <list type="bullet">
    /// <item>la cartera debe pertenecer al <b>tenant en el que se está
    /// operando</b>. Un usuario puede tener carteras en varios tenants (el suyo
    /// y los que opera por delegación), y sin este filtro los clientes de un
    /// workspace se colarían en otro;</item>
    /// <item>su operación debe estar <b>vigente</b>. Una cartera bajo una
    /// operación cerrada o suspendida no concede nada, y el cierre en cascada
    /// puede no haber corrido todavía si la operación caducó por fecha.</item>
    /// <item>su operación debe ser <b>Outbound</b>, amparada por su DelegacionTenant de origen. Solo se pide cartera fuera
    /// del papel Inbound: con papel Inbound la Asignación de Cartera no da ni quita alcance (Q25, opción B;
    /// <see cref="ObtenerAlcanceRealAsync"/>). Una cartera bajo una Asignación de Operación Inbound no concede nada aquí,
    /// tampoco cuando es universal y la Outbound está acotada a un Cliente empresarial (B-02a).</item>
    /// </list>
    /// Cada cartera cuenta por su ámbito efectivo: la intersección con el de su
    /// operación. Una cartera universal bajo una operación universal da el Tenant
    /// entero (<see cref="AlcanzaTenantEnteroPorCarteraAsync"/>), no solo sus
    /// Clientes empresariales; bajo una operación acotada a un Cliente empresarial,
    /// solo ese Cliente. Si varios usuarios aportan carteras (Coordinador CAE),
    /// basta una universal efectiva.
    /// </summary>
    private async Task<AlcanceCartera> ObtenerCarteraAsync(
        IReadOnlyList<Guid> usuarioIds, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } propietarioTenantId) return AlcanceCartera.Ninguno;

        // La otra mitad de la política de posición: además de que la cartera
        // sea del tenant en el que se opera, la operación que la ampara tiene
        // que estar operada por el tenant de ORIGEN del usuario. Sin esto, una
        // cartera mal formada cuyo PropietarioTenantId casara con el tenant
        // activo entraría en el alcance aunque perteneciera a otra posición.
        // Es el tenant del claim de sesión, nunca el activo: dentro de un
        // workspace delegado el activo es el del propietario.
        var operadorTenantId = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (operadorTenantId is null) return AlcanceCartera.Ninguno;

        var ahora = DateTime.UtcNow;

        var carteras = await dbContext.AsignacionesCartera
            .Where(c => usuarioIds.Contains(c.UsuarioId)
                        && c.PropietarioTenantId == propietarioTenantId
                        && c.Estado == EstadoAsignacion.Vigente
                        // Defensa en profundidad (D-7): el CHECK de la base de datos impide una cartera no cerrada
                        // por Cliente empresarial; si alguna existiera, no concede nada (nunca el ámbito de su
                        // operación, que sería más ancho que lo que decía la fila).
                        && c.AmbitoRelacionClienteId == null
                        && c.VigenciaDesde <= ahora
                        && (c.VigenciaHasta == null || ahora < c.VigenciaHasta))
            // La Asignación de Operación unida también tiene que ser del Tenant propietario en el que se
            // opera, no solo la cartera (revisión de seguridad 2026-10-23, Z1-3). La FK compuesta
            // (AsignacionOperacionId, PropietarioTenantId) de AsignacionesCartera ya lo impide en la base de
            // datos; la consulta lo repite para fallar en cerrado si una fila mal formada llegara a existir
            // —o si la FK se relajara—, en vez de conceder el ámbito de una Operación de otro Tenant.
            //
            // Y tiene que ser Outbound (B-02a; Q25, opción B): una Asignación de Cartera bajo una Asignación de Operación
            // Inbound, universal, del mismo Operador CAE y Tenant propietario convertiría en el Tenant entero el ámbito de
            // una Outbound acotada a un Cliente empresarial, y con papel Inbound la cartera ya no interviene.
            //
            // Y una Asignación de Operación externa solo autoriza amparada por la DelegacionTenant concreta de la
            // que nació, activa, sin caducar y sin revocaciones desde entonces (AmparoDeOrigen): otra
            // delegación vigente del par no la sostiene, una que sobrevivió a una revocación no vuelve al
            // reactivarse, y sin origen falla cerrada. La raíz y las internas no dependen de ninguna delegación.
            .Join(dbContext.AsignacionesOperacion
                    .AmparadasPorSuOrigen(dbContext.DelegacionesTenant, ahora)
                    .Where(o =>
                    o.Estado == EstadoAsignacion.Vigente
                    && o.Servicio == ServicioCae.Outbound
                    && o.PropietarioTenantId == propietarioTenantId
                    && o.OperadorTenantId == operadorTenantId.Value
                    && o.VigenciaDesde <= ahora
                    && (o.VigenciaHasta == null || ahora < o.VigenciaHasta)),
                c => c.AsignacionOperacionId, o => o.Id, (c, o) => new
                {
                    Operacion = o.AmbitoRelacionClienteId,
                    DimensionDiferida = c.AmbitoCentroId != null || c.AmbitoTrabajadorId != null || c.AmbitoProyectoId != null
                                        || o.AmbitoCentroId != null || o.AmbitoTrabajadorId != null || o.AmbitoProyectoId != null
                })
            .Distinct()
            .ToListAsync(cancellationToken);

        // Ámbito efectivo = intersección del de la cartera con el de la operación que la ampara
        // (AsignacionCartera, ADR-011 § 2.7). La cartera es siempre el Tenant entero en la dimensión de Cliente
        // empresarial: una cartera no cerrada no puede repartirse por Cliente empresarial, lo impide el CHECK
        // CK_AsignacionesCartera_TenantEnteroSalvoCerrada (D-7) y la consulta lo repite. Por eso el ámbito
        // efectivo es el de la operación: bajo una operación acotada a un Cliente empresarial da solo ese Cliente, nunca el
        // Tenant entero. Una dimensión que F1 no sabe resolver (centro, trabajador, proyecto) falla
        // cerrado: no concede nada.
        var efectivas = new List<Guid?>();
        foreach (var fila in carteras)
        {
            if (fila.DimensionDiferida) continue;
            efectivas.Add(fila.Operacion);
        }

        if (efectivas.Count == 0) return AlcanceCartera.Ninguno;

        // Ámbito universal: el Tenant entero (decisión del propietario 2026-09-23: la cartera de un
        // Gestor CAE es siempre sobre el Tenant entero). Las listas las materializa cada método de
        // rama: ver AlcanzaTenantEnteroPorCarteraAsync. Un rol de alcance total ya salió por
        // TieneAccesoTotalAsync sin consultar carteras; a un rol de cartera solo se le emite una
        // universal por un acto explícito: un Coordinador CAE acepta su solicitud de
        // incorporación al Tenant propietario entero, o quien tiene la autoridad se lo asigna
        // (CatalogoIncorporacionCartera, AsignarCarteraGestorCaeCommand).
        if (efectivas.Any(id => id is null))
            return AlcanceCartera.Universal;

        return AlcanceCartera.DeLista(efectivas.Select(id => id!.Value).Distinct().ToList());
    }

    private IQueryable<Centro> CentrosDeTitulares(IReadOnlyList<Guid> titulares) =>
        dbContext.Centros.Where(c => titulares.Contains(c.ClienteId));

    public async Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_centroIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        var clienteIds = await ObtenerClienteIdsVisiblesAsync(cancellationToken);

        IReadOnlyList<Guid>? resultado = clienteIds switch
        {
            null => null,
            // Antes que el corte por lista vacía: un Tenant sin ningún Cliente empresarial sigue
            // siendo entero para una cartera universal.
            _ when await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken) =>
                await dbContext.Centros.Select(c => c.Id).ToListAsync(cancellationToken),
            { Count: 0 } => [],
            _ => await CentrosDeTitulares(clienteIds)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken)
        };
        Memoizar(_centroIds, tenant, generacion, resultado);

        return resultado;
    }

    // La misma distinción de rol que ObtenerEmpresaIdsParaGestionAsync (el rol
    // Cliente es un usuario de portal, lee pero no opera), SIN su alcance: no
    // deniega nada por sí solo, ver el contrato en la interfaz.
    public async Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) =>
        await currentUserService.ObtenerRolEfectivoAsync() != Roles.Cliente;

    // Sin memoizar: un Documento recién generado para otro tiene que quedar fuera ya, no al caducar la generación.
    public async Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
        await OperaDesdeElLadoDeGestionAsync(cancellationToken) || tenantActual.TenantId is not { } tenantId
            ? [] // Sin Tenant resuelto tampoco se lee ningún Documento.
            : await DocumentosHechosParaOtroCliente.TodosLosAjenosAsync(
                dbContext, dbContext, dbContext, dbContext, tenantId, await ObtenerClientesEmpresarialesAsync(null, cancellationToken) ?? [], cancellationToken);

    public async Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default)
    {
        // Mismo criterio que ObtenerEmpresaIdsParaGestionAsync (REC-153): el rol
        // Cliente es un usuario de portal y ve el estado de sus Centros, pero
        // no opera sobre ellos. Lista vacía y no null — null significa "sin
        // restricción", que aquí sería exactamente lo contrario de lo que toca
        // (fallo cerrado).
        //
        // Regla operativa del rol Consulta (opción C, DECISION_LOG 2026-11-14,
        // «Tanda 1 de decisiones pendientes», punto 1): solo se excluye al rol
        // Cliente. Consulta (rol de gestión en solo lectura, por cualquier vía:
        // su Tenant de origen, un Tenant beneficiario delegado por Asignación
        // de Operación o la delegación heredada del acceso de soporte) recibe
        // la dirección del portal y las notas del canal. Otra regla,
        // RolesQueLeenReclamaciones, corta en el servidor el registro de un
        // cambio de estado anotado a mano (su nota, su motivo y su autor), los
        // rastros de reclamaciones (sin respuesta de Inicio, última del Centro
        // y última de los documentos de la situación) y el último motivo del
        // historial de rechazos de la acreditación, donde CambiarEstadoAMano
        // guarda también el de un rechazo anotado a mano: a null en
        // ObtenerAcreditacionesDelDocumentoQuery, ObtenerDocumentosQuery y
        // ObtenerAcreditacionesPorProveedorQuery (detalle en el comentario de
        // esa lista).
        // El historial de reclamaciones enviadas no pasa por esa lista en el
        // servidor y se le corta a Consulta en la presentación (detalle en el
        // comentario de esa lista). No añadir Consulta a esta condición.
        if (await currentUserService.ObtenerRolEfectivoAsync() == Roles.Cliente)
            return [];

        return await ObtenerCentroIdsVisiblesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default)
    {
        // El rol Cliente es un usuario de portal: ve la documentación de las
        // contratistas relacionadas con su Cliente, pero no opera sobre ellas.
        // Lista vacía y no null — null significa "sin restricción", que aquí
        // sería exactamente lo contrario de lo que toca (fallo cerrado).
        if (await currentUserService.ObtenerRolEfectivoAsync() == Roles.Cliente)
            return [];

        return await ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
    }

    /// <summary>
    /// F4 — reescrito sobre <c>RelacionEmpresarial</c> en vez de
    /// <c>EmpresaCliente</c> (contrato verificado con paridad exacta OLD/NEW,
    /// ver Project-Hydra-Negocio/tecnico/f4-diseno-fisico-relacionempresarial-2026-08-26.md § 6/8ter).
    /// <c>porCentro</c> no cambia: F4 no toca <c>Centro</c> (eso es F5).
    ///
    /// D-8 (piloto Outbound): además, un Gestor/Coordinador CAE con cartera no vacía ve las Empresas
    /// propias del Tenant actual aunque no exista Centro ni Relación Empresarial que las una a un
    /// Cliente de su cartera (la Empresa propia es parte estructural del contexto, no algo que
    /// haya que fabricar con un Centro o una Relación). Con el mismo criterio
    /// (<see cref="IncluyeEstructuraPropiaAsync"/>) ve también a todos sus Trabajadores, tengan o no
    /// Asignación: ver <see cref="ObtenerTrabajadorIdsVisiblesAsync"/>.
    ///
    /// El filtro <c>Proveedora.EsPropia</c> repone una garantía que antes
    /// daba gratis la separación física de tablas — en la tabla unificada
    /// hay que comprobarlo explícitamente, o una relación Subcontrata→Cliente
    /// (mismo ClienteId) se colaría aquí.
    /// </summary>
    public async Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_empresaIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        // Antes que el corte por lista vacía: un Tenant sin ningún Cliente empresarial sigue siendo
        // entero para una cartera universal.
        if (await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
        {
            var todas = await TodasLasEmpresasDelTenantAsync(cancellationToken);
            Memoizar(_empresaIds, tenant, generacion, todas);
            return todas;
        }

        var clienteIds = await ObtenerClienteIdsVisiblesAsync(cancellationToken);

        if (clienteIds is null || clienteIds.Count == 0)
        {
            var vacioOSinRestriccion = clienteIds is null ? null : (IReadOnlyList<Guid>)[];
            Memoizar(_empresaIds, tenant, generacion, vacioOSinRestriccion);
            return vacioOSinRestriccion;
        }

        var porCentro = CentrosDeTitulares(clienteIds).Select(c => c.EmpresaId);
        var porVinculoDirecto = dbContext.RelacionesEmpresariales
            .Where(r => clienteIds.Contains(r.ClienteId) && r.VigenciaHasta == null)
            .Join(dbContext.Empresas.Where(e => e.EsPropia), r => r.ProveedoraId, e => e.Id, (r, e) => e.Id);

        // D-8 (piloto Outbound): la Empresa propia es parte estructural del Tenant del que el Gestor
        // tiene cartera, con o sin Centro ni Relación Empresarial.
        // dbContext ya está acotado al Tenant actual (RLS + filtro), así que no cruza Tenants.
        var visibles = porCentro.Concat(porVinculoDirecto);
        if (await IncluyeEstructuraPropiaAsync(cancellationToken))
            visibles = visibles.Concat(dbContext.Empresas.Where(e => e.EsPropia).Select(e => e.Id));

        var resultado = await visibles.Distinct().ToListAsync(cancellationToken);
        Memoizar(_empresaIds, tenant, generacion, resultado);

        return resultado;
    }

    /// <summary>
    /// D-8 (piloto Outbound): si quien mira, con cartera no vacía en el Tenant actual, alcanza la
    /// estructura propia del Tenant —la Empresa propia y toda su plantilla— sin que haga falta un
    /// Centro, una Relación Empresarial ni una Asignación que la una a un Cliente de su cartera.
    /// Criterio único para <see cref="ObtenerEmpresaIdsVisiblesAsync"/> y
    /// <see cref="ObtenerTrabajadorIdsVisiblesAsync"/>: si divergieran, un Gestor CAE vería la
    /// Empresa propia sin su plantilla, o al revés.
    ///
    /// Solo los roles de cartera de Operador (Gestor/Coordinador CAE): el rol Cliente (portal) no
    /// gana estructura del Tenant, y cualquier otro rol que llegue aquí con cartera no vacía sigue
    /// sin ella (falla cerrado). Consulta no pasa por aquí porque ya tiene alcance total dentro del
    /// Tenant. La lente de demo Gestor muestra lo mismo que vería ese Gestor con su propia cuenta,
    /// así que también la incluye (sin ella, la lente y la cuenta real mostrarían datos distintos);
    /// solo cuenta si quien mira ya tiene alcance total real (Administrador, Consulta), para quien
    /// la estructura propia ya estaba a su alcance: la lente no amplía nada.
    ///
    /// Solo decide el rol: quien llama ya ha comprobado que la cartera no está vacía.
    /// </summary>
    private async Task<bool> IncluyeEstructuraPropiaAsync(CancellationToken cancellationToken) =>
        await RolQueDecideAlcanceAsync() is Roles.GestorCae or Roles.CoordinadorCae
        || (await ObtenerGestorDeLenteAsync(cancellationToken) is not null
            && await TieneAccesoTotalRealAsync(cancellationToken));

    /// <summary>
    /// F4 — reescrito sobre <c>RelacionEmpresarial</c> en vez de
    /// <c>SubcontrataCliente</c>/<c>SubcontrataEmpresa</c> (contrato
    /// verificado con paridad exacta OLD/NEW).
    ///
    /// El filtro <c>Proveedora.NivelServicio != null</c> es el marcador
    /// TRANSITORIO de F3a que distingue una subcontrata — no el contrato
    /// definitivo. Se retira cuando F4 termine de re-anclar el nivel de
    /// servicio a <c>RelacionEmpresarial</c>, nunca antes: ver el ratchet
    /// pendiente (§ 6 del diseño físico) que debe existir antes de retirar
    /// esa columna mientras este método siga dependiendo de ella.
    /// </summary>
    public async Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_subcontrataIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        // Antes que el corte por lista vacía: un Tenant sin ningún Cliente empresarial sigue siendo
        // entero para una cartera universal.
        // Tenant entero: toda Subcontrata (NivelServicio != null), tenga o no Relación. No todas las
        // Empresas: los Commands de Subcontrata cargan la Empresa sin comprobar su tipo y confían en
        // esta lista, así que con un superconjunto la Empresa propia o un Cliente empresarial
        // podrían tratarse como Subcontrata.
        if (await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
        {
            var todas = await dbContext.Empresas.Where(e => e.NivelServicio != null).Select(e => e.Id).ToListAsync(cancellationToken);
            Memoizar(_subcontrataIds, tenant, generacion, todas);
            return todas;
        }

        var clienteIds = await ObtenerClienteIdsVisiblesAsync(cancellationToken);

        if (clienteIds is null || clienteIds.Count == 0)
        {
            var vacioOSinRestriccion = clienteIds is null ? null : (IReadOnlyList<Guid>)[];
            Memoizar(_subcontrataIds, tenant, generacion, vacioOSinRestriccion);
            return vacioOSinRestriccion;
        }

        var empresaIds = await ObtenerEmpresaIdsVisiblesAsync(cancellationToken) ?? [];

        var relacionesConSubcontrataComoProveedora = dbContext.RelacionesEmpresariales
            .Where(r => r.VigenciaHasta == null)
            .Join(dbContext.Empresas.Where(e => e.NivelServicio != null), r => r.ProveedoraId, e => e.Id, (r, e) => new { r.ClienteId, SubcontrataId = e.Id });

        var porCliente = relacionesConSubcontrataComoProveedora.Where(x => clienteIds.Contains(x.ClienteId)).Select(x => x.SubcontrataId);
        var porEmpresa = relacionesConSubcontrataComoProveedora.Where(x => empresaIds.Contains(x.ClienteId)).Select(x => x.SubcontrataId);

        var resultado = await porCliente.Concat(porEmpresa).Distinct().ToListAsync(cancellationToken);
        Memoizar(_subcontrataIds, tenant, generacion, resultado);

        return resultado;
    }

    public async Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default)
    {
        // Mismo criterio que ObtenerEmpresaIdsParaGestionAsync (REC-159, gemelo
        // de REC-153): el rol Cliente es un usuario de portal y ve la
        // documentación de las subcontratas de su Cliente, pero no opera sobre
        // ellas. Lista vacía y no null — null significa "sin restricción", que
        // aquí sería exactamente lo contrario de lo que toca (fallo cerrado).
        if (await currentUserService.ObtenerRolEfectivoAsync() == Roles.Cliente)
            return [];

        return await ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
    }

    /// <summary>
    /// Las mismas ramas, en el mismo orden, que <see cref="ObtenerSubcontrataIdsParaGestionAsync"/>
    /// → <see cref="ObtenerSubcontrataIdsVisiblesAsync"/>, sin el cruce con <c>dbContext.Empresas</c>
    /// (su filtro global oculta la eliminada). Sin memoizar: solo lo llama el «Deshacer» de una baja.
    /// </summary>
    public async Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default)
    {
        if (await currentUserService.ObtenerRolEfectivoAsync() == Roles.Cliente)
            return false;

        if (await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
            return true;

        var clienteIds = await ObtenerClienteIdsVisiblesAsync(cancellationToken);
        if (clienteIds is null) return true;
        if (clienteIds.Count == 0) return false;

        var empresaIds = await ObtenerEmpresaIdsVisiblesAsync(cancellationToken) ?? [];

        return await dbContext.RelacionesEmpresariales.AnyAsync(
            r => r.VigenciaHasta == null && r.ProveedoraId == subcontrataId
                 && (clienteIds.Contains(r.ClienteId) || empresaIds.Contains(r.ClienteId)),
            cancellationToken);
    }

    public async Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default)
    {
        var empresaIds = await ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        if (empresaIds is null || await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
            return true;

        if (empresaId is { } empresa && empresaIds.Contains(empresa))
            return true;

        return empresaSubcontratistaId is { } subcontratista
            && (await ObtenerSubcontrataIdsVisiblesAsync(cancellationToken))?.Contains(subcontratista) == true;
    }

    /// <summary>
    /// Dos vías, unidas:
    /// <list type="bullet">
    /// <item>por Asignación: los Trabajadores —de cualquier empleador— con una <c>Asignacion</c>
    /// activa en un Centro visible;</item>
    /// <item>por estructura propia (decisión del propietario 2026-09-22, opción A): toda la
    /// plantilla de la Empresa propia del Tenant, desde su alta y sin Asignación, para que el Gestor
    /// CAE prepare el expediente antes de la primera. Mismo criterio que la Empresa propia en
    /// <see cref="ObtenerEmpresaIdsVisiblesAsync"/> (<see cref="IncluyeEstructuraPropiaAsync"/>).
    /// Solo Trabajadores de la Empresa propia: los de una Subcontrata o de otra Empresa contraparte
    /// siguen entrando únicamente por Asignación.</item>
    /// </list>
    /// La condición de entrada es la cartera (Clientes visibles), no los Centros: un Gestor CAE con
    /// cartera pero sin ningún Centro todavía ve la plantilla propia. Sin cartera, [].
    /// </summary>
    public async Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_trabajadorIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        // Antes que el corte por lista vacía: un Tenant sin ningún Cliente empresarial sigue siendo
        // entero para una cartera universal.
        if (await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
        {
            var todos = await dbContext.Trabajadores.Select(t => t.Id).ToListAsync(cancellationToken);
            Memoizar(_trabajadorIds, tenant, generacion, todos);
            return todos;
        }

        var clienteIds = await ObtenerClienteIdsVisiblesAsync(cancellationToken);

        if (clienteIds is null || clienteIds.Count == 0)
        {
            var vacioOSinRestriccion = clienteIds is null ? null : (IReadOnlyList<Guid>)[];
            Memoizar(_trabajadorIds, tenant, generacion, vacioOSinRestriccion);
            return vacioOSinRestriccion;
        }

        var centroIds = await ObtenerCentroIdsVisiblesAsync(cancellationToken) ?? [];
        var visibles = dbContext.Asignaciones
            .Where(a => centroIds.Contains(a.CentroId) && a.FechaBaja == null)
            .Select(a => a.TrabajadorId);

        // dbContext ya está acotado al Tenant actual (RLS + filtro), así que no cruza Tenants. Un
        // Trabajador de Subcontrata tiene EmpresaId null (CK_Trabajadores_EmpresaXorSubcontrata), así
        // que el join con la Empresa propia ya lo deja fuera.
        if (await IncluyeEstructuraPropiaAsync(cancellationToken))
            visibles = visibles.Concat(dbContext.Trabajadores
                .Join(dbContext.Empresas.Where(e => e.EsPropia), t => t.EmpresaId, e => (Guid?)e.Id, (t, e) => t.Id));

        var resultado = await visibles.Distinct().ToListAsync(cancellationToken);
        Memoizar(_trabajadorIds, tenant, generacion, resultado);

        return resultado;
    }

    public async Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = ClaveTenantVigente();
        var generacion = _generacion;
        if (_vehiculoIds.TryGetValue(tenant, out var cacheado)) return cacheado;

        var empresaIds = await ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        if (empresaIds is null)
        {
            Memoizar(_vehiculoIds, tenant, generacion, null);
            return null;
        }

        if (await AlcanzaTenantEnteroPorCarteraAsync(cancellationToken))
        {
            var todos = await dbContext.Vehiculos.Select(v => v.Id).ToListAsync(cancellationToken);
            Memoizar(_vehiculoIds, tenant, generacion, todos);
            return todos;
        }

        var subcontrataIds = await ObtenerSubcontrataIdsVisiblesAsync(cancellationToken) ?? [];

        IReadOnlyList<Guid> resultado = empresaIds.Count == 0 && subcontrataIds.Count == 0
            ? []
            : await dbContext.Vehiculos
                .Where(v =>
                    (v.EmpresaId != null && empresaIds.Contains(v.EmpresaId.Value)) ||
                    (v.SubcontrataId != null && subcontrataIds.Contains(v.SubcontrataId.Value)))
                .Select(v => v.Id)
                .ToListAsync(cancellationToken);
        Memoizar(_vehiculoIds, tenant, generacion, resultado);

        return resultado;
    }

    /// <summary>
    /// Sin memoización por diseño: a diferencia de los seis alcances de
    /// arriba (un único valor por request, reutilizado por varios filtros de
    /// una misma Query), esto se llama con un Id distinto cada vez —
    /// memoizar por Id sería un diccionario para un método que ya resuelve
    /// con una única consulta indexada por clave primaria.
    ///
    /// Falla en cerrado (revisión de seguridad 2026-10-23, Z1-5): una conexión
    /// que no se puede leer —Id inexistente, de otro Tenant (filtro de
    /// consulta y RLS) o eliminada— no es visible. Antes, la ausencia de fila
    /// se confundía con «buzón general» (<c>GestorPropietarioId</c> null) y
    /// devolvía true. Un buzón general existente del Tenant sigue siendo
    /// visible; la cartera de Cliente la comprueba cada llamador aparte.
    /// </summary>
    public async Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default)
    {
        var conexion = await dbContext.ConexionesIntegracion
            .Where(c => c.Id == conexionIntegracionId)
            .Select(c => new { c.GestorPropietarioId })
            .FirstOrDefaultAsync(cancellationToken);

        if (conexion is null) return false;
        if (conexion.GestorPropietarioId is null) return true;

        var usuarioActualId = await currentUserService.ObtenerUsuarioActualIdAsync();
        return conexion.GestorPropietarioId == usuarioActualId;
    }
}
