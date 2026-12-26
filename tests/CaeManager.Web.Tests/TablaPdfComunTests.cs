using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Reportes;
using FluentAssertions;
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
        LectorInformeVigenciaExportado.RegistrarFuente();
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
    public void El_informe_conserva_los_textos_de_la_fila_en_sus_columnas_y_el_subtitulo_entre_margenes()
    {
        LectorInformeVigenciaExportado.RegistrarFuente();
        const string empresa = "Empresa de servicios y mantenimiento industrial";
        const string tipo = "Certificado de estar al corriente con la Seguridad Social";
        var subtitulo = string.Join(" ", Enumerable.Repeat("Centro", 30));
        var pdf = GeneradorPdfInforme.Generar("Titulo", subtitulo,
            ["Estado", "Trabajador", "Empresa", "Tipo de documento", "Vencimiento"], [55, 130, 120, 130, 80],
            [["Vigente", "Persona", empresa, tipo, "01/02/2027"], ["Fin", "Otra", "Empresa", "Otro", "03/04/2027"]]);

        using var documento = PdfDocument.Open(pdf);
        var pagina = documento.GetPage(1);
        var palabras = pagina.GetWords().ToList();
        var centros = palabras.Where(p => p.Text == "Centro").ToList();
        centros.Should().HaveCount(30);
        centros.Select(p => p.Letters[0].StartBaseLine.Y).Distinct().Count().Should().BeGreaterThan(1);
        centros.Max(p => p.BoundingBox.Right).Should().BeLessThanOrEqualTo(pagina.Width - 40);

        var inicio = Math.Round(palabras.Single(p => p.Text == "Vigente").Letters[0].StartBaseLine.Y);
        var fin = Math.Round(palabras.Single(p => p.Text == "Fin").Letters[0].StartBaseLine.Y);
        string Celda(double izquierda, double derecha)
        {
            var celda = palabras.Where(p => Math.Round(p.Letters[0].StartBaseLine.Y) <= inicio && Math.Round(p.Letters[0].StartBaseLine.Y) > fin
                    && Math.Round(p.Letters[0].StartBaseLine.X) >= izquierda && Math.Round(p.Letters[0].StartBaseLine.X) < derecha)
                .OrderByDescending(p => Math.Round(p.Letters[0].StartBaseLine.Y)).ThenBy(p => p.BoundingBox.Left).ToList();
            celda.Max(p => p.BoundingBox.Right).Should().BeLessThanOrEqualTo(derecha);
            return string.Join(" ", celda.Select(p => p.Text));
        }
        Celda(225, 345).Should().Be(empresa);
        Celda(345, 475).Should().Be(tipo);
        Celda(475, 555).Should().Be("01/02/2027");
        (inicio - fin).Should().BeGreaterThan(20);
    }

    [Fact]
    public void El_informe_pasa_la_fila_completa_a_la_pagina_siguiente_y_repite_la_cabecera_de_varias_lineas()
    {
        LectorInformeVigenciaExportado.RegistrarFuente();
        var filas = Filas(33).ToList();
        filas.Add(["Ultima", new string('W', 75), "Final"]);
        var paginas = Leer(GeneradorPdfInforme.Generar("Titulo", "Subtitulo",
            ["Col1", "Col2", "Documento presentado"], Anchos, filas));

        paginas.Should().HaveCount(2);
        paginas[0].Should().Contain("94 | 310:presentado");
        paginas[0].Last().Should().Be(Fila(750, 33));
        paginas[1].Take(2).Should().Equal("40 | 40:Col1 160:Col2 310:Documento", "52 | 310:presentado");
        paginas[1][2].Should().StartWith("68 | 40:Ultima ").And.EndWith("310:Final");
        string.Concat(paginas[1]).Count(c => c == 'W').Should().Be(75);
    }

    [Fact]
    public void Una_fila_mayor_que_la_pagina_continua_en_la_siguiente_bajo_la_cabecera_sin_perder_texto()
    {
        LectorInformeVigenciaExportado.RegistrarFuente();
        var paginas = Leer(GeneradorPdfInforme.Generar("Titulo", "Subtitulo", Cabeceras, Anchos,
            [["Larga", new string('W', 1500), "Final"], ["Otra", "b", "c"]]));

        paginas.Should().HaveCountGreaterThan(1);
        paginas.Skip(1).Should().OnlyContain(p => p[0] == Cabecera(40));
        paginas.SelectMany(p => p).Select(l => int.Parse(l.Split(' ')[0])).Max().Should().BeLessThanOrEqualTo(802);
        string.Concat(paginas.SelectMany(p => p)).Count(c => c == 'W').Should().Be(1500);
        paginas[^1].Last().Should().EndWith("40:Otra 160:b 310:c");
    }

    [Fact]
    public void Las_notas_del_resumen_de_permanencia_van_6_pt_bajo_la_ultima_fila_cada_12_pt()
    {
        LectorInformeVigenciaExportado.RegistrarFuente();
        var pdf = GeneradorPdfResumenPermanencia.Generar("Titulo", "Subtitulo", Cabeceras, Anchos, Filas(1), ["Nota1", "Nota2"]);

        Leer(pdf).Should().BeEquivalentTo(
            [new List<string> { "40 | 40:Titulo", "62 | 40:Subtitulo", Cabecera(82), Fila(98, 1), "124 | 40:Nota1", "136 | 40:Nota2" }],
            opciones => opciones.WithStrictOrdering());
    }

    [Fact]
    public void Las_notas_que_no_caben_pasan_a_una_pagina_nueva_que_repite_la_cabecera()
    {
        LectorInformeVigenciaExportado.RegistrarFuente();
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
