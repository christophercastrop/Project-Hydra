using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>Los registros operativos de M9 conservan el diagnóstico depurado de cada fallo.</summary>
public class RegistrosDeM9SinDatosSensiblesTests
{
    private const string UsingsImplicitos = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.Extensions.Logging;
        """;

    [Theory]
    [InlineData("src/CaeManager.Application/Inbound/CredencialesAcceso/Commands/RotarClaveFirmaCredenciales/RotarClaveFirmaCredencialesCommand.cs")]
    [InlineData("src/CaeManager.Web/Features/Inbound/TenantTec/Servicios/SubidaDocumentoTenantTecConBackend.cs")]
    [InlineData("src/CaeManager.Web/Features/Comunicaciones/Pages/Bandeja.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Comunicaciones/Pages/Buzon.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Comunicaciones/Pages/Macros.razor.cs")]
    public void Las_llamadas_de_registro_no_reciben_excepciones_enteras_mensajes_ni_urls_de_archivo(string relativa)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull("los tests tienen que correr dentro del repositorio");

        var fuente = File.ReadAllText(Path.Combine(raiz!.FullName, relativa));
        foreach (var (configuracion, opciones) in SinTransaccionesFueraDeEfTests.Configuraciones)
        {
            var llamadas = AnalizarRegistros(fuente, opciones).ToList();
            llamadas.Should().NotBeEmpty($"el instrumento tiene que ver las llamadas de registro de {relativa} en {configuracion}");
            llamadas.Where(llamada => llamada.Infractora).Select(llamada => $"{relativa}:{llamada.Linea}")
                .Should().BeEmpty($"los registros de M9 en {configuracion} deben usar un diagnóstico depurado y datos estructurados seguros");
        }
    }

    [Theory]
    [InlineData("Logger.LogWarning(\n ex, \"x\");", true)]
    [InlineData("Logger.LogWarning(exception, \"x\");", true)]
    [InlineData("Logger.LogWarning(exception: null, message: \"x\");", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", fallo);", true)]
    [InlineData("try { } catch (IOException error) { Logger.LogError(error, \"x\"); }", true)]
    [InlineData("Logger?.LogWarning(\"x {Mensaje}\", fallo?.Message);", true)]
    [InlineData("Logger.LogWarning(\"x {Mensaje}\", resultado.Mensaje);", true)]
    [InlineData("Logger.LogWarning(\"x {ArchivoUrl}\", resultado.ArchivoUrl);", true)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(ex));", false)]
    public void El_detector_distingue_los_argumentos_prohibidos_del_diagnostico_depurado(string sentencia, bool infractora)
    {
        var fuente = $$"""
            using CaeManager.Application.Common;
            class Fallo : Exception { }
            class Ejemplo(ILogger Logger)
            {
                void Registrar(Exception ex, string exception, Fallo fallo, (string Mensaje, string ArchivoUrl) resultado)
                {
                    {{sentencia}}
                }
            }
            """;

        AnalizarRegistros(fuente).Should().ContainSingle().Which.Infractora.Should().Be(infractora);
    }

    private static IEnumerable<(int Linea, bool Infractora)> AnalizarRegistros(string fuente, CSharpParseOptions? opciones = null)
    {
        var (compilacion, arbol) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(fuente, opciones);
        compilacion = compilacion.AddSyntaxTrees(CSharpSyntaxTree.ParseText(UsingsImplicitos, (CSharpParseOptions)arbol.Options));
        var modelo = compilacion.GetSemanticModel(arbol);
        var tipoExcepcion = compilacion.GetTypeByMetadataName("System.Exception")
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a System.Exception.");

        foreach (var llamada in arbol.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var nombre = llamada.Expression switch
            {
                SimpleNameSyntax directa => directa.Identifier.ValueText,
                MemberAccessExpressionSyntax miembro => miembro.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax condicional => condicional.Name.Identifier.ValueText,
                _ => "",
            };
            if (!nombre.StartsWith("Log", StringComparison.Ordinal)) continue;

            var argumentos = llamada.ArgumentList.Arguments;
            var infractora = argumentos.Any(argumento => argumento.NameColon?.Name.Identifier.ValueText == "exception"
                || EsExcepcion(modelo.GetTypeInfo(argumento.Expression).Type, tipoExcepcion)
                || ContieneDatoSensible(argumento.Expression));
            infractora |= argumentos.FirstOrDefault()?.Expression is IdentifierNameSyntax primero
                && primero.Identifier.ValueText is "ex" or "exception";
            yield return (arbol.GetLineSpan(llamada.Span).StartLinePosition.Line + 1, infractora);
        }
    }

    private static bool EsExcepcion(ITypeSymbol? tipo, INamedTypeSymbol tipoExcepcion)
    {
        for (; tipo is not null; tipo = tipo.BaseType)
            if (SymbolEqualityComparer.Default.Equals(tipo, tipoExcepcion)) return true;
        return false;
    }

    // shortcut: los datos sensibles se buscan en la expresión de cada argumento, añadir análisis de flujo si se guardan en variables intermedias.
    private static bool ContieneDatoSensible(ExpressionSyntax expresion) =>
        expresion.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(nombre =>
            nombre.Identifier.ValueText == "ArchivoUrl"
            || (nombre.Identifier.ValueText is "Message" or "Mensaje"
                && nombre.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax));
}
