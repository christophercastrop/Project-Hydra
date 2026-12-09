using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El enforcement de solo lectura del plano 3 se aplica en
/// <c>TenantRlsConnectionInterceptor</c>, al abrir la conexión. Toda su
/// garantía descansa en una premisa: que <b>no exista otra forma</b> de llegar a
/// la base de datos. Una conexión abierta al margen de EF no pasa por ningún
/// interceptor, así que no lleva ni el <c>SET ROLE</c> del rol de soporte ni el
/// <c>app.tenant_id</c> del que dependen las políticas de RLS — una sesión de
/// soporte que llegara por ahí escribiría, y además vería todos los tenants.
///
/// La premisa se comprobó a mano al construir F2b-3 y era cierta. Este test la
/// mantiene cierta: una conexión nueva abierta por fuera hace fallar el build en
/// vez de desarmar el control en silencio.
///
/// Mismo mecanismo de ratchet por texto que
/// <see cref="AccesoRestringidoACatalogosDeAsignacionTests"/>: son llamadas, no
/// dependencias de tipo, así que la reflexión sobre el ensamblado no las ve.
/// </summary>
public class ConexionesFueraDelInterceptorTests
{
    /// <summary>
    /// Las formas de conseguir una conexión sin pasar por EF.
    ///
    /// <para>
    /// La primera versión de este patrón vigilaba un constructor concreto y dos
    /// nombres de tipo. Dos formas triviales la esquivaban compilando,
    /// demostradas por mutación: el constructor <b>cualificado</b> (que no casa
    /// con un patrón escrito sin el prefijo del espacio de nombres) y la
    /// <b>fábrica estática</b> de la fuente de datos (que no es el Builder).
    /// Las dos abren una conexión real, sin <c>app.tenant_id</c> y sin el
    /// <c>SET ROLE</c> de solo lectura.
    /// </para>
    ///
    /// <para>
    /// Vigilar un constructor medía una propiedad más estrecha que la que este
    /// ratchet promete, que es <b>que no haya otra forma de llegar a la base de
    /// datos</b>. Ahora se vigila el tipo entero de la fuente de datos —cubre el
    /// Builder, la fábrica estática y una fuente inyectada—, el constructor con
    /// o sin cualificar, y los dos verbos que devuelven una conexión viva, que
    /// es por donde se escaparía una fuente que llegara por inyección sin que
    /// su tipo se nombre nunca en el fichero.
    /// </para>
    /// </summary>
    private static readonly Regex PatronConexionCruda = new(
        @"new\s+(?:Npgsql\.)?NpgsqlConnection\b|\bNpgsqlDataSource\b|\bGetDbConnection\s*\("
        + @"|\bOpenConnectionAsync\s*\(|\bCreateConnection\s*\(",
        RegexOptions.Compiled);

    /// <summary>
    /// Los únicos sitios que abren una conexión por su cuenta, con lo que hace
    /// cada uno y por qué no rompe la premisa.
    /// </summary>
    private static readonly HashSet<string> ArchivosAutorizados =
    [
        // Elección de líder para trabajos de fondo: pide un advisory lock
        // (pg_try_advisory_lock) y nada más. No lee ni escribe ninguna tabla,
        // así que no hay filas que aislar ni escritura que impedir. Corre en un
        // servicio de fondo, sin petición ni usuario en juego.
        "src/CaeManager.Infrastructure/Coordinacion/EleccionLiderPostgresService.cs",

        // P1-M2: particiones mensuales futuras de la auditoría. Solo llama a
        // app_asegurar_particiones_eventos (SECURITY DEFINER, sin nombres ni
        // SQL del llamador), que no devuelve filas de ningún Tenant: dos
        // recuentos. No hay filas que aislar; corre en un servicio de fondo.
        "src/CaeManager.Infrastructure/Auditing/ParticionesEventosHostedService.cs",

        // P1-M3: transición del historial de migraciones a la línea base
        // compactada. La abre el migrador con la cadena propietaria, antes de
        // MigrateAsync; solo lee y reescribe __EFMigrationsHistory, que no es
        // de ningún Tenant, así que no hay filas que aislar.
        "src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs",

        // Comprobación de arranque de que la identidad de conexión del tráfico
        // está sometida a RLS. No lee ninguna tabla de negocio: solo
        // current_user, sus atributos en pg_roles y si es propietaria de alguna
        // tabla con RLS — metadatos de la sesión, no filas que aislar, así que
        // no hay nada que app.tenant_id pudiera filtrar.
        //
        // Y el SET ROLE de soporte sería justamente lo que la invalidaría:
        // adoptar otro rol cambia current_user, de modo que la comprobación
        // mediría la identidad adoptada en vez de aquella con la que la
        // aplicación autentica, que es la única que decide si PostgreSQL aplica
        // las políticas. Pasar por el interceptor no la haría más segura: la
        // dejaría ciega a lo que existe para observar.
        "src/CaeManager.Infrastructure/Persistence/VerificacionIdentidadDeRuntime.cs",

        // (Aquí vivía VerificacionRolRuntimeHostedService, del Módulo 8, que
        // comprobaba lo mismo que la entrada de arriba. Retirado de acuerdo con
        // esa sesión: con las dos montadas, la de arriba aborta el arranque en
        // el scope de Program.cs antes de que el host levante los hosted
        // services, así que el aviso de aquella no llegaba a emitirse nunca.
        // Lo que sí se conservó de su diseño es el aviso ruidoso al degradar,
        // ahora en Program.cs.)

        // PD-A3: NO abre una conexión nueva al margen de EF — usa
        // contexto.Database.GetDbConnection(), la MISMA conexión que EF ya
        // abrió a través de TenantRlsConnectionInterceptor y que ya lleva
        // app.tenant_id fijado. Lo único que ejecuta aquí es SET ROLE, para
        // mover esa conexión entre cae_app_soporte y cae_app_aprovisionamiento
        // dentro de un AmbitoEscrituraPrivilegiada ya abierto — el mismo SET
        // ROLE que el propio interceptor ejecuta en su ciclo normal de
        // apertura, solo que aquí puede hacer falta a mitad de request si la
        // conexión ya estaba abierta cuando el ámbito se establece.
        "src/CaeManager.Infrastructure/Plataforma/ElevacionEscrituraPrivilegiada.cs",

        // TenantSelladoInterceptor: mismo patrón que
        // ElevacionEscrituraPrivilegiada.cs de arriba — NO abre ninguna
        // conexión: usa contexto.Database.GetDbConnection() (la MISMA conexión
        // que TenantRlsConnectionInterceptor ya abrió) solo para devolverle,
        // al terminar el lote, el app.tenant_id y el app.contexto que tenía
        // antes; si está cerrada no hace nada. El movimiento al TenantId
        // PROPIETARIO de la cuenta de una fila de auditoría de Identity (sin
        // sesión, o un Workspace operativo derivado seleccionado) se hace sobre
        // la conexión del primer comando de SaveChanges del propio lote
        // (command.Connection), ya dentro de su ámbito transaccional: el BEGIN o
        // el punto de guardado del lote solo abren ese ámbito.
        "src/CaeManager.Infrastructure/MultiTenancy/TenantSelladoInterceptor.cs",

        // P6: ClaveContextoRls registra la clave del contexto RLS firmado con
        // la cadena PROPIETARIA (el migrador en staging y producción; el
        // registro de respaldo de FirmanteContextoRls en desarrollo y tests), a
        // propósito fuera de EF y del interceptor: es la única identidad que
        // puede escribir en app_privado.claves_contexto, y la conexión solo toca
        // esa tabla (INSERT de la clave nueva y DELETE de las caducadas). No lee
        // ni escribe filas de ningún Tenant, así que no hay nada que aislar; y
        // pasar por el interceptor sería circular: el interceptor necesita la
        // clave para firmar la conexión que abre.
        "src/CaeManager.Infrastructure/Persistence/ContextoRls/ClaveContextoRls.cs",

        // P6: el /salud de la clave abre una conexión de TRÁFICO cruda y solo
        // llama a app_claves_contexto_protegidas(), que devuelve la clave
        // cifrada. No lee filas de ningún Tenant; por el interceptor no
        // serviría, porque comprobaría la clave usándola para firmar.
        "src/CaeManager.Infrastructure/Persistence/ContextoRls/ClaveContextoRlsHealthCheck.cs",

    ];

    // La apertura pasa por EF y su interceptor. La referencia a su conexión sirve para descartar la sesión física
    // si falla la liberación del cerrojo; todas las demás coincidencias del fichero se inspeccionan.
    private const string RutaCerrojo = "src/CaeManager.Infrastructure/Persistence/CerrojoFechasDocumento.cs";
    private const string ReferenciaDeEf = "var conexion = (NpgsqlConnection)contexto.Database.GetDbConnection();";
    private const string AperturaDeEf = "await contexto.Database.OpenConnectionAsync(ct);";
    private static readonly string[] UsosDeLimpieza =
    [
        ReferenciaDeEf,
        "if (conexion.State == ConnectionState.Open)",
        "NpgsqlConnection.ClearPool(conexion);",
        "await conexion.CloseAsync();",
    ];

    private static bool EsInvocacionDeclarada(string ruta, string linea) =>
        ruta == RutaCerrojo && linea.Trim() is ReferenciaDeEf or AperturaDeEf;

    private static IEnumerable<string> AccesosSinDeclarar(string ruta, IEnumerable<string> lineas) =>
        lineas.Where(l => PatronConexionCruda.IsMatch(l) && !EsInvocacionDeclarada(ruta, l));

    private static IEnumerable<string> UsosDeLaReferencia(string codigo)
    {
        var arbol = CSharpSyntaxTree.ParseText(codigo);
        var lineas = arbol.GetText().Lines;
        return arbol.GetRoot().DescendantTokens()
            .Where(t => t.RawKind == (int)SyntaxKind.IdentifierToken && t.ValueText == "conexion")
            .Select(t => lineas.GetLineFromPosition(t.SpanStart).ToString().Trim());
    }

    [Fact]
    public void Solo_los_puntos_autorizados_abren_conexiones_al_margen_de_EF()
    {
        var raiz = RaizDelRepositorio();
        var carpetas = new[] { "src/CaeManager.Application", "src/CaeManager.Infrastructure", "src/CaeManager.Web" };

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

                if (AccesosSinDeclarar(rutaRelativa, File.ReadLines(archivo)).Any())
                    infractores.Add(rutaRelativa);
            }
        }

        string.Join(Environment.NewLine, infractores.OrderBy(x => x)).Should().BeEmpty(
            "una conexión abierta fuera de EF no pasa por TenantRlsConnectionInterceptor, así que no lleva " +
            "app.tenant_id (y RLS no la filtra) ni el SET ROLE de solo lectura (y una sesión de soporte podría " +
            "escribir por ahí); si el acceso está justificado, añádelo a ArchivosAutorizados en este mismo commit " +
            "explicando qué toca y por qué no necesita ninguna de las dos cosas");
    }

    /// <summary>
    /// Guarda del propio test: si el patrón dejara de encontrar los accesos ya
    /// conocidos, estaría vigilando algo que ya no existe.
    /// </summary>
    [Fact]
    public void Hay_accesos_autorizados_que_inspeccionar()
    {
        var raiz = RaizDelRepositorio();

        var encontrados = ArchivosAutorizados.Count(ruta =>
        {
            var archivo = Path.Combine(raiz, ruta.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(archivo) && File.ReadLines(archivo).Any(l => PatronConexionCruda.IsMatch(l));
        });

        encontrados.Should().Be(ArchivosAutorizados.Count,
            "cada archivo de la lista tiene que seguir abriendo una conexión cruda; si ya no lo hace, sobra de la " +
            "lista y dejarlo ahí solo relaja el ratchet");

        File.ReadLines(Path.Combine(raiz, RutaCerrojo)).Where(l => EsInvocacionDeclarada(RutaCerrojo, l))
            .Select(l => l.Trim()).Should().BeEquivalentTo([ReferenciaDeEf, AperturaDeEf],
                "cada invocación declarada aparece exactamente una vez");
    }

    [Fact]
    public void La_apertura_por_EF_no_exime_otras_coincidencias_del_mismo_fichero()
    {
        const string otraApertura = "await origen.OpenConnectionAsync(ct);";
        const string dosAccesos = AperturaDeEf + " origen.CreateConnection();";
        AccesosSinDeclarar(RutaCerrojo, [ReferenciaDeEf, AperturaDeEf, otraApertura, dosAccesos])
            .Should().Equal(otraApertura, dosAccesos);
        AccesosSinDeclarar("Otro.cs", [AperturaDeEf]).Should().ContainSingle();
    }

    [Fact]
    public void La_conexion_del_cerrojo_solo_se_usa_para_la_limpieza()
    {
        var codigo = File.ReadAllText(Path.Combine(RaizDelRepositorio(), RutaCerrojo));
        UsosDeLaReferencia(codigo).Should().BeEquivalentTo(UsosDeLimpieza,
            "la referencia solo permite comprobar el estado, descartar la sesión física y cerrarla");
    }

    [Theory]
    [InlineData("conexion.Open();")]
    [InlineData("await conexion.OpenAsync(ct);")]
    [InlineData("await @conexion\n    .OpenAsync(ct);")]
    [InlineData("var otra = conexion;")]
    public void El_control_detecta_aperturas_directas_y_alias_de_la_conexion(string codigo)
    {
        var uso = UsosDeLaReferencia(codigo).Should().ContainSingle().Which;
        UsosDeLimpieza.Should().NotContain(uso);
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
