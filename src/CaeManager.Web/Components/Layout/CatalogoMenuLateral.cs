using System.Security.Claims;
using CaeManager.Application.VistaDemo;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Documentos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Lo que el menú lateral necesita saber de quien lo mira para decidir qué enlaces existen. No
/// es autoridad: cada pantalla y cada comando se autorizan por su cuenta (ver
/// <see cref="MenuPorVista"/>); esto solo decide qué pestañas se pintan.
/// </summary>
/// <param name="ParticipaEnIncorporacionCartera">Gestor o Coordinador CAE en su tenant de origen
/// (ParticipaEnIncorporacionCarteraQuery). No sale de <see cref="Usuario"/>: dentro de un Workspace
/// operativo derivado su claim de rol es el de la cartera en ese Tenant propietario.</param>
/// <param name="RotulosPrimeraPersona">«Mi empresa» / «Mis trabajadores» en vez de «Empresas» /
/// «Trabajadores» (UsaRotulosPrimeraPersonaQuery: perfil Cliente Directo y usuario del propio Tenant
/// propietario). El perfil solo no basta: un Operador CAE externo dentro de un Tenant beneficiario
/// ve una lista ajena.</param>
/// <param name="LineaInboundVigente">El Producto Contratado del Tenant beneficiario tiene activa la línea Inbound
/// (<see cref="ILineaInboundVigente"/>). Es el gate de la sección «Inbound»; sin la línea no hay grupo.</param>
/// <param name="EsTenantTecInbound">El Tenant TEC tiene contratos visibles o puede gestionar la lectura de sus documentos
/// (<see cref="IEsTenantTecInbound"/>). Es la condición del grupo
/// «Mis Clientes», independiente de <paramref name="LineaInboundVigente"/>: el Tenant TEC no necesita la línea.</param>
public sealed record ContextoMenuLateral(
    ClaimsPrincipal Usuario,
    VistaDemo? Vista,
    bool ComunicacionesActivo,
    bool EsAdministradorPlataforma,
    PerfilVocabularioTenant Perfil,
    bool VariosTenants,
    bool ParticipaEnIncorporacionCartera = false,
    bool RotulosPrimeraPersona = false,
    bool HerramientasPdfDisponibles = true,
    bool MiTrabajoOculto = false,
    bool LineaInboundVigente = false,
    bool EsTenantTecInbound = false,
    bool ConPapelInbound = false,
    bool OperacionQueYaNoAutoriza = false,
    bool SoloInboundEnOrigen = false,
    bool ConfiguracionRetirada = false)
{
    public bool SinConfiguracionInbound => ConfiguracionRetirada && TieneAlgunRol(Roles.Administrador);

    /// <summary>
    /// Mismo criterio que <c>&lt;AuthorizeView Roles="…"&gt;</c>, que era como el marcado lo
    /// decidía: la lista separada por comas, acotada por la lente de demo (que solo puede
    /// ocultar), y basta con uno de los roles.
    /// </summary>
    public bool TieneAlgunRol(string roles) =>
        MenuPorVista.Acotar(Vista, roles)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(Usuario.IsInRole);
}

/// <summary>
/// La línea de producto a la que pertenece un grupo del menú, para el rótulo separador que aparece solo cuando el menú
/// enseña las dos (D-2, interfaz Inbound/Outbound, 2026-11-16). Una agrupación visual: no es autoridad ni gate.
/// </summary>
public enum LineaMenu
{
    /// <summary>Grupo común a las dos líneas (Inicio, Dashboards) o de administración de la plataforma: no lleva rótulo.</summary>
    SinLinea,

    /// <summary>Negocio, Operación y Control.</summary>
    Outbound,

    /// <summary>Inbound, con sus avisos y reglas.</summary>
    Inbound,
}

/// <summary>Un grupo del menú lateral (<c>&lt;details data-grupo="…"&gt;</c>).</summary>
/// <param name="Id">Identificador estable: es el <c>data-grupo</c> que persiste menu-lateral.js y la clave del orden guardado.</param>
/// <param name="AbiertoPorDefecto">Si nace abierto en el primer render (menu-lateral.js respeta lo que el usuario haya tocado).</param>
/// <param name="Visible">Si el grupo existe para quien mira; sus enlaces solo pueden restringirlo más.</param>
/// <param name="Linea">Línea de producto del grupo; decide dónde cae el rótulo separador (<see cref="CatalogoMenuLateral.RotulosDeLinea"/>).</param>
/// <param name="ClaveTitulo">Clave del título en <c>TextosComunes</c> cuando el título se localiza (un título de varias palabras no
/// puede vivir como literal: ratchet de textos sin localizar). Si no es null, <paramref name="Titulo"/> solo repite esa clave y el
/// texto lo resuelve <see cref="TituloEn"/>; quien pinte el título tiene que usar <see cref="TituloEn"/>, nunca <paramref name="Titulo"/>.</param>
public sealed record GrupoMenuLateral(
    string Id,
    string Titulo,
    bool AbiertoPorDefecto,
    Func<ContextoMenuLateral, bool> Visible,
    LineaMenu Linea = LineaMenu.SinLinea,
    string? ClaveTitulo = null)
{
    /// <summary>El título con el idioma activo cuando lleva clave; si no, el literal.</summary>
    public string TituloEn(IStringLocalizer textos) => ClaveTitulo is null ? Titulo : textos[ClaveTitulo].Value;
}

/// <summary>Un enlace del menú lateral. Pertenece a un único grupo, el que fija el catálogo: un orden guardado no puede cambiarlo.</summary>
/// <param name="Id">Identificador estable, clave del orden guardado; no cambia aunque cambie la ruta o el rótulo.</param>
/// <param name="Condicion">Restricción propia además de la del grupo; null si basta con ver el grupo.</param>
/// <param name="CoincidenciaExacta">NavLinkMatch.All en vez de prefijo (el Dashboard, cuya ruta vacía casaría con todo).</param>
/// <param name="RotuloPorContexto">Rótulo que depende del contexto (perfil de vocabulario); si es null, <paramref name="Rotulo"/>.</param>
/// <param name="RutaPorContexto">Ruta que depende del contexto; si es null, <paramref name="Ruta"/>.</param>
/// <param name="ClaveRotulo">Clave del rótulo en <c>TextosComunes</c> cuando el rótulo se localiza (ratchet
/// de textos sin localizar: un rótulo de varias palabras no puede vivir como literal). Si no es null,
/// <paramref name="Rotulo"/> solo repite esa clave y el texto lo resuelve
/// <see cref="RotuloPara(ContextoMenuLateral, IStringLocalizer)"/>.</param>
public sealed record EnlaceMenuLateral(
    string Id,
    string GrupoId,
    string Ruta,
    string Icono,
    string Rotulo,
    Func<ContextoMenuLateral, bool>? Condicion = null,
    bool CoincidenciaExacta = false,
    Func<ContextoMenuLateral, string>? RotuloPorContexto = null,
    Func<ContextoMenuLateral, string>? RutaPorContexto = null,
    string? ClaveRotulo = null)
{
    /// <summary>
    /// Rótulo sin idioma: solo para quien no tiene localizador. Un enlace con <see cref="ClaveRotulo"/> devuelve aquí su
    /// clave cruda; todo lo que se pinta usa <see cref="RotuloPara(ContextoMenuLateral, IStringLocalizer)"/> o <see cref="RotuloEn"/>.
    /// </summary>
    public string RotuloPara(ContextoMenuLateral contexto) => RotuloPorContexto?.Invoke(contexto) ?? Rotulo;

    /// <summary>Como <see cref="RotuloPara(ContextoMenuLateral)"/>, pero con el idioma activo cuando el rótulo lleva clave.</summary>
    public string RotuloPara(ContextoMenuLateral contexto, IStringLocalizer textos) =>
        RotuloPorContexto?.Invoke(contexto) ?? (ClaveRotulo is null ? Rotulo : textos[ClaveRotulo].Value);

    /// <summary>El rótulo sin contexto, con el idioma activo cuando lleva clave.</summary>
    public string RotuloEn(IStringLocalizer textos) => ClaveRotulo is null ? Rotulo : textos[ClaveRotulo].Value;
    public string RutaPara(ContextoMenuLateral contexto) => RutaPorContexto?.Invoke(contexto) ?? Ruta;
}

/// <summary>
/// Una opción DENTRO de la página de un enlace del menú (una sección de Configuración, un Id de
/// <c>?pestana=</c> de Documentos, que redirige a su sustituto): no es un enlace del menú, solo lo que encuentra la lupa de la cabecera. Solo cabe aquí
/// lo que se puede direccionar con una URL (ruta o <c>?pestana=</c>) y cuya autorización es exactamente
/// la del enlace padre o una regla que el catálogo ya conoce: una subopción nunca concede nada.
/// </summary>
/// <param name="Id">Identificador estable.</param>
/// <param name="EnlaceId">Enlace padre del catálogo: la subopción solo existe si ese enlace es visible para quien mira.</param>
/// <param name="Ruta">Ruta relativa con su parámetro si lo lleva (<c>documentos?pestana=plantillas</c>).</param>
/// <param name="ClaveRotulo">Clave del rótulo en los recursos localizados (nunca un literal: el menú se pinta en cada idioma).</param>
/// <param name="Fuente">Recurso de donde sale el rótulo: el hub de Configuración para sus secciones (una sola fuente), o TextosComunes.</param>
/// <param name="Condicion">Restricción propia además de la del padre; null si basta con ver el padre.</param>
public sealed record SubopcionMenuLateral(
    string Id,
    string EnlaceId,
    string Ruta,
    string ClaveRotulo,
    FuenteRotuloSubopcion Fuente,
    Func<ContextoMenuLateral, bool>? Condicion = null);

/// <summary>Recurso localizado del que sale el rótulo de una <see cref="SubopcionMenuLateral"/>.</summary>
public enum FuenteRotuloSubopcion
{
    TextosComunes,
    TextosConfiguracion,
}

/// <summary>
/// Catálogo del menú lateral de los usuarios internos: cada grupo y cada enlace con su
/// identificador estable, su regla de visibilidad y su posición por defecto (el orden de las
/// listas). El menú del rol Cliente NO está aquí: es deliberadamente distinto y mínimo (Fase 31),
/// fijo, y vive como marcado en <c>NavMenu.razor</c>.
///
/// <para>
/// Solo se listan los módulos que ya existen y funcionan (ver Project-Hydra-Negocio/tecnico/ROADMAP.md): un enlace a una
/// pantalla que todavía no existe es peor que no tener el enlace. Los datos que ve cada enlace ya
/// quedan acotados por IAlcanceDatosService en las Queries — este catálogo solo decide qué
/// pestañas existen, no qué filas aparecen dentro. Un único set de iconos outline (ver
/// Project-Hydra-Negocio/tecnico/docs/archive/design/DESIGN_SYSTEM.md, "Iconografía").
/// </para>
/// </summary>
public static class CatalogoMenuLateral
{
    private const string RolesConMenuCompleto =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae},{Roles.Consulta}";

    private const string RolesDeAdministracionAmpliada = $"{Roles.Administrador},{Roles.DireccionCae}";

    /// <summary>
    /// Distinto de <see cref="RolesDeAdministracionAmpliada"/> a propósito: Consulta ve todo el
    /// negocio en solo lectura (Roles.cs) y el Dashboard actual ya le mostraba "Empresas en
    /// riesgo" — al migrar esa pieza a Dashboard Ejecutivo (Project-Hydra-Negocio/tecnico/docs/blueprints/OPERATIONAL-HOME.md
    /// § 7) no debía perder esa visibilidad. No se añade Consulta al rol de administración
    /// ampliada porque ese también gatea Facturación y Administración, que Consulta no debe ver.
    /// </summary>
    private const string RolesDeDashboardEjecutivo = $"{Roles.Administrador},{Roles.DireccionCae},{Roles.Consulta}";

    /// <summary>
    /// Los roles que admite la página <c>/direccion</c> (Cuadro de dirección) y su guard de Application
    /// (<c>AutorizacionCuadroDireccion</c>): Dirección CAE, Coordinador CAE y Administrador ven la misma vista.
    /// </summary>
    private const string RolesDeCuadroDireccion = $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae}";

    private const string RolesDeCartera = $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae}";

    /// <summary>
    /// Quién ve las subopciones de gestión documental de Documentos (los Ids de <c>?pestana=</c> que ya no tienen barra). Mismo
    /// valor que <c>Documentos.RolesDeGestionDocumental</c> (lo vigila un test): la página redirige a su sustituto solo a estos
    /// roles, y el menú no debe ofrecer un destino que la página niega.
    /// </summary>
    private const string RolesDeGestionDocumental =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae}";

    /// <summary>
    /// Quién tiene «Mi trabajo». Mismo valor que el <c>[Authorize]</c> de <c>Bandeja</c> y de
    /// <c>MiTrabajo</c> (lo vigila un test): el rol Consulta ve Operación, pero esas dos páginas le
    /// deniegan el acceso, y el menú no debe ofrecer un destino que la página niega. Público porque
    /// quien enlace a Mi trabajo desde otra pantalla decide con esto si ofrece el enlace.
    /// </summary>
    public const string RolesDeMiTrabajo =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae}";

    /// <summary>
    /// Adónde lleva «Mi trabajo»: con más de un Tenant autorizado, a la cola agregada de toda la
    /// cartera (<c>/mi-trabajo</c>); con uno solo, a <c>/bandeja</c>. Una sola regla para el menú y
    /// para cualquier pantalla que enlace allí, que así no pueden divergir.
    /// </summary>
    public static string RutaMiTrabajo(bool variosTenants) => variosTenants ? "mi-trabajo" : "bandeja";

    /// <summary>El grupo de un solo enlace que va arriba. Su título repite el del enlace, así que las migas lo omiten.</summary>
    public const string GrupoInicio = "inicio";

    private const string GrupoDashboards = "dashboards";

    public static IReadOnlyList<GrupoMenuLateral> Grupos { get; } =
    [
        // Inicio va solo y arriba, común a las dos líneas: salió de «Dashboards» cuando la Validación de contratistas pasó a ser lo
        // primero del menú (Chris, 2026-12-19). Con un único enlace se pinta plano, sin cabecera.
        new(GrupoInicio, "MenuInicio", AbiertoPorDefecto: true, c => c.TieneAlgunRol(RolesConMenuCompleto), ClaveTitulo: "MenuInicio"),

        // El tramo completo de la línea Inbound va antes que el resto (Chris, 2026-12-19). Sus tres grupos se mueven juntos:
        // RotulosDeLinea rotula cada cambio de línea, y con uno suelto el rótulo «Valida» saldría dos veces.
        // Inbound (plan de pantallas Inbound, § 1): la sección del Tenant beneficiario que recibe contratistas en sus Centros
        // (Documentos por validar, Bitácora de ingresos y Configuración, entre otros). Existe solo con la línea Inbound activa en el Producto Contratado
        // (ContextoMenuLateral.LineaInboundVigente) y con los roles del menú completo.
        // El título no puede ser «Inbound»: es el nombre interno de la línea y no debe llegar a la pantalla (D2 de Chris, 2026-11-19).
        new("inbound", "MenuGrupoInbound", AbiertoPorDefecto: true, c => c.LineaInboundVigente && c.TieneAlgunRol(RolesConMenuCompleto),
            Linea: LineaMenu.Inbound, ClaveTitulo: "MenuGrupoInbound"),

        // Control de acceso (AF-01 del plan de control de acceso físico): el menú reducido de la persona de portería del Tenant TCE.
        // Solo el rol «Control de acceso» (no está en el menú completo) y con la línea Inbound vigente; un único enlace, a «Mis Centros».
        new("inbound-control-acceso", "Control de acceso", AbiertoPorDefecto: true,
            c => c.LineaInboundVigente && c.TieneAlgunRol(Roles.ControlAcceso), Linea: LineaMenu.Inbound,
            ClaveTitulo: "MenuGrupoControlAcceso"),

        // Avisos y reglas (pantallas 18 y 20 del plan): Reglas de aviso y Gobierno del Tenant TCE. No se llama «Configuración» porque ese es el nombre de la entrada que reúne requisitos, contratos y Centros. Mismo gate que «Inbound» (línea vigente), pero
        // sin el rol Consulta: ninguna de sus páginas lo autoriza. «Reglas de aviso» hereda esta condición (un test la compara con el [Authorize] de su página); Gobierno añade la suya.
        new("inbound-config", "MenuGrupoInboundAvisos", AbiertoPorDefecto: true,
            c => c.LineaInboundVigente && !c.SinConfiguracionInbound && c.TieneAlgunRol(RolesDeGestionDocumental), Linea: LineaMenu.Inbound,
            ClaveTitulo: "MenuGrupoInboundAvisos"),

        // Dashboard / Visión de cartera / Dashboard Ejecutivo son tres Operational Home distintos
        // (DDL-004 § 1.1), con conjuntos de roles no anidados (Consulta ve Dashboard+Ejecutivo pero
        // no Cartera; CoordinadorCae ve Dashboard+Cartera pero no Ejecutivo) — no se pliegan en
        // pestañas de una sola pantalla porque Pestanas no autoriza por pestaña hoy y sus layouts
        // son incompatibles. Agruparlos solo bajo un mismo encabezado visual "Dashboards" (informe
        // de consolidación de menú, 2026-09-01 § 6) deja esa pregunta de producto abierta.
        new(GrupoDashboards, "Dashboards", AbiertoPorDefecto: true, c => c.TieneAlgunRol(RolesConMenuCompleto)),

        // Reparto y orden por mandato explícito del propietario (2026-09-29), que sustituye al de
        // DDL-073 (cadena de titularidad, Documentos al final). Negocio, desde el 2026-10-18 en el
        // orden del marco de Design: Empresas, Subcontratas, Trabajadores, Clientes, Centros, Documentos,
        // Vehículos y Proyectos.
        new("negocio", "Negocio", AbiertoPorDefecto: true, c => c.TieneAlgunRol(RolesConMenuCompleto), Linea: LineaMenu.Outbound),

        // Mismo mandato. Operación: Mi trabajo, Comunicaciones, Gestiones y Visitas, en ese orden;
        // Vehículos y Proyectos pasaron a Negocio y Mi trabajo llegó desde Control. Incidencias salió
        // el 2026-10-17 (entrega de Design) como pestaña de sección de Documentos y volvió en la PR8 (barra retirada).
        new("operacion", "Operación", AbiertoPorDefecto: true, c => c.TieneAlgunRol(RolesConMenuCompleto), Linea: LineaMenu.Outbound),

        // Control: Alertas, Calendario, Reportes y Facturación, y por el mandato del propietario del
        // 2026-09-29 cierra con Conectar extensión (Mi trabajo salió a Operación). Nace ABIERTO desde el
        // 2026-10-18: en el marco de Design (marco-talveg.js, DDL-083) solo Administración y Plataforma
        // llevan «closed»; el colapsado de Control venía del informe de consolidación de 2026-09-01.
        new("control", "Control", AbiertoPorDefecto: true, c => c.TieneAlgunRol(RolesConMenuCompleto), Linea: LineaMenu.Outbound),

        // «Mis Clientes» (demo de Inbound, pieza P4): el menú del Tenant TEC, la Empresa contratista que autoriza la lectura de
        // sus documentos. EsTenantTecInbound exige ParticipanteTec y conserva «Quién lee» aunque se oculte el último
        // contrato si queda lectura que gestionar. Es independiente de la línea Inbound. Solo el
        // Administrador, el rol que autorizan sus cinco
        // páginas ([Authorize(Roles = Administrador)] en Requerimientos, en Mis contratos de acceso, en Quién lee mis documentos, en los carnés y en Mis ingresos). Sin línea de producto
        // (SinLinea): no es de la sección «Valida», y así no lleva ese rótulo ni cuenta como una segunda línea.
        new("inbound-tec", "MenuGrupoInboundTec", AbiertoPorDefecto: true,
            c => c.EsTenantTecInbound && c.TieneAlgunRol(Roles.Administrador), ClaveTitulo: "MenuGrupoInboundTec"),

        // Un único grupo visual para dos audiencias: DireccionCae solo ve Equipo; solo
        // Administrador ve el resto (Condicion de cada enlace). Nace colapsado (marco de Design, DDL-083).
        new("administracion", "Administración", AbiertoPorDefecto: false, c => c.TieneAlgunRol(RolesDeAdministracionAmpliada)),

        // Delegaciones y Estado comercial: fuera de "administracion" a propósito (#401/#403,
        // revisión adversarial de Codex). Ambas páginas se autorizan por CAPACIDAD (`[Authorize]`
        // sin Roles: el claim de rol se retira bajo sesión privilegiada), así que el grupo aparece
        // también para una sesión AdminPlataforma sin el rol Administrador — mismo criterio que
        // CrearClienteDeleganteCommand y el botón "Nueva delegación" (EsAdministradorPlataformaQuery:
        // "si divergieran, el botón diría una cosa y el comando otra"). Delegaciones es doble
        // audiencia y Estado comercial es solo de plataforma (su Query falla cerrado a lista vacía
        // sin la capacidad): comparten el mismo gate aceptando que un Administrador normal vea
        // "Estado comercial" vacío.
        new("plataforma", "Plataforma", AbiertoPorDefecto: false,
            c => c.Usuario.Identity?.IsAuthenticated == true
                 && (c.TieneAlgunRol(Roles.Administrador) || c.EsAdministradorPlataforma)),
    ];

    public static IReadOnlyList<EnlaceMenuLateral> Enlaces { get; } =
    [
        new("dashboard", GrupoInicio, "", "inicio", "MenuInicio", CoincidenciaExacta: true, ClaveRotulo: "MenuInicio"),
        new("vision-cartera", "dashboards", "vision-cartera", "cartera", "Visión de cartera",
            Condicion: c => c.TieneAlgunRol(RolesDeCartera)),
        // «Solicitudes de cartera» (/cartera/solicitudes) ya NO tiene enlace en el menú (2026-10-18): el
        // marco de Design (marco-talveg.js, DDL-083) no lo trae en Dashboards. La ruta sigue funcionando:
        // CabeceraGestorCae enlaza a ella y RutasIncorporacionCartera.Bandeja la usa para los avisos.
        // Entrega de Design del 2026-10-17: «Dashboard Ejecutivo» pasa a llamarse «Cuadro de dirección»
        // y su ruta es /direccion. Conserva el Id de la entrada anterior (el orden guardado no se rompe) pero
        // sus roles son los que admite la página: Administrador, Dirección CAE y Coordinador CAE (2026-10-19). La Sesión
        // Privilegiada no trae roles y no ve la entrada: entra por la ruta, como a las fichas 360.
        new("dashboard-ejecutivo", "dashboards", "direccion", "tendencia", "Cuadro de dirección",
            Condicion: c => c.TieneAlgunRol(RolesDeCuadroDireccion)),
        // «Indicadores de IA y BPO» (Design): la pantalla que antes se llamaba Dashboard Ejecutivo,
        // limitada a las categorías IA, Operativa (BPO) y Fricción (BPO). Mismos roles que su página.
        new("indicadores-ia-bpo", "dashboards", "dashboard-ejecutivo", "ia", "Indicadores de IA y BPO",
            Condicion: c => c.TieneAlgunRol(RolesDeDashboardEjecutivo)),

        // DDL-072 (decisión del propietario 2026-09-28): "Mi empresa" (registro único) solo si el
        // perfil es Cliente Directo Y el usuario es del propio Tenant propietario; "Empresas" (lista)
        // en cualquier otro caso. La condición vive en UsaRotulosPrimeraPersonaQuery, la misma que
        // usan los títulos de página; aquí solo se consume como RotulosPrimeraPersona.
        new("empresas", "negocio", "empresas", "empresas", "Empresas",
            RotuloPorContexto: c => c.RotulosPrimeraPersona ? "Mi empresa" : "Empresas"),
        // Orden de Negocio: el del marco de Design (marco-talveg.js, DDL-083, 2026-10-18), que sustituye al
        // del mandato del 2026-09-29. Subcontratas sube al segundo puesto.
        new("subcontratas", "negocio", "subcontratas", "subcontratas", "Subcontratas"),
        new("trabajadores", "negocio", "trabajadores", "trabajadores", "Trabajadores",
            RotuloPorContexto: c => c.RotulosPrimeraPersona ? "Mis trabajadores" : "Trabajadores"),
        new("clientes", "negocio", "clientes", "clientes", "Clientes"),
        new("centros", "negocio", "centros", "centros", "Centros"),
        // Revisión IA y Documentos generados no tienen enlace propio (Revisión IA es una pantalla propia a la que se llega
        // desde Documentos, D-49). Plantillas SÍ lo tiene desde la PR8 del lienzo «Documentos · listado sin pestañas»
        // (P-5 y D-27): al retirar la barra de pestañas de /documentos deja de haber otra puerta a /plantillas. El grupo
        // «Ciclo documental» de D-27 no existe como grupo del menú (es el antetítulo de las pantallas), así que cuelga de
        // Negocio, justo tras Documentos, que es donde vive el resto del ciclo documental. Mismos roles que su [Authorize]
        // (un test los compara).
        new("documentos", "negocio", "documentos", "documentos", "Documentos"),
        new("plantillas", "negocio", "plantillas", "plantilla", "MenuSubDocumentosPlantillas",
            Condicion: c => c.TieneAlgunRol(RolesDeGestionDocumental), ClaveRotulo: "MenuSubDocumentosPlantillas"),
        // Vehículos y Proyectos son de Negocio por mandato del propietario del 2026-09-29.
        // "Vehículos" y no "Vehículos y Maquinaria": Maquinaria es un tramo bloqueado
        // (2.4, pendiente de ADR-006) y un enlace no se adelanta a una entidad que no existe.
        new("vehiculos", "negocio", "vehiculos", "vehiculos", "Vehículos"),
        new("proyectos", "negocio", "proyectos", "proyectos", "Proyectos"),

        // "Mi trabajo" y no "Bandeja": "bandeja" en español significa inbox de correo. Con más de
        // un Tenant autorizado (mismo criterio que el selector de Tenant de la cabecera) es la cola
        // agregada de toda la cartera (/mi-trabajo); con uno solo, /bandeja. Abre Operación por
        // mandato del propietario del 2026-09-29. No se ofrece al rol Consulta: ninguna de las dos
        // páginas lo autoriza (ver RolesDeMiTrabajo). Desaparece entera con MiTrabajo:Oculto
        // (MiTrabajoVisibilidad, demo del 2026-11-10): ContextoMenuLateral.MiTrabajoOculto.
        new("mi-trabajo", "operacion", "bandeja", "mi-trabajo", "Mi trabajo",
            Condicion: c => !c.MiTrabajoOculto && c.TieneAlgunRol(RolesDeMiTrabajo),
            RutaPorContexto: c => RutaMiTrabajo(c.VariosTenants)),
        // Comunicaciones es la excepción explícita a "solo lo que ya funciona": se oculta con
        // Comunicaciones:Activo porque no hay ingesta real detrás (ver ComunicacionesOptions).
        new("comunicaciones", "operacion", "comunicaciones", "chat", "Comunicaciones",
            Condicion: c => c.ComunicacionesActivo),
        new("gestiones", "operacion", "gestiones", "evaluaciones", "Gestiones"),
        new("visitas", "operacion", "visitas", "visitas", "Visitas"),
        new("herramientas-pdf", "operacion", "herramientas-pdf", "tijeras", "MenuHerramientasPdf",
            Condicion: c => c.HerramientasPdfDisponibles && c.TieneAlgunRol(RolesDeGestionDocumental),
            ClaveRotulo: "MenuHerramientasPdf"),
        // Incidencias recupera su entrada propia en Operación (PR8 del lienzo «Documentos · listado sin pestañas», P-6 y
        // D-1): salió el 2026-10-17 porque era pestaña de la sección Documentos, y esa barra se retira. Vuelve a
        // Operación, al final del grupo. Mismos roles que su [Authorize] (los cinco del menú completo; un test los compara).
        new("incidencias", "operacion", "incidencias", "incidencias", "SeccionIncidencias",
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeIncidencias), ClaveRotulo: "SeccionIncidencias"),

        // Inbound del Tenant beneficiario que recibe contratistas (el Tenant TCE del plan de pantallas). Las rutas son fijas: las
        // páginas de «Documentos por validar» las crea otra línea de trabajo. Las cinco entradas del Tenant TEC (Requerimientos,
        // Mis contratos de acceso, Quién lee mis documentos, los carnés y Mis ingresos) cuelgan de su propio grupo, «inbound-tec», más abajo.
        new("inbound-validacion", "inbound", "inbound/validacion", "seleccion", "MenuInboundValidacion",
            ClaveRotulo: "MenuInboundValidacion"),
        // Bitácora de ingresos (AF-08, tarjeta 43): las entradas y salidas de portería. Cuelga del grupo del Tenant TCE, no del grupo
        // del rol «Control de acceso»: ese rol no tiene LeerInbound y la consulta no le devolvería nada.
        new("inbound-bitacora", "inbound", "inbound/bitacora", "reloj", "MenuInboundBitacora",
            ClaveRotulo: "MenuInboundBitacora"),
        new("inbound-informacion-centro", "inbound", "inbound/informacion-centro", "tipos-documento", "MenuInboundInformacionCentro",
            ClaveRotulo: "MenuInboundInformacionCentro"),
        // «Configuración» reúne Requisitos, Contratos de acceso y Centros como apartados de un panel lateral
        // (CatalogoSeccionesMenu). Lleva a Requisitos; el rol Consulta, que no puede abrir esa pantalla, llega a
        // Contratos de acceso.
        new("inbound-configuracion", "inbound", "inbound/plantillas", "editar", "MenuInboundConfiguracion",
            Condicion: c => !c.SinConfiguracionInbound,
            RutaPorContexto: c => c.TieneAlgunRol(RolesDeGestionDocumental) ? "inbound/plantillas" : "inbound/contratos",
            ClaveRotulo: "MenuInboundConfiguracion"),
        // Mis Centros (AF-01): los Centros en los que la persona de portería opera. La portería (AF-07) cuelga de aquí.
        new("inbound-control-acceso-centros", "inbound-control-acceso", "inbound/control-acceso", "check", "MenuInboundControlAccesoCentros",
            ClaveRotulo: "MenuInboundControlAccesoCentros"),
        // Reglas de aviso (pantalla 18, CA-19). La cartera determina qué reglas se pueden modificar.
        new("inbound-reglas-aviso", "inbound-config", "inbound/reglas-aviso", "correo", "MenuInboundReglasAviso",
            ClaveRotulo: "MenuInboundReglasAviso"),
        // Gobierno de Inbound (pantalla 20, CA-21): solo el Administrador del Tenant TCE, como el resto de la configuración del Tenant.
        // shortcut: sin backend, cablear cuando entre B-36 (convalidación y Gobierno); la autorización es el rol Administrador.
        new("inbound-gobierno", "inbound-config", "inbound/gobierno", "roles", "MenuInboundGobierno",
            Condicion: c => c.TieneAlgunRol(Roles.Administrador)
                            && !CaeManager.Web.Services.PaginasExcluidasDelEncargo.RigenLasExclusiones(c.Usuario), ClaveRotulo: "MenuInboundGobierno"),

        // Inbound del Tenant TEC (la Empresa contratista que autoriza la lectura de sus documentos; demo P4, D6). Las cinco páginas
        // son solo del rol Administrador, el mismo que exige el grupo «inbound-tec», que sus enlaces heredan. No dependen de la
        // línea Inbound. Rutas y páginas: Features/Inbound/TenantTec (Requerimientos.razor, MisContratosAcceso.razor, QuienLeeMisDocumentos.razor y, del
        // control de acceso físico AF-04, Credenciales.razor con los carnés de los Trabajadores y, de AF-15b, MisIngresos.razor).
        new("inbound-requerimientos", "inbound-tec", "inbound/requerimientos", "subir", "MenuInboundRequerimientos",
            ClaveRotulo: "MenuInboundRequerimientos"),
        // Contratos de acceso (#179, maqueta A3Contratos). La entrada hereda del grupo EsTenantTecInbound y el rol Administrador.
        // Icono «adjunto», no el «solicitud» de la maqueta: lo usaba «Contratos de acceso» de Inbound y un test exige un icono propio por enlace.
        // shortcut: sin contador de contratos pendientes (la maqueta lo dibuja), no hay Query que lo dé; añadirlo cuando exista.
        new("inbound-mis-contratos-acceso", "inbound-tec", "inbound/mis-contratos-acceso", "adjunto", "MenuInboundMisContratosAcceso",
            ClaveRotulo: "MenuInboundMisContratosAcceso"),
        new("inbound-quien-lee", "inbound-tec", "inbound/quien-lee", "contacto", "MenuInboundQuienLee",
            ClaveRotulo: "MenuInboundQuienLee"),
        new("inbound-credenciales", "inbound-tec", "inbound/credenciales", "descargar", "MenuInboundCredenciales",
            ClaveRotulo: "MenuInboundCredenciales"),
        // Mis ingresos (AF-15b): las entradas y salidas de sus Trabajadores en los Centros de los Tenants TCE; MisIngresos.razor.
        new("inbound-mis-ingresos", "inbound-tec", "inbound/mis-ingresos", "agenda", "MenuInboundMisIngresos",
            ClaveRotulo: "MenuInboundMisIngresos"),

        // Alertas NO es una segunda cola de "qué hacer ahora": desde DEC-4 es la vista agregada de
        // documentación a reclamar, que conserva a propósito EstadoDocumento.Proximo.
        new("alertas", "control", "alertas", "alertas", "Alertas"),
        // Orden de Control: el del marco de Design (DDL-083): Alertas, Calendario, Reportes, Facturación.
        new("calendario", "control", "calendario", "calendario", "Calendario"),
        new("reportes", "control", "reportes", "reportes", "Reportes"),
        new("facturacion", "control", "facturacion", "facturacion", "Facturación",
            Condicion: c => c.TieneAlgunRol(RolesDeAdministracionAmpliada)),
        // Cierra Control por mandato del propietario del 2026-09-29 (salvo el enlace de equipo del Coordinador CAE, de más abajo).
        new("conectar-extension", "control", "cuenta/extension", "conectar", "Conectar extensión"),
        // Rótulo «Equipo» (entrega de Design del 2026-10-17: Usuarios, Roles y Carteras de gestores se
        // agrupan bajo «Equipo», con pestañas de sección; ver CatalogoSeccionesMenu). Lo ven dos
        // audiencias distintas y nunca a la vez, así que el rótulo no se repite ante una misma persona.
        // D-12: el Coordinador CAE gestiona su equipo en /usuarios (la página ya lo autoriza por rol,
        // Usuarios.razor) pero no ve el grupo «Administración», que es de Administrador y Dirección CAE.
        // Este enlace solo hace descubrible lo ya autorizado: misma ruta, misma autorización, ningún
        // permiso nuevo. Administrador y Dirección CAE conservan «usuarios» en Administración, y no
        // lo ven duplicado aquí.
        new("usuarios-equipo", "control", "usuarios", "equipo", "Equipo",
            Condicion: c => c.TieneAlgunRol(Roles.CoordinadorCae)
                            && !c.TieneAlgunRol(RolesDeAdministracionAmpliada)),

        // Roles, Claves API, Conexiones, Retención, Tipos de documento, Auditoría e Importación
        // viven como paneles de Configuración (DDL-078), su único punto de entrada. Usuarios se
        // queda porque Dirección CAE lo ve y Configuración es solo de Administrador; Verificación
        // en dos pasos apunta al alta personal de 2FA del propio usuario, no a la política.
        // «Equipo» (Design, 2026-10-17): la entrada lleva a Usuarios, la primera pestaña de la sección
        // Equipo (Usuarios · Roles). Mismo Id, ruta y roles de siempre: Dirección CAE sigue viendo solo esta.
        new("usuarios", "administracion", "usuarios", "usuarios", "Equipo"),
        new("configuracion", "administracion", "configuracion", "configuracion", "Configuración",
            Condicion: c => c.TieneAlgunRol(Roles.Administrador)),
        // «Auditoría» (marco de Design, DDL-083): tercera entrada de Administración. Misma ruta y misma
        // autorización de siempre (/auditoria es solo del Administrador); también sigue siendo un panel
        // de Configuración. «Verificación en dos pasos» salió del menú: en el marco es la entrada «Mi cuenta»
        // de Configuración, que ya lleva a cuenta/configurar-2fa.
        new("auditoria", "administracion", "auditoria", "auditoria", "MenuAuditoria",
            Condicion: c => c.TieneAlgunRol(Roles.Administrador), ClaveRotulo: "MenuAuditoria"),

        // Plataforma, en el orden del marco de Design: Administración de plataforma, Delegaciones, Estado
        // comercial y Estado del sistema. «Estado del sistema» NO tiene enlace: no hay pantalla que lo respalde
        // (pantalla por construir). «Conectores CAE» no está en el marco, pero es una función existente: se
        // conserva al final.
        // Solo con capacidad de plataforma: la pantalla se autoriza por capacidad y un Administrador normal no tiene nada que hacer allí.
        new("plataforma-administracion", "plataforma", "configuracion/plataforma", "plataforma", "MenuAdministracionPlataforma",
            Condicion: c => c.EsAdministradorPlataforma, ClaveRotulo: "MenuAdministracionPlataforma"),
        new("delegaciones", "plataforma", "delegaciones", "delegacion", "Delegaciones"),
        new("estado-comercial", "plataforma", "configuracion/comercial", "etiqueta", "Estado comercial"),
        new("conectores-cae", "plataforma", "plataforma/conectores-cae", "importar", "Conectores CAE"),
        // Cola de validación de contactos de seguridad (aviso de violaciones de seguridad, incremento 3a). Solo
        // con capacidad de plataforma, como «Administración de plataforma»: la autoriza la concesión
        // AdminPlataforma global en Application y en la RLS, no el rol de ningún Tenant.
        new("contactos-seguridad", "plataforma", "plataforma/contactos-seguridad", "seguridad", "MenuContactosSeguridad",
            Condicion: c => c.EsAdministradorPlataforma, ClaveRotulo: "MenuContactosSeguridad"),
    ];

    /// <summary>Las rutas del catálogo van sin la barra inicial (<c>documentos?…</c>).</summary>
    private static string RutaSinBarra(string ruta) => ruta.TrimStart('/');

    /// <summary>
    /// Opciones que la lupa encuentra dentro de las páginas del menú. Criterio de inclusión: tiene URL
    /// propia (ruta o <c>?pestana=</c>) y la misma autorización que su enlace padre o una regla del
    /// catálogo. Quedan FUERA a propósito: las pestañas de Facturación y de los detalles por registro
    /// (Proyectos, Empresas…), que se cambian en la página sin dejar rastro en la URL; y, dentro de
    /// Configuración, las entradas que tienen autoridad propia distinta del rol Administrador del hub
    /// (organización, plataforma, orden del menú y accesos a documentos sensibles).
    /// </summary>
    public static IReadOnlyList<SubopcionMenuLateral> Subopciones { get; } =
    [
        // Configuración: el hub resuelve /configuracion/{id}; los ids y las claves de rótulo son los de
        // Configuracion.razor.cs (lo vigila un test). Visibilidad = la del enlace «configuracion»
        // (rol Administrador), que es la misma [Authorize] del hub. Usuarios y Roles ya no son entradas
        // del hub (viven en la sección Equipo) y «Mi cuenta» son salidas puras: ninguna es subopción.
        new("config-api", "configuracion", "configuracion/api", "EntradaApiNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-integraciones", "configuracion", "configuracion/integraciones", "EntradaIntegracionesNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-importar", "configuracion", "configuracion/importar", "EntradaImportarNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-tipos", "configuracion", "configuracion/tipos", "EntradaTiposNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-ia", "configuracion", "configuracion/ia", "EntradaIaNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-macros", "configuracion", "configuracion/macros", "EntradaMacrosNombre", FuenteRotuloSubopcion.TextosConfiguracion,
            // Macros.razor.cs expulsa a /not-found sin Comunicaciones:Activo: mismo gate que el enlace «comunicaciones».
            Condicion: c => c.ComunicacionesActivo),
        new("config-params", "configuracion", "configuracion/params", "EntradaParamsNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-retencion", "configuracion", "configuracion/retencion", "EntradaRetencionNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-auditoria", "configuracion", "configuracion/auditoria", "EntradaAuditoriaNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-auditoria-ia", "configuracion", "configuracion/auditoria-ia", "EntradaAuditoriaIaNombre", FuenteRotuloSubopcion.TextosConfiguracion),
        new("config-automatizaciones", "configuracion", "configuracion/automatizaciones", "EntradaAutomatizacionesNombre", FuenteRotuloSubopcion.TextosConfiguracion),

        // Ids de ?pestana= de Documentos (Documentos.IdDePestanaDeUrl), que desde la PR8 del lienzo «listado sin
        // pestañas» ya no tienen barra: cada uno redirige a su sustituto (RedireccionDePestanas) con paridad de roles.
        // Los que se sustituyen por el propio listado con filtros (Plataformas CAE y Preventivo) se enlazan directos a ese
        // destino, de la misma tabla: desde dentro de /documentos la traducción del enlace sería una navegación más de la
        // página. Elegirlos aquí es elegir esos filtros, como en la barra: estando ya en /documentos se recuerdan como vista
        // (desde otra pantalla, la pieza toma la URL de llegada como línea base y no escribe). «Estado» es la propia página.
        new("documentos-plataformas", "documentos", RutaSinBarra(RedireccionDePestanas.RutaPlataformaCae), "MenuSubDocumentosPlataformas", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(RolesDeGestionDocumental)),
        new("documentos-reclamaciones", "documentos", "documentos?pestana=reclamaciones", "MenuSubDocumentosReclamaciones", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(RolesDeGestionDocumental)),
        new("documentos-preventivo", "documentos", RutaSinBarra(RedireccionDePestanas.RutaPreventivo), "MenuSubDocumentosPreventivo", FuenteRotuloSubopcion.TextosComunes),
        new("documentos-revision-ia", "documentos", "documentos?pestana=revision-ia", "MenuSubDocumentosRevisionIa", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(RolesDeGestionDocumental)),
        // Plantillas e Incidencias ya son entradas del menú (id «plantillas» e «incidencias»): la lupa las encuentra por su enlace
        // y no se repiten aquí como subopción.

        // Pestañas de sección sin entrada propia en el menú (entrega de Design del 2026-10-17): la lupa sigue
        // encontrando Usuarios y Roles. Mismos roles que la pestaña y que su pantalla
        // (CatalogoSeccionesMenu); Roles tampoco se ofrece a quien administra por un Encargo no pleno.
        new("equipo-usuarios", "usuarios", "usuarios", "SeccionUsuarios", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeUsuarios)),
        // Apartados de «Configuración» de la validación de contratistas: la lupa los sigue encontrando.
        new("inbound-config-requisitos", "inbound-configuracion", "inbound/plantillas", "SeccionRequisitos", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeRevisionIa)),
        new("inbound-config-contratos", "inbound-configuracion", "inbound/contratos", "SeccionContratosAcceso", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeIncidencias)),
        new("inbound-config-trabajadores", "inbound-configuracion", "inbound/trabajadores", "SeccionTrabajadoresValidacion", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeRevisionIa)),
        new("inbound-config-centros", "inbound-configuracion", "inbound/centros", "SeccionCentrosValidacion", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeIncidencias)),
        new("inbound-config-empresas-contratistas", "inbound-configuracion", "inbound/empresas-contratistas", "SeccionEmpresasContratistas", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeIncidencias)),
        new("equipo-roles", "usuarios", "roles", "SeccionRoles", FuenteRotuloSubopcion.TextosComunes,
            Condicion: c => c.TieneAlgunRol(CatalogoSeccionesMenu.RolesDeRoles)
                            && !CaeManager.Web.Services.PaginasExcluidasDelEncargo.RigenLasExclusiones(c.Usuario)),
    ];

    /// <summary>Una subopción visible con el enlace padre bajo el que se muestra.</summary>
    public sealed record SubopcionVisible(SubopcionMenuLateral Subopcion, EnlaceMenuLateral Enlace);

    /// <summary>
    /// Las subopciones que <paramref name="contexto"/> puede ver: solo las de un enlace que ya está en
    /// <paramref name="visibles"/> (mismos grupo y condición del catálogo) y que cumplen su propia
    /// condición. Nunca añade un destino que el menú no ofrecería ya.
    /// </summary>
    public static IReadOnlyList<SubopcionVisible> SubopcionesVisibles(
        ContextoMenuLateral contexto, IReadOnlyList<GrupoVisible> visibles)
    {
        var enlaces = visibles.SelectMany(g => g.Enlaces).ToDictionary(e => e.Id);
        return Subopciones
            .Where(s => enlaces.ContainsKey(s.EnlaceId) && (s.Condicion?.Invoke(contexto) ?? true))
            .Select(s => new SubopcionVisible(s, enlaces[s.EnlaceId]))
            .ToList();
    }

    /// <summary>Un grupo visible con sus enlaces visibles, en el orden en que se pintan.</summary>
    public sealed record GrupoVisible(GrupoMenuLateral Grupo, IReadOnlyList<EnlaceMenuLateral> Enlaces);

    /// <summary>
    /// Los grupos y enlaces que <paramref name="contexto"/> puede ver, en el orden global guardado
    /// por el Actor de Plataforma TALVEG (o en el del catálogo si no hay ninguno). Un enlace solo
    /// se ve si se ve su grupo y cumple su propia condición: el orden nunca añade nada, solo
    /// recoloca lo que el rol ya permitía ver.
    /// </summary>
    public static IReadOnlyList<GrupoVisible> Visibles(
        ContextoMenuLateral contexto,
        IReadOnlyList<string>? ordenGrupos = null,
        IReadOnlyList<string>? ordenEnlaces = null)
    {
        var enlaces = Reconciliar(Enlaces, e => e.Id, ordenEnlaces);

        return Reconciliar(Grupos, g => g.Id, OrdenGuardadoDeGrupos(ordenGrupos))
            .Where(g => g.Visible(contexto))
            .Select(g => new GrupoVisible(g, enlaces
                .Where(e => e.GrupoId == g.Id && (e.Condicion?.Invoke(contexto) ?? true))
                .ToList()))
            .ToList();
    }

    /// <summary>
    /// Los rótulos separadores de línea (D-2): para cada grupo que abre un tramo de su línea, la línea cuyo rótulo
    /// («Acredita», «Valida») se pinta justo antes. Solo hay rótulos cuando <paramref name="visibles"/>
    /// enseña grupos con enlaces de las DOS líneas; con una sola el menú queda como si los rótulos no existieran.
    /// Se rotula cada cambio de línea en el orden pintado (con el orden por defecto, un rótulo por línea; si el
    /// orden guardado por el Actor de Plataforma TALVEG las intercala, el rótulo se repite en vez de mentir sobre
    /// qué línea es cada grupo). El primer grupo sin línea (Dashboards, Administración, Plataforma) que sigue a un tramo con
    /// rótulo lleva <see cref="LineaMenu.SinLinea"/>: no es un rótulo sino el cierre del tramo, para que no parezca
    /// parte de Inbound. Los grupos sin línea previos a todo tramo (Inicio) no llevan nada.
    /// </summary>
    /// <returns>Id del grupo → línea que lo precede con rótulo, o <see cref="LineaMenu.SinLinea"/> si lo que lo precede
    /// es el cierre de un tramo. Vacío si no hay dos líneas.</returns>
    public static IReadOnlyDictionary<string, LineaMenu> RotulosDeLinea(IReadOnlyList<GrupoVisible> visibles)
    {
        var pintados = visibles.Where(g => g.Enlaces.Count > 0).ToList();
        var rotulos = new Dictionary<string, LineaMenu>();
        if (pintados.Where(g => g.Grupo.Linea != LineaMenu.SinLinea).Select(g => g.Grupo.Linea).Distinct().Count() < 2)
            return rotulos;

        var anterior = LineaMenu.SinLinea;
        foreach (var g in pintados)
        {
            if (g.Grupo.Linea != anterior)
                rotulos[g.Grupo.Id] = g.Grupo.Linea;
            anterior = g.Grupo.Linea;
        }

        return rotulos;
    }

    /// <summary>
    /// El orden de grupos guardado, con «Inicio» en su sitio. Un orden guardado cuando Inicio aún era un enlace de «Dashboards» no
    /// nombra su grupo, y <see cref="Reconciliar{T}"/> lo mandaría al final del menú, debajo de Plataforma: hereda el puesto de
    /// Dashboards, justo delante. Si el orden ya lo nombra, o no nombra Dashboards, queda como está.
    /// </summary>
    public static IReadOnlyList<string>? OrdenGuardadoDeGrupos(IReadOnlyList<string>? guardado)
    {
        if (guardado is null || guardado.Contains(GrupoInicio) || !guardado.Contains(GrupoDashboards))
            return guardado;

        var puesto = guardado.TakeWhile(id => id != GrupoDashboards).Count();
        return [.. guardado.Take(puesto), GrupoInicio, .. guardado.Skip(puesto)];
    }

    /// <summary>
    /// Reconciliación del orden guardado con el catálogo actual (decisión del 2026-09-23): lo que
    /// está guardado va primero y en ese orden; lo que el catálogo tiene y el orden no nombra
    /// (un grupo o enlace nuevo) va al final, en el orden por defecto; un identificador guardado
    /// que ya no existe se ignora. Sin orden guardado, el catálogo tal cual.
    ///
    /// <para>
    /// Los enlaces se reordenan como una lista plana: como cada enlace pertenece a un único grupo,
    /// su posición relativa dentro del grupo es la que manda, y cambiar de grupo es imposible por
    /// construcción.
    /// </para>
    /// </summary>
    public static IReadOnlyList<T> Reconciliar<T>(
        IReadOnlyList<T> catalogo, Func<T, string> id, IReadOnlyList<string>? orden)
    {
        if (orden is null || orden.Count == 0)
            return catalogo;

        var posicion = new Dictionary<string, int>(StringComparer.Ordinal);
        // Nulos y repetidos no los deja entrar el dominio, pero la fila solo se valida al escribir:
        // una fila tocada por SQL no puede tumbar el menú de todos los Tenants.
        foreach (var identificador in orden)
            if (identificador is not null)
                posicion.TryAdd(identificador, posicion.Count);

        // OrderBy es estable: entre los que no están guardados se conserva el orden del catálogo.
        return catalogo
            .OrderBy(item => posicion.TryGetValue(id(item), out var p) ? p : int.MaxValue)
            .ToList();
    }
}
