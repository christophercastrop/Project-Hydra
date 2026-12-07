using CaeManager.Application.Common;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

public class RegistrosDeM9AsistenteIaVisitasTests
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
    [InlineData("src/CaeManager.Application/DocumentosIa/DocumentAIRouterService.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Antelacion/ReevaluarExpedientesTrasCambioDeAcreditacionBehavior.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/AnadirTrabajadorAVisita/AnadirTrabajadorAVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/CrearVisita/CrearVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/EditarVisita/EditarVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/EnviarPaqueteAcreditacionVisita/EnviarPaqueteAcreditacionVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/QuitarTrabajadorDeVisita/QuitarTrabajadorDeVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/ReabrirExpedienteVisita/ReabrirExpedienteVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Commands/ReactivarVisita/ReactivarVisitaCommand.cs")]
    [InlineData("src/CaeManager.Application/Visitas/Eventos/EvaluarExpedienteAlCambiarDocumentacionHandler.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicAsistenteIaService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDecisionesCerradasService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDeteccionGestionCorreoService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDeteccionIntencionCaeService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDeteccionRelevanciaCaeService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDeteccionVisitaCorreoService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicDocumentAIProvider.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicExtraccionTrabajadoresIaService.cs")]
    [InlineData("src/CaeManager.Infrastructure/AsistenteIa/AnthropicRedaccionRespuestaIaService.cs")]
    [InlineData("src/CaeManager.Infrastructure/DocumentosIa/PdfSharpClasificadorDocumentoService.cs")]
    [InlineData("src/CaeManager.Infrastructure/DocumentosIa/PdfSharpExtractorTextoDigitalService.cs")]
    [InlineData("src/CaeManager.Infrastructure/DocumentosIa/PdfToPngRasterizadorPaginasPdfService.cs")]
    public void Los_registros_operativos_excluyen_excepciones_y_mensajes(string relativa)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull("los tests tienen que correr dentro del repositorio");

        var ruta = Path.Combine(raiz!.FullName, relativa);
        File.Exists(ruta).Should().BeTrue($"el fichero protegido por M9 debe existir: {relativa}");
        var fuente = File.ReadAllText(ruta);
        foreach (var (configuracion, opciones) in SinTransaccionesFueraDeEfTests.Configuraciones)
        {
            var llamadas = AnalizarRegistros(fuente, relativa, opciones).ToList();
            llamadas.Should().NotBeEmpty($"el detector debe observar registros en {relativa} en {configuracion}");
            llamadas.Where(llamada => llamada.Infractora).Select(llamada => $"{relativa}:{llamada.Linea}")
                .Should().BeEmpty($"el registro en {configuracion} solo debe conservar el diagnóstico depurado");
        }
    }

    [Theory]
    [InlineData("Logger.LogWarning(\n fallo, \"x\");", true)]
    [InlineData("Logger.LogWarning(exception: null, message: \"x\");", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", (object)fallo);", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo.ToString());", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo?.ToString());", true)]
    [InlineData("Logger.LogError($\"x {fallo}\");", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo.StackTrace);", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", new object[] { fallo.InnerException });", true)]
    [InlineData("try { } catch (IOException error) { Logger.LogError(error, \"x\"); }", true)]
    [InlineData("try { } catch (IOException) { Logger.LogWarning(\"x\"); }", false)]
    [InlineData("Logger?.LogWarning(\"x {Mensaje}\", fallo?.Message);", true)]
    [InlineData("Logger.LogWarning(\"x {Mensaje}\", resultado.Mensaje);", true)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(fallo), fallo.Message);", true)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(fallo));", false)]
    [InlineData("Logger.LogWarning(\"x {CodigoError}\", resultado.Codigo);", false)]
    public void El_detector_distingue_los_datos_prohibidos_del_diagnostico_depurado(string sentencia, bool infractora)
    {
        var fuente = $$"""
            using CaeManager.Application.Common;
            class Fallo : Exception { }
            class Ejemplo(ILogger Logger)
            {
                void Registrar(Fallo fallo, (string Mensaje, string Codigo) resultado)
                {
                    {{sentencia}}
                }
            }
            """;

        AnalizarRegistros(fuente).Should().ContainSingle().Which.Infractora.Should().Be(infractora);
    }

    [Theory]
    [InlineData("ExcepcionInexistente")]
    [InlineData("string")]
    public void El_detector_falla_si_el_tipo_del_catch_no_es_una_excepcion_resuelta(string tipo)
    {
        var fuente = $$"""
            class Ejemplo(ILogger Logger)
            {
                void Registrar()
                {
                    try { } catch ({{tipo}} error) { Logger.LogWarning("x"); }
                }
            }
            """;

        Action analizar = () => AnalizarRegistros(fuente, "Capturas.cs").ToList();
        analizar.Should().Throw<InvalidOperationException>()
            .WithMessage($"Capturas.cs:5: el tipo {tipo} del catch debe resolverse y derivar de System.Exception.");
    }

    private static IEnumerable<(int Linea, bool Infractora)> AnalizarRegistros(
        string fuente, string fichero = "Ejemplo.cs", CSharpParseOptions? opciones = null)
    {
        var (compilacion, arbol) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(fuente, opciones);
        compilacion = compilacion.AddSyntaxTrees(CSharpSyntaxTree.ParseText(UsingsImplicitos, (CSharpParseOptions)arbol.Options));
        var modelo = compilacion.GetSemanticModel(arbol);
        var tipoExcepcion = compilacion.GetTypeByMetadataName(typeof(Exception).FullName!)
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a System.Exception.");
        var tipoDiagnostico = compilacion.GetTypeByMetadataName(typeof(DiagnosticoExcepcion).FullName!)
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a DiagnosticoExcepcion.");

        var raiz = arbol.GetRoot();
        // Toda captura tipada debe resolverse para que el detector pueda reconocer sus excepciones.
        foreach (var captura in raiz.DescendantNodes().OfType<CatchDeclarationSyntax>())
        {
            var tipo = (modelo.GetDeclaredSymbol(captura) as ILocalSymbol)?.Type ?? modelo.GetTypeInfo(captura.Type).Type;
            if (tipo is IErrorTypeSymbol || !EsExcepcion(tipo, tipoExcepcion))
            {
                var linea = arbol.GetLineSpan(captura.Span).StartLinePosition.Line + 1;
                throw new InvalidOperationException($"{fichero}:{linea}: el tipo {captura.Type} del catch debe resolverse y derivar de System.Exception.");
            }
        }

        foreach (var llamada in raiz.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var nombre = llamada.Expression switch
            {
                SimpleNameSyntax directa => directa.Identifier.ValueText,
                MemberAccessExpressionSyntax miembro => miembro.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax condicional => condicional.Name.Identifier.ValueText,
                _ => "",
            };
            if (!nombre.StartsWith("Log", StringComparison.Ordinal)) continue;

            var infractora = llamada.ArgumentList.Arguments.Any(argumento =>
                argumento.NameColon?.Name.Identifier.ValueText == "exception"
                || ContieneMiembroSensible(argumento.Expression)
                || argumento.Expression.DescendantNodesAndSelf(nodo => !EsDiagnosticoDepurado(nodo))
                    .OfType<ExpressionSyntax>().Any(ExponeExcepcion));
            yield return (arbol.GetLineSpan(llamada.Span).StartLinePosition.Line + 1, infractora);
        }

        bool EsDiagnosticoDepurado(SyntaxNode nodo) =>
            nodo is InvocationExpressionSyntax invocacion
            && modelo.GetSymbolInfo(invocacion).Symbol is IMethodSymbol metodo
            && metodo.Name == nameof(DiagnosticoExcepcion.Describir)
            && SymbolEqualityComparer.Default.Equals(metodo.ContainingType, tipoDiagnostico);

        bool ExponeExcepcion(ExpressionSyntax expresion)
        {
            var tipo = modelo.GetTypeInfo(expresion).Type;
            if (tipo is null || modelo.GetSymbolInfo(expresion).Symbol is ITypeSymbol)
                return false;
            return EsExcepcion(tipo, tipoExcepcion);
        }
    }

    private static bool EsExcepcion(ITypeSymbol? tipo, INamedTypeSymbol tipoExcepcion)
    {
        for (; tipo is not null; tipo = tipo.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(tipo, tipoExcepcion))
                return true;
            if (tipo is ITypeParameterSymbol parametro)
                return parametro.ConstraintTypes.Any(restriccion => EsExcepcion(restriccion, tipoExcepcion));
        }
        return false;
    }

    // shortcut: los argumentos se analizan dentro de su expresión, añadir análisis de flujo cuando el registro reciba valores copiados antes a variables.
    private static bool ContieneMiembroSensible(ExpressionSyntax expresion) =>
        expresion.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(nombre =>
            nombre.Identifier.ValueText is "Message" or "Mensaje" or "StackTrace"
            && nombre.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax);
}
