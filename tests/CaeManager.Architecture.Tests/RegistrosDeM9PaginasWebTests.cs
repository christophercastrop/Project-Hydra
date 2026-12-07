using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Los registros operativos conservan solo diagnósticos depurados.
/// De las excepciones se admiten miembros booleanos, numéricos, enum o Guid,
/// y la propiedad de texto SqlState de PostgresException.
/// Un tipo sin resolver en un argumento de registro o en un catch hace fallar el análisis.
/// </summary>
public class RegistrosDeM9PaginasWebTests
{
    private const string UsingsImplicitos = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    [Theory]
    [InlineData("src/CaeManager.Web/Components/DesignSystem/VistaRecordadaDeListado.cs")]
    [InlineData("src/CaeManager.Web/Components/Layout/MainLayout.razor.cs")]
    [InlineData("src/CaeManager.Web/Components/Layout/SelectorClienteActivo.razor.cs")]
    [InlineData("src/CaeManager.Web/Components/Layout/SelectorTema.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/ApiKeys/Pages/ClavesApi.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/ApiKeys/Pages/ClavesApiOrganizacion.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Bandeja/Pages/Bandeja.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Bandeja/Pages/MiTrabajo.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Calendario/Components/CapasCalendario.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Comercial/Pages/EstadoComercial.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Configuracion/Pages/SeleccionarClienteLecturaIa.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/CuadroDireccion/Components/FacturacionOperador.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/CuadroDireccion/Pages/CuadroDireccion.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/DashboardEjecutivo/Pages/DashboardEjecutivo.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Delegaciones/OperadoresCaeExternosPanel.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Delegaciones/Pages/Delegaciones.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Documentos/Components/DrawerGestionDocumento.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Documentos/Pages/Documentos.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Documentos/Pages/SubidaMasiva.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/EncargoDeAdministracion/EncargoAdministracionPanel.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/HerramientasPdf/Pages/DividirPdf.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/HerramientasPdf/Pages/UnirPdf.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Importacion/ImportacionEstructura.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Importacion/Pages/Importacion.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/IncorporacionCartera/Components/AvisoSinAsignacionCartera.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/IncorporacionCartera/Components/VacioSegunAlcance.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Proyectos/Pages/Proyectos.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Retencion/Pages/Retencion.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/Usuarios/Pages/MiFirma.razor.cs")]
    [InlineData("src/CaeManager.Web/Features/VisionCartera/Pages/VisionCartera.razor.cs")]
    public void Las_llamadas_de_registro_excluyen_excepciones_mensajes_y_urls_de_archivo(string relativa)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull("los tests tienen que correr dentro del repositorio");

        var ruta = Path.Combine(raiz!.FullName, relativa);
        File.Exists(ruta).Should().BeTrue($"el fichero {relativa} debe seguir bajo el trinquete");
        var fuente = File.ReadAllText(ruta);
        foreach (var (configuracion, opciones) in SinTransaccionesFueraDeEfTests.Configuraciones)
        {
            var registros = AnalizarRegistros(fuente, opciones).ToList();
            registros.Should().NotBeEmpty($"el instrumento debe ver llamadas de registro en {relativa} ({configuracion})");
            registros.Where(registro => registro.Infractora).Select(registro => $"{relativa}:{registro.Linea}")
                .Should().BeEmpty($"los registros de M9 en {configuracion} deben usar un diagnóstico depurado");
        }
    }

    [Theory]
    [InlineData("Logger.LogWarning(\n ex, \"x\");", true)]
    [InlineData("Logger.LogWarning(exception: null, message: \"x\");", true)]
    [InlineData("Logger.LogWarning(\"x {Fallo}\", new object[] { fallo });", true)]
    [InlineData("try { } catch (IOException error) { Logger.LogError(error, \"x\"); }", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo.ToString());", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo?.ToString());", true)]
    [InlineData("Logger.LogError(\"x {Fallo}\", fallo.InnerException);", true)]
    [InlineData("Logger.LogInformation($\"Fallo: {ex}\");", true)]
    [InlineData("Logger?.LogCritical(\"x {Traza}\", ex?.StackTrace);", true)]
    [InlineData("Logger.LogWarning(\"x {Mensaje}\", ex.Message);", true)]
    [InlineData("Logger.LogWarning(\"x {Datos}\", fallo.Data);", true)]
    [InlineData("if (!usuarioTieneAsignacionDeCartera) Logger.LogWarning(\"Alta fuera de cartera {Detalle}\", pg.Detail);", true)]
    [InlineData("Logger.LogWarning(\"x {MensajePg}\", pg.MessageText);", true)]
    [InlineData("Logger.LogWarning(\"x {ContextoPg}\", pg?.Where);", true)]
    [InlineData("Logger.LogWarning(\"x {Archivo}\", fnf.FileName);", true)]
    [InlineData("Logger.LogWarning(\"x {Mensaje}\", resultado.Mensaje);", true)]
    [InlineData("Logger.LogWarning(\"x {ArchivoUrl}\", resultado.ArchivoUrl);", true)]
    [InlineData("Logger.LogWarning(\"x {ArchivoUrl}\", \"ruta\");", true)]
    [InlineData("Logger.LogWarning(\"x {DocumentoId} {Diagnostico}\", documentoId, DiagnosticoExcepcion.Describir(ex));", false)]
    [InlineData("Logger.LogWarning(\"x {CodigoError}\", resultado.Codigo);", false)]
    [InlineData("Logger.LogWarning(\"x {Limite}\", ex.Filas ? \"filas\" : \"celdas\");", false)]
    [InlineData("Logger.LogWarning(\"x {Filas}\", (fallo).Filas, fallo?.Filas);", false)]
    [InlineData("Logger.LogWarning(\"x {Codigo} {Dia} {TenantId}\", ex.HResult, fallo.Dia, fallo.TenantPropietarioId);", false)]
    [InlineData("if (!usuarioTieneAsignacionDeCartera) Logger.LogWarning(\"Alta fuera de cartera {Estado}\", pg.SqlState);", false)]
    [InlineData("try { } catch (IOException) { Logger.LogWarning(\"x {Estado}\", StatusCodes.Status400BadRequest); }", false)]
    public void El_detector_distingue_los_datos_prohibidos_del_diagnostico_depurado(string sentencia, bool infractora)
    {
        var fuente = $$"""
            using CaeManager.Application.Common;
            using Npgsql;
            class Fallo : Exception
            {
                public bool Filas { get; }
                public DayOfWeek Dia { get; }
                public Guid TenantPropietarioId { get; }
            }
            class Ejemplo(ILogger Logger)
            {
                void Registrar(Fallo ex, Fallo fallo, PostgresException pg, FileNotFoundException fnf, bool usuarioTieneAsignacionDeCartera,
                    Guid documentoId, (string Mensaje, string ArchivoUrl, string Codigo) resultado)
                {
                    {{sentencia}}
                }
            }
            """;

        AnalizarRegistros(fuente).Should().ContainSingle().Which.Infractora.Should().Be(infractora);
    }

    [Theory]
    [InlineData("TipoInexistente dato = default!; Logger.LogWarning(\"x {Dato}\", dato);")]
    [InlineData("try { } catch (TipoInexistente) { }")]
    public void Un_argumento_o_un_catch_con_tipo_sin_resolver_es_infractor(string sentencia)
    {
        var fuente = $$"""
            class Ejemplo(ILogger Logger)
            {
                void Registrar() { {{sentencia}} }
            }
            """;

        AnalizarRegistros(fuente).Should().ContainSingle().Which.Infractora.Should().BeTrue();
    }

    [Fact]
    public void Los_comentarios_y_los_metodos_ajenos_al_registro_no_cuentan_como_llamadas() =>
        AnalizarRegistros("""
            class Ejemplo
            {
                string LogoDePlataforma() => "";
                void Renderizar() { /* Logger.LogWarning("x"); */ LogoDePlataforma(); }
            }
            """).Should().BeEmpty();

    private static IEnumerable<(int Linea, bool Infractora)> AnalizarRegistros(string fuente, CSharpParseOptions? opciones = null)
    {
        var (compilacion, arbol) = SinTransaccionesFueraDeEfTests.CompilacionDeEjemplo(fuente, opciones);
        compilacion = compilacion.AddSyntaxTrees(CSharpSyntaxTree.ParseText(UsingsImplicitos, (CSharpParseOptions)arbol.Options));
        var modelo = compilacion.GetSemanticModel(arbol);
        var tipoExcepcion = compilacion.GetTypeByMetadataName("System.Exception")
            ?? throw new InvalidOperationException("Roslyn necesita la referencia a System.Exception.");
        var tipoDiagnostico = compilacion.GetTypeByMetadataName("CaeManager.Application.Common.DiagnosticoExcepcion")
            ?? throw new InvalidOperationException("Roslyn necesita la referencia al diagnóstico depurado de Application.");

        var raiz = arbol.GetRoot();
        foreach (var captura in raiz.DescendantNodes().OfType<CatchDeclarationSyntax>())
        {
            if (modelo.GetTypeInfo(captura.Type).Type is IErrorTypeSymbol)
                yield return (arbol.GetLineSpan(captura.Span).StartLinePosition.Line + 1, true);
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
            if (nombre != "Log" && !(nombre.StartsWith("Log", StringComparison.Ordinal)
                && nombre.Length > 3 && char.IsUpper(nombre[3]))) continue;

            var infractora = llamada.ArgumentList.Arguments.Any(argumento =>
                argumento.NameColon?.Name.Identifier.ValueText == "exception"
                || ContieneDatoSensible(argumento.Expression)
                || argumento.Expression
                    .DescendantNodesAndSelf(nodo => !EsDiagnosticoDepurado(nodo, modelo, tipoDiagnostico))
                    .OfType<ExpressionSyntax>()
                    .Any(expresion =>
                    {
                        var tipo = modelo.GetTypeInfo(expresion).Type;
                        return tipo is IErrorTypeSymbol || (EsExcepcion(tipo, tipoExcepcion) && EsUsoNoDepuradoDeExcepcion(expresion, modelo));
                    }));
            yield return (arbol.GetLineSpan(llamada.Span).StartLinePosition.Line + 1, infractora);
        }
    }

    private static bool EsDiagnosticoDepurado(SyntaxNode nodo, SemanticModel modelo, INamedTypeSymbol tipoDiagnostico) =>
        nodo is InvocationExpressionSyntax llamada
        && modelo.GetSymbolInfo(llamada).Symbol is IMethodSymbol { Name: "Describir" } metodo
        && SymbolEqualityComparer.Default.Equals(metodo.ContainingType, tipoDiagnostico);

    private static bool EsExcepcion(ITypeSymbol? tipo, INamedTypeSymbol tipoExcepcion)
    {
        if (tipo is ITypeParameterSymbol parametro)
            return parametro.ConstraintTypes.Any(restriccion => EsExcepcion(restriccion, tipoExcepcion));

        for (; tipo is not null; tipo = tipo.BaseType)
            if (SymbolEqualityComparer.Default.Equals(tipo, tipoExcepcion)) return true;
        return false;
    }

    private static bool EsUsoNoDepuradoDeExcepcion(ExpressionSyntax expresion, SemanticModel modelo)
    {
        while (expresion.Parent is ParenthesizedExpressionSyntax parentesis)
            expresion = parentesis;

        // En «ex?.Propiedad.Otra» el miembro de la excepción es el enlace inicial.
        ExpressionSyntax? miembro = expresion.Parent switch
        {
            MemberAccessExpressionSyntax acceso when acceso.Expression == expresion => acceso,
            ConditionalAccessExpressionSyntax acceso when acceso.Expression == expresion =>
                acceso.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>()
                    .FirstOrDefault(enlace => enlace.SpanStart == acceso.WhenNotNull.SpanStart),
            _ => null,
        };

        var simbolo = miembro is null ? null : modelo.GetSymbolInfo(miembro).Symbol;
        if (simbolo is IPropertySymbol { Name: "SqlState", Type.SpecialType: SpecialType.System_String } propiedad
            && propiedad.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Npgsql.PostgresException")
            return false;

        var tipo = simbolo switch
        {
            IPropertySymbol propiedadAccedida => propiedadAccedida.Type,
            IFieldSymbol campo => campo.Type,
            _ => null,
        };
        return tipo?.TypeKind != TypeKind.Enum
            && tipo?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Guid"
            && tipo?.SpecialType is not (SpecialType.System_Boolean
                or SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal);
    }

    // shortcut: los datos sensibles se buscan en los argumentos, añadir análisis de flujo si se guardan en variables intermedias.
    private static bool ContieneDatoSensible(ExpressionSyntax expresion) =>
        expresion.DescendantNodesAndSelf().Any(nodo => nodo switch
        {
            LiteralExpressionSyntax literal => literal.Token.ValueText.Contains("{ArchivoUrl}", StringComparison.Ordinal),
            SimpleNameSyntax nombre => nombre.Identifier.ValueText is "ArchivoUrl" or "_archivoUrl" or "archivoUrl"
                || (nombre.Identifier.ValueText is "Message" or "Mensaje" or "StackTrace"
                    && (nombre.Parent is MemberAccessExpressionSyntax acceso && acceso.Name == nombre
                        || nombre.Parent is MemberBindingExpressionSyntax enlace && enlace.Name == nombre)),
            _ => false,
        });
}
