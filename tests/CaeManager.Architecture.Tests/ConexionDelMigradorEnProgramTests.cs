using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace CaeManager.Architecture.Tests;

public class ConexionDelMigradorEnProgramTests
{
    [Fact]
    public void MigrarBaseDeDatosAsync_limita_la_espera_solo_en_el_contexto_que_ejecuta_las_migraciones()
    {
        var ruta = Path.Combine(FuentesDeSrc.RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs");
        var programa = CSharpSyntaxTree.ParseText(File.ReadAllText(ruta)).GetCompilationUnitRoot();
        var migrar = Assert.Single(programa.Members.OfType<GlobalStatementSyntax>()
            .Select(s => s.Statement).OfType<LocalFunctionStatementSyntax>(),
            f => f.Identifier.ValueText == "MigrarBaseDeDatosAsync");
        var nodos = migrar.DescendantNodes().ToArray();

        var cadena = Assert.Single(nodos.OfType<VariableDeclaratorSyntax>(),
            v => v.Identifier.ValueText == "cadenaMigraciones");
        var origen = Assert.IsType<BinaryExpressionSyntax>(cadena.Initializer!.Value);
        Assert.Equal(SyntaxKind.CoalesceExpression, origen.Kind());
        Assert.IsType<ThrowExpressionSyntax>(origen.Right);
        Assert.True(SyntaxFactory.AreEquivalent(origen.Left,
            SyntaxFactory.ParseExpression("""configuration.GetConnectionString("CaeManagerDb")""")),
            "La cadena original debe proceder directamente de CaeManagerDb.");

        nodos.OfType<SimpleNameSyntax>().Should().NotContain(n => n.Identifier.ValueText == "UseNpgsql",
            "solo ConexionMigracionesEf debe configurar el proveedor del migrador");
        var contexto = Assert.Single(nodos.OfType<ObjectCreationExpressionSyntax>(),
            c => c.Type.GetLastToken().ValueText == "CaeManagerDbContext");
        var opciones = LlamadaConCadenaOriginal("ConexionMigracionesEf", "CrearOpciones");
        Assert.Same(opciones, contexto.ArgumentList!.Arguments[0].Expression);
        var variable = Assert.IsType<VariableDeclaratorSyntax>(contexto.Parent!.Parent);
        var migracion = Assert.Single(nodos.OfType<InvocationExpressionSyntax>(),
            i => i.Expression.GetLastToken().ValueText == "MigrateAsync");
        Assert.True(SyntaxFactory.AreEquivalent(migracion.Expression,
            SyntaxFactory.ParseExpression($"{variable.Identifier.Text}.Database.MigrateAsync")),
            "MigrateAsync debe usar el contexto creado con las opciones limitadas.");

        LlamadaConCadenaOriginal("TransicionLineaBaseCompactada", "AplicarAsync");
        LlamadaConCadenaOriginal("ClaveContextoRls", "RegistrarAsync");
        // Los tres argumentos agotan los usos de la cadena. También se detecta una reasignación previa.
        nodos.OfType<IdentifierNameSyntax>().Count(n => n.Identifier.ValueText == cadena.Identifier.ValueText)
            .Should().Be(3);

        InvocationExpressionSyntax LlamadaConCadenaOriginal(string tipo, string metodo)
        {
            var llamada = Assert.Single(nodos.OfType<InvocationExpressionSyntax>(),
                i => i.Expression is MemberAccessExpressionSyntax acceso
                     && acceso.Expression.GetLastToken().ValueText == tipo
                     && acceso.Name.Identifier.ValueText == metodo);
            var argumento = Assert.IsType<IdentifierNameSyntax>(llamada.ArgumentList.Arguments[0].Expression);
            argumento.Identifier.ValueText.Should().Be(cadena.Identifier.ValueText,
                $"{tipo}.{metodo} debe recibir la cadena original de CaeManagerDb");
            return llamada;
        }
    }
}
