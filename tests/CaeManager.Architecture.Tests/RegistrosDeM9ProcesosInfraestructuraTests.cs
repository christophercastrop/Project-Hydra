using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CaeManager.Architecture.Tests;

public class RegistrosDeM9ProcesosInfraestructuraTests
{
    private static readonly string[] FicherosVigilados =
    [
        "BandejaSalida/DespachadorBandejaSalida.cs",
        "BandejaSalida/DespachadorBandejaSalidaHostedService.cs",
        "Conversion/LibreOfficeConversorWordPdfService.cs",
        "Conversion/LimpiezaTemporalesConversionWordHostedService.cs",
        "Dashboard/CierreMensualCuadroDireccionHostedService.cs",
        "Dashboard/RegistroLiquidacionesOperadorCae.cs",
        "DataProtection/VerificacionDataProtectionS3HostedService.cs",
        "DataProtection/VerificacionKmsHostedService.cs",
        "Documentos/ConciliacionAcreditacionesEmpresaHostedService.cs",
        "EstadoMaterializado/AvisoEstadoTrasConfirmarInterceptor.cs",
        "EstadoMaterializado/CambioDeDiaEstadoMaterializadoHostedService.cs",
        "EstadoMaterializado/ColaEstadoMaterializadoHostedService.cs",
        "EstadoMaterializado/EncoladoTrasAmbitoSinRecalculo.cs",
        "EstadoMaterializado/ProcesadorColaEstadoMaterializado.cs",
        "EstadoMaterializado/RecalculoEstadoEnLinea.cs",
        "Exportacion/GeneradorExportacionCompletaHostedService.cs",
    ];

    [Fact]
    public void Los_procesos_de_infraestructura_registran_diagnosticos_saneados()
    {
        const string proyecto = "CaeManager.Infrastructure";
        var carpeta = Path.Combine(FuentesDeSrc.RaizDelRepositorio(), "src", proyecto);
        // Usings implícitos de Microsoft.NET.Sdk, habilitados en Directory.Build.props.
        var (referencias, usings) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """);
        var separador = Path.DirectorySeparatorChar;
        var arboles = Directory.EnumerateFiles(carpeta, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Fichero: f, Ruta: Path.GetRelativePath(carpeta, f)))
            .Where(f => !f.Ruta.StartsWith($"obj{separador}", StringComparison.OrdinalIgnoreCase)
                        && !f.Ruta.StartsWith($"bin{separador}", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.Ruta.Replace('\\', '/'), f => CSharpSyntaxTree.ParseText(
                File.ReadAllText(f.Fichero), (CSharpParseOptions)usings.Options, path: f.Ruta.Replace('\\', '/')));
        var compilacion = CSharpCompilation.Create(proyecto, [usings, .. arboles.Values],
            referencias.References.Where(r => Path.GetFileName(r.Display) != proyecto + ".dll"), referencias.Options);

        var infracciones = new List<string>();
        foreach (var ruta in FicherosVigilados)
        {
            Assert.True(arboles.TryGetValue(ruta, out var arbol), $"Falta el fichero vigilado: {ruta}");
            infracciones.AddRange(Inspeccionar(compilacion, arbol!));
        }

        infracciones.Should().BeEmpty("los registros M9 admiten el diagnóstico saneado de la excepción");
    }

    [Theory]
    [InlineData("logger.LogError(\n    ObtenerFallo(),\n    \"Falló la operación\");", "argumento de tipo Exception")]
    [InlineData("logger.LogError(\"Falló la operación {Fallo}\", (object)fallo);", "argumento de tipo Exception")]
    [InlineData("logger.LogError(exception: null, message: \"Falló la operación\");", "argumento exception:")]
    [InlineData("logger.LogWarning($\"Falló la operación: {fallo?.Message}\");", "acceso a .Message o .Mensaje")]
    [InlineData("logger.LogInformation(\"Falló la operación {Texto}\", resultado.Mensaje);", "acceso a .Message o .Mensaje")]
    public void Detecta_argumentos_prohibidos_en_llamadas_validas(string llamada, string motivo)
    {
        var (compilacion, arbol) = CrearEjemplo(llamada);

        Assert.Contains(motivo, Assert.Single(Inspeccionar(compilacion, arbol)));
    }

    [Fact]
    public void Admite_texto_fijo_ids_y_diagnostico_saneado()
    {
        var (compilacion, arbol) = CrearEjemplo("""
            // logger.LogError(fallo, fallo.Message);
            logger.LogError("Falló el proceso del Tenant propietario {TenantId}. {Diagnostico}",
                tenantId, DiagnosticoExcepcion.Describir(fallo));
            logger.LogInformation("El literal dice .Message, .Mensaje y exception:");
            """);

        Inspeccionar(compilacion, arbol).Should().BeEmpty();
    }

    private static (CSharpCompilation Compilacion, SyntaxTree Arbol) CrearEjemplo(string llamada) =>
        SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo($$"""
            using System;
            using System.IO;
            using CaeManager.Application.Common;
            using Microsoft.Extensions.Logging;

            class Proceso
            {
                record Resultado(string Mensaje);
                static IOException ObtenerFallo() => new IOException();

                void Registrar(ILogger logger, Guid tenantId, Exception fallo, Resultado resultado)
                {
                    {{llamada}}
                }
            }
            """);

    private static List<string> Inspeccionar(CSharpCompilation compilacion, SyntaxTree arbol)
    {
        var llamadas = arbol.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(l => NombreDeLlamada(l.Expression).StartsWith("Log", StringComparison.Ordinal)).ToArray();
        Assert.True(llamadas.Length > 0, $"No se encontraron llamadas Log* en {arbol.FilePath}");
        var modelo = compilacion.GetSemanticModel(arbol);
        var infracciones = new List<string>();

        foreach (var llamada in llamadas)
        {
            var linea = llamada.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var ubicacion = $"{arbol.FilePath}:{linea}";
            Assert.True(modelo.GetSymbolInfo(llamada).Symbol is IMethodSymbol, $"No se pudo resolver el registro en {ubicacion}");
            foreach (var argumento in llamada.ArgumentList.Arguments)
            {
                var motivo = MotivoDeInfraccion(argumento, modelo);
                if (motivo is not null)
                    infracciones.Add($"{ubicacion} ({NombreDeLlamada(llamada.Expression)}): {motivo}");
            }
        }

        return infracciones;
    }

    private static string NombreDeLlamada(ExpressionSyntax expresion) => expresion switch
    {
        SimpleNameSyntax nombre => nombre.Identifier.ValueText,
        MemberAccessExpressionSyntax acceso => acceso.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax acceso => acceso.Name.Identifier.ValueText,
        _ => "",
    };

    private static string? MotivoDeInfraccion(ArgumentSyntax argumento, SemanticModel modelo)
    {
        if (argumento.NameColon?.Name.Identifier.ValueText == "exception")
            return "argumento exception:";

        if (argumento.Expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(n =>
                (n is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax) && NombreDeLlamada(n) is "Message" or "Mensaje"))
            return "acceso a .Message o .Mensaje";

        // El tipo original sigue siendo relevante si el argumento se convierte a object para el registro estructurado.
        if (EsExcepcion(modelo.GetTypeInfo(argumento.Expression).Type))
            return "argumento de tipo Exception";

        var operacion = modelo.GetOperation(argumento.Expression);
        while (operacion is IConversionOperation conversion)
        {
            if (EsExcepcion(conversion.Type))
                return "argumento de tipo Exception";
            operacion = conversion.Operand;
        }

        return EsExcepcion(operacion?.Type) ? "argumento de tipo Exception" : null;
    }

    private static bool EsExcepcion(ITypeSymbol? tipo)
    {
        if (tipo is ITypeParameterSymbol parametro)
            return parametro.ConstraintTypes.Any(EsExcepcion);

        for (var actual = tipo; actual is not null; actual = actual.BaseType)
        {
            if (actual.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Exception")
                return true;
        }

        return false;
    }
}
