using CaeManager.Application.Common;
using FluentAssertions;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// Preescaneo compartido por los consumidores de PDF, incluidas las subidas en el proceso aparte.
/// Lectura real de /Count, abstención ante formas no cubiertas, último
/// trailer de varias actualizaciones incrementales, y los dos hallazgos de
/// la revisión adversarial de REC-176 (clave que es prefijo de otra, número
/// de objeto que no cabe en un entero).
/// </summary>
public class LectorRecuentoPaginasPdfSinAbrirTests
{
    private static byte[] CrearPdfConPaginas(int numeroPaginas)
    {
        using var documento = new PdfDocument();
        for (var i = 0; i < numeroPaginas; i++)
            documento.AddPage();

        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    [Fact]
    public void Lee_el_recuento_real_de_un_pdf_de_pdfsharp()
    {
        // 2500 páginas: por encima del tope de 2000 de los sitios que usan
        // este lector, que es el caso que el pre-escaneo existe para cazar.
        // Sin tope de búsqueda a propósito: el tope se mide en reloj de pared
        // y cada búsqueda aquí dura ~1 ms, así que solo salta si el hilo se
        // queda parado ≥200 ms (CPU disputada por otras compilaciones, pausa
        // de GC). Entonces la lectura se abstiene —correcto en producción—
        // y este test fallaba sin que la lógica de lectura tuviera nada mal.
        // El valor de producción lo fija El_tope_de_produccion_es_200_ms.
        var pdf = CrearPdfConPaginas(2500);

        LectorRecuentoPaginasPdfSinAbrir
            .IntentarLeerRecuentoDePaginasSinAbrir(pdf, System.Text.RegularExpressions.Regex.InfiniteMatchTimeout)
            .Should().Be(2500);
    }

    [Fact]
    public void El_tope_de_produccion_es_200_ms()
    {
        // Defensa en profundidad sobre bytes no confiables (REC-186): el
        // punto de entrada público usa este valor y solo este. Subirlo o
        // quitarlo para que un test pase en una máquina cargada debilita esa
        // defensa, así que cambiarlo exige cambiar también este test.
        LectorRecuentoPaginasPdfSinAbrir.TimeoutBusquedaTextual.Should().Be(TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public void No_confunde_un_pdf_moderado_con_uno_que_excede()
    {
        var pdf = CrearPdfConPaginas(5);

        LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(pdf).Should().Be(5);
    }

    [Fact]
    public void Se_abstiene_sin_trailer_literal()
    {
        // Forma de un PDF con xref STREAM (PDF 1.5+): no lleva la palabra
        // "trailer" en absoluto. Debe devolver null -- no inventar un cero
        // ni un número cualquiera -- para que el sitio que llama caiga al
        // camino de siempre (abrir y mirar PageCount), la red de seguridad
        // para esta forma.
        var sinTrailer = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.7\n1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 50000/Kids[]>>\nendobj\n" +
            "3 0 obj\n<</Type/XRef/Size 4/Root 1 0 R/W[1 1 1]>>stream\nBASURA\nendstream\nendobj\n" +
            "startxref\n9\n%%EOF");

        LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(sinTrailer).Should().BeNull();
    }

    [Fact]
    public void Usa_el_ultimo_trailer_de_dos_actualizaciones_incrementales()
    {
        // Dos "trailer": el primero es una versión vieja del documento con
        // pocas páginas, el segundo (el vigente) declara muchísimas. Leer
        // el trailer equivocado daría un falso negativo -- aceptaría un
        // documento que en realidad excede el tope.
        var incremental = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 3/Kids[]>>\nendobj\n" +
            "trailer\n<</Root 1 0 R/Size 3>>\n" +
            "%%EOF\n" +
            "1 0 obj\n<</Type/Catalog/Pages 4 0 R>>\nendobj\n" +
            "4 0 obj\n<</Type/Pages/Count 500000/Kids[]>>\nendobj\n" +
            "trailer\n<</Root 1 0 R/Size 5>>\n" +
            "%%EOF");

        LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(incremental).Should().Be(500_000);
    }

    [Fact]
    public void No_confunde_una_clave_que_es_prefijo_de_otra()
    {
        // Buscar "/Pages" con un lookahead flojo podría casar con
        // "/PagesBackup" (que CONTIENE "/Pages" como subcadena) en vez de
        // con la clave real "/Pages". El objeto 10 existe adrede y también
        // parece un árbol de páginas válido, para que un match erróneo no
        // se note por casualidad.
        var conClavePrefijo = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<</Type/Catalog/PagesBackup 10 0 R/Pages 2 0 R>>\nendobj\n" +
            "2 0 obj\n<</Type/Pages/Count 7/Kids[]>>\nendobj\n" +
            "10 0 obj\n<</Type/Pages/Count 999999/Kids[]>>\nendobj\n" +
            "trailer\n<</Root 1 0 R/Size 11>>\n" +
            "%%EOF");

        LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(conClavePrefijo).Should().Be(7);
    }

    [Theory]
    [InlineData("301 0 R", null)]
    [InlineData("301\n0\nR", null)]
    [InlineData("301", 301L)]
    [InlineData("301/Rotate 0", 301L)]
    [InlineData("301 /Kids[3 0 R]", 301L)]
    public void Un_recuento_escrito_como_referencia_no_se_toma_por_un_numero_de_paginas(string recuento, long? esperado)
    {
        var pdf = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n" +
            $"2 0 obj\n<</Type/Pages/Count {recuento}>>\nendobj\n301 0 obj\n3\nendobj\n" +
            "trailer\n<</Root 1 0 R/Size 302>>\n%%EOF");

        LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(pdf).Should().Be(esperado);
    }

    [Fact]
    public void Se_abstiene_ante_un_numero_de_objeto_que_no_cabe_en_un_entero()
    {
        // Once nueves no caben en un Int32 -- el contrato de esta función
        // es no lanzar nunca sobre bytes no confiables, sino abstenerse.
        var numeroDeObjetoDesmesurado = System.Text.Encoding.Latin1.GetBytes(
            "%PDF-1.4\n" +
            "trailer\n<</Root 99999999999 0 R/Size 1>>\n" +
            "%%EOF");

        var actuar = () => LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(numeroDeObjetoDesmesurado);

        actuar.Should().NotThrow();
        actuar().Should().BeNull();
    }
}
