using CaeManager.Infrastructure.Plantillas;
using FluentAssertions;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>El tope de páginas de una plantilla (REC-186): se mide en el proceso aparte y, si el PDF ya dice pasarse, sin abrirlo.</summary>
public class ConfigurarPlantillaTests
{
    [Fact]
    public void Un_pdf_de_tamano_normal_no_se_rechaza()
    {
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);

        var comprobar = () => PdfSharpMedidorPaginas.Medir(salida.ToArray());

        comprobar.Should().NotThrow().Which.Should().ContainSingle();
    }

    [Fact]
    public void Un_pdf_que_declara_demasiadas_paginas_se_rechaza()
    {
        using var documento = new PdfDocument();
        for (var i = 0; i < 2001; i++)
            documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);

        var comprobar = () => PdfSharpMedidorPaginas.Medir(salida.ToArray());

        comprobar.Should().Throw<InvalidDataException>();
    }

    /// <summary>
    /// Declara 999.999 páginas en texto plano y lo demás no es un PDF legible: abrirlo daría <c>PdfReaderException</c>, así que
    /// el <see cref="InvalidDataException"/> demuestra que se rechaza sin abrirlo.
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

        var comprobar = () => PdfSharpMedidorPaginas.Medir(bombaIlegible);

        comprobar.Should().Throw<InvalidDataException>().WithMessage("*declara demasiadas páginas*");
    }
}
