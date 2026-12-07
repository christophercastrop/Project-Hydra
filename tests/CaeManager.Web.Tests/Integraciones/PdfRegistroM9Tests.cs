using System.Security.Cryptography;
using System.Text;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf.IO;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

public class PdfRegistroM9Tests
{
    private const string Correo = "persona@ejemplo.test";

    [Fact]
    public async Task Clasificar_registra_el_hash_y_excluye_el_nombre_y_el_error_del_lector()
    {
        var contenido = Encoding.UTF8.GetBytes(Correo);
        var errorDelLector = CapturarErrorDePdfSharp(contenido);
        var registro = new RegistroQueCapturaTodo<PdfSharpClasificadorDocumentoService>();

        var resultado = await new PdfSharpClasificadorDocumentoService(registro).ClasificarAsync(contenido, $"{Correo}.pdf");

        resultado.Error.Codigo.Should().Be("ClasificacionDocumento.ArchivoInvalido");
        var hash = Convert.ToHexStringLower(SHA256.HashData(contenido));
        Comprobar(registro, errorDelLector, $"No se pudo clasificar el archivo (hash {hash}).", $"HashContenido={hash}");
    }

    [Fact]
    public void Extraer_texto_registra_el_tamano_y_excluye_el_error_del_lector()
    {
        var contenido = Encoding.UTF8.GetBytes(Correo);
        var errorDelLector = CapturarErrorDePdfSharp(contenido);
        var registro = new RegistroQueCapturaTodo<PdfSharpExtractorTextoDigitalService>();

        var resultado = new PdfSharpExtractorTextoDigitalService(registro).ExtraerTextoPorPagina(contenido);

        resultado.Error.Codigo.Should().Be("ExtractorTextoDigital.ArchivoInvalido");
        Comprobar(registro, errorDelLector, $"No se pudo extraer el texto digital del PDF ({contenido.Length} bytes).",
            $"Bytes={contenido.Length}");
    }

    [Fact]
    // El rasterizador de produccion solo corre en estas plataformas (PdfToPngRasterizadorPaginasPdfService).
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public void Rasterizar_registra_el_indice_y_excluye_el_error_del_lector()
    {
        const int indice = 3;
        var contenido = Encoding.UTF8.GetBytes(Correo);
        var errorDelLector = Record.Exception(() => { _ = global::PDFtoImage.Conversion.GetPageSize(contenido, new Index(indice), password: null); });
        errorDelLector.Should().NotBeNull();
        var registro = new RegistroQueCapturaTodo<PdfToPngRasterizadorPaginasPdfService>();

        var resultado = new PdfToPngRasterizadorPaginasPdfService(registro).RasterizarPagina(contenido, indice);

        resultado.Error.Codigo.Should().Be("Rasterizador.FalloConversion");
        Comprobar(registro, errorDelLector!, $"No se pudo rasterizar la página {indice} del PDF.", $"Pagina={indice}");
    }

    private static Exception CapturarErrorDePdfSharp(byte[] contenido)
    {
        using var flujo = new MemoryStream(contenido);
        var excepcion = Record.Exception(() => { using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import); });
        excepcion.Should().NotBeNull();
        return excepcion!;
    }

    private static void Comprobar<T>(RegistroQueCapturaTodo<T> registro, Exception errorDelLector, string texto, string campo)
    {
        errorDelLector.Message.Should().NotBeNullOrEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(Correo, errorDelLector.Message);
        var entrada = registro.Entradas.Should().ContainSingle().Subject;
        entrada.Nivel.Should().Be(LogLevel.Error);
        entrada.Contenido.Should().StartWith(texto).And.Contain(campo)
            .And.Contain($"Diagnostico={errorDelLector.GetType().Name}");
    }
}
