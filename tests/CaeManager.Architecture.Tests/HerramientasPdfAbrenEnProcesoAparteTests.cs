using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El proceso web no abre, interpreta ni convierte a imagen un PDF ajeno: PDFsharp carga todo el PDF al abrirlo, los intérpretes
/// de contenido son recursivos y PDFium es nativo, así que un PDF hostil que pase los filtros previos acabaría con la aplicación
/// para todos. Los motores solo corren en el proceso aparte, que tiene un límite de memoria y de tiempo, y el proceso web solo
/// ve los envoltorios que le mandan el PDF.
///
/// <para>
/// <b>Contrato efectivo.</b> El detector es sintáctico y mira todo <c>src</c>: cuenta los identificadores de código (no los
/// comentarios ni las referencias de la documentación) que nombran a un motor o a <c>PdfReader</c>, y los espacios de nombres de
/// los intérpretes y de PDFium. NO ve un motor alcanzado por reflexión. Las implementaciones de los puertos se buscan también
/// por sintaxis, en la lista de bases.
/// </para>
/// </summary>
public class HerramientasPdfAbrenEnProcesoAparteTests
{
    /// <summary>Los que leen un PDF para un análisis: su texto, sus palabras, de qué clase es y dónde están sus firmas.</summary>
    private static readonly string[] Lectores =
        ["PdfSharpExtractorTextoDigitalService", "PdfSharpClasificadorDocumentoService", "PdfPigExtractorPalabrasPdf", "PdfSharpLocalizadorFirmas"];

    /// <summary>Los que miden, leen y rellenan el PDF de una plantilla, y el que convierte páginas en imagen.</summary>
    private static readonly string[] MotoresDePlantillasEImagenes =
        ["PdfSharpMedidorPaginas", "ExtractorCamposAcroFormService", "RellenadorPlantillaPdfService", "PdfToPngRasterizadorPaginasPdfService"];

    /// <summary>El que compone un formulario de Centro y el que añade la constancia de una firma en campo.</summary>
    private static readonly string[] MotoresDeFormulariosYFirma = ["CompositorFormularioCentroPdf", "EstampadoFirmaEnCampoPdfService"];

    private static readonly string[] Motores =
        ["PdfSharpUnidorPdf", "PdfSharpDivisorPdf", .. Lectores, .. MotoresDePlantillasEImagenes, .. MotoresDeFormulariosYFirma];

    /// <summary>Los ficheros de los motores que abren con PDFsharp.</summary>
    private static readonly string[] AbrenEnElProcesoAparte =
    [
        "PdfSharpUnidorPdf.cs", "PdfSharpDivisorPdf.cs", "PdfSharpExtractorTextoDigitalService.cs", "PdfSharpClasificadorDocumentoService.cs",
        "LocalizadorFirmasPdf.cs", "PdfSharpMedidorPaginas.cs", "ExtractorCamposAcroFormService.cs", "RellenadorPlantillaPdfService.cs",
        "CompositorFormularioCentroPdf.cs", "EstampadoFirmaEnCampoPdfService.cs",
    ];

    /// <summary>Los propios motores y el punto de entrada del proceso aparte, que es el único que los construye.</summary>
    private static readonly string[] FicherosQuePuedenNombrarLosMotores =
    [
        "PdfSharpUnidorPdf.cs", "PdfSharpDivisorPdf.cs", "ProcesoHerramientasPdf.cs",
        "PdfSharpExtractorTextoDigitalService.cs", "PdfSharpClasificadorDocumentoService.cs", "PdfPigExtractorPalabrasPdf.cs",
        // Junto a su puerto y a quien lo manda al proceso aparte.
        "LocalizadorFirmasPdf.cs",
        "PdfSharpMedidorPaginas.cs", "ExtractorCamposAcroFormService.cs", "RellenadorPlantillaPdfService.cs",
        "PdfToPngRasterizadorPaginasPdfService.cs", "CompositorFormularioCentroPdf.cs", "EstampadoFirmaEnCampoPdfService.cs",
    ];

    private static string RaizDelRepositorio()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.sln"))
               && !Directory.GetFiles(directorio.FullName, "*.slnx").Any())
            directorio = directorio.Parent;

        return directorio?.FullName ?? throw new InvalidOperationException("No se encuentra la raíz del repositorio.");
    }

    private static bool EsGenerado(string ruta) =>
        ruta.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj");

    private static List<(string Fichero, string Texto)> Fuentes(IEnumerable<string> directorios) =>
        directorios
            .SelectMany(d => Directory.GetFiles(Path.Combine(RaizDelRepositorio(), d), "*.cs", SearchOption.AllDirectories))
            .Where(f => !EsGenerado(f))
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f)))
            .ToList();

    private static List<string> EnMarcado(params string[] nombres) =>
        Directory.GetFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.razor", SearchOption.AllDirectories)
            .Where(f => !EsGenerado(f) && nombres.Any(File.ReadAllText(f).Contains))
            .Select(f => Path.GetFileName(f)!)
            .ToList();

    /// <summary>El árbol de los fuentes que pueden nombrar alguno de <paramref name="nombres"/>; los demás no se analizan.</summary>
    private static IEnumerable<(string Fichero, SyntaxNode Raiz)> Arboles(
        IEnumerable<(string Fichero, string Texto)> fuentes, params string[] nombres) =>
        fuentes
            .Where(f => PrefiltroDeFuentes.PuedeNombrarAlguno(f.Texto, nombres))
            .Select(f => (f.Fichero, CSharpSyntaxTree.ParseText(f.Texto).GetRoot()));

    /// <summary>Identificadores de código: <c>DescendantNodes</c> no entra en la documentación ni en los comentarios.</summary>
    private static IEnumerable<string> Identificadores(SyntaxNode raiz) =>
        raiz.DescendantNodes().OfType<SimpleNameSyntax>().Select(n => n.Identifier.ValueText);

    private static List<string> Implementaciones(List<(string Fichero, string Texto)> fuentes, string puerto) =>
        Arboles(fuentes, puerto)
            .SelectMany(f => f.Raiz.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .Where(t => t.BaseList?.Types.Any(b => b.Type is SimpleNameSyntax { Identifier.ValueText: var nombre } && nombre == puerto) == true)
            .Select(t => t.Identifier.ValueText)
            .ToList();

    [Fact]
    public void Solo_el_proceso_aparte_nombra_los_motores_que_abren_un_PDF()
    {
        var fuentes = Fuentes(["src"]);
        fuentes.Should().HaveCountGreaterThan(500, "si baja de golpe, el escáner dejó de mirar src");

        var quienLosNombra = Arboles(fuentes, Motores)
            .Where(f => Identificadores(f.Raiz).Any(Motores.Contains))
            .Select(f => f.Fichero)
            .Distinct()
            .ToList();

        quienLosNombra.Should().Contain("ProcesoHerramientasPdf.cs", "si no, el detector no ve las referencias que debería");
        quienLosNombra.Should().BeSubsetOf(FicherosQuePuedenNombrarLosMotores,
            "el proceso web no construye ni registra un motor: el PDF se abre en el proceso aparte");
    }

    /// <summary>
    /// El punto de entrada del proceso aparte (<c>ProcesoHerramientasPdf.Ejecutar</c>) puede nombrar los motores, así que
    /// llamarlo desde el proceso web abriría el PDF en él. Solo lo llama Program.cs, dentro del <c>if</c> que reconoce el
    /// argumento del proceso aparte, antes de construir la aplicación. Sintáctico, como el resto: no ve una llamada por
    /// reflexión ni un alias del tipo.
    /// </summary>
    [Fact]
    public void El_punto_de_entrada_del_proceso_aparte_solo_se_llama_al_arrancar_como_proceso_aparte()
    {
        var raiz = RaizDelRepositorio();
        var fuentes = Directory.GetFiles(Path.Combine(raiz, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !EsGenerado(f))
            .Select(f => (Fichero: Path.GetRelativePath(raiz, f).Replace('\\', '/'), Texto: File.ReadAllText(f)))
            .ToList();

        var llamadas = Arboles(fuentes, "ProcesoHerramientasPdf")
            .SelectMany(f => f.Raiz.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i => i.Expression is MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "Ejecutar",
                    Expression: var tipo,
                } && tipo.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == "ProcesoHerramientasPdf"))
                .Select(i => (f.Fichero, Llamada: i)))
            .ToList();

        llamadas.Should().NotBeEmpty("si no, el detector no ve la llamada que debería");
        llamadas.Select(l => l.Fichero).Should().OnlyContain(f => f == "src/CaeManager.Web/Program.cs",
            "el proceso web no entra en el proceso aparte: solo Program.cs lo hace, al arrancar con su argumento");
        llamadas.Should().OnlyContain(l => l.Llamada.Ancestors().OfType<IfStatementSyntax>()
                .Any(si => si.Statement.Span.Contains(l.Llamada.Span)
                           && Identificadores(si.Condition).Contains("Argumento")
                           && Identificadores(si.Condition).Contains("ProcesoHerramientasPdf")),
            "fuera de la rama del if que reconoce el argumento (también en su else), la aplicación web abriría el PDF en su propio proceso");
    }

    /// <summary>Cualquier <c>PdfReader</c> nuevo de <c>src</c>, esté donde esté, tiene que ser el de un motor del proceso aparte.</summary>
    [Fact]
    public void Solo_los_motores_del_proceso_aparte_abren_un_PDF_con_PDFsharp()
    {
        // XPdfForm también abre el PDF, aunque sea para dibujarlo en otro.
        string[] abren = ["PdfReader", "XPdfForm"];

        var quienes = Arboles(Fuentes(["src"]), abren)
            .Where(f => Identificadores(f.Raiz).Any(abren.Contains))
            .Select(f => f.Fichero)
            .ToList();

        quienes.Should().BeEquivalentTo(AbrenEnElProcesoAparte,
            "un PDF ajeno se abre en el proceso aparte; si uno de la lista ya no lo abre, se quita de ella");
        EnMarcado("PdfReader", "XPdfForm", "PDFtoImage", "UglyToad").Should().BeEmpty("un .razor tampoco abre un PDF");
    }

    /// <summary>PDFium es nativo: un fallo suyo no se puede capturar y acaba con el proceso en el que corre.</summary>
    [Fact]
    public void Solo_el_conversor_del_proceso_aparte_usa_PDFium()
    {
        Arboles(Fuentes(["src"]), "PDFtoImage")
            .Where(f => Identificadores(f.Raiz).Contains("PDFtoImage"))
            .Select(f => f.Fichero)
            .Should().Equal("PdfToPngRasterizadorPaginasPdfService.cs");
    }

    [Fact]
    public void Las_plantillas_los_formularios_la_firma_en_campo_y_las_paginas_en_imagen_solo_tienen_la_implementacion_que_manda_el_PDF_al_proceso_aparte()
    {
        var fuentes = Fuentes(["src"]);

        Implementaciones(fuentes, "IMedidorPaginasPdf").Should().Equal("MedidorPaginasPdfEnProcesoAparte");
        Implementaciones(fuentes, "IExtractorCamposAcroFormService").Should().Equal("ExtractorCamposAcroFormEnProcesoAparte");
        Implementaciones(fuentes, "IRellenadorPlantillaPdfService").Should().Equal("RellenadorPlantillaPdfEnProcesoAparte");
        Implementaciones(fuentes, "IRasterizadorPaginasPdfService").Should().Equal("RasterizadorPaginasPdfEnProcesoAparte");
        Implementaciones(fuentes, "ICompositorFormularioCentroPdf").Should().Equal("CompositorFormularioCentroEnProcesoAparte");
        Implementaciones(fuentes, "IEstampadoFirmaEnCampoPdfService").Should().Equal("EstampadoFirmaEnCampoEnProcesoAparte");
    }

    [Fact]
    public void Unir_Dividir_y_las_subidas_solo_tienen_la_implementacion_que_manda_el_PDF_al_proceso_aparte()
    {
        var fuentes = Fuentes(["src"]);

        Implementaciones(fuentes, "IUnidorPdf").Should().Equal("UnidorPdfEnProcesoAparte");
        Implementaciones(fuentes, "IDivisorPdf").Should().Equal("DivisorPdfEnProcesoAparte");
        Implementaciones(fuentes, "ICombinadorPdfSubida").Should().Equal("CombinadorPdfSubida");
    }

    [Fact]
    public void Los_analisis_solo_leen_un_PDF_por_la_implementacion_que_lo_manda_al_proceso_aparte()
    {
        var fuentes = Fuentes(["src"]);

        Implementaciones(fuentes, "IExtractorTextoDigitalService").Should().Equal("ExtractorTextoDigitalEnProcesoAparte");
        Implementaciones(fuentes, "IClasificadorDocumentoService").Should().Equal("ClasificadorDocumentoEnProcesoAparte");
        Implementaciones(fuentes, "IExtractorPalabrasPdf").Should().Equal("ExtractorPalabrasPdfEnProcesoAparte");
        Implementaciones(fuentes, "ILocalizadorFirmasPdf").Should().Equal("LocalizadorFirmasPdfEnProcesoAparte");
    }

    /// <summary>
    /// Los intérpretes del contenido de una página (el de PDFsharp y PdfPig) son recursivos o cargan la página entera: con el
    /// límite del proceso aparte acaban ahí, y en el proceso web acabarían con la aplicación. Se mira por su espacio de
    /// nombres, así que también cae un lector nuevo con otro nombre.
    /// </summary>
    [Fact]
    public void Solo_los_lectores_del_proceso_aparte_interpretan_el_contenido_de_un_PDF()
    {
        var quienes = Fuentes(["src"])
            .Where(f => f.Texto.Contains("PdfSharp.Pdf.Content", StringComparison.Ordinal) || f.Texto.Contains("UglyToad.PdfPig", StringComparison.Ordinal))
            .Select(f => f.Fichero);

        quienes.Should().BeEquivalentTo(
            ["PdfSharpExtractorTextoDigitalService.cs", "PdfSharpClasificadorDocumentoService.cs", "PdfPigExtractorPalabrasPdf.cs"]);
    }
}
