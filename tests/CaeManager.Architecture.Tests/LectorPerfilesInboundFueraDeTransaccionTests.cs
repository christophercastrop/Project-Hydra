using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>Sin consumidor ni permiso de ejecución para el rol de la aplicación. La consulta de control
/// solo vive en integración. La lectura que deja traza se protege antes de abrir la conexión.</summary>
public class LectorPerfilesInboundFueraDeTransaccionTests
{
    private const string Funcion = "app_inbound_perfiles_del_contrato";
    private const string Fixture = "tests/CaeManager.IntegrationTests/Inbound/AutorizacionesLectura/LecturaInboundBajoRuntimeTests.Perfiles.cs";
    private static readonly Regex Comentario = new(@"^\s*//.*$", RegexOptions.Multiline);

    [Fact]
    public void El_control_de_integracion_rechaza_ambas_transacciones_antes_de_abrir_la_conexion()
    {
        var codigo = File.ReadAllText(Ruta(Fixture));
        Protegido(codigo).Should().BeTrue();
        Protegido(codigo.Replace("contexto.Database.CurrentTransaction is not null || ", "", StringComparison.Ordinal))
            .Should().BeFalse("sin la transacción de EF");
        Protegido(codigo.Replace(" || System.Transactions.Transaction.Current is not null", "", StringComparison.Ordinal))
            .Should().BeFalse("sin la transacción ambiental");
        Protegido(codigo.Replace("if (contexto.Database.CurrentTransaction", "await contexto.Database.OpenConnectionAsync(); if (contexto.Database.CurrentTransaction",
            StringComparison.Ordinal)).Should().BeFalse("una guarda tardía no protege la lectura");
    }

    private static bool Protegido(string codigo)
    {
        var metodo = CSharpSyntaxTree.ParseText(codigo).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "PerfilesFueraDeTransaccionAsync");
        static string Codigo(Microsoft.CodeAnalysis.SyntaxNode nodo) => string.Concat(nodo.DescendantTokens().Select(t => t.Text));

        return metodo.Body!.Statements is [IfStatementSyntax { Statement: ThrowStatementSyntax } guarda, var abrir, TryStatementSyntax consulta]
            && Codigo(guarda.Condition) == "contexto.Database.CurrentTransactionisnotnull||System.Transactions.Transaction.Currentisnotnull"
            && Codigo(abrir) == "awaitcontexto.Database.OpenConnectionAsync();"
            && Codigo(consulta.Block.Statements.First()) == "varfilas=awaitPerfilesAsync(contexto,contrato);";
    }

    [Fact]
    public void Ningun_codigo_de_produccion_invoca_la_funcion_fuera_de_las_migraciones()
    {
        var raiz = RaizDelRepositorio();
        var src = Path.Combine(raiz, "src");
        var migraciones = Path.Combine(src, "CaeManager.Migrations.PostgreSQL") + Path.DirectorySeparatorChar;

        var quienes = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(migraciones, StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => SinComentarios(File.ReadAllText(f)).Contains(Funcion, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(raiz, f).Replace('\\', '/'))
            .ToList();

        quienes.Should().BeEmpty("el rol de ejecución carece de EXECUTE y no hay consumidor de esta lectura");
    }

    private static string SinComentarios(string codigo) => Comentario.Replace(codigo.ReplaceLineEndings("\n"), string.Empty);

    private static string Ruta(string relativa) => Path.Combine(RaizDelRepositorio(), relativa.Replace('/', Path.DirectorySeparatorChar));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        actual.Should().NotBeNull("los tests tienen que correr dentro del repositorio");
        return actual!.FullName;
    }
}
