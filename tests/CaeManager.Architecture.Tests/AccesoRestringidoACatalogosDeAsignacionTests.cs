using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Capa 2 de la política de lectura de los catálogos globales de asignación
/// operativa (plano 2 del ADR-011, endurecimiento E1 del plan de migración).
///
/// <c>AsignacionesOperacion</c> y <c>AsignacionesCartera</c> están
/// <b>deliberadamente fuera del filtro global de tenant</b>: una asignación
/// cruza fronteras por naturaleza (el operador puede ser otro tenant), así que
/// no puede llevar <c>TenantId</c>. Pero estar fuera del filtro no las hace
/// legibles sin restricción: cada fila revela quién opera para quién y sobre
/// qué ámbito, que es metadata empresarial.
///
/// Toda consulta debe acotarse a la posición del llamante — propietario por
/// <c>PropietarioTenantId</c>, operador por <c>OperadorTenantId</c> = su tenant
/// de ORIGEN — y eso no se puede comprobar leyendo texto. Lo que sí se puede es
/// mantener corta y explícita la lista de sitios donde se toca: si el acceso
/// vive en seis archivos revisados, revisar la política es leer seis archivos.
/// Un handler nuevo que consulte estos DbSets sin filtro de posición hace
/// fallar este test y obliga a justificarlo.
///
/// Mismo mecanismo de ratchet por texto que
/// <see cref="ProhibicionSqlCrudoYFiltrosIgnoradosTests"/>, y por el mismo
/// motivo: son accesos a propiedad, no dependencias de tipo, así que la
/// reflexión sobre el ensamblado no los ve sin desensamblar cada método.
/// </summary>
public class AccesoRestringidoACatalogosDeAsignacionTests
{
    /// <summary>
    /// Cubre los dos planos que viven fuera del filtro de tenant: el de
    /// operación (asignaciones) y el de privilegio de plataforma (concesiones y
    /// sesiones). Las filas del segundo son, si cabe, más sensibles: dicen qué
    /// usuario de TALVEG puede abrir los datos de qué cliente y hasta cuándo.
    ///
    /// <para>
    /// Los nombres de los <c>DbSet</c> no son la única forma de llegar a esas
    /// tablas, y la primera versión de este patrón solo vigilaba esos. Un
    /// <c>Set&lt;AsignacionOperacion&gt;()</c> —el tipo de entidad, en
    /// singular— devuelve el catálogo global entero, de todos los tenants, sin
    /// filtro de posición, y pasaba en verde. Demostrado por mutación.
    /// </para>
    ///
    /// <para>
    /// Se vigila la <b>forma de acceso</b> y no el nombre del tipo a secas, y
    /// es deliberado: los cinco tipos se mencionan en sitios que no son
    /// accesos —<c>TipoViaAcceso.SesionPrivilegiada</c> es un valor de enum, no
    /// una consulta—, y meterlos pelados obligaría a justificar seis ficheros
    /// que no tocan ninguna tabla. Una lista de excepciones llena de entradas
    /// que no son accesos deja de servir para revisar la política, que es justo
    /// para lo que existe.
    /// </para>
    ///
    /// <para>
    /// <b>Límite conocido</b>: un alias de <c>using</c> sobre el tipo permitiría
    /// escribir <c>Set&lt;AO&gt;()</c>. Se cubre vigilando también la línea del
    /// alias, que sí tiene que nombrar el tipo completo.
    /// </para>
    /// </summary>
    private static readonly Regex PatronAcceso = new(
        @"\bAsignacionesOperacion\b|\bAsignacionesCartera\b"
        + @"|\bConcesionesPrivilegio\b|\bSesionesPrivilegiadas\b|\bTenantsAlcanzadosPorConcesion\b"
        + @"|\bObjetivosDeConcesion\b|\bObjetivoDeConcesion\b"
        + @"|\bSet<\s*(?:[\w.]*\.)?" + NombresDeEntidad + @"\s*>"
        + @"|^\s*using\s+\w+\s*=\s*[\w.]*" + NombresDeEntidad + @"\s*;",
        RegexOptions.Compiled);

    /// <summary>Los tipos de entidad de los dos planos, para las formas de acceso que no usan el DbSet.</summary>
    private const string NombresDeEntidad =
        @"(?:AsignacionOperacion|AsignacionCartera|ConcesionPrivilegio|SesionPrivilegiada|TenantAlcanzadoPorConcesion)";

    /// <summary>
    /// Los puntos autorizados, con el papel que cumple cada uno. Añadir uno
    /// nuevo es una decisión de diseño que se revisa en el mismo commit, no un
    /// descuido que se cuela.
    /// </summary>
    private static readonly HashSet<string> ArchivosAutorizados =
    [
        // Calendario y aviso de Crítica: exige el Tenant propietario activo y filtra por esa posición y vigencia.
        "src/CaeManager.Infrastructure/Comunicaciones/ContextoOperativoConversacionService.cs",
        // Encargo de administración (decisión D-8, 2026-10-08): lee la Asignación de Operación a la
        // que se liga el encargo, sin seguimiento y acotada a la posición de PROPIETARIO
        // (Id == el pedido y PropietarioTenantId == el Tenant activo de quien registra). Quién
        // puede llegar hasta aquí lo decide antes AutoridadSobreElEncargo.
        "src/CaeManager.Infrastructure/Persistence/Repositories/EncargoAdministracionRepository.cs",

        // Autoridad de AdminPlataforma (A3): decide si el usuario puede ejercer
        // la capacidad sobre un tenant o globalmente. Consulta acotada al propio
        // usuario —UsuarioPlataformaId == el de la sesión—, el mismo predicado
        // que la política RLS del plano de privilegio, así que no introduce una
        // segunda definición de "sus concesiones".
        "src/CaeManager.Infrastructure/Plataforma/AutorizacionAdminPlataformaPorConcesion.cs",

        // Matriz de auto-concesión (A2): consulta si el usuario tiene una
        // concesión AdminPlataforma VIGENTE para decidir si puede darse
        // SoporteLectura. Consulta acotada al propio usuario —el filtro de
        // posición es UsuarioPlataformaId== el de la sesión—, que es
        // exactamente lo que este ratchet exige, y además coincide con el
        // predicado de la política RLS del plano de privilegio.
        "src/CaeManager.Infrastructure/Plataforma/AutorizacionAutoConcesionPorMatriz.cs",

        // El contrato de lectura proyecta los objetivos explícitos y sus nombres para la consulta
        // de aprovisionamiento, que limita las concesiones a las del Actor real.
        "src/CaeManager.Application/Plataforma/IConcesionesAprovisionamientoQueryContext.cs",
        // Concesiones de Aprovisionamiento PROPIAS para ofrecer la apertura de la sesión: filtra por
        // UsuarioPlataformaId == el Actor real del servidor. Solo informa; la apertura lo comprueba todo.
        "src/CaeManager.Application/Plataforma/Queries/ObtenerConcesionesAprovisionamiento/ObtenerConcesionesAprovisionamientoQuery.cs",
        // Alimenta la revocación de concesiones vigentes de Aprovisionamiento en las que el Actor real
        // es beneficiario (UsuarioPlataformaId) o concedente (ConcedidaPorUsuarioId). Solo lee objetivos propios.
        "src/CaeManager.Application/Plataforma/Queries/ObtenerGestionAprovisionamiento/ObtenerGestionAprovisionamientoQuery.cs",

        // El contrato de consulta (expone el DbSet) y el unico escritor. El
        // contrato de ESCRITURA no esta aqui: declara firmas sobre los tipos de
        // entidad, no toca ninguna tabla. Era otra entrada muerta, destapada por
        // la guarda por igualdad.
        "src/CaeManager.Application/Operaciones/IOperacionesQueryContext.cs",
        "src/CaeManager.Infrastructure/Operaciones/AsignacionesOperativasWriter.cs",

        // Solicitud de incorporación a cartera: calcula los Tenants candidatos
        // del Gestor CAE (operación vigente de su Operador CAE que aún no tiene
        // en cartera) y, al aceptar o revocar, escribe la cartera universal y
        // la fila heredada. Autorización en los handlers de Application.
        "src/CaeManager.Infrastructure/Operaciones/CatalogoIncorporacionCartera.cs",

        // Responsabilidad Inbound (Q25, PR-6): abre y cierra la Asignación de Cartera Inbound de un
        // Gestor CAE, que no autoriza. Toda consulta va por una operación Inbound del Operador CAE;
        // la autorización está en los Commands de Application.
        "src/CaeManager.Infrastructure/Operaciones/ResponsabilidadInbound.cs",

        // Regla de emisión de la marca de principal: «¿hay ya una cartera principal viva bajo
        // esta Asignación de Operación?». Acotada por la operación que el escritor ya validó,
        // y leída con el Tenant propietario como Tenant activo. La comparten los dos escritores.
        "src/CaeManager.Infrastructure/Operaciones/PrincipalDeOperacion.cs",

        // Job de expiración de vigencias: sin posición de llamante (no hay
        // sesión en un job de fondo). Acotado por Tenant propietario —un
        // AmbitoTenantExplicito por pase— y por la RLS de cae_app_runtime.
        "src/CaeManager.Infrastructure/Operaciones/ExpiracionAsignacionesHostedService.cs",

        // Backfill de F1: recorre todos los tenants una vez, al arrancar.
        "src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs",

        // Siembra de la maqueta de las páginas 360 (inerte salvo DatosPrueba:Fichas360, rechazada en
        // Producción): una lectura de las carteras vigentes del Tenant propietario Pizza Planet, acotada por
        // PropietarioTenantId, para llegar a la Gestora CAE del Operador CAE externo que registra las
        // verificaciones externas. No escribe en el catálogo.
        "src/CaeManager.Infrastructure/Persistence/Seed/Fichas360DemoSeeder.cs",

        // Siembra del piloto Outbound (inerte salvo DatosPrueba:PilotoOutbound:Activo; la administrativa solo desde
        // el modo de CLI): dentro del ámbito de cada Tenant propietario del piloto, lee su operación externa vigente
        // del Operador CAE externo y añade, si falta, la Asignación de Cartera del Tenant entero con rol Coordinador
        // CAE y sin marca de principal del Administrador de ese Operador CAE, la misma que emite el escalado del
        // principal; es la que el Encargo de administración de la siembra eleva (decisión de Chris, 2026-10-16).
        "src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundSeeder.cs",

        // Siembras de demostración (PR #2237, ronda 3 tras Codex r2): decide si un par (Tenant propietario, Operador
        // CAE externo) tiene historia. Solo lee las Asignaciones de Operación Outbound externas del par, acotadas por
        // PropietarioTenantId y OperadorTenantId de la DelegacionTenant que recibe; nunca escribe.
        "src/CaeManager.Infrastructure/Persistence/Seed/HistoriaDelParEnSiembra.cs",

        // Siembra de la línea P de Development: la guarda de gestión propia pregunta, solo lectura y dentro del
        // AmbitoTenantExplicito del propio Tenant de su lista cerrada, si ese Tenant tiene alguna Asignación de Operación
        // Outbound externa como propietario (PropietarioTenantId = ese Tenant); nunca escribe esa tabla.
        "src/CaeManager.Infrastructure/Persistence/Seed/LineaOutboundGestionPropiaDemoSeeder.cs",

        // Registro de los DbSet y de las interfaces de consulta.
        "src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.cs",

        // Autorización fina del usuario que MIRA: qué ve él. Filtra por
        // propietario (el tenant activo) y por operador de origen (el del claim
        // de su sesión).
        "src/CaeManager.Infrastructure/Autorizacion/AlcanceDatosService.cs",

        // Retiene con FOR SHARE, sin devolver ninguna fila, las que dan acceso al usuario que ESCRIBE. La operación, por
        // PropietarioTenantId = el Tenant activo y OperadorTenantId = su Tenant de origen; la cartera, por PropietarioTenantId =
        // el Tenant activo, las cuentas retenidas (la suya y las de su equipo) y esa misma posición en la operación Outbound de
        // la que cuelga.
        "src/CaeManager.Infrastructure/Persistence/BloqueoAccesoEfectivo.cs",

        // La misma pregunta, hecha sobre OTROS: qué alcanza cada cuenta del
        // tenant, para poder pintarlo en /usuarios. Aplica las dos mitades del
        // filtro de posición, con la única diferencia que impone la pregunta —
        // el operador no puede salir del claim de sesión, que es el de quien
        // mira, así que sale del tenant de ORIGEN de cada usuario listado
        // (OperadorTenantId == usuario.TenantId, join contra AspNetUsers). El
        // propietario sí es el tenant activo, y quien llama ocupa esa posición:
        // la pantalla es [Authorize(Administrador, DireccionCae, CoordinadorCae)],
        // y el Coordinador CAE sin los otros dos va por la rama de equipo, que no
        // lee carteras. No expone ninguna fila de otro propietario ni de una
        // posición ajena; ni siquiera devuelve las asignaciones, solo su ámbito
        // por usuario.
        //
        // Segunda pregunta (ObtenerEmpresasGestionadasAsync, 2026-10-21): las
        // Empresas gestionadas (Tenants beneficiarios: Id y nombre) de cada
        // persona del Operador CAE, en la posición de OPERADOR: solo si el
        // tenant activo es el de origen de quien mira (claim de sesión), con
        // OperadorTenantId == ese origen y personas de ese mismo Tenant. Es lo
        // que la RLS posicion_en_la_asignacion ya entrega a esa sesión y lo que
        // el selector de la persona listada le muestra a ella.
        "src/CaeManager.Infrastructure/Autorizacion/DirectorioUsuariosTenant.cs",

        // Configuraciones EF de las dos tablas.
        "src/CaeManager.Infrastructure/Persistence/Configurations/AsignacionOperacionConfiguration.cs",
        "src/CaeManager.Infrastructure/Persistence/Configurations/AsignacionCarteraConfiguration.cs",

        // Configuraciones EF de las tres tablas del plano de privilegio de
        // plataforma. Mismo motivo que las de asignación: definen la tabla, no
        // la consultan.
        "src/CaeManager.Infrastructure/Persistence/Configurations/ConcesionPrivilegioConfiguration.cs",
        "src/CaeManager.Infrastructure/Persistence/Configurations/SesionPrivilegiadaConfiguration.cs",
        "src/CaeManager.Infrastructure/Persistence/Configurations/TenantAlcanzadoPorConcesionConfiguration.cs",

        // Predicado ÚNICO de los Tenants beneficiarios que un usuario puede
        // activar (lote 0 del selector de Tenant beneficiario, invariante I2):
        // filtra por OperadorTenantId = Tenant de origen del usuario y por su
        // propia cartera vigente, excluye la raíz y el propio origen. Lo usan la
        // lista del selector, /cuenta/cliente-activo, la revalidación del
        // middleware y del circuito, el rol efectivo (CurrentUserService) y el
        // Tenant por defecto; ninguno de ellos toca ya los catálogos por su
        // cuenta, y la ausencia de sus antiguas entradas aquí es lo que impide
        // que una copia vuelva a aparecer en Web.
        "src/CaeManager.Application/Tenants/TenantsBeneficiariosAutorizados.cs",

        // Marca «es de mi cartera» de las entradas Inbound del selector (Q25, opción B, PR-4): no
        // decide qué entradas salen (las decide TenantsBeneficiariosAutorizados), solo pinta. Lee
        // las Asignaciones de Cartera de la propia persona (UsuarioId) bajo su Operador CAE de
        // origen (OperadorTenantId = Tenant de origen), con Servicio Inbound por su Asignación de
        // Operación y solo bajo las operaciones que ya autorizan la entrada. Fichero propio para
        // que el handler del selector no quede autorizado entero.
        "src/CaeManager.Application/Tenants/Queries/ObtenerClientesAutorizados/MarcaDeMiCarteraInbound.cs",

        // Tarifas del Operador CAE externo: comprueba que el Operador (Tenant de
        // ORIGEN, OperadorTenantId) opera hoy a la Empresa gestionada antes de
        // fijarle una tarifa; la consulta se acota a mano a OperadorTenantId.
        "src/CaeManager.Application/Dashboard/TarifasOperadorCae/TarifasOperadorCae.cs",

        // Contrato de lectura del plano 3. "No existe ni debe existir un
        // listar sesiones" habla de un catálogo navegable —una pantalla que
        // enumere "todas las mías"—, y eso sigue sin existir. Los dos
        // consumidores de abajo son búsquedas puntuales por un Id que YA se
        // conoce de antemano, nunca una enumeración: la resolución de la
        // sesión que el token de la petición en curso nombra
        // (SesionPrivilegiadaActual), y desde H-2 (plan de sesiones nocturnas
        // 2026-09-02, DEC-2) el detalle de la sesión que
        // /cuenta/soporte/salir trae en su propia redirección de salida, para
        // mostrar tenant/motivo/TTL en la pantalla de cierre. Ninguno de los
        // dos añade una forma de descubrir un Id que no se tuviera ya: el
        // segundo lo recibe del primero, nunca lo busca.
        "src/CaeManager.Application/Plataforma/IPlataformaQueryContext.cs",
        "src/CaeManager.Infrastructure/Plataforma/SesionPrivilegiadaActual.cs",
        "src/CaeManager.Application/Plataforma/Queries/ObtenerSesionPrivilegiadaPorId/ObtenerSesionPrivilegiadaPorIdQuery.cs",
        // La otra posición que el contrato de IPlataformaQueryContext prevé:
        // "el tenant visitado ve las que le apuntan". SÍ enumera, pero no el
        // plano de privilegio: solo las sesiones cuyo TenantObjetivoId es el
        // Tenant de ORIGEN de un Administrador de ese Tenant (resuelto contra
        // la base), y RLS (administrador_del_tenant_objetivo) exige lo mismo
        // por debajo. No proyecta concesión, capacidad ni técnico. Es la
        // transparencia que compensa la concesión global de SoporteLectura
        // (ADR-011 § 8.7 y § 8.9).
        "src/CaeManager.Application/Plataforma/Queries/ObtenerAccesosSoporteTalveg/ObtenerAccesosSoporteTalvegQuery.cs",

        // NOTA: aqui vivia InfrastructureServiceCollectionExtensions.cs, justificado
        // como "registro del contrato en el contenedor". Nunca caso con el patron:
        // registra IOperacionesQueryContext e IPlataformaQueryContext por el nombre de
        // la interfaz, sin nombrar ninguna tabla. Era una entrada muerta desde el
        // origen, y una entrada muerta afirma una revision que no corresponde con el
        // codigo. La destapo la guarda por igualdad, no una lectura a ojo.

        // Ceremonia de apertura y cierre de sesiones privilegiadas (F2b-6), y
        // el único escritor del plano 3.
        //
        // Desde F2b-5 estos tres accesos tienen una acotación que los de
        // asignación no tienen: RLS con FORCE sobre las tres tablas, con la
        // política privilegio_del_usuario. Aunque un comando pidiera una
        // concesión ajena por Id, la base no la devuelve — la política solo
        // entrega las filas que nombran a app.usuario_id. La excepción es la
        // lectura: la política administrador_del_tenant_objetivo deja ver la
        // Sesión Privilegiada al Administrador del Tenant beneficiario, así que
        // el cierre sí comprueba a mano que la concesión nombra al usuario
        // actual (Z2-6); la barrera de escritura sigue siendo la de RLS.
        "src/CaeManager.Application/Plataforma/Commands/AbrirSesionPrivilegiada/AbrirSesionPrivilegiadaCommand.cs",
        "src/CaeManager.Application/Plataforma/Commands/CerrarSesionPrivilegiada/CerrarSesionPrivilegiadaCommand.cs",
        // Revocacion puntual por Id: el handler exige beneficiario o concedente, igual que RLS.
        "src/CaeManager.Application/Plataforma/Commands/RevocarConcesionPrivilegio/RevocarConcesionPrivilegioCommand.cs",
        "src/CaeManager.Infrastructure/Plataforma/PlataformaWriter.cs",

        // Retirada de tenant de demo (incidente del 2026-08-28): limpia
        // SesionesPrivilegiadas/TenantsAlcanzadosPorConcesion que pudieran
        // nombrar al tenant retirado (p. ej. como TenantObjetivoId de una
        // sesión de soporte abierta sobre él en algún momento), acotado a mano
        // por TenantId == el tenant ya validado contra la allowlist de demo —
        // el mismo filtro de posición que exige esta política, aplicado al
        // tenant en vez de al usuario.
        "src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs",

        // Lente del selector de vista de demo: lista los Gestores CAE elegibles y los Tenants
        // propietarios de la cartera de uno, acotado a mano por OperadorTenantId == el tenant de
        // ORIGEN de la cuenta (ya validado como Tenant de demo) y por vigencia. Solo lectura y solo
        // para ESTRECHAR un alcance que AlcanceDatosService ya calcula con la autorización real.
        "src/CaeManager.Infrastructure/Autorizacion/VistaDemoActual.cs",
    ];

    [Fact]
    public void Solo_los_puntos_autorizados_tocan_los_catalogos_de_asignacion()
    {
        var raiz = RaizDelRepositorio();
        var carpetas = new[]
        {
            "src/CaeManager.Application", "src/CaeManager.Infrastructure", "src/CaeManager.Web"
        };

        var infractores = new List<string>();

        foreach (var carpeta in carpetas)
        {
            var directorio = Path.Combine(raiz, carpeta.Replace('/', Path.DirectorySeparatorChar));

            // Los .razor entran igual que los code-behind: un bloque @code es C#.
            // obj/ y bin/ quedan fuera para no contar el C# que el compilador genera
            // a partir de cada .razor como si fuera un acceso más.
            var archivos = Directory
                .EnumerateFiles(directorio, "*", SearchOption.AllDirectories)
                .Where(a => a.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            || a.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                .Where(a => !a.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                            && !a.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

            foreach (var archivo in archivos)
            {
                var rutaRelativa = Path.GetRelativePath(raiz, archivo).Replace(Path.DirectorySeparatorChar, '/');
                if (ArchivosAutorizados.Contains(rutaRelativa)) continue;

                if (File.ReadLines(archivo).Any(linea => PatronAcceso.IsMatch(linea)))
                    infractores.Add(rutaRelativa);
            }
        }

        string.Join("\n", infractores.OrderBy(x => x)).Should().BeEmpty(
            "los catálogos de asignación están fuera del filtro global de tenant, así que cada consulta debe " +
            "acotarse a mano a la posición del llamante (propietario por PropietarioTenantId, operador por " +
            "OperadorTenantId = tenant de ORIGEN, ver ADR-011 § 2.7 y el endurecimiento E1 del plan) — si el " +
            "acceso listado está justificado, añádelo a ArchivosAutorizados en este mismo commit explicando qué " +
            "filtro de posición aplica");
    }

    /// <summary>
    /// Guarda del propio test: cada archivo de la lista tiene que seguir
    /// <b>observándose</b>, no un número cualquiera por encima de un umbral.
    ///
    /// <para>
    /// Antes exigía "más de cinco de los autorizados casan". Con dos docenas en
    /// la lista, eso deja pasar que la mayoría se quedaran obsoletos —carpeta
    /// movida, tipo renombrado, línea reformateada— sin que nada lo dijera, y
    /// cada entrada muerta es un fichero que dejó de estar vigilado mientras
    /// la lista sigue afirmando que se revisó.
    /// </para>
    /// </summary>
    [Fact]
    public void Cada_acceso_autorizado_sigue_observandose()
    {
        var raiz = RaizDelRepositorio();

        var desaparecidos = ArchivosAutorizados
            .Where(ruta =>
            {
                var archivo = Path.Combine(raiz, ruta.Replace('/', Path.DirectorySeparatorChar));
                return !File.Exists(archivo) || !File.ReadLines(archivo).Any(l => PatronAcceso.IsMatch(l));
            })
            .OrderBy(x => x)
            .ToList();

        string.Join(Environment.NewLine, desaparecidos).Should().BeEmpty(
            "un autorizado que ya no casa con el patrón es una entrada muerta: o el escaneo dejó de mirar donde " +
            "cree que mira, o el acceso se retiró sin actualizar la lista; en ambos casos la lista afirma una " +
            "revisión que ya no corresponde con el código");
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio, no solo los ensamblados compilados.");

        return actual.FullName;
    }
}
