using System.Runtime.CompilerServices;
using Npgsql;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.ContextoRls;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace CaeManager.IntegrationTests;

/// <summary>
/// Conexión a PostgreSQL para los tests de integración. Cada test tiene su
/// propia base de datos con nombre único (las fixtures corren en paralelo) y
/// la borra en el teardown con <c>EnsureDeletedAsync</c> — Npgsql vacía su
/// pool de conexiones antes del DROP, así que no hace falta el equivalente
/// del <c>ClearAllPools</c> que exigía SQLite.
///
/// <para>
/// <b>Esa base ya nace migrada.</b> <see cref="CadenaConexionUnica"/> la crea
/// como clon de una plantilla a la que se le aplicaron todas las migraciones una
/// sola vez (<see cref="PlantillaMigradaDePruebas"/>), así que el
/// <c>MigrateAsync</c> que cada clase sigue llamando en su
/// <c>InitializeAsync</c> comprueba el historial y no aplica nada. Los tests cuyo
/// objeto es la propia migración o el arranque reciben una base que aún no
/// existe, como antes: ver <see cref="CadenaConexionDeBaseVacia"/> y
/// <see cref="MigraPorSiMismo"/>.
/// </para>
///
/// Por defecto apunta al servidor local (sin Docker en la máquina de
/// desarrollo, ver Project-Hydra-Negocio/tecnico/ROADMAP.md § migración a PostgreSQL); en CI se apunta al
/// servicio de postgres del workflow con la variable
/// <c>CAEMANAGER_TESTS_PG</c> (cadena sin <c>Database=</c>, que se añade
/// aquí).
/// </summary>
internal static class BaseDatosPostgresDePruebas
{
    /// <summary>
    /// Cadena del servidor, sin <c>Database=</c>. En GitHub Actions la variable es
    /// obligatoria: el servicio de PostgreSQL del job publica un puerto dinámico
    /// y el valor por defecto (5432) apuntaría a otro clúster del mismo host,
    /// p. ej. el de desarrollo en el runner propio. Mejor fallar que conectarse ahí.
    /// </summary>
    internal static readonly string Servidor = ResolverServidor();

    private static string ResolverServidor()
    {
        var servidor = Environment.GetEnvironmentVariable("CAEMANAGER_TESTS_PG");
        if (!string.IsNullOrWhiteSpace(servidor))
            return servidor;
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            throw new InvalidOperationException(
                "CAEMANAGER_TESTS_PG no está definida en CI: falta el paso «Exponer el puerto de PostgreSQL del job».");
        return "Host=localhost;Username=postgres;Password=postgres";
    }

    /// <summary>
    /// Tope de conexiones POR CLASE de test — la causa de la inestabilidad que
    /// la suite arrastraba (diagnosticada 2026-08-13).
    ///
    /// Cada clase usa una cadena distinta (base propia), y Npgsql abre un pool
    /// por cadena con <c>Maximum Pool Size = 100</c> por defecto. Con 74 clases
    /// y xUnit paralelizando por núcleo (16 en la máquina de desarrollo), la
    /// suma de conexiones vivas superaba el <c>max_connections = 100</c> del
    /// servidor: la clase que tocaba arrancar en ese momento moría en el
    /// handshake de autenticación ("se ha forzado la interrupción de una
    /// conexión existente por el host remoto"), siempre dentro de
    /// <c>InitializeAsync</c> y siempre en una clase distinta — por eso parecía
    /// aleatorio y por eso pasaba en aislamiento.
    ///
    /// El total de conexiones vivas es <c>clases en paralelo × conexiones por
    /// clase</c>, así que se acotan los dos factores: el paralelismo de xUnit
    /// baja a 6 en <c>xunit.runner.json</c> (por defecto usaba los 16 núcleos)
    /// y aquí se limita el pool de cada clase. 6 × 10 = 60 en el peor caso,
    /// con holgura bajo el límite de 100.
    ///
    /// El tope por clase NO puede ser mínimo: varios tests anidan contextos
    /// (<c>await using</c> dentro de otro <c>await using</c>) y algunos abren
    /// el suyo mientras el del <c>InitializeAsync</c> sigue vivo — con 4 la
    /// suite entera moría por "connection pool has been exhausted", medido.
    ///
    /// La poda devuelve al servidor los slots de una clase ya terminada, en
    /// vez de retenerlos hasta que muera el proceso de test.
    /// </summary>
    /// <remarks>
    /// <c>Connection Idle Lifetime</c> tiene que ser mayor que
    /// <c>Connection Pruning Interval</c> o Npgsql rechaza la cadena entera al
    /// construir el pool.
    /// </remarks>
    private const string LimitesDePool =
        "Maximum Pool Size=10;Minimum Pool Size=0;Connection Idle Lifetime=15;Connection Pruning Interval=5";

    /// <summary>
    /// Para el bootstrap de clúster: base de mantenimiento y sin pool. Corre una
    /// sola vez por proceso y no debe dejar conexiones vivas compitiendo con las
    /// de la suite, que ya vive al límite de <c>max_connections</c>.
    /// </summary>
    internal static string CadenaDeMantenimientoSinPool() =>
        $"{Servidor};Database=postgres;Pooling=false";

    /// <summary>
    /// Anillo de DataProtection del proceso de tests: el que cifra la clave del
    /// contexto RLS al registrarla y el que la descifra al firmar, como el
    /// volumen que comparten migrador y app en producción.
    /// </summary>
    internal static IDataProtectionProvider ProteccionDePruebas { get; } = new EphemeralDataProtectionProvider();

    /// <summary>
    /// Firmante del contexto RLS (P6) para los tests que montan
    /// <c>TenantRlsConnectionInterceptor</c> a mano. Uno por proceso, como en
    /// producción. Ninguna base de test pasa por el migrador, así que usa el
    /// registro de respaldo con cadena propietaria: registra una clave en cada
    /// base la primera vez que firma una conexión de esa base, y la lee por la
    /// vía de producción. Sin pool: la conexión propietaria se usa una vez por
    /// base y no debe quedar viva sumando a <c>max_connections</c>.
    /// </summary>
    internal static FirmanteContextoRls FirmanteContextoRls { get; } = new(
        CadenaDeMantenimientoSinPool(), ProteccionDePruebas, TimeProvider.System,
        FirmanteContextoRls.TtlPorDefecto, FirmanteContextoRls.RotacionPorDefecto);

    /// <summary>
    /// Cadena de una base nueva, de nombre único y <b>ya migrada</b>: se crea aquí
    /// mismo como clon de la plantilla. El <c>MigrateAsync</c> posterior del test
    /// no aplica nada, y su teardown la borra igual que antes.
    ///
    /// <para>
    /// <b>Excepción por construcción.</b> Si quien llama es un fichero de
    /// <c>Arranque/</c> o de <c>Migraciones/</c> (ver <see cref="MigraPorSiMismo"/>),
    /// no se clona nada y la base no existe hasta que ese código la cree: ahí
    /// migrar es lo que se prueba, o se migra por pasos desde un esquema
    /// intermedio. <c>ArnesDeArranqueRuntime</c> no pasa por esta regla: pide un clon
    /// salvo que se le diga <c>baseSinMigrar</c>.
    /// </para>
    ///
    /// <para>
    /// Fuera de esas carpetas, un test que necesite una base sin crear pide
    /// <see cref="CadenaConexionDeBaseVacia"/>;
    /// <c>ClonDeLaPlantillaSoloParaQuienNoMigraTests</c> pone en rojo al que use
    /// esta y además maneje el migrador o cree la base por su cuenta.
    /// </para>
    /// </summary>
    /// <param name="ficheroLlamante">Lo rellena el compilador. No se pasa a mano.</param>
    internal static string CadenaConexionUnica([CallerFilePath] string ficheroLlamante = "")
    {
        return MigraPorSiMismo(ficheroLlamante) ? CadenaConexionDeBaseVacia() : CadenaConexionDeClon();
    }

    /// <summary>Cadena de una base nueva, clon de la plantilla migrada, pida quien la pida.</summary>
    internal static string CadenaConexionDeClon()
    {
        var cadena = CadenaConexionDeBaseVacia();
        PlantillaMigradaDePruebas.DeLaSuite.Clonar(cadena);
        return cadena;
    }

    /// <summary>
    /// El mismo clon que <see cref="CadenaConexionDeClon"/>, para el test de una migración que empieza con todo aplicado y
    /// después deshace y rehace pasos sobre esa base. Partir de cero no le aporta nada: su primer paso era migrar hasta el
    /// final, que es lo que trae el clon.
    /// </summary>
    internal static string CadenaConexionDeClonQueSeDeshace() => CadenaConexionDeClon();

    /// <summary>
    /// Cadena de una base nueva como estaba justo antes de <paramref name="migracionDelCambio"/>: todo aplicado y deshecho
    /// hasta la migración inmediatamente anterior. El test la siembra y aplica el cambio de verdad.
    /// </summary>
    internal static string CadenaConexionDeClonAnteriorA(string migracionDelCambio)
    {
        var migraciones = PlantillaMigradaDePruebas.MigracionesDelEnsamblado();
        var indice = migraciones.IndexOf(migracionDelCambio);
        if (indice < 1)
            throw new InvalidOperationException($"«{migracionDelCambio}» no existe en el ensamblado o es la línea base.");

        return CadenaConexionDeClonDeshechaHasta(migraciones[indice - 1]);
    }

    /// <summary>Cadena de una base nueva con todo aplicado y deshecho hasta <paramref name="migracion"/>, que queda aplicada.</summary>
    internal static string CadenaConexionDeClonDeshechaHasta(string migracion)
    {
        // Primero la de la suite: la deshecha se construye con el cerrojo tomado y copia la otra en vez de migrar desde cero.
        using (var conexion = new NpgsqlConnection(CadenaDeMantenimientoSinPool()))
        {
            conexion.Open();
            PlantillaMigradaDePruebas.DeLaSuite.Asegurar(conexion);
        }

        var cadena = CadenaConexionDeBaseVacia();
        PlantillaMigradaDePruebas.DeshechaHasta(migracion).Clonar(cadena);
        return cadena;
    }

    /// <summary>
    /// Cadena de una base de nombre único que <b>todavía no existe</b>: la crea y
    /// la migra quien la pide. Para los tests en que migrar es lo que se prueba
    /// (migración por pasos, <c>IMigrator</c>, <c>CREATE DATABASE</c> propio,
    /// identidad con la que se migra).
    /// </summary>
    internal static string CadenaConexionDeBaseVacia() =>
        ParaBaseNueva($"{Servidor};Database=caemanager_tests_{Guid.NewGuid():N};{LimitesDePool}");

    // Solo bases desechables recién creadas por la suite, sin instancias anteriores.
    // Una conexión que cambie de base no podrá reutilizar la declaración.
    internal static string ParaBaseNueva(string cadena)
    {
        var conexion = new NpgsqlConnectionStringBuilder(cadena);
        conexion.Options = $"{conexion.Options} -c talveg.inbound_04=sin_anteriores_al_corte_3:{conexion.Database}".TrimStart();
        return conexion.ConnectionString;
    }

    /// <summary>
    /// Verdadero si el fichero que pide la cadena está en <c>Arranque/</c> o en
    /// <c>Migraciones/</c>, o si no se sabe qué fichero es: ante la duda, base sin
    /// crear y migración real, que es lo que hacía todo test antes de la
    /// plantilla.
    /// </summary>
    internal static bool MigraPorSiMismo(string ficheroLlamante)
    {
        if (string.IsNullOrWhiteSpace(ficheroLlamante))
            return true;

        var segmentos = ficheroLlamante.Split('/', '\\');
        var proyecto = Array.LastIndexOf(segmentos, "CaeManager.IntegrationTests");
        if (proyecto < 0)
            return true;

        return segmentos
            .Skip(proyecto + 1)
            .SkipLast(1)
            .Any(carpeta => carpeta is "Arranque" or "Migraciones");
    }

    /// <summary>
    /// Contraseña de <c>cae_app_runtime</c> en el clúster de pruebas. Fija y en
    /// claro a propósito: no protege nada —el clúster de tests ya usa
    /// <c>postgres/postgres</c>— y su único fin es permitir una conexión de LOGIN
    /// real con ese rol.
    /// </summary>
    internal const string ContrasenaRuntimeDePruebas = "runtime-de-pruebas";

    /// <summary>
    /// La misma base, pero <b>autenticando como <c>cae_app_runtime</c></b> en vez
    /// de adoptarlo con <c>SET ROLE</c> desde el propietario.
    ///
    /// <para>
    /// La diferencia importa: <c>SET ROLE</c> demuestra que las políticas se
    /// aplican, pero parte de una sesión que ya entró como superusuario. Una
    /// conexión de login reproduce además la autenticación y los privilegios
    /// efectivos del rol, que es lo que hace producción.
    /// </para>
    ///
    /// <para>
    /// <b>Esta vía solo existe desde #256.</b> Antes, el bootstrap de clúster
    /// convergía ese rol a <c>NOLOGIN</c> en cada ejecución, así que el arnés le
    /// habría retirado el LOGIN justo después de concedérselo.
    /// </para>
    /// </summary>
    internal static string CadenaComoRuntime(string cadenaDeLaBase)
    {
        var constructor = new NpgsqlConnectionStringBuilder(cadenaDeLaBase)
        {
            Username = "cae_app_runtime",
            Password = ContrasenaRuntimeDePruebas,
        };

        return constructor.ConnectionString;
    }

    /// <summary>
    /// Migra la base (creándola si aún no existe; sobre un clon de la plantilla no
    /// aplica nada) con un contexto propietario SIN interceptores, como
    /// el migrador de producción (<c>MigrarBaseDeDatosAsync</c> en
    /// <c>Program.cs</c>). Migrar con un contexto que ya lleva
    /// <c>TenantRlsConnectionInterceptor</c> no sirve desde P6: el interceptor
    /// firma el contexto RLS al abrir cada conexión, y las que abre la migración
    /// —la de mantenimiento que crea la base y la de la base aún sin migrar— no
    /// tienen <c>app_privado.claves_contexto</c> donde registrar la clave
    /// (42P01).
    /// </summary>
    internal static async Task MigrarAsync(string cadenaConexion)
    {
        await using var contexto = ContextoParaMigrar(cadenaConexion);
        await contexto.Database.MigrateAsync();
    }

    /// <summary>Deja la base, que aún no existe, con todas las migraciones aplicadas y deshechas hasta <paramref name="migracion"/>.</summary>
    internal static async Task MigrarYDeshacerHastaAsync(string cadenaConexion, string migracion)
    {
        // Sin la copia, MigrarAsync crea la base y las aplica todas; con ella, comprueba el historial y no aplica nada.
        PlantillaMigradaDePruebas.DeLaSuite.CopiarSiYaEstaAsegurada(cadenaConexion);
        await MigrarAsync(cadenaConexion);

        await using var contexto = ContextoParaMigrar(cadenaConexion);
        await contexto.GetService<IMigrator>().MigrateAsync(migracion);
    }

    /// <summary>Para leer del modelo o del ensamblado de migraciones: la cadena solo configura el proveedor.</summary>
    internal static CaeManagerDbContext ContextoSinConexion() => ContextoParaMigrar("Host=no-se-conecta;Database=no-se-conecta");

    private static CaeManagerDbContext ContextoParaMigrar(string cadenaConexion)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
    }

    /// <summary>
    /// Borra la base de datos del test sin pasar por un DbContext — los tests
    /// que crean el contexto por método (<c>await using var contexto = ...</c>)
    /// no tienen ninguno vivo en el teardown. <c>WITH (FORCE)</c> corta las
    /// conexiones del pool que pudieran quedar, el papel que en SQLite hacía
    /// <c>ClearAllPools</c>.
    /// </summary>
    internal static async Task EliminarAsync(string cadenaConexion)
    {
        var constructor = new Npgsql.NpgsqlConnectionStringBuilder(cadenaConexion);
        var baseDatos = constructor.Database;

        // Devolver los slots del pool de ESTA clase al servidor antes de nada.
        // Sin esto, las conexiones ociosas del pool seguían contando contra
        // max_connections hasta el final del proceso de test, aunque su base ya
        // no existiera (se encontraron 92 bases huérfanas acumuladas).
        Npgsql.NpgsqlConnection.ClearPool(new Npgsql.NpgsqlConnection(cadenaConexion));

        constructor.Database = "postgres";

        await using var conexion = new Npgsql.NpgsqlConnection(constructor.ConnectionString);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = $"DROP DATABASE IF EXISTS \"{baseDatos}\" WITH (FORCE);";
        await comando.ExecuteNonQueryAsync();
    }

    // Nota: las bases huérfanas de ejecuciones interrumpidas (Ctrl+C, proceso
    // muerto) no se limpian solas a propósito — un barrido automático con
    // DROP ... WITH (FORCE) mataría las conexiones de una segunda ejecución
    // simultánea en la misma máquina. Se limpian a mano cuando molesten:
    //   SELECT datname FROM pg_database WHERE datname LIKE 'caemanager_tests_%';
    // Las plantillas llevan otro prefijo a propósito (PlantillaMigradaDePruebas.Prefijo)
    // y esa limpieza no las toca.
}
