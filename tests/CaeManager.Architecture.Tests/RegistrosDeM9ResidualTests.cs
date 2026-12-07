using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>Los registros operativos de M9 conservan el diagnóstico depurado de cada fallo.</summary>
public class RegistrosDeM9ResidualTests
{
    private const string UsingsImplicitos = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private const string UsingsImplicitosWeb = """
        global using System.Net.Http.Json;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private static readonly string[] FicherosVigilados =
    [
        "src/CaeManager.Application/Auditoria/RegistroCambioContextoService.cs",
        "src/CaeManager.Application/Bandeja/Queries/ObtenerMiTrabajoAgregado/ObtenerMiTrabajoAgregadoQuery.cs",
        "src/CaeManager.Application/Configuracion/Commands/GuardarVistaRecordada/GuardarVistaRecordadaCommand.cs",
        "src/CaeManager.Application/Cumplimiento/AceptacionContractual/AceptacionFueraDelAlta.cs",
        "src/CaeManager.Application/EstadoMaterializado/Frescura/NotificadorEstadoTenant.cs",
        "src/CaeManager.Application/HerramientasPdf/CrearDocumentosDesdeDivisionCommand.cs",
        "src/CaeManager.Application/Marco/Queries/ObtenerContextoMarco/ObtenerContextoMarcoQuery.cs",
        "src/CaeManager.Application/Retencion/EjecucionPurgaService.cs",
        "src/CaeManager.Application/Usuarios/Commands/CambiarActivacionUsuario/AvisoDeCarteraSinGestorCae.cs",
        "src/CaeManager.Infrastructure/AltaAutonoma/LimpiezaSolicitudesAltaHostedService.cs",
        "src/CaeManager.Infrastructure/Auditing/ParticionesEventosHostedService.cs",
        "src/CaeManager.Infrastructure/Autenticacion/ApiKeyAuthenticationHandler.cs",
        "src/CaeManager.Infrastructure/Autenticacion/EmisorTokenClaveIntegracion.cs",
        "src/CaeManager.Infrastructure/Comercial/StripePaymentProvider.cs",
        "src/CaeManager.Infrastructure/Coordinacion/NotificadorMensajesTiempoReal.cs",
        "src/CaeManager.Infrastructure/Coordinacion/VerificacionSignalRRedisHostedService.cs",
        "src/CaeManager.Infrastructure/Firmas/VerificadorFirmaPdfService.cs",
        "src/CaeManager.Infrastructure/HerramientasPdf/LanzadorProcesoAislado.cs",
        "src/CaeManager.Infrastructure/Identity/PreferenciasCuentaPropia.cs",
        "src/CaeManager.Infrastructure/MultiTenancy/TenantSelladoInterceptor.cs",
        "src/CaeManager.Infrastructure/Plataforma/RegistroLecturaSesionPrivilegiada.cs",
        "src/CaeManager.Infrastructure/Proyectos/CierreEventosTerminadosHostedService.cs",
        "src/CaeManager.Infrastructure/Retencion/PurgaRegistrosCaducadosHostedService.cs",
        "src/CaeManager.Web/Features/Configuracion/Pages/OrdenMenuLateral.razor.cs",
        "src/CaeManager.Web/Features/HerramientasPdf/Pages/FotoAPdf.razor.cs",
        "src/CaeManager.Web/Features/Usuarios/Pages/MiAvatar.razor.cs",
        "src/CaeManager.Web/Features/Usuarios/Pages/Usuarios.razor.cs",
        "src/CaeManager.Web/Program.cs",
        "src/CaeManager.Web/Services/TenantBeneficiarioPorDefectoMiddleware.cs",
    ];

    [Fact]
    public void Los_registros_residuales_de_M9_excluyen_excepciones_y_datos_sensibles()
    {
        var raiz = FuentesDeSrc.RaizDelRepositorio();
        var infracciones = new List<string>();
        foreach (var grupo in FicherosVigilados.GroupBy(ruta => ruta.Split('/')[1]))
        {
            var proyecto = grupo.Key;
            var carpeta = Path.Combine(raiz, "src", proyecto);
            var separador = Path.DirectorySeparatorChar;
            var fuentes = Directory.EnumerateFiles(carpeta, "*.cs", SearchOption.AllDirectories)
                .Select(ruta => (Ruta: ruta, Relativa: Path.GetRelativePath(carpeta, ruta)))
                .Where(fichero => !fichero.Relativa.StartsWith($"obj{separador}", StringComparison.OrdinalIgnoreCase)
                    && !fichero.Relativa.StartsWith($"bin{separador}", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(fichero => Path.GetRelativePath(raiz, fichero.Ruta).Replace('\\', '/'),
                    fichero => File.ReadAllText(fichero.Ruta));

            foreach (var (configuracion, opciones) in SinTransaccionesFueraDeEfTests.Configuraciones)
            {
                var (referencias, usings) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(
                    UsingsDelProyecto(proyecto == "CaeManager.Web"), opciones);
                var arboles = fuentes.ToDictionary(fichero => fichero.Key,
                    fichero => CSharpSyntaxTree.ParseText(fichero.Value, opciones, path: fichero.Key));
                var compilacion = CSharpCompilation.Create(proyecto, [usings, .. arboles.Values],
                    referencias.References.Where(r => !string.Equals(
                        Path.GetFileName(r.Display), proyecto + ".dll", StringComparison.OrdinalIgnoreCase)), referencias.Options);

                foreach (var relativa in grupo)
                {
                    Assert.True(arboles.TryGetValue(relativa, out var arbol), $"Falta el fichero vigilado: {relativa}");
                    var (llamadas, hallazgos) = Analizar(compilacion, arbol!);
                    Assert.True(llamadas > 0, $"No se encontraron llamadas Log* en {relativa} ({configuracion})");
                    infracciones.AddRange(hallazgos.Select(hallazgo => $"{relativa}:{hallazgo} [{configuracion}]"));
                }
            }
        }

        infracciones.Should().BeEmpty("los registros de M9 deben usar solo diagnósticos depurados y datos estructurados seguros");
    }

    [Theory]
    [InlineData("Logger.LogWarning(\n fallo, \"x\");", true)]
    [InlineData("Logger.LogWarning(exception: null, message: \"x\");", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", (object)fallo);", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", new object[] { fallo });", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", new Exception(\"x\"));", true)]
    [InlineData("void Local<T>(T error) where T : Exception { Logger.LogError(\"x {Fallo}\", error); }", true)]
    [InlineData("try { } catch (IOException error) { Logger.LogError(error, \"x\"); }", true)]
    [InlineData("Logger?.LogWarning(\"x {Fallo}\", fallo?.ToString());", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", fallo.ToString());", true)]
    [InlineData("Logger.LogWarning($\"x {fallo}\");", true)]
    [InlineData("Logger.LogWarning(\"x {Detalle}\", fallo.StackTrace);", true)]
    [InlineData("Logger.LogWarning(\"x {Detalle}\", fallo.InnerException?.GetType().Name);", true)]
    [InlineData("Logger?.LogWarning(\"x {Mensaje}\", fallo?.Message);", true)]
    [InlineData("Logger.LogWarning(\"x {Mensaje}\", resultado.Mensaje);", true)]
    [InlineData("Logger.LogWarning(\"x {ArchivoUrl}\", resultado.ArchivoUrl);", true)]
    [InlineData("Logger.LogWarning(\"x {Detalle}\", new TipoInexistente());", true)]
    [InlineData("Logger.LogWarning(\"x {Detalle}\", (object)new TipoInexistente());", true)]
    [InlineData("try { } catch (TipoInexistente) { Logger.LogError(\"x\"); }", true)]
    [InlineData("try { } catch (string) { Logger.LogError(\"x\"); }", true)]
    [InlineData("try { } catch { Logger.LogError(\"x\"); }", false)]
    [InlineData("Logger.LogWarning(\"x {Filas}\", fallo.Filas);", false)]
    [InlineData("Logger.LogWarning(\"x {Filas}\", (fallo)?.Filas);", false)]
    [InlineData("Logger.LogWarning(\"x {Tipo}\", typeof(InvalidOperationException).Name);", false)]
    [InlineData("Logger.LogWarning(\"x {Tipo}\", fallo.GetType().Name);", false)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(fallo));", false)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir((fallo)));", false)]
    [InlineData("Logger.LogWarning(\"x {Diagnostico}\", DiagnosticoExcepcion.Describir(fallo.InnerException!));", true)]
    public void El_detector_distingue_los_argumentos_prohibidos_y_falla_ante_tipos_desconocidos(
        string sentencia, bool infractora)
    {
        var fuente = $$"""
            using CaeManager.Application.Common;
            using Microsoft.Extensions.Logging;
            class Fallo : Exception { public int Filas => 0; }
            class Ejemplo(ILogger Logger)
            {
                void Registrar(Fallo fallo, (string Mensaje, string ArchivoUrl) resultado)
                {
                    {{sentencia}}
                }
            }
            """;

        var (llamadas, infracciones) = Analizar(fuente);
        llamadas.Should().Be(1);
        infracciones.Any().Should().Be(infractora);
    }

    [Fact]
    public void El_detector_resuelve_los_tipos_aportados_por_los_usings_del_SDK_Web()
    {
        const string fuente = """
            class Ejemplo
            {
                void Registrar(WebApplication app, HttpContext contexto)
                {
                    app.Logger.LogWarning("x {Ruta}", contexto.Request.Path.Value);
                }
            }
            """;

        var (llamadas, infracciones) = Analizar(fuente, esWeb: true);
        llamadas.Should().Be(1);
        infracciones.Should().BeEmpty();
        Analizar(fuente).Infracciones.Should().NotBeEmpty();
    }

    private static string UsingsDelProyecto(bool esWeb) =>
        esWeb ? UsingsImplicitos + "\n" + UsingsImplicitosWeb : UsingsImplicitos;

    private static (int Llamadas, IReadOnlyList<string> Infracciones) Analizar(string fuente, bool esWeb = false)
    {
        var (compilacion, arbol) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(fuente);
        var usings = CSharpSyntaxTree.ParseText(UsingsDelProyecto(esWeb), (CSharpParseOptions)arbol.Options);
        return Analizar(compilacion.AddSyntaxTrees(usings), arbol);
    }

    private static (int Llamadas, IReadOnlyList<string> Infracciones) Analizar(CSharpCompilation compilacion, SyntaxTree arbol)
    {
        var modelo = compilacion.GetSemanticModel(arbol, ignoreAccessibility: true);
        var tipoExcepcion = compilacion.GetTypeByMetadataName("System.Exception")
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a System.Exception.");
        var tipoDiagnostico = compilacion.GetTypeByMetadataName("CaeManager.Application.Common.DiagnosticoExcepcion")
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a DiagnosticoExcepcion.");
        var raiz = arbol.GetRoot();
        var infracciones = new List<string>();

        foreach (var captura in raiz.DescendantNodes().OfType<CatchDeclarationSyntax>())
        {
            var tipo = modelo.GetTypeInfo(captura.Type).Type;
            if (TipoSinResolver(tipo) || !EsExcepcion(tipo, tipoExcepcion))
                infracciones.Add($"{Linea(captura)} (tipo de catch sin resolver o ajeno a System.Exception)");
        }

        var llamadas = raiz.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(llamada => Nombre(llamada.Expression).StartsWith("Log", StringComparison.Ordinal)).ToArray();
        foreach (var llamada in llamadas)
        {
            // Razor puede declarar el logger en el archivo generado. Los argumentos se tipan desde el fuente.
            foreach (var argumento in llamada.ArgumentList.Arguments)
            {
                if (argumento.NameColon?.Name.Identifier.ValueText == "exception"
                    || ContieneDatoSensible(argumento.Expression, modelo, tipoExcepcion, tipoDiagnostico))
                    infracciones.Add($"{Linea(argumento)} (argumento sensible o sin resolver en {Nombre(llamada.Expression)})");
            }
        }

        return (llamadas.Length, infracciones);

        int Linea(SyntaxNode nodo) => arbol.GetLineSpan(nodo.Span).StartLinePosition.Line + 1;
    }

    private static string Nombre(ExpressionSyntax expresion) => expresion switch
    {
        SimpleNameSyntax directa => directa.Identifier.ValueText,
        MemberAccessExpressionSyntax miembro => miembro.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax condicional => condicional.Name.Identifier.ValueText,
        _ => "",
    };

    private static bool EsExcepcion(ITypeSymbol? tipo, INamedTypeSymbol tipoExcepcion)
    {
        if (tipo is ITypeParameterSymbol parametro)
            return parametro.ConstraintTypes.Any(restriccion => EsExcepcion(restriccion, tipoExcepcion));

        for (; tipo is not null; tipo = tipo.BaseType)
            if (SymbolEqualityComparer.Default.Equals(tipo, tipoExcepcion))
                return true;
        return false;
    }

    private static bool TipoSinResolver(ITypeSymbol? tipo) => tipo switch
    {
        IErrorTypeSymbol => true,
        IArrayTypeSymbol arreglo => TipoSinResolver(arreglo.ElementType),
        INamedTypeSymbol nombrado => nombrado.TypeArguments.Any(TipoSinResolver),
        _ => false,
    };

    // shortcut: los datos sensibles se buscan en la expresión de cada argumento, añadir análisis de flujo si aparecen variables intermedias con datos crudos.
    private static bool ContieneDatoSensible(ExpressionSyntax argumento, SemanticModel modelo,
        INamedTypeSymbol tipoExcepcion, INamedTypeSymbol tipoDiagnostico)
    {
        var tipoFinal = modelo.GetTypeInfo(argumento);
        if (tipoFinal.Type is null && tipoFinal.ConvertedType is null
            && !argumento.IsKind(SyntaxKind.NullLiteralExpression))
            return true;

        foreach (var expresion in argumento.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            if (expresion is SimpleNameSyntax && expresion.Parent is MemberAccessExpressionSyntax acceso && acceso.Name == expresion
                || expresion is SimpleNameSyntax && expresion.Parent is MemberBindingExpressionSyntax enlace && enlace.Name == expresion)
                continue;

            var miembro = expresion is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax
                ? Nombre(expresion)
                : "";
            if (miembro is "Message" or "MessageText" or "Mensaje" or "ArchivoUrl" or "StackTrace"
                or "InnerException" or "InnerExceptions")
                return true;
            if (miembro == "ToString" && Receptor(expresion) is { } receptor
                && EsExcepcion(modelo.GetTypeInfo(receptor).Type, tipoExcepcion))
                return true;

            var tipos = modelo.GetTypeInfo(expresion);
            if (TipoSinResolver(tipos.Type) || TipoSinResolver(tipos.ConvertedType))
                return true;
            if (EsExcepcion(tipos.Type ?? tipos.ConvertedType, tipoExcepcion)
                && modelo.GetSymbolInfo(expresion).Symbol is not ITypeSymbol
                && !EsUsoPermitidoDeLaExcepcion(expresion, modelo, tipoDiagnostico))
                return true;
        }

        return false;
    }

    private static ExpressionSyntax? Receptor(ExpressionSyntax miembro) => miembro switch
    {
        MemberAccessExpressionSyntax acceso => acceso.Expression,
        MemberBindingExpressionSyntax enlace => enlace.Ancestors().OfType<ConditionalAccessExpressionSyntax>()
            .FirstOrDefault()?.Expression,
        _ => null,
    };

    private static bool EsUsoPermitidoDeLaExcepcion(
        ExpressionSyntax expresion, SemanticModel modelo, INamedTypeSymbol tipoDiagnostico)
    {
        while (expresion.Parent is ExpressionSyntax envoltura
            && (envoltura.IsKind(SyntaxKind.ParenthesizedExpression)
                || envoltura.IsKind(SyntaxKind.SuppressNullableWarningExpression)))
            expresion = envoltura;

        return expresion.Parent switch
        {
            MemberAccessExpressionSyntax acceso => acceso.Expression == expresion,
            ConditionalAccessExpressionSyntax condicional => condicional.Expression == expresion,
            ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax llamada } =>
                modelo.GetSymbolInfo(llamada).Symbol is IMethodSymbol { Name: "Describir" } metodo
                && SymbolEqualityComparer.Default.Equals(metodo.ContainingType, tipoDiagnostico),
            _ => false,
        };
    }
}
