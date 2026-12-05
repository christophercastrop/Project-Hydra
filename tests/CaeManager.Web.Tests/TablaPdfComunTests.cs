using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Reportes;
using FluentAssertions;
using PdfSharp.Fonts;
using UglyToad.PdfPig;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Fija la estructura de la tabla que dibujan <see cref="GeneradorPdfInforme"/> (informes de Reportes) y
/// <see cref="GeneradorPdfResumenPermanencia"/> (resumen de permanencia): número de páginas, título y subtítulo solo en la
/// primera, cabecera repetida en cada página, filas en orden y la posición de cada texto. Los valores se midieron sobre los
/// dos generadores antes de que compartieran el dibujo de tabla, así que mover, quitar o reordenar un texto o cambiar la
/// paginación rompe aquí. Solo mide textos y posiciones: la fuente, el tamaño, el color y la raya bajo la cabecera no los fija.
/// </summary>
public class TablaPdfComunTests
{
    private static readonly string[] Cabeceras = ["Col1", "Col2", "Col3"];
    private static readonly double[] Anchos = [120, 150, 100];

    public static TheoryData<string> Generadores => new() { "informe", "permanencia" };

    private static IReadOnlyList<string[]> Filas(int numero) =>
        Enumerable.Range(1, numero).Select(i => new[] { $"a{i}", $"b{i}", $"c{i}" }).ToList();

    private static byte[] Generar(string generador, int filas)
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        return generador == "informe"
            ? GeneradorPdfInforme.Generar("Titulo", "Subtitulo", Cabeceras, Anchos, Filas(filas))
            : GeneradorPdfResumenPermanencia.Generar("Titulo", "Subtitulo", Cabeceras, Anchos, Filas(filas));
    }

    /// <summary>Cada página como líneas de texto «alto desde arriba | x:texto x:texto…», de arriba abajo.</summary>
    private static List<List<string>> Leer(byte[] pdf)
    {
        using var documento = PdfDocument.Open(pdf);
        return documento.GetPages().Select(pagina => pagina.GetWords()
                .GroupBy(palabra => Math.Round(pagina.Height - palabra.Letters[0].StartBaseLine.Y))
                .OrderBy(linea => linea.Key)
                .Select(linea => $"{linea.Key} | " + string.Join(" ", linea
                    .OrderBy(palabra => palabra.BoundingBox.Left)
                    .Select(palabra => $"{Math.Round(palabra.Letters[0].StartBaseLine.X)}:{palabra.Text}")))
                .ToList())
            .ToList();
    }

    private static string Cabecera(int alto) => $"{alto} | 40:Col1 160:Col2 310:Col3";

    private static string Fila(int alto, int i) => $"{alto} | 40:a{i} 160:b{i} 310:c{i}";

    [Theory]
    [MemberData(nameof(Generadores))]
    public void Cien_filas_ocupan_tres_paginas_con_la_cabecera_en_cada_una_y_el_titulo_solo_en_la_primera(string generador)
    {
        var paginas = Leer(Generar(generador, 100));

        paginas.Should().HaveCount(3);

        string[] primera = ["40 | 40:Titulo", "62 | 40:Subtitulo", Cabecera(82), .. Enumerable.Range(0, 35).Select(k => Fila(98 + 20 * k, k + 1))];
        paginas[0].Should().Equal(primera, "35 filas en la primera página, la primera a 98 pt y cada 20 pt");

        string[] segunda = [Cabecera(40), .. Enumerable.Range(0, 37).Select(k => Fila(56 + 20 * k, k + 36))];
        paginas[1].Should().Equal(segunda, "las páginas siguientes repiten la cabecera sin título y caben 37 filas");

        string[] tercera = [Cabecera(40), .. Enumerable.Range(0, 28).Select(k => Fila(56 + 20 * k, k + 73))];
        paginas[2].Should().Equal(tercera);
    }

    [Theory]
    [MemberData(nameof(Generadores))]
    public void Sin_filas_hay_una_pagina_con_titulo_subtitulo_y_cabecera(string generador)
    {
        Leer(Generar(generador, 0)).Should().BeEquivalentTo(
            [new List<string> { "40 | 40:Titulo", "62 | 40:Subtitulo", Cabecera(82) }],
            opciones => opciones.WithStrictOrdering());
    }

    [Fact]
    public void Las_notas_del_resumen_de_permanencia_van_6_pt_bajo_la_ultima_fila_cada_12_pt()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var pdf = GeneradorPdfResumenPermanencia.Generar("Titulo", "Subtitulo", Cabeceras, Anchos, Filas(1), ["Nota1", "Nota2"]);

        Leer(pdf).Should().BeEquivalentTo(
            [new List<string> { "40 | 40:Titulo", "62 | 40:Subtitulo", Cabecera(82), Fila(98, 1), "124 | 40:Nota1", "136 | 40:Nota2" }],
            opciones => opciones.WithStrictOrdering());
    }

    [Fact]
    public void Las_notas_que_no_caben_pasan_a_una_pagina_nueva_que_repite_la_cabecera()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var pdf = GeneradorPdfResumenPermanencia.Generar("Titulo", "Subtitulo", Cabeceras, Anchos, Filas(35), ["Nota1", "Nota2", "Nota3"]);

        var paginas = Leer(pdf);

        paginas.Should().HaveCount(2);
        string[] primera = ["40 | 40:Titulo", "62 | 40:Subtitulo", Cabecera(82), .. Enumerable.Range(0, 35).Select(k => Fila(98 + 20 * k, k + 1))];
        paginas[0].Should().Equal(primera, "las 35 filas llenan la primera pagina y ninguna nota cabe en ella");
        paginas[1].Should().Equal(
            [Cabecera(40), "56 | 40:Nota1", "68 | 40:Nota2", "80 | 40:Nota3"],
            "las notas pasan a una pagina nueva que repite la cabecera, sin titulo");
    }
}
