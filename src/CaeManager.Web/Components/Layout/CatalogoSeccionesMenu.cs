using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Una pestaña de sección: una pantalla que cuelga de una entrada del menú lateral y se alcanza desde la
/// barra de 48 px bajo la cabecera (<c>BarraSeccion</c>), no desde el menú.
/// </summary>
/// <param name="Id">Identificador estable.</param>
/// <param name="ClaveRotulo">Clave del rótulo en <c>TextosComunes</c>: la barra se pinta en cada idioma.</param>
/// <param name="Ruta">Destino relativo a la base (con su <c>?pestana=</c> si lo lleva).</param>
/// <param name="Roles">
/// Quién ve la pestaña: los mismos roles que la autorización de la pantalla de destino (un test lo
/// compara con su <c>[Authorize]</c>). Solo decide qué pestañas se pintan: la pantalla se autoriza
/// por su cuenta y una pestaña nunca concede nada.
/// </param>
/// <param name="EstaActiva">Si la ruta actual (sin query, sin barras) y su <c>?pestana=</c> son de esta pestaña.</param>
/// <param name="Pagina">
/// La pantalla de destino cuando es una página propia de Administrador que el Encargo de administración no
/// pleno no abre (<see cref="PaginasExcluidasDelEncargo"/>): quien administra por ese encargo no ve la
/// pestaña, porque la pantalla se la negaría. Solo puede ocultar, nunca mostrar.
/// </param>
/// <param name="ClaveDescripcion">Línea de ayuda bajo el rótulo; solo la pinta el panel lateral.</param>
/// <param name="ClaveGrupo">Encabezado bajo el que se agrupa en el panel lateral.</param>
public sealed record PestanaSeccionMenu(
    string Id,
    string ClaveRotulo,
    string Ruta,
    string Roles,
    Func<string, string?, bool> EstaActiva,
    Type? Pagina = null,
    string? ClaveDescripcion = null,
    string? ClaveGrupo = null);

/// <summary>
/// Una sección con pestañas (entrega de Design del 2026-10-17, <c>SECC</c> de <c>marco-talveg.js</c>):
/// varias pantallas bajo una sola entrada del menú lateral.
/// </summary>
/// <param name="EnlaceId">La entrada del menú lateral bajo la que vive; de ella salen el grupo y las migas.</param>
/// <param name="ConPanel">
/// La sección se pinta como panel lateral junto al contenido (<c>PanelConfiguracion</c>) y no como barra bajo la
/// cabecera; en las migas su nivel no es un enlace, porque no tiene una pantalla propia que abran todos sus roles.
/// </param>
public sealed record SeccionMenu(
    string Id,
    string ClaveRotulo,
    string EnlaceId,
    IReadOnlyList<PestanaSeccionMenu> Pestanas,
    bool ConPanel = false);

/// <summary>Una sección con las pestañas que ve quien mira, y cuál es la actual.</summary>
public sealed record SeccionVisible(SeccionMenu Seccion, IReadOnlyList<PestanaVisible> Pestanas);

public sealed record PestanaVisible(PestanaSeccionMenu Pestana, bool Activa);

/// <summary>
/// Catálogo de las secciones con pestañas. Solo lista pantallas que existen: una pestaña a una pantalla
/// que no existe es peor que no tener la pestaña. Por eso <b>«Carteras de gestores»</b> (pestaña de Equipo en
/// el diseño) no está todavía: hoy la Asignación de Cartera se gestiona dentro de Usuarios y no hay
/// pantalla propia. Se añade aquí cuando exista.
/// </summary>
public static class CatalogoSeccionesMenu
{
    // Cada constante es la de la pantalla de destino; SeccionesMenuAutorizacionTests la compara con su
    // [Authorize(Roles = …)]. Una pestaña no puede ofrecer un destino que la pantalla niega.
    internal const string RolesDeIncidencias =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae},{Roles.Consulta}";

    internal const string RolesDeRevisionIa =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae}";

    internal const string RolesDeUsuarios = $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae}";

    internal const string RolesDeRoles = Roles.Administrador;

    /// <summary>
    /// Todos los roles con menú completo y el rol Cliente: «Todos los documentos» es la propia pantalla
    /// Documentos (<c>[Authorize]</c> sin roles); la barra solo se pinta con dos pestañas visibles o más.
    /// </summary>
    private static readonly string RolesDeDocumentos =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae},{Roles.Consulta},{Roles.Cliente}";

    private const string PestanaRevisionIa = "revision-ia";

    /// <summary>Id de la sección Documentos: ya no tiene barra de pestañas (PR8); <c>BarraSeccion</c> no la pinta y el catálogo solo sirve a migas y menú lateral.</summary>
    internal const string IdSeccionDocumentos = "documentos";

    /// <summary>Id de la sección «Configuración» de la validación de contratistas: panel lateral, no barra.</summary>
    internal const string IdSeccionConfiguracionValidacion = "configuracion-validacion";

    private static bool EsRuta(string ruta, string destino) =>
        ruta.Equals(destino, StringComparison.OrdinalIgnoreCase)
        || ruta.StartsWith(destino + "/", StringComparison.OrdinalIgnoreCase);

    private static bool EsRevisionIa(string ruta, string? pestana) =>
        ruta.Equals("documentos/revision-ia", StringComparison.OrdinalIgnoreCase)
        || (ruta.Equals("documentos", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(pestana, PestanaRevisionIa, StringComparison.OrdinalIgnoreCase)
                // Alias que Documentos acepta si se escribe a mano (Documentos.IdDePestanaDeUrl).
                || string.Equals(pestana, "revision", StringComparison.OrdinalIgnoreCase)));

    public static IReadOnlyList<SeccionMenu> Secciones { get; } =
    [
        // «Todos los documentos» es la pantalla Documentos tal cual, sin barra de pestañas desde la PR8 del lienzo «Documentos ·
        // listado sin pestañas»: lo que eran sus pestañas internas son filtros del listado o pantallas propias, y cada Id de
        // `?pestana=` se conserva como redirección (RedireccionDePestanas). Revisión IA es una pantalla propia de esta sección,
        // /documentos/revision-ia (D-49); /documentos?pestana=revision-ia redirige a ella para enlaces guardados. Incidencias ya
        // NO es de esta sección: tiene su entrada propia en Operación (CatalogoMenuLateral, P-6 y D-1), con sus propias migas.
        // BarraSeccion NO pinta esta sección en ninguna ruta y ninguna otra barra la sustituye.
        // Este catálogo sigue sirviendo a las migas y al menú lateral (qué pantalla es de qué sección).
        new(IdSeccionDocumentos, "SeccionDocumentos", "documentos",
        [
            new("documentos-todos", "SeccionTodosLosDocumentos", "documentos", RolesDeDocumentos,
                (ruta, pestana) => ruta.Equals("documentos", StringComparison.OrdinalIgnoreCase) && !EsRevisionIa(ruta, pestana)),
            new("documentos-revision-ia", "MenuSubDocumentosRevisionIa", "documentos/revision-ia", RolesDeRevisionIa,
                EsRevisionIa),
        ]),

        // «Configuración» de la validación de contratistas (lienzo «Inbound · Configuración», 2026-12-24): reúne bajo una
        // sola entrada del menú lo que se pide, para qué contratos y en qué Centros, y quién entra. Cada apartado lleva
        // los roles de su pantalla. «Usuarios» nunca queda activo aquí: al abrirlo se está en la sección Equipo.
        new(IdSeccionConfiguracionValidacion, "SeccionConfiguracionValidacion", "inbound-configuracion",
        [
            new("configuracion-requisitos", "SeccionRequisitos", "inbound/plantillas", RolesDeRevisionIa,
                (ruta, _) => EsRuta(ruta, "inbound/plantillas"),
                ClaveDescripcion: "SeccionRequisitosDescripcion", ClaveGrupo: "SeccionGrupoQueSePide"),
            new("configuracion-contratos", "SeccionContratosAcceso", "inbound/contratos", RolesDeIncidencias,
                (ruta, _) => EsRuta(ruta, "inbound/contratos"),
                ClaveDescripcion: "SeccionContratosAccesoDescripcion", ClaveGrupo: "SeccionGrupoQueSePide"),
            new("configuracion-trabajadores", "SeccionTrabajadoresValidacion", "inbound/trabajadores", RolesDeRevisionIa,
                (ruta, _) => EsRuta(ruta, "inbound/trabajadores"),
                ClaveDescripcion: "SeccionTrabajadoresValidacionDescripcion", ClaveGrupo: "SeccionGrupoQueSePide"),
            new("configuracion-centros", "SeccionCentrosValidacion", "inbound/centros", RolesDeIncidencias,
                (ruta, _) => EsRuta(ruta, "inbound/centros"),
                ClaveDescripcion: "SeccionCentrosValidacionDescripcion", ClaveGrupo: "SeccionGrupoQueSePide"),
            new("configuracion-empresas-contratistas", "SeccionEmpresasContratistas", "inbound/empresas-contratistas", RolesDeIncidencias,
                (ruta, _) => EsRuta(ruta, "inbound/empresas-contratistas"),
                ClaveDescripcion: "SeccionEmpresasContratistasDescripcion", ClaveGrupo: "SeccionGrupoQueSePide"),
            new("configuracion-usuarios", "SeccionUsuarios", "usuarios", RolesDeUsuarios,
                (_, _) => false,
                ClaveDescripcion: "SeccionUsuariosDescripcion", ClaveGrupo: "SeccionGrupoQuienEntra"),
        ], ConPanel: true),

        // Equipo: Usuarios y Roles. El enlace del menú es «usuarios» (Administración) o «usuarios-equipo»
        // (Coordinador CAE); la sección cuelga del primero, que es el que da el grupo a las migas.
        new("equipo", "SeccionEquipo", "usuarios",
        [
            new("equipo-usuarios", "SeccionUsuarios", "usuarios", RolesDeUsuarios,
                (ruta, _) => EsRuta(ruta, "usuarios")),
            new("equipo-roles", "SeccionRoles", "roles", RolesDeRoles,
                (ruta, _) => EsRuta(ruta, "roles"), typeof(Features.GestionRoles.Pages.Roles)),
        ]),
    ];

    /// <summary>
    /// La sección a la que pertenece la ruta actual, con las pestañas que <paramref name="contexto"/> puede
    /// ver. <c>null</c> si la ruta no es de ninguna sección o si quedan menos de dos pestañas visibles (una
    /// barra de una sola pestaña no lleva a ninguna parte).
    /// </summary>
    /// <param name="ruta">Ruta relativa a la base, sin query ni barras de los extremos.</param>
    /// <param name="pestana">Valor de <c>?pestana=</c>, si lo hay.</param>
    public static SeccionVisible? Resolver(string ruta, string? pestana, ContextoMenuLateral contexto)
    {
        var seccion = SeccionDe(ruta, pestana);
        if (seccion is null || (seccion.Id == IdSeccionConfiguracionValidacion && contexto.SinConfiguracionInbound))
            return null;

        var visibles = seccion.Pestanas
            .Where(p => contexto.TieneAlgunRol(p.Roles))
            .Where(p => !PaginasExcluidasDelEncargo.RigenLasExclusiones(contexto.Usuario) || !PaginasExcluidasDelEncargo.Contiene(p.Pagina))
            .Select(p => new PestanaVisible(p, p.EstaActiva(ruta, pestana)))
            .ToList();

        return visibles.Count >= 2 ? new SeccionVisible(seccion, visibles) : null;
    }

    /// <summary>La sección y la pestaña de la ruta actual, vea quien vea la barra (para las migas).</summary>
    public static (SeccionMenu Seccion, PestanaSeccionMenu Pestana)? PestanaDe(string ruta, string? pestana)
    {
        foreach (var seccion in Secciones)
            foreach (var p in seccion.Pestanas)
                if (p.EstaActiva(ruta, pestana)) return (seccion, p);
        return null;
    }

    private static SeccionMenu? SeccionDe(string ruta, string? pestana) => PestanaDe(ruta, pestana)?.Seccion;
}
