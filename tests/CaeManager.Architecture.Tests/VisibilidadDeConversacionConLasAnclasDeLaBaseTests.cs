using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// En un circuito de Blazor Server el DbContext devuelve la <see cref="Conversacion"/> que ya rastrea, con las anclas de
/// antes de una reasignación. La visibilidad se decide con anclas proyectadas (<c>RepartoAdjuntos.ConversacionVisibleAsync</c>
/// o un <c>Select</c>) o con una entidad leída con <c>AsNoTracking()</c>, nunca con una entidad que pueda venir del rastreo
/// (issue #757).
///
/// <para>
/// Cuenta toda llamada a <c>ConversacionVisibleAsync</c> o <c>AdjuntoAlcanzableAsync</c> de Application que recibe una
/// <see cref="Conversacion"/> o un miembro suyo, salvo si la variable de la que sale se inicializa con
/// <c>AsNoTracking()</c> en la propia consulta, no en una subconsulta. No ve las anclas copiadas antes a otra variable ni el criterio aplicado sin esas llamadas.
/// </para>
/// </summary>
public class VisibilidadDeConversacionConLasAnclasDeLaBaseTests
{
    private static readonly HashSet<string> Decisiones = ["ConversacionVisibleAsync", "AdjuntoAlcanzableAsync"];

    /// <summary>
    /// Lo que queda. Solo puede encoger. El motor elige candidatas ya filtradas en SQL por el Cliente empresarial guardado.
    /// </summary>
    private static readonly string[] Pendientes =
    [
        "Comunicaciones/Matching/IMotorCoincidenciaConversacionesService.cs = 1"
    ];

    [Fact]
    public void Nadie_mas_decide_la_visibilidad_con_una_conversacion_que_puede_estar_rastreada()
    {
        var aplicacion = Path.Combine(Raiz(), "src", "CaeManager.Application");
        var arboles = Directory.EnumerateFiles(aplicacion, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Contains("bin"))
            // obj solo aporta los using globales implícitos.
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Contains("obj") || f.EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal))
            .GroupBy(f => f.EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal) ? "usings" : f)
            .Select(g => CSharpSyntaxTree.ParseText(File.ReadAllText(g.First()), path: g.First()))
            .ToList();

        Medir(arboles)
            .GroupBy(x => Path.GetRelativePath(aplicacion, x.Fichero).Replace('\\', '/'))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} = {g.Count()}")
            .Should().Equal(Pendientes,
                "el alcance se decide con las anclas de la base; si se corrigió uno, se quita de la lista");
    }

    [Fact]
    public void El_medidor_distingue_la_entidad_rastreada_de_la_proyeccion_y_de_AsNoTracking()
    {
        const string codigo = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;
            using CaeManager.Domain.Comunicaciones;
            class Sonda(IQueryable<Conversacion> hilos)
            {
                static bool ConversacionVisibleAsync(Guid? cliente, Guid? empresa) => true;
                static bool ConversacionVisibleAsync(Conversacion hilo) => true;
                async Task M()
                {
                    var rastreada = await hilos.FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(rastreada!.ClienteId, rastreada.EmpresaId);     // cuenta
                    _ = ConversacionVisibleAsync(rastreada);                                     // cuenta
                    var dentro = await hilos.Select(h => new { Hilo = h }).FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(dentro!.Hilo);                                  // cuenta
                    foreach (var hilo in await hilos.ToListAsync()) ConversacionVisibleAsync(hilo); // cuenta
                    var limpia = await hilos.AsNoTracking().FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(limpia!);
                    var ancla = await hilos.Select(h => new { h.ClienteId, h.EmpresaId }).FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(ancla!.ClienteId, ancla.EmpresaId);
                    var subconsulta = await hilos.FirstOrDefaultAsync(h => hilos.AsNoTracking().Any(o => o.Id == h.Id));
                    _ = ConversacionVisibleAsync(subconsulta!);                                  // cuenta
                    var unida = await (from h in hilos.AsNoTracking() select new { Hilo = h }).FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(unida!.Hilo);
                    var retomada = await hilos.AsNoTracking().AsTracking().FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(retomada!);                                     // cuenta
                    var limpiaAlFinal = await hilos.AsTracking().AsNoTracking().FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(limpiaAlFinal!);                                // cuenta: basta un AsTracking
                    var unidaRetomada = await (from h in hilos.AsNoTracking() join o in hilos.AsTracking() on h.Id equals o.Id
                                               select new { Hilo = h }).FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(unidaRetomada!.Hilo);                           // cuenta
                    var conIdentidad = await hilos.AsNoTrackingWithIdentityResolution().FirstOrDefaultAsync();
                    _ = ConversacionVisibleAsync(conIdentidad!);
                }
            }
            """;

        Medir([CSharpSyntaxTree.ParseText(codigo, path: "Sonda.cs")]).Select(x => x.Linea)
            .Should().Equal(13, 14, 16, 17, 23, 27, 29, 32);
    }

    private static List<(string Fichero, int Linea)> Medir(IReadOnlyList<SyntaxTree> arboles)
    {
        var referencias = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => Path.GetFileName(f) != "CaeManager.Application.dll" || arboles.Count == 1)
            .Select(f => MetadataReference.CreateFromFile(f));
        var compilacion = CSharpCompilation.Create("medicion", arboles, referencias,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var conversacion = compilacion.GetTypeByMetadataName(typeof(Conversacion).FullName!)!;

        return (from arbol in arboles
                from llamada in arbol.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                where Decisiones.Contains(Nombre(llamada))
                let modelo = compilacion.GetSemanticModel(arbol)
                where llamada.ArgumentList.Arguments.Any(a => SaleDeLaEntidad(a.Expression, modelo, conversacion))
                select (arbol.FilePath, arbol.GetLineSpan(llamada.Span).StartLinePosition.Line + 1)).ToList();
    }

    private static string Nombre(InvocationExpressionSyntax llamada) => llamada.Expression switch
    {
        MemberAccessExpressionSyntax acceso => acceso.Name.Identifier.Text,
        IdentifierNameSyntax nombre => nombre.Identifier.Text,
        _ => ""
    };

    private static bool SaleDeLaEntidad(ExpressionSyntax argumento, SemanticModel modelo, INamedTypeSymbol conversacion)
    {
        var expresiones = argumento.DescendantNodesAndSelf().OfType<ExpressionSyntax>().ToList();
        if (!expresiones.Any(e => SymbolEqualityComparer.Default.Equals(modelo.GetTypeInfo(e).Type, conversacion))) return false;

        var origen = expresiones.OfType<IdentifierNameSyntax>().Select(i => modelo.GetSymbolInfo(i).Symbol)
            .FirstOrDefault(s => s is ILocalSymbol or IParameterSymbol);
        // El parámetro de la extensión que recibe la entidad: se cuenta a quien la llama.
        if (origen is IParameterSymbol { ContainingSymbol: IMethodSymbol metodo } && Decisiones.Contains(metodo.Name)) return false;

        return origen?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax { Initializer.Value: { } valor }
            || !SinRastreo(valor);
    }

    /// <summary>
    /// Si la consulta quita el rastreo en su cadena o en una de sus fuentes; en EF vale para toda ella. Un
    /// <c>AsTracking()</c> en cualquiera de ellas la descarta: puede devolver el rastreo, y ante la duda se cuenta.
    /// </summary>
    private static bool SinRastreo(ExpressionSyntax consulta)
    {
        var llamadas = LlamadasDeLaCadena(consulta).ToList();
        return !llamadas.Contains("AsTracking")
            && llamadas.Any(n => n is "AsNoTracking" or "AsNoTrackingWithIdentityResolution");
    }

    /// <summary>Los métodos encadenados de la consulta y de sus fuentes, sin entrar en los argumentos: ahí están las subconsultas.</summary>
    private static IEnumerable<string> LlamadasDeLaCadena(ExpressionSyntax consulta) => consulta switch
    {
        AwaitExpressionSyntax espera => LlamadasDeLaCadena(espera.Expression),
        ParenthesizedExpressionSyntax parentesis => LlamadasDeLaCadena(parentesis.Expression),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax acceso } =>
            LlamadasDeLaCadena(acceso.Expression).Append(acceso.Name.Identifier.Text),
        QueryExpressionSyntax q => q.Body.Clauses.Select(c => c switch
            {
                JoinClauseSyntax union => union.InExpression,
                FromClauseSyntax otra => otra.Expression,
                _ => null
            })
            .OfType<ExpressionSyntax>().Prepend(q.FromClause.Expression).SelectMany(LlamadasDeLaCadena),
        _ => []
    };

    private static string Raiz()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}
