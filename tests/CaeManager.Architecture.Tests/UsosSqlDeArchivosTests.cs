using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

public class UsosSqlDeArchivosTests
{
    private static string Raiz()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CaeManager.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Falta el árbol fuente de CaeManager.");
    }

    private const string Borrado = """DELETE FROM "ArchivosPendientesDeReferencia" WHERE "TenantId" = @tenant AND "Clave" = @clave""";
    private const string Rol = "SELECT current_user::text";

    [Fact]
    public void EnElLote_es_privado_y_solo_ejecuta_los_dos_literales_revisados()
    {
        var fuente = File.ReadAllText(Path.Combine(Raiz(),
            "src/CaeManager.Infrastructure/Persistence/Interceptors/TomaDeArchivoApuntadoInterceptor.cs"));
        SoloDosLiterales(fuente).Should().BeTrue();
        SoloDosLiterales(fuente.Replace("private static DbCommand EnElLote", "public static DbCommand EnElLote", StringComparison.Ordinal))
            .Should().BeFalse();
        SoloDosLiterales(fuente.Replace(Borrado, "DELETE FROM otra", StringComparison.Ordinal)).Should().BeFalse();
        SoloDosLiterales(fuente.Replace("\"" + Rol + "\"", "sentencia", StringComparison.Ordinal)).Should().BeFalse();
        SoloDosLiterales(fuente.Replace("return comando;", "EnElLote(delLote, sql); return comando;", StringComparison.Ordinal))
            .Should().BeFalse();
    }

    private static bool SoloDosLiterales(string fuente)
    {
        var raiz = CSharpSyntaxTree.ParseText(fuente).GetRoot();
        var metodos = raiz.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText == "EnElLote").ToArray();
        if (metodos is not [var fabrica] || !fabrica.Modifiers.Any(m => m.IsKind(SyntaxKind.PrivateKeyword)))
            return false;
        var usos = raiz.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(n => n.Identifier.ValueText == "EnElLote").ToArray();
        if (usos.Length != 2)
            return false;
        var textos = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["QuitarApunteAsync"] = Borrado,
            ["EsAprovisionamientoAsync"] = Rol
        };
        foreach (var uso in usos)
        {
            if (uso.Parent is not InvocationExpressionSyntax llamada
                || llamada.ArgumentList.Arguments.Count != 2
                || llamada.ArgumentList.Arguments[0].Expression.ToString() != "delLote"
                || llamada.ArgumentList.Arguments[1].Expression is not LiteralExpressionSyntax literal
                || uso.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is not { } metodo
                || !textos.Remove(metodo.Identifier.ValueText, out var esperado)
                || literal.Token.ValueText != esperado)
                return false;
        }
        return true;
    }

    [Fact]
    public void ConsultaDeTenant_solo_se_usa_en_los_seis_puntos_revisados()
    {
        var src = Path.Combine(Raiz(), "src");
        var reales = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".razor")
            .Select(f => (Ruta: Path.GetRelativePath(src, f).Replace('\\', '/'), Archivo: f))
            .Where(f => !f.Ruta.Split('/').Any(c => c is "bin" or "obj"))
            .SelectMany(f => Llamadores(f.Ruta, File.ReadAllText(f.Archivo))).ToList();
        const string infraestructura = "CaeManager.Infrastructure/";
        reales.Should().BeEquivalentTo(new[]
        {
            infraestructura + "Exportacion/ExportacionCompletaTenant.cs:EscribirDocumentosAsync",
            infraestructura + "Exportacion/ExportacionCompletaTenant.cs:LeerConjunto",
            infraestructura + "FileStorage/ContribucionReferenciasArchivo.cs:De",
            infraestructura + "Inbound/Persistence/ExportacionObservacionesSombra.cs:Leer",
            infraestructura + "Inbound/Persistence/UsuarioControlAccesoCentroRepository.cs:CentrosDeBajaAsignadosAsync",
            infraestructura + "Inbound/Persistence/UsuarioControlAccesoCentroRepository.cs:CentrosDeBajaAsignadosAsync"
        });
        Llamadores("extra.cs", "class Extra { void Nuevo() => ConsultaDeTenant<Empresa>(db, id); }")
            .Should().Equal("extra.cs:Nuevo");
    }

    private static IEnumerable<string> Llamadores(string ruta, string texto)
    {
        if (!texto.Contains("ConsultaDeTenant", StringComparison.Ordinal))
            yield break;
        foreach (var nombre in CSharpSyntaxTree.ParseText(texto).GetRoot().DescendantNodes()
                     .OfType<SimpleNameSyntax>().Where(n => n.Identifier.ValueText == "ConsultaDeTenant"))
        {
            var metodo = nombre.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            yield return ruta + ":" + metodo?.Identifier.ValueText;
        }
    }
}
