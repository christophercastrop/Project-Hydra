using CaeManager.Application.Common;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>
/// PdfSharpClasificadorDocumentoService (Fase 1 de Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md)
/// se prueba contra PDFs reales generados con PdfSharp — una página con
/// texto dibujado de verdad (BT/Tj real) y una con solo un rectángulo
/// (sin ningún operador de texto), para no depender de heurísticas sobre
/// archivos de muestra externos. Reutiliza EmbeddedFontResolver de
/// CaeManager.Web (misma fuente DejaVu Sans embebida que usa
/// GeneradorPdfReporteDocumentos) para poder dibujar texto real en este
/// proceso de test, mismo motivo por el que otras pruebas de PDF de este
/// proyecto (ver DeteccionTrabajadoresServiceTests) evitaron antes dibujar
/// texto real sin registrar el resolver.
/// </summary>
public class ClasificadorDocumentoServiceTests
{
    static ClasificadorDocumentoServiceTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    private readonly PdfSharpClasificadorDocumentoService _servicio =
        new(NullLogger<PdfSharpClasificadorDocumentoService>.Instance);

    [Fact]
    public void Clasifica_como_digital_un_pdf_con_texto_real_en_todas_las_paginas()
    {
        var pdf = CrearPdf(true, true);

        var resultado = _servicio.ClasificarPdf(pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoContenidoDocumento.Digital);
        resultado.Valor.TotalPaginas.Should().Be(2);
        resultado.Valor.PaginasConTextoDigital.Should().OnlyContain(tieneTexto => tieneTexto);
    }

    [Fact]
    public void Clasifica_como_escaneado_un_pdf_sin_ningun_texto_embebido()
    {
        var pdf = CrearPdf(false, false);

        var resultado = _servicio.ClasificarPdf(pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoContenidoDocumento.Escaneado);
        resultado.Valor.PaginasConTextoDigital.Should().OnlyContain(tieneTexto => !tieneTexto);
    }

    [Fact]
    public void Clasifica_como_mixto_un_pdf_con_una_pagina_digital_y_otra_escaneada()
    {
        var pdf = CrearPdf(true, false);

        var resultado = _servicio.ClasificarPdf(pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoContenidoDocumento.Mixto);
        resultado.Valor.PaginasConTextoDigital.Should().Equal(true, false);
    }

    [Fact]
    public void Devuelve_fallo_ante_un_pdf_corrupto()
    {
        var resultado = _servicio.ClasificarPdf([0x25, 0x50, 0x44, 0x46, 0x00, 0x00]);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ClasificacionDocumento.ArchivoInvalido");
    }

    // ── REC-186: el rechazo por demasiadas páginas tiene que ocurrir SIN
    // parsear el árbol de páginas completo, no solo "rechazar" — misma
    // trampa que REC-176 (ver ConversorArchivosPdfTests). ──────────────────

    /// <summary>
    /// El PDF declara trailer→Root→Pages→Count en texto plano (999 999
    /// páginas), pero el resto del fichero es basura deliberada: no hay
    /// tabla xref válida. Medido en REC-176 contra PdfSharp 6.2.4:
    /// <c>PdfReader.Open</c> sobre estos bytes exactos lanza
    /// <c>PdfReaderException</c> para los cuatro <c>PdfDocumentOpenMode</c>
    /// públicos — PdfSharp jamás llega a devolver un PageCount para este
    /// documento. Que el resultado observado sea el código
    /// "DemasiadasPaginas" (y no "ArchivoInvalido", el código del catch
    /// genérico que produciría un PdfReaderException capturado) es la
    /// prueba de que el rechazo ocurrió ANTES de invocar PdfReader.Open.
    /// </summary>
    [Fact]
    public void Rechaza_antes_de_abrir_un_pdf_que_declara_demasiadas_paginas()
    {
        var bombaIlegible = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 999999/Kids[]>>\nendobj\n" +
            "AQUI NO HAY TABLA XREF VALIDA, SOLO BASURA DELIBERADA\n" +
            "trailer\n<</Root 1 0 R/Size 3>>\n" +
            "startxref\n0\n%%EOF");

        var resultado = _servicio.ClasificarPdf(bombaIlegible);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ClasificacionDocumento.DemasiadasPaginas");
    }

    private static byte[] CrearPdf(bool paginaConTexto, params bool[] paginasAdicionalesConTexto)
    {
        using var documento = new PdfDocument();

        void AgregarPagina(bool conTexto)
        {
            var pagina = documento.AddPage();
            using var graficos = XGraphics.FromPdfPage(pagina);
            if (conTexto)
            {
                var fuente = new XFont(EmbeddedFontResolver.NombreFuente, 12);
                graficos.DrawString("Documento de prueba con texto digital real.", fuente, XBrushes.Black, new XPoint(50, 50));
            }
            else
            {
                graficos.DrawRectangle(XBrushes.Gray, 10, 10, 100, 100);
            }
        }

        AgregarPagina(paginaConTexto);
        foreach (var conTexto in paginasAdicionalesConTexto)
            AgregarPagina(conTexto);

        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }
}
