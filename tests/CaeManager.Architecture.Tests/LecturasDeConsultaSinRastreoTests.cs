using System.Text.RegularExpressions;
using CaeManager.Domain.Common;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// En un circuito de Blazor Server el DbContext vive lo que el circuito. Una consulta que materializa entidades con rastreo
/// devuelve, si la fila ya se leyó, la instancia anterior: lo que otra persona cambió entre medias no se ve. Las consultas
/// leen con <c>AsNoTracking()</c> o proyectan a valores; las que quedan están congeladas en
/// <c>Congelados/LecturasConRastreo.txt</c> y la lista solo puede encoger.
///
/// <para>
/// Se mira el tipo que se materializa, no el texto: cuentan también los objetos anónimos, tuplas y registros que llevan una
/// entidad dentro. Un <c>AsTracking()</c> en la cadena cuenta siempre como rastreo, esté donde esté. Fuera de alcance: los
/// Commands (también un handler de consulta que viva en su carpeta) y los repositorios, que leen para guardar, e
/// Infrastructure. Un <c>AsNoTracking()</c> que no esté en la propia cadena ni en la variable de la que parte no se ve y
/// cuenta como rastreo.
/// </para>
///
/// <para>
/// Lo que no detecta: un <c>foreach</c> directo sobre la consulta, <c>FindAsync</c>, <c>LoadAsync</c> y <c>ToLookupAsync</c>;
/// un <c>AsTracking()</c> aplicado dentro de un método auxiliar; una clase (no un registro) que lleve una entidad dentro; y
/// una cadena con rastreo cuyo único <c>AsNoTracking()</c> está en una subconsulta.
/// </para>
/// </summary>
public class LecturasDeConsultaSinRastreoTests
{
    private static readonly HashSet<string> Materializadores =
    [
        "ToListAsync", "ToArrayAsync", "ToDictionaryAsync", "ToHashSetAsync", "FirstAsync", "FirstOrDefaultAsync",
        "SingleAsync", "SingleOrDefaultAsync", "LastAsync", "LastOrDefaultAsync", "AsAsyncEnumerable", "ForEachAsync"
    ];

    /// <summary>Los mismos nombres valen para una colección en memoria: solo cuentan sobre un <see cref="IQueryable"/>.</summary>
    private static readonly HashSet<string> MaterializadoresSincronos =
    [
        "ToList", "ToArray", "ToDictionary", "ToHashSet", "ToLookup", "First", "FirstOrDefault", "Single", "SingleOrDefault",
        "Last", "LastOrDefault", "AsEnumerable"
    ];

    /// <summary>Lo que <c>CaeManagerDbContext</c> ya entrega sin rastreo al implementar cada interfaz de consulta.</summary>
    private static readonly Lazy<HashSet<string>> ContextoSinRastreo = new(() =>
        Regex.Matches(
                File.ReadAllText(Path.Combine(Raiz(), "src", "CaeManager.Infrastructure", "Persistence", "CaeManagerDbContext.cs")),
                @"IQueryable<[^>]+> (?:[\w.]+\.)?(?<interfaz>\w+)\.(?<propiedad>\w+)\s*=>\s*(?<valor>[^;]+);")
            .Where(m => m.Groups["valor"].Value.Contains(".AsNoTracking()", StringComparison.Ordinal))
            .Select(m => $"{m.Groups["interfaz"].Value}.{m.Groups["propiedad"].Value}")
            .ToHashSet(StringComparer.Ordinal));

    [Fact]
    public void Ninguna_consulta_nueva_materializa_entidades_con_rastreo()
    {
        var medido = Medir();
        var lineas = medido.GroupBy(x => $"{x.Fichero} :: {x.Entidad}").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} = {g.Count()}").ToList();
        var congelado = File.ReadAllLines(Path.Combine(Raiz(), "tests", "CaeManager.Architecture.Tests", "Congelados", "LecturasConRastreo.txt"))
            .Where(l => l.Length > 0 && l[0] != '#').ToList();

        lineas.Should().Equal(congelado,
            "una consulta lee con AsNoTracking() o proyecta; si se corrigió una, se quita de la lista. Medidas: {0}",
            string.Join("; ", medido.Select(x => $"{x.Fichero}:{x.Linea} {x.Entidad}")));
    }

    [Fact]
    public void El_medidor_distingue_rastreo_proyeccion_y_AsNoTracking()
    {
        const string codigo = """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;
            using CaeManager.Domain.Centros;
            class Sonda(IQueryable<Centro> centros, System.Collections.Generic.List<Centro> cargados)
            {
                async System.Threading.Tasks.Task M()
                {
                    _ = await centros.ToListAsync();                                             // cuenta
                    _ = await centros.Select(c => new { c.Id, Dentro = c }).ToListAsync();       // cuenta
                    var rastreada = centros.Where(c => c.Nombre != "");
                    _ = await rastreada.FirstOrDefaultAsync();                                   // cuenta
                    _ = await centros.AsNoTracking().ToListAsync();
                    _ = await centros.Select(c => new { c.Id, c.Nombre }).ToListAsync();
                    var limpia = centros.AsNoTracking().Where(c => c.Nombre != "");
                    _ = await limpia.ToDictionaryAsync(c => c.Id);
                    _ = await (from c in centros.AsNoTracking() select c).ToListAsync();
                    _ = await centros.CountAsync();
                    _ = await centros.AsNoTracking().AsTracking().ToListAsync();                 // cuenta
                    var reactivada = centros.AsNoTracking().AsTracking();
                    _ = await reactivada.ToListAsync();                                          // cuenta
                    _ = centros.ToList();                                                        // cuenta
                    _ = centros.Where(c => c.Nombre != "").First();                              // cuenta
                    _ = centros.ToDictionary(c => c.Id);                                         // cuenta
                    _ = centros.AsNoTracking().ToList();
                    _ = centros.Select(c => c.Nombre).ToList();
                    var enMemoria = await centros.AsNoTracking().ToListAsync();
                    _ = enMemoria.Where(c => c.Nombre != "").ToList();
                    _ = enMemoria.First();
                    _ = cargados.Where(c => c.Nombre != "").ToList();
                    _ = await centros.Select(c => centros.Where(o => o.Id == c.Id).First().Nombre).ToListAsync();
                }
            }
            """;

        MedirArboles([CSharpSyntaxTree.ParseText(codigo, path: "Sonda.cs")], _ => "Sonda.cs")
            .Select(x => (x.Linea, x.Entidad)).Should().Equal(
                new[] { 8, 9, 11, 18, 20, 21, 22, 23 }.Select(linea => (linea, "Centro")));
    }

    private static List<(string Fichero, int Linea, string Entidad)> Medir()
    {
        var raiz = Raiz();
        var aplicacion = Path.Combine(raiz, "src", "CaeManager.Application");
        var arboles = Directory.EnumerateFiles(aplicacion, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Contains("bin"))
            // obj solo aporta los using globales implícitos.
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Contains("obj") || f.EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal))
            .GroupBy(f => Path.GetFileName(f).EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal) ? "usings" : f)
            .Select(g => g.First())
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f))
            .ToList();
        return MedirArboles(arboles, f => Path.GetRelativePath(aplicacion, f).Replace('\\', '/'));
    }

    private static List<(string Fichero, int Linea, string Entidad)> MedirArboles(
        IReadOnlyList<SyntaxTree> arboles, Func<string, string> nombre)
    {
        var referencias = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => Path.GetFileName(f) != "CaeManager.Application.dll" || arboles.Count == 1)
            .Select(f => MetadataReference.CreateFromFile(f));
        var compilacion = CSharpCompilation.Create("medicion", arboles, referencias,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var entidad = compilacion.GetTypeByMetadataName(typeof(Entity).FullName!)!;
        var resultado = new List<(string, int, string)>();

        foreach (var arbol in arboles)
        {
            if (Regex.IsMatch(arbol.FilePath, @"[\\/]Commands[\\/]|Command\.cs$")) continue;
            var modelo = compilacion.GetSemanticModel(arbol);
            foreach (var llamada in arbol.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (llamada.Expression is not MemberAccessExpressionSyntax acceso
                    || !Materializa(llamada, acceso, modelo)
                    || (modelo.GetTypeInfo(acceso.Expression).Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() is not { } fila
                    || EntidadDentro(fila, entidad, []) is not { } leida
                    || SinRastreo(acceso.Expression, modelo)) continue;
                resultado.Add((nombre(arbol.FilePath), arbol.GetLineSpan(acceso.Name.Span).StartLinePosition.Line + 1, leida));
            }
        }

        return resultado.OrderBy(x => x.Item1, StringComparer.Ordinal).ThenBy(x => x.Item2).ToList();
    }

    private static bool Materializa(InvocationExpressionSyntax llamada, MemberAccessExpressionSyntax acceso, SemanticModel modelo)
    {
        if (Materializadores.Contains(acceso.Name.Identifier.Text)) return true;
        return MaterializadoresSincronos.Contains(acceso.Name.Identifier.Text)
            && modelo.GetTypeInfo(acceso.Expression).Type is { } tipo
            && tipo.AllInterfaces.Append(tipo).Any(t => t is { Name: nameof(IQueryable) })
            // Dentro de una expresión no se materializa: se traduce a SQL con la consulta que la contiene.
            && !llamada.Ancestors().OfType<LambdaExpressionSyntax>()
                .Any(l => modelo.GetTypeInfo(l).ConvertedType is { Name: "Expression" });
    }

    private static string? EntidadDentro(ITypeSymbol tipo, INamedTypeSymbol entidad, HashSet<ITypeSymbol> vistos)
    {
        for (var t = tipo; t is not null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t, entidad)) return tipo.Name;
        if (!vistos.Add(tipo) || tipo is not INamedTypeSymbol con) return null;

        var partes = con.TypeArguments.AsEnumerable();
        // Solo se abren los tipos que se construyen en la propia consulta; un servicio o un tipo del framework no.
        if (con.IsAnonymousType || con.IsRecord) partes = partes.Concat(con.GetMembers().OfType<IPropertySymbol>().Select(p => p.Type));
        return partes.Select(p => EntidadDentro(p, entidad, vistos)).FirstOrDefault(x => x is not null);
    }

    private static bool SinRastreo(ExpressionSyntax cadena, SemanticModel modelo)
    {
        var accesos = Tramos(cadena, modelo, 0)
            .SelectMany(t => t.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()).ToList();
        return !accesos.Any(m => m.Name.Identifier.Text is "AsTracking")
            && accesos.Any(m => m.Name.Identifier.Text is "AsNoTracking" or "AsNoTrackingWithIdentityResolution"
                || (modelo.GetSymbolInfo(m).Symbol is IPropertySymbol p
                    && ContextoSinRastreo.Value.Contains($"{p.ContainingType.Name}.{p.Name}")));
    }

    /// <summary>La cadena y, si parte de una variable local, la expresión con la que se declaró, hasta cuatro saltos.</summary>
    private static IEnumerable<ExpressionSyntax> Tramos(ExpressionSyntax cadena, SemanticModel modelo, int saltos)
    {
        yield return cadena;
        if (saltos == 4) yield break;

        var origen = cadena;
        while (origen is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m }) origen = m.Expression;
        var declaracion = modelo.GetSymbolInfo(origen).Symbol is ILocalSymbol local
            ? local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax : null;
        if (declaracion?.Initializer?.Value is not { } valor) yield break;
        foreach (var tramo in Tramos(valor, modelo, saltos + 1)) yield return tramo;
    }

    private static string Raiz()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}