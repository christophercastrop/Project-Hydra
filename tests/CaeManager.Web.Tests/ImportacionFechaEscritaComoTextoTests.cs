using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Las plantillas de importación leen las fechas escritas en el orden de España y avisan de lo que no entienden.</summary>
public class ImportacionFechaEscritaComoTextoTests
{
    [Theory]
    [InlineData("14/05/1985", 1985, 5, 14)]
    [InlineData("3/4/1990", 1990, 4, 3)]
    [InlineData(" 01/12/2000 ", 2000, 12, 1)]
    [InlineData("1985-05-14", 1985, 5, 14)]
    public void Un_texto_se_lee_como_dia_mes_anio_o_ISO(string texto, int anio, int mes, int dia)
    {
        var leida = Leer(c => c.Value = texto);

        leida.Estado.Should().Be(EstadoCeldaFecha.Valida);
        leida.Fecha.Should().Be(new DateOnly(anio, mes, dia));
    }

    [Theory]
    [InlineData("05/14/1985")]
    [InlineData("31/02/2000")]
    [InlineData("14/05/85")]
    [InlineData("mayo de 1985")]
    [InlineData("14/05")]
    [InlineData("14/05/0985")]
    public void Un_texto_ambiguo_o_imposible_no_se_adivina(string texto)
    {
        var leida = Leer(c => c.Value = texto);

        leida.Estado.Should().Be(EstadoCeldaFecha.Ilegible);
        leida.ValorBruto.Should().Be(texto);
    }

    [Fact]
    public void Una_celda_de_fecha_se_lee_tal_cual()
    {
        var leida = Leer(c =>
        {
            c.Value = new DateTime(1985, 5, 14);
            c.Style.DateFormat.Format = "mm/dd/yyyy";
        });

        leida.Fecha.Should().Be(new DateOnly(1985, 5, 14));
    }

    /// <summary>Un .xlsx guarda el otro libro por su número, <c>[1]</c>; <c>A1</c> es aquí una referencia a sí misma.</summary>
    [Theory]
    [InlineData("[1]Hoja1!A1")]
    [InlineData("'[otro.xlsx]Hoja1'!A1")]
    [InlineData("A1")]
    public void Una_formula_que_no_se_puede_calcular_no_tumba_el_analisis(string formula)
    {
        var leida = Leer(c => c.FormulaA1 = formula);

        leida.Estado.Should().Be(EstadoCeldaFecha.Ilegible);
    }

    private static ResultadoFechaCelda Leer(Action<IXLCell> escribir)
    {
        using var libro = new XLWorkbook();
        var celda = libro.AddWorksheet("Datos").Cell(1, 1);
        escribir(celda);
        return FechaCeldaAyudante.Leer(celda);
    }
}
