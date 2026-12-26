using CaeManager.Application.Common;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Web.Documentos;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// Un PDF firmado se guarda con los bytes que llegaron, así que puede seguir protegido con contraseña de propietario (se
/// abre sin contraseña y restringe su edición). Los lectores de la aplicación lo leen igual.
/// </summary>
public sealed class PdfProtegidoSoloPorPropietarioTests
{
    static PdfProtegidoSoloPorPropietarioTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    [Fact]
    public async Task Un_unico_PDF_firmado_y_protegido_se_devuelve_con_sus_mismos_bytes()
    {
        var pdf = FirmadoYProtegido();
        System.Text.Encoding.Latin1.GetString(pdf).Should().Contain("/Encrypt", "control");

        var resultado = await ConversorArchivosPdf.UnificarAsync([(pdf, "certificado.pdf")], conversorWord: null!, CombinadorPdfDePrueba.Real());

        resultado.Firmas.Should().Equal(FirmaEnArchivoSubido.ConFirmaQueSeConserva);
        resultado.Contenido.Should().Equal(pdf);
    }

    [Fact]
    public async Task Con_enlaces_no_se_conserva_porque_estan_cifrados_y_no_se_sabe_adonde_llevan()
    {
        var resultado = await ConversorArchivosPdf.UnificarAsync(
            [(FirmadoYProtegido("https://ejemplo.test/"), "certificado.pdf")], conversorWord: null!, CombinadorPdfDePrueba.Real());

        resultado.Firmas.Should().Equal(FirmaEnArchivoSubido.ConFirma);
    }

    [Fact]
    public async Task Los_lectores_de_texto_y_de_imagen_lo_leen_sin_contrasena()
    {
        var pdf = FirmadoYProtegido();

        (await new PdfSharpClasificadorDocumentoService(NullLogger<PdfSharpClasificadorDocumentoService>.Instance)
            .ClasificarAsync(pdf, "certificado.pdf")).EsExitoso.Should().BeTrue();
        new PdfSharpExtractorTextoDigitalService(NullLogger<PdfSharpExtractorTextoDigitalService>.Instance)
            .ExtraerTextoPorPagina(pdf).Valor.Should().ContainSingle();
        new PdfPigExtractorPalabrasPdf(NullLogger<PdfPigExtractorPalabrasPdf>.Instance)
            .ExtraerPalabras(pdf).Valor.Should().ContainSingle()
            .Which.Palabras.Select(palabra => palabra.Texto).Should().ContainInOrder("Certificado", "de", "prueba");
        new PdfToPngRasterizadorPaginasPdfService(NullLogger<PdfToPngRasterizadorPaginasPdfService>.Instance)
            .RasterizarPagina(pdf, 0).Valor.Should().NotBeEmpty();
    }

    private static byte[] FirmadoYProtegido(string? enlace = null)
    {
        using var entrada = new MemoryStream(UnionSobrePdfRealTests.Pdf("Certificado de prueba"));
        using var documento = PdfReader.Open(entrada, PdfDocumentOpenMode.Modify);
        if (enlace is not null)
            documento.Pages[0].AddWebLink(new PdfSharp.Pdf.PdfRectangle(new XRect(50, 50, 100, 20)), enlace);
        documento.SecuritySettings.OwnerPassword = "propietario";
        DigitalSignatureHandler.ForDocument(documento, new Firmante(), new DigitalSignatureOptions { Rectangle = new XRect(50, 100, 200, 50) });
        using var salida = new MemoryStream();
        documento.Save(salida, closeStream: false);
        return salida.ToArray();
    }

    private sealed class Firmante : IDigitalSigner
    {
        public string CertificateName => "Firmante de prueba";

        public Task<int> GetSignatureSizeAsync() => Task.FromResult(8192);

        public Task<byte[]> GetSignatureAsync(Stream stream)
        {
            var datos = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(datos);
            return Task.FromResult(PdfFirmadoDePrueba.Firmar(datos));
        }
    }
}
