using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Infrastructure.Inbound.Importacion;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public sealed class LectorEmpresasContratistasCsvTests
{
    [Fact]
    public void Conserva_numero_fisico_campos_parciales_comillas_y_separadores()
    {
        var filas = LectorEmpresasContratistasCsv.Leer(
            "\uFEFFRAZÓN  SOCIAL,NIF\r\n,\r\n\"Taller \"\"Norte\"\", SL\",B12345678\n, A1 \nSur,\n"u8, ',');
        filas.Should().Equal(new FilaEmpresaContratistaAImportar(3, "B12345678", "Taller \"Norte\", SL"),
            new FilaEmpresaContratistaAImportar(4, "A1", null), new FilaEmpresaContratistaAImportar(5, null, "Sur"));
    }

    [Theory]
    [InlineData("CIF;Razón social;CNAE;CNAE\n1;2;3;4")]
    [InlineData("CIF;Razón social;SPA;Organización SPA\n1;2;3;4")]
    [InlineData("CIF;NIF\n1;2")]
    [InlineData("CIF;Nombre\n1;2")]
    [InlineData("CIF;Razón social\n1;2;3")]
    [InlineData("CIF;Razón social\n1;\"sin cierre\n2;Sur")]
    [InlineData("CIF;Razón social\n1;\0")]
    public void Rechaza_sin_devolver_el_contenido_ni_un_lote_parcial(string texto)
    {
        var leer = () => LectorEmpresasContratistasCsv.Leer(Encoding.UTF8.GetBytes(texto), ';');
        leer.Should().Throw<ArchivoRechazadoException>().Which.Message.Should().NotContain("sin cierre");
    }

    [Fact]
    public void Rechaza_codificacion_invalida_y_excesos_antes_del_alta()
    {
        var limite = ImportarEmpresasContratistasCommand.MaximoFilas;
        var texto = "CIF;Razón social\n" + string.Concat(Enumerable.Repeat("X;Empresa\n", limite));
        LectorEmpresasContratistasCsv.Leer(Encoding.UTF8.GetBytes(texto), ';').Should().HaveCount(limite);
        foreach (var bytes in new byte[][] {
            [0xff], new byte[LectorEmpresasContratistasCsv.MaximoBytes + 1],
            Encoding.UTF8.GetBytes(texto + "Y;Otra"),
            Encoding.UTF8.GetBytes("CIF;Razón social\n" + new string(' ', 1025)),
            Encoding.UTF8.GetBytes("CIF;Razón social\nY;" + new string('a', 257)) })
        {
            var leer = () => LectorEmpresasContratistasCsv.Leer(bytes, ';');
            leer.Should().Throw<ArchivoRechazadoException>();
        }
    }
}
