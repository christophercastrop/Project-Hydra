using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// DN-1 (decisión de Chris del 2026-12-05, opción 1): <c>CifsPropietarioTenant</c> tiene un único escritor de producción, el
/// comando de plataforma <c>MarcarTenantComoParticipanteTecCommand</c>, que declara el CIF por
/// <c>ICifPropietarioTenantRepository</c> bajo <c>cae_app_aprovisionamiento</c> (política
/// <c>aprovisionamiento_declara_cif_del_tenant</c>, solo INSERT de la fila de su Tenant), y un escritor de demostración
/// acotado, <c>ParticipanteTecDemoSeeder</c>, que lo escribe con la identidad de bootstrap en los tres Tenants TEC de la
/// siembra Inbound de Development. En la base lo garantizan la RLS con FORCE y la política (lo prueba la integración); aquí se
/// congela el código: quién escribe en el DbSet, quién construye la fila, quién nombra el puerto, y que nada en
/// <c>src</c> la inserte con SQL a mano. Mismo método que <see cref="UnicoEscritorDeEsParticipanteTecTests"/>: barrido del
/// árbol fuente, con los snapshots de EF excluidos por sufijo y nunca por carpeta.
/// </summary>
public class UnicoEscritorDeCifPropietarioTenantTests
{
    /// <summary>Toda operación de escritura sobre el DbSet (alta, cambio, baja o adjuntar), en lote o no.</summary>
    private static readonly Regex EscrituraEnElDbSet = new(
        @"\bCifsPropietarioTenant\s*\.\s*(Add|AddRange|AddAsync|AddRangeAsync|Update|UpdateRange|Remove|RemoveRange|Attach|AttachRange|Entry|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b",
        RegexOptions.Compiled);

    /// <summary>La única forma de construir la fila: un <c>Add</c> genérico del contexto también pasa por aquí.</summary>
    private static readonly Regex ConstruccionDeLaFila = new(@"\bCifPropietarioTenant\s*\.\s*Declarar\s*\(", RegexOptions.Compiled);

    /// <summary>El DbSet sin su nombre: <c>Set&lt;CifPropietarioTenant&gt;()</c>.</summary>
    private static readonly Regex SetGenerico = new(@"\bSet\s*<\s*(\w+\.)*CifPropietarioTenant\s*>", RegexOptions.Compiled);

    private static readonly Regex Puerto = new(@"\bICifPropietarioTenantRepository\b", RegexOptions.Compiled);

    /// <summary>SQL a mano que escribe en la tabla, con o sin esquema y con o sin comillas (escapadas o no).</summary>
    private static readonly Regex EscrituraSql = new(
        @"\b(INSERT\s+INTO|UPDATE|DELETE\s+FROM|COPY|MERGE\s+INTO)\s+(public\s*\.\s*)?\\?""?CifsPropietarioTenant\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string Comando = "src/CaeManager.Application/Tenants/Commands/MarcarParticipanteTec/MarcarTenantComoParticipanteTecCommand.cs";
    private const string Interfaz = "src/CaeManager.Domain/Tenants/ICifPropietarioTenantRepository.cs";
    private const string Repositorio = "src/CaeManager.Infrastructure/Persistence/Repositories/CifPropietarioTenantRepository.cs";
    private const string Registro = "src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";
    private const string Contexto = "src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.cs";

    /// <summary>
    /// La siembra de demostración: solo en Development, con la identidad de bootstrap. Sus límites los fijan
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
    public void Nada_en_src_escribe_la_tabla_con_SQL_a_mano()
    {
        var raiz = RaizDelRepositorio();
        var encontrados = new List<string>();
        var vistos = 0;
        foreach (var archivo in Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*", SearchOption.AllDirectories))
        {
            if (!NoEstaEnBinNiObj(archivo) || EsGenerado(archivo)) continue;
            var extension = Path.GetExtension(archivo);
            if (!extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".sql", StringComparison.OrdinalIgnoreCase))
                continue;

            var texto = File.ReadAllText(archivo);
            if (texto.Contains("CifsPropietarioTenant", StringComparison.Ordinal)) vistos++;
            if (EscrituraSql.IsMatch(texto))
                encontrados.Add(Relativa(raiz, archivo));
        }

        vistos.Should().BeGreaterThan(3, "control del instrumento: el barrido ve los ficheros que nombran la tabla");
        encontrados.Should().BeEmpty(
            "la única vía SQL de escritura es la política de INSERT de cae_app_aprovisionamiento, que usa el repositorio; " +
            "una función o un guion que insertara a mano sería otro escritor");
    }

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
