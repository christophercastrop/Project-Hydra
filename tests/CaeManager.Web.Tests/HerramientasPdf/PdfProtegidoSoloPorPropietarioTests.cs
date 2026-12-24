using CaeManager.Application.Common;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Web.Documentos;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf.IO;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// Un PDF firmado se guarda con los bytes que llegaron, así que puede seguir protegido con contraseña de propietario (se
/// abre sin contraseña y restringe su edición). Los lectores de la aplicación lo leen igual.
/// </summary>
public sealed class PdfProtegidoSoloPorPropietarioTests
{
    private static readonly byte[] Protegido = ConContrasenaDePropietario(
        UnionSobrePdfRealTests.ConCampoDeFirma(UnionSobrePdfRealTests.Pdf("Certificado de prueba")));

    [Fact]
    public async Task Un_unico_PDF_firmado_y_protegido_se_devuelve_con_sus_mismos_bytes()
    {
        var resultado = await ConversorArchivosPdf.UnificarAsync([(Protegido, "certificado.pdf")], new SinWord(), CombinadorPdfDePrueba.Real());

        resultado.Firmas.Should().Equal(FirmaEnArchivoSubido.ConFirma);
        resultado.Contenido.Should().Equal(Protegido);
    }

    [Fact]
    public async Task Los_lectores_de_texto_y_de_imagen_lo_leen_sin_contrasena()
    {
        (await new PdfSharpClasificadorDocumentoService(NullLogger<PdfSharpClasificadorDocumentoService>.Instance)
            .ClasificarAsync(Protegido, "certificado.pdf")).EsExitoso.Should().BeTrue();
        new PdfSharpExtractorTextoDigitalService(NullLogger<PdfSharpExtractorTextoDigitalService>.Instance)
            .ExtraerTextoPorPagina(Protegido).Valor.Should().ContainSingle();
        new PdfPigExtractorPalabrasPdf(NullLogger<PdfPigExtractorPalabrasPdf>.Instance)
            .ExtraerPalabras(Protegido).Valor.Should().ContainSingle()
            .Which.Palabras.Select(palabra => palabra.Texto).Should().Equal("Certificado", "de", "prueba");
        new PdfToPngRasterizadorPaginasPdfService(NullLogger<PdfToPngRasterizadorPaginasPdfService>.Instance)
            .RasterizarPagina(Protegido, 0).Valor.Should().NotBeEmpty();
    }

    private static byte[] ConContrasenaDePropietario(byte[] pdf)
    {
        using var entrada = new MemoryStream(pdf);
        using var documento = PdfReader.Open(entrada, PdfDocumentOpenMode.Modify);
        documento.SecuritySettings.OwnerPassword = "propietario";
        using var salida = new MemoryStream();
        documento.Save(salida, closeStream: false);
        return salida.ToArray();
    }

    private sealed class SinWord : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}