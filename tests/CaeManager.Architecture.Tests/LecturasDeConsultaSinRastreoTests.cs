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
/// entidad dentro. Fuera de alcance: los Commands y los repositorios, que leen para guardar, e Infrastructure. Un
/// <c>AsNoTracking()</c> que no esté en la propia cadena ni en la variable de la que parte no se ve y cuenta como rastreo.
/// </para>
/// </summary>
public class LecturasDeConsultaSinRastreoTests
{
    private static readonly HashSet<string> Materializadores =
    [
        "ToListAsync", "ToArrayAsync", "ToDictionaryAsync", "ToHashSetAsync", "FirstAsync", "FirstOrDefaultAsync",
        "SingleAsync", "SingleOrDefaultAsync", "LastAsync", "LastOrDefaultAsync", "AsAsyncEnumerable", "ForEachAsync"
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
            class Sonda(IQueryable<Centro> centros)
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
                }
            }
            """;

        MedirArboles([CSharpSyntaxTree.ParseText(codigo, path: "Sonda.cs")], _ => "Sonda.cs")
            .Select(x => (x.Linea, x.Entidad)).Should().Equal((8, "Centro"), (9, "Centro"), (11, "Centro"));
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
                    || !Materializadores.Contains(acceso.Name.Identifier.Text)
                    || (modelo.GetTypeInfo(acceso.Expression).Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() is not { } fila
                    || EntidadDentro(fila, entidad, []) is not { } leida
                    || SinRastreo(acceso.Expression, modelo, 0)) continue;
                resultado.Add((nombre(arbol.FilePath), arbol.GetLineSpan(acceso.Name.Span).StartLinePosition.Line + 1, leida));
            }
        }

        return resultado.OrderBy(x => x.Item1, StringComparer.Ordinal).ThenBy(x => x.Item2).ToList();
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

    private static bool SinRastreo(ExpressionSyntax cadena, SemanticModel modelo, int saltos)
    {
        if (cadena.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Any(m => m.Name.Identifier.Text is "AsNoTracking" or "AsNoTrackingWithIdentityResolution"
                || (modelo.GetSymbolInfo(m).Symbol is IPropertySymbol p
                    && ContextoSinRastreo.Value.Contains($"{p.ContainingType.Name}.{p.Name}")))) return true;
        if (saltos == 4) return false;

        // La variable o la ayuda local de la que parte la cadena.
        var origen = cadena;
        while (origen is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m }) origen = m.Expression;
        var declaracion = modelo.GetSymbolInfo(origen).Symbol is ILocalSymbol local
            ? local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax : null;
        return declaracion?.Initializer?.Value is { } valor && SinRastreo(valor, modelo, saltos + 1);
    }

    private static string Raiz()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}