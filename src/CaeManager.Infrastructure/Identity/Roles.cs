namespace CaeManager.Infrastructure.Identity;

/// <summary>
/// Roles del sistema, jerarquía de mayor a menor alcance: Administrador y
/// DireccionCae ven todo el negocio; CoordinadorCae ve la cartera de los
/// GestorCae que tiene asignados (ver AsignarCoordinadorCommand, futuro);
/// GestorCae ve el Tenant entero en el que tiene una Asignación de Cartera
/// (siempre el Tenant entero: D-7, 2026-10-02; Empresa.EjecutivoUsuarioId es solo
/// la referencia de un Cliente empresarial y no concede alcance); Consulta ve todo en solo lectura; Cliente
/// ve únicamente su propio Cliente (ApplicationUser.ClienteId) en solo
/// lectura. El código de cada constante es el nombre real guardado en
/// AspNetRoles — estable aunque el nombre visible cambie (ver
/// <see cref="NombreVisible"/>), para no invalidar asignaciones ya hechas.
/// CoordinadorCae y GestorCae se llamaban "Supervisor" y "EjecutivoCae" en
/// versiones anteriores — ver migración AgregarRolesJerarquia.
/// </summary>
public static class Roles
{
    public const string Administrador = "Administrador";
    public const string DireccionCae = "DireccionCae";
    public const string CoordinadorCae = "CoordinadorCae";
    public const string GestorCae = "GestorCae";
    public const string Consulta = "Consulta";
    public const string Cliente = "Cliente";

    /// <summary>
    /// Control de acceso (AF-01 del plan de control de acceso físico, D-12): la persona de portería del Tenant TCE. No escribe
    /// (fuera de <see cref="ConEscrituraCsv"/>) salvo los comandos marcados <c>IComandoDeControlAcceso</c> —registrar una entrada
    /// o una salida, decisión del 2026-11-23—, no lee contratos, documentos ni validación (sin <c>LeerInbound</c>) y solo
    /// opera los Centros que el Gestor CAE le asigna (<c>UsuarioControlAccesoCentro</c>). Pasa los comandos de autoservicio
    /// como cualquier rol reconocido. No es un rol de alcance total ni de Operación: su alcance de datos de cartera es ninguno.
    /// </summary>
    public const string ControlAcceso = "ControlAcceso";

    public static readonly IReadOnlyList<string> Todos =
        [Administrador, DireccionCae, CoordinadorCae, GestorCae, Consulta, Cliente, ControlAcceso];

    /// <summary>
    /// Roles que pueden crear, editar y eliminar, separados por coma para un
    /// <c>AuthorizeView Roles=</c>. La UI decide con esto qué disparadores de
    /// escritura ofrece; quien decide de verdad es
    /// <c>AutorizacionEscrituraBehavior</c>, que repite esta lista a propósito
    /// (Application no puede referenciar Infrastructure.Identity). Que las dos
    /// no diverjan lo vigila <c>RolesConEscrituraParidadTests</c>: una UI que
    /// ofrece lo que el behavior va a denegar es justo el defecto que esta lista
    /// existe para evitar.
    /// </summary>
    public const string ConEscrituraCsv = $"{Administrador},{DireccionCae},{CoordinadorCae},{GestorCae}";

    /// <summary>
    /// Roles que pueden ejecutar cargas masivas del Importador (decisión de Chris, 2026-11-01): Administrador, y como
    /// nivel mínimo dentro del Tenant el Coordinador CAE, con la Dirección CAE por estar por encima. El Gestor CAE no:
    /// conserva la escritura unitaria y la entrada de Importación no se le ofrece. Quien decide de verdad es
    /// <c>IAutorizacionEscrituraEfectiva.ObtenerAutoridadCargaMasivaAsync</c>, que repite esta lista (Application no
    /// puede referenciar Infrastructure.Identity); lo vigila <c>RolesConEscrituraParidadTests (Cada_rol_del_sistema_carga_masivamente_…)</c>.
    /// </summary>
    public const string ConCargaMasivaCsv = $"{Administrador},{DireccionCae},{CoordinadorCae}";

    private static readonly IReadOnlyDictionary<string, string> NombresVisibles = new Dictionary<string, string>
    {
        [Administrador] = "Administrador",
        [DireccionCae] = "Dirección CAE",
        [CoordinadorCae] = "Coordinador CAE",
        [GestorCae] = "Gestor CAE",
        [Consulta] = "Consulta",
        [Cliente] = "Usuario de Cliente",
        [ControlAcceso] = "Control de acceso"
    };

    /// <summary>Etiqueta en español para mostrar en la UI — el código interno nunca se muestra tal cual.</summary>
    public static string NombreVisible(string codigo) => NombresVisibles.GetValueOrDefault(codigo, codigo);

    /// <summary>
    /// Si el rol alcanza toda la organización por sí mismo, sin depender de
    /// ninguna Asignación de Cartera. Consulta entra: ve todo, aunque sea en
    /// solo lectura — alcance y autoridad son ejes distintos.
    ///
    /// <para>
    /// Vive aquí y no en <c>AlcanceDatosService</c> porque hay dos lectores con
    /// preguntas simétricas: aquel resuelve el alcance de quien MIRA (y
    /// restringe datos con él), y la lista de /usuarios lo pinta para OTROS. Con
    /// la condición escrita dos veces, añadir un rol de alcance total dejaba una
    /// de las dos en silencio: la pantalla diría "sin cartera" de alguien que ve
    /// todo, y nada se pondría rojo.
    /// </para>
    ///
    /// <para>
    /// <b>Alcance total NO es privilegio de plataforma</b>: aquí solo se decide
    /// por rol de negocio. Las capacidades SoporteLectura y BreakGlass abren el
    /// contexto por otra vía y se resuelven antes que el rol — ver
    /// <c>AlcanceDatosService.TieneAccesoTotalAsync</c>, que consulta el plano 3
    /// primero justamente porque una sesión privilegiada no tiene rol.
    /// </para>
    /// </summary>
    public static bool AlcanzaTodaLaOrganizacion(string? codigo) =>
        codigo is Administrador or DireccionCae or Consulta;
}
