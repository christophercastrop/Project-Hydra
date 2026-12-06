using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// DN-1 (decisión de Chris del 2026-12-05, opción 1): <c>CifsPropietarioTenant</c> tiene un único escritor de producción, el
/// comando de plataforma <c>MarcarTenantComoParticipanteTecCommand</c>, que declara el CIF por
/// <c>ICifPropietarioTenantRepository</c> bajo <c>cae_app_aprovisionamiento</c> (política
/// <c>aprovisionamiento_declara_cif_del_tenant</c>, solo INSERT de la fila de su Tenant), y un escritor de demostración
/// acotado, <c>ParticipanteTecDemoSeeder</c>, que lo escribe con la identidad de bootstrap en los tres Tenants TEC de la
/// siembra Inbound, en el arranque de Development y por el modo de línea de órdenes de la vía administrativa
/// (<c>InboundDemoAdministrativa</c>, servicio <c>migrador</c> de staging; decisión de Chris del 2026-12-05). En la base lo
/// garantizan la RLS con FORCE y la política (lo prueba la integración); aquí se congela el código: quién escribe en el
/// DbSet, también por <c>ExecuteUpdate</c> o <c>ExecuteDelete</c> en cadena; quién construye la fila; que ningún fichero
/// que nombra la entidad la quite, la cambie o la adjunte al contexto; quién nombra el puerto; y que nada en <c>src</c>,
/// migraciones incluidas, la escriba con SQL a mano ni con <c>InsertData</c>, <c>UpdateData</c> o <c>DeleteData</c>. Mismo
/// método que <see cref="UnicoEscritorDeEsParticipanteTecTests"/>: barrido del árbol fuente de <c>src</c> (los tests, que
/// preparan estados con el contexto, quedan fuera), con los snapshots de EF excluidos por sufijo y nunca por carpeta. La
/// sensibilidad de cada patrón no depende de que exista código real que lo cumpla: la fijan las muestras literales de
/// <see cref="Cada_patron_detecta_su_forma_de_escritura"/>.
///
/// <para>
/// <b>Límite del instrumento.</b> Es un barrido de texto, no un análisis semántico: ve la escritura en cadena dentro de la
/// misma sentencia y la del contexto en los ficheros que nombran la entidad. No ve el DbSet guardado en un alias y escrito
/// en otra sentencia, un <c>Entry(...).State</c> o un <c>Remove</c> en un fichero que no nombra la entidad, el nombre de
/// la tabla interpolado o compuesto en el SQL, ni guiones fuera de <c>src</c>. La barrera real está en la base: los GRANT
/// de la tabla (ningún rol de la aplicación la lee, la cambia ni la borra, y <c>cae_app_aprovisionamiento</c> solo
/// inserta la fila de su Tenant, con RLS y FORCE), que prueba la integración. Este test congela el código para que un
/// escritor nuevo se vea en la revisión, no sustituye a esa barrera.
/// </para>
/// </summary>
public class UnicoEscritorDeCifPropietarioTenantTests
{
    /// <summary>
    /// Toda operación de escritura sobre el DbSet (alta, cambio, baja o adjuntar), en lote o no; y, en la misma sentencia,
    /// un <c>ExecuteUpdate</c> o <c>ExecuteDelete</c> detrás de cualquier cadena (<c>.Where(...)</c>, <c>.IgnoreQueryFilters()</c>).
    /// </summary>
    private static readonly Regex EscrituraEnElDbSet = new(
        @"\bCifsPropietarioTenant\s*\.\s*(Add|AddRange|AddAsync|AddRangeAsync|Update|UpdateRange|Remove|RemoveRange|Attach|AttachRange|Entry|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b"
        + @"|\bCifsPropietarioTenant\b[^;]*?\bExecute(Update|Delete)(Async)?\b",
        RegexOptions.Compiled);

    /// <summary>La única forma de construir la fila: un <c>Add</c> genérico del contexto también pasa por aquí.</summary>
    private static readonly Regex ConstruccionDeLaFila = new(@"\bCifPropietarioTenant\s*\.\s*Declarar\s*\(", RegexOptions.Compiled);

    /// <summary>El DbSet sin su nombre: <c>Set&lt;CifPropietarioTenant&gt;()</c>.</summary>
    private static readonly Regex SetGenerico = new(@"\bSet\s*<\s*(\w+\.)*CifPropietarioTenant\s*>", RegexOptions.Compiled);

    private static readonly Regex Puerto = new(@"\bICifPropietarioTenantRepository\b", RegexOptions.Compiled);

    /// <summary>Un fichero que nombra la entidad, por su tipo o por su DbSet.</summary>
    private static readonly Regex NombraLaEntidad = new(@"\bCifs?PropietarioTenant\b", RegexOptions.Compiled);

    /// <summary>
    /// Quitar, cambiar o adjuntar por el contexto una fila leída (<c>contexto.Remove(fila)</c>, <c>contexto.Update(fila)</c>,
    /// <c>contexto.Attach(fila)</c>, <c>contexto.Entry(fila)</c>, con o sin argumento de tipo): el barrido del DbSet no lo
    /// ve, porque no nombra el DbSet. Ningún fichero de <c>src</c> que nombra la entidad usa hoy <c>Entry(</c>; un
    /// <c>ChangeTracker.Entries()</c> no cuenta.
    /// </summary>
    private static readonly Regex EscrituraPorElContexto = new(
        @"\.\s*(Remove|RemoveRange|Update|UpdateRange|Attach|AttachRange|Entry)\s*(<[^>;]*>)?\s*\(", RegexOptions.Compiled);

    /// <summary>
    /// SQL a mano que escribe en la tabla: con o sin esquema; sin comillas, con comillas, con comillas escapadas
    /// (<c>\"</c>) o dobladas de cadena literal (<c>""</c>), también en el esquema; con <c>ONLY</c>; y <c>TRUNCATE</c>,
    /// también de varias tablas en la misma sentencia.
    /// </summary>
    private static readonly Regex EscrituraSql = new(
        @"\b(INSERT\s+INTO|UPDATE(\s+ONLY)?|DELETE\s+FROM(\s+ONLY)?|COPY|MERGE\s+INTO(\s+ONLY)?)\s+(\\?""{0,2}public\\?""{0,2}\s*\.\s*)?\\?""{0,2}CifsPropietarioTenant\b"
        + @"|\bTRUNCATE\b[^;]*?\bCifsPropietarioTenant\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// La escritura de datos de una migración (<c>migrationBuilder.InsertData</c>, <c>UpdateData</c> o <c>DeleteData</c>)
    /// sobre la tabla, con el nombre por parámetro con nombre o posicional. Un <c>HasData</c> de la configuración acaba aquí.
    /// </summary>
    private static readonly Regex EscrituraPorMigracion = new(
        @"\b(InsertData|UpdateData|DeleteData)\s*\([^;]*?""CifsPropietarioTenant""", RegexOptions.Compiled);

    private const string Comando = "src/CaeManager.Application/Tenants/Commands/MarcarParticipanteTec/MarcarTenantComoParticipanteTecCommand.cs";
    private const string Interfaz = "src/CaeManager.Domain/Tenants/ICifPropietarioTenantRepository.cs";
    private const string Repositorio = "src/CaeManager.Infrastructure/Persistence/Repositories/CifPropietarioTenantRepository.cs";
    private const string Registro = "src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";
    private const string Contexto = "src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.cs";

    /// <summary>
    /// La siembra de demostración, con la identidad de bootstrap: en el arranque, solo en Development; en staging, solo por el
    /// modo de línea de órdenes de <c>InboundDemoAdministrativa</c> con el servicio <c>migrador</c>. Sus límites los fijan
    /// <c>FronteraDeSeedersDeBootstrapTests</c> e <c>InboundDemoSoloDesdeElModoCliTests</c>.
    /// </summary>
    private const string SiembraDeDemo = "src/CaeManager.Infrastructure/Persistence/Seed/ParticipanteTecDemoSeeder.cs";

    [Fact]
    public void Solo_el_repositorio_y_la_siembra_de_demo_escriben_en_el_DbSet()
    {
        var (conteos, universo) = Escanear(EscrituraEnElDbSet);

        universo.Should().Contain(Repositorio, "el barrido tiene que haber visto el repositorio para que su resultado signifique algo");
        conteos.Should().BeEquivalentTo(new Dictionary<string, int> { [Repositorio] = 1, [SiembraDeDemo] = 1 },
            "CifPropietarioTenantRepository es el único escritor de producción de CifsPropietarioTenant (DN-1), y " +
            "ParticipanteTecDemoSeeder el de la demostración");
    }

    [Fact]
    public void Solo_el_comando_de_plataforma_y_la_siembra_de_demo_construyen_la_fila()
    {
        var (conteos, _) = Escanear(ConstruccionDeLaFila);

        conteos.Should().BeEquivalentTo(new Dictionary<string, int> { [Comando] = 1, [SiembraDeDemo] = 1 },
            "una fila construida en otro sitio llegaría a la tabla por un Add genérico del contexto sin pasar por el DbSet");
    }

    [Fact]
    public void Ningun_fichero_que_nombra_la_entidad_la_quita_la_cambia_ni_la_adjunta_por_el_contexto()
    {
        var raiz = RaizDelRepositorio();
        var encontrados = new List<string>();
        var vistos = new List<string>();
        foreach (var archivo in FicherosDeSrc(raiz, "*.cs"))
        {
            var texto = File.ReadAllText(archivo);
            if (!NombraLaEntidad.IsMatch(texto)) continue;
            vistos.Add(Relativa(raiz, archivo));
            encontrados.AddRange(EscrituraPorElContexto.Matches(texto).Select(m => $"{Relativa(raiz, archivo)}: {m.Value}"));
        }

        vistos.Should().Contain([Repositorio, SiembraDeDemo, Comando],
            "control del instrumento: el barrido ve los ficheros que nombran la entidad");
        encontrados.Should().BeEmpty(
            "ningún escritor permitido quita, cambia ni adjunta la fila: el repositorio y la siembra solo la añaden por el DbSet, " +
            "y un Remove, Update o Attach del contexto sobre una fila leída sería otro escritor que el barrido del DbSet no ve");
    }

    [Fact]
    public void Solo_el_contexto_nombra_el_DbSet_por_su_tipo()
    {
        var (conteos, _) = Escanear(SetGenerico);

        conteos.Should().BeEquivalentTo(new Dictionary<string, int> { [Contexto] = 1 },
            "Set<CifPropietarioTenant>() fuera del contexto es el DbSet con otro nombre, que el barrido de arriba no vería");
    }

    [Fact]
    public void Solo_el_comando_la_DI_la_interfaz_y_el_repositorio_nombran_el_puerto()
    {
        var (conteos, _) = Escanear(Puerto);

        conteos.Keys.Should().BeEquivalentTo([Comando, Registro, Interfaz, Repositorio],
            "otro consumidor de ICifPropietarioTenantRepository sería otro escritor de producción del CIF del Tenant propietario");
    }

    [Fact]
    public void Nada_en_src_escribe_la_tabla_con_SQL_a_mano_ni_con_datos_de_migracion()
    {
        var raiz = RaizDelRepositorio();
        var encontrados = new List<string>();
        var vistos = 0;
        var migracionesVistas = 0;
        foreach (var archivo in FicherosDeSrc(raiz, "*"))
        {
            var extension = Path.GetExtension(archivo);
            if (!extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".sql", StringComparison.OrdinalIgnoreCase))
                continue;

            var texto = File.ReadAllText(archivo);
            if (texto.Contains("CifsPropietarioTenant", StringComparison.Ordinal))
            {
                vistos++;
                if (Relativa(raiz, archivo).Contains("/Migrations/", StringComparison.Ordinal)) migracionesVistas++;
            }

            if (EscrituraSql.IsMatch(texto) || EscrituraPorMigracion.IsMatch(texto))
                encontrados.Add(Relativa(raiz, archivo));
        }

        vistos.Should().BeGreaterThan(3, "control del instrumento: el barrido ve los ficheros que nombran la tabla");
        migracionesVistas.Should().BeGreaterThan(1, "control del instrumento: el barrido ve las migraciones que nombran la tabla");
        encontrados.Should().BeEmpty(
            "la única vía SQL de escritura es la política de INSERT de cae_app_aprovisionamiento, que usa el repositorio; " +
            "una función, un guion o los datos de una migración que escribieran a mano serían otro escritor");
    }

    /// <summary>
    /// Control positivo de cada patrón con muestras literales de las formas que tiene que ver, para que su sensibilidad no
    /// dependa de que exista hoy código real que las use.
    /// </summary>
    [Theory]
    [InlineData("DbSet", "db.CifsPropietarioTenant.Add(fila);")]
    [InlineData("DbSet", "await db.CifsPropietarioTenant.Where(c => c.TenantId == id).ExecuteDeleteAsync(ct);")]
    [InlineData("DbSet", "await db.CifsPropietarioTenant\n    .IgnoreQueryFilters()\n    .Where(c => c.TenantId == id)\n    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Cif, nuevo), ct);")]
    [InlineData("DbSet", "db.CifsPropietarioTenant.Where(c => true).ExecuteDelete();")]
    [InlineData("Contexto", "contexto.Remove(fila);")]
    [InlineData("Contexto", "contexto.Update(fila);")]
    [InlineData("Contexto", "contexto.Attach(fila);")]
    [InlineData("Contexto", "contexto.RemoveRange(filas);")]
    [InlineData("Contexto", "contexto.Remove<CifPropietarioTenant>(fila);")]
    [InlineData("Contexto", "contexto.Entry(fila).State = EntityState.Deleted;")]
    [InlineData("Sql", "INSERT INTO \"CifsPropietarioTenant\" VALUES (@t, @c)")]
    [InlineData("Sql", "INSERT INTO public.\"CifsPropietarioTenant\" VALUES (@t, @c)")]
    [InlineData("Sql", "INSERT INTO \"public\".\"CifsPropietarioTenant\" VALUES (@t, @c)")]
    [InlineData("Sql", "@\"DELETE FROM \"\"CifsPropietarioTenant\"\" WHERE 1 = 1\"")]
    [InlineData("Sql", "@\"UPDATE \"\"public\"\".\"\"CifsPropietarioTenant\"\" SET \"\"Cif\"\" = ''\"")]
    [InlineData("Sql", "\"DELETE FROM \\\"CifsPropietarioTenant\\\"\"")]
    [InlineData("Sql", "UPDATE ONLY public.\"CifsPropietarioTenant\" SET \"Cif\" = ''")]
    [InlineData("Sql", "DELETE FROM ONLY \"public\".\"CifsPropietarioTenant\"")]
    [InlineData("Sql", "TRUNCATE public.\"CifsPropietarioTenant\";")]
    [InlineData("Sql", "TRUNCATE TABLE ONLY \"Otra\", \"CifsPropietarioTenant\" CASCADE;")]
    [InlineData("Sql", "copy \"CifsPropietarioTenant\" FROM STDIN")]
    [InlineData("Migracion", "migrationBuilder.InsertData(\n    table: \"CifsPropietarioTenant\",\n    columns: new[] { \"TenantId\", \"Cif\" },\n    values: new object[] { id, cif });")]
    [InlineData("Migracion", "migrationBuilder.UpdateData(table: \"CifsPropietarioTenant\", keyColumn: \"TenantId\", keyValue: id, column: \"Cif\", value: cif);")]
    [InlineData("Migracion", "migrationBuilder.DeleteData(\"CifsPropietarioTenant\", \"TenantId\", id);")]
    public void Cada_patron_detecta_su_forma_de_escritura(string patron, string muestra)
    {
        PatronDe(patron).IsMatch(muestra).Should().BeTrue($"el patrón {patron} tiene que ver «{muestra}»");
    }

    /// <summary>Control de especificidad: lo que el código de hoy hace con la tabla sin escribirla no cuenta como escritura.</summary>
    [Theory]
    [InlineData("DbSet", "var cifs = await db.CifsPropietarioTenant.Where(c => ids.Contains(c.TenantId)).ToListAsync(ct);")]
    [InlineData("Contexto", "foreach (var entrada in contexto.ChangeTracker.Entries().ToList()) entrada.State = EntityState.Detached;")]
    [InlineData("Sql", "ALTER TABLE ONLY public.\"CifsPropietarioTenant\" FORCE ROW LEVEL SECURITY;")]
    [InlineData("Sql", "GRANT INSERT ON TABLE public.\"CifsPropietarioTenant\" TO cae_app_aprovisionamiento;")]
    [InlineData("Sql", "IF EXISTS (SELECT 1 FROM public.\"CifsPropietarioTenant\" c WHERE c.\"Cif\" = p_cif_nif)")]
    [InlineData("Migracion", "migrationBuilder.InsertData(table: \"Tenants\", columns: new[] { \"Id\" }, values: new object[] { id });")]
    public void Ningun_patron_cuenta_una_lectura_o_un_permiso_como_escritura(string patron, string muestra)
    {
        PatronDe(patron).IsMatch(muestra).Should().BeFalse($"«{muestra}» no escribe la tabla");
    }

    private static Regex PatronDe(string patron) => patron switch
    {
        "DbSet" => EscrituraEnElDbSet,
        "Contexto" => EscrituraPorElContexto,
        "Sql" => EscrituraSql,
        "Migracion" => EscrituraPorMigracion,
        _ => throw new ArgumentOutOfRangeException(nameof(patron), patron, "patrón desconocido"),
    };

    private static (Dictionary<string, int> Conteos, List<string> Universo) Escanear(Regex patron)
    {
        var raiz = RaizDelRepositorio();
        var conteos = new Dictionary<string, int>(StringComparer.Ordinal);
        var universo = new List<string>();

        foreach (var archivo in Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (!NoEstaEnBinNiObj(archivo)) continue;
            var relativa = Relativa(raiz, archivo);
            universo.Add(relativa);
            if (EsGenerado(archivo)) continue;

            var apariciones = patron.Matches(File.ReadAllText(archivo)).Count;
            if (apariciones > 0) conteos[relativa] = apariciones;
        }

        return (conteos, universo);
    }

    private static IEnumerable<string> FicherosDeSrc(string raiz, string filtro) =>
        Directory.EnumerateFiles(Path.Combine(raiz, "src"), filtro, SearchOption.AllDirectories)
            .Where(a => NoEstaEnBinNiObj(a) && !EsGenerado(a));

    private static string Relativa(string raiz, string archivo) =>
        Path.GetRelativePath(raiz, archivo).Replace(Path.DirectorySeparatorChar, '/');

    private static bool EsGenerado(string archivo)
    {
        var nombre = Path.GetFileName(archivo);
        return nombre.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
               || nombre.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool NoEstaEnBinNiObj(string archivo) =>
        !archivo.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !archivo.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory + ": este test necesita el árbol fuente.");
    }
}
