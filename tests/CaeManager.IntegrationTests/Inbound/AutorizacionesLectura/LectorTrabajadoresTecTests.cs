using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Trabajadores;
using CaeManager.Infrastructure.Inbound.Importacion;
using ClosedXML.Excel;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public sealed class LectorTrabajadoresTecTests
{
    private const string Cabecera = "Tipo de contratación;Documento;Apellidos;Nombre";

    [Fact]
    public void Conserva_numeros_de_fila_y_datos_incompletos_en_ambos_formatos()
    {
        var csv = Encoding.UTF8.GetBytes(Cabecera + "\n\nAutónomo;00000001R;Sanz;Eva\n;;;Ana");
        var filas = LectorTrabajadoresTec.LeerCsv(csv, ';');
        filas.Should().Equal(new FilaTrabajadorTec(3, "Eva", "Sanz", "00000001R", "Autónomo"),
            new FilaTrabajadorTec(4, "Ana", null, null, null));
        using var archivo = Libro(hoja =>
        {
            hoja.Cell("A3").Value = "Autónomo";
            hoja.Cell("B3").Value = "00000001R";
            hoja.Cell("C3").Value = "Sanz";
            hoja.Cell("D3").Value = "Eva";
            hoja.Cell("D4").Value = "Ana";
        });
        new LectorTrabajadoresTec().LeerXlsx(archivo).Should().Equal(filas);
        filas[0].ToString().Should().Be("Fila 3");
    }

    [Theory]
    [InlineData("formula")]
    [InlineData("numero")]
    [InlineData("extra")]
    [InlineData("duplicada")]
    public void Una_celda_ambigua_no_devuelve_un_lote_parcial_ni_el_contenido(string caso)
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell("D2").Value = "Eva";
            hoja.Cell("C3").Value = "Apellido reservado";
            if (caso == "formula") hoja.Cell("B3").FormulaA1 = "2+3";
            if (caso == "numero") hoja.Cell("B3").Value = 12345678;
            if (caso == "extra") hoja.Cell("E3").Value = "Dato extra";
            if (caso == "duplicada") hoja.Cell("D1").Value = "Documento";
        });
        var leer = () => new LectorTrabajadoresTec().LeerXlsx(archivo);
        leer.Should().Throw<ArchivoRechazadoException>().Which.Message.Should().NotContain("Apellido reservado");
    }

    [Theory]
    [InlineData("Nombre,Apellidos,DNI,Documento")]
    [InlineData("Nombre,Apellidos,DNI,Contratación\nEva,Sanz,00000001R,Autónomo,extra")]
    public void El_csv_tampoco_descarta_columnas(string texto)
    {
        var leer = () => LectorTrabajadoresTec.LeerCsv(Encoding.UTF8.GetBytes(texto), ',');
        leer.Should().Throw<ArchivoRechazadoException>();
    }

    private static MemoryStream Libro(Action<IXLWorksheet> rellenar)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add("Trabajadores");
        var columnas = Cabecera.Split(';');
        for (var i = 0; i < columnas.Length; i++)
            hoja.Cell(1, i + 1).Value = columnas[i];
        rellenar(hoja);
        var archivo = new MemoryStream();
        libro.SaveAs(archivo);
        archivo.Position = 0;
        return archivo;
    }
}
