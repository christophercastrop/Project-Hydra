using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Signatures;

namespace CaeManager.Web.Tests.Firmas;

/// <summary>
/// El verificador completo sobre PDF firmados en la propia prueba, sin red ni base de datos. Los certificados no
/// publican puntos de revocación, así que una firma confiable queda en «revocación no comprobada».
/// </summary>
public sealed class VerificadorFirmaPdfCoberturaYSelloTests : IDisposable
{
    private readonly X509Certificate2 _raiz = CrearRaiz("CN=Raiz admitida de prueba");
    private readonly X509Certificate2 _firmante;

    static VerificadorFirmaPdfCoberturaYSelloTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    public VerificadorFirmaPdfCoberturaYSelloTests()
    {
        _firmante = Emitir(
            _raiz, "CN=Firmante de prueba", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public void Dispose()
    {
        _firmante.Dispose();
        _raiz.Dispose();
    }

    [Fact]
    public async Task Un_rango_exacto_cubre_el_documento_completo()
    {
        var (nivel, firma) = await VerificarAsync(CrearPdfFirmado(datos => Firmar(datos, _firmante)));

        nivel.Should().Be(NivelConfianzaDocumental.FirmaValidaSinRevocacion);
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CubreDocumentoCompleto.Should().BeTrue();
        firma.MotivoInvalidez.Should().BeNull();
    }

    [Theory]
    [InlineData("desplazado")]
    [InlineData("corto")]
    [InlineData("hueco mayor")]
    public async Task Un_rango_que_no_abarca_el_documento_deja_la_firma_integra_sin_cobertura(string caso)
    {
        var pdf = FirmarConOtroRango(rango => caso switch
        {
            "desplazado" => [5, rango[1] - 5, rango[2], rango[3]],
            "corto" => [0, rango[1], rango[2], rango[3] - 3],
            _ => [0, rango[1] - 12, rango[2], rango[3]],
        });

        var (nivel, firma) = await VerificarAsync(pdf);

        nivel.Should().Be(NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable);
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CadenaConfiable.Should().BeTrue();
        firma.CubreDocumentoCompleto.Should().BeFalse();
        firma.MotivoInvalidez.Should().Be("La firma no cubre el documento completo.");
    }

    [Fact]
    public async Task Un_rango_que_no_se_puede_comprobar_se_muestra_como_firma_sin_cobertura()
    {
        var pdf = FirmarConOtroRango(rango => [0, rango[1], rango[2], rango[3] + 1], firmar: false);

        var (nivel, firma) = await VerificarAsync(pdf);

        nivel.Should().Be(NivelConfianzaDocumental.SoloLectura);
        firma.Estado.Should().Be(EstadoFirmaPdf.NoSoportada);
        firma.CubreDocumentoCompleto.Should().BeFalse();
        firma.MotivoInvalidez.Should().Be("La firma no cubre el documento completo.");
    }

    [Fact]
    public async Task Lo_que_se_anade_detras_de_la_firma_queda_sin_cubrir()
    {
        var pdf = CrearPdfFirmado(datos => Firmar(datos, _firmante));

        var (nivel, firma) = await VerificarAsync([.. pdf, .. "\n% nota posterior\n"u8]);

        nivel.Should().Be(NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable);
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CubreDocumentoCompleto.Should().BeFalse();
        firma.MotivoInvalidez.Should().Be("La firma no cubre el documento completo.");
    }

    [Fact]
    public async Task Un_sello_de_emisor_admitido_situa_la_firma_en_la_fecha_del_sello()
    {
        using var caducado = EmitirFirmanteCaducado();
        using var emisorSello = EmitirEmisorDeSellos(_raiz);
        var fechaSello = DateTimeOffset.UtcNow.AddDays(-200);

        var (nivel, firma) = await VerificarAsync(
            CrearPdfFirmado(datos => FirmarConSello(datos, caducado, emisorSello, fechaSello)));

        nivel.Should().Be(NivelConfianzaDocumental.FirmaValidaSinRevocacion);
        firma.TieneSelloDeTiempo.Should().BeTrue();
        firma.FechaFirmaUtc.Should().BeCloseTo(fechaSello.UtcDateTime, TimeSpan.FromSeconds(1));
        firma.CadenaConfiable.Should().BeTrue();
    }

    [Fact]
    public async Task Un_sello_de_emisor_no_admitido_no_cuenta_y_la_cadena_se_comprueba_hoy()
    {
        using var otraRaiz = CrearRaiz("CN=Raiz no admitida de prueba");
        using var caducado = EmitirFirmanteCaducado();
        using var emisorSello = EmitirEmisorDeSellos(otraRaiz);

        var (nivel, firma) = await VerificarAsync(CrearPdfFirmado(
            datos => FirmarConSello(datos, caducado, emisorSello, DateTimeOffset.UtcNow.AddDays(-200))));

        nivel.Should().Be(NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable);
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CubreDocumentoCompleto.Should().BeTrue();
        firma.TieneSelloDeTiempo.Should().BeFalse();
        firma.FechaFirmaUtc.Should().BeNull();
        firma.CadenaConfiable.Should().BeFalse();
    }

    [Fact]
    public async Task Con_el_certificado_vigente_un_sello_no_admitido_no_resta_confianza_a_la_firma()
    {
        using var otraRaiz = CrearRaiz("CN=Raiz no admitida de prueba");
        using var emisorSello = EmitirEmisorDeSellos(otraRaiz);

        var (nivel, firma) = await VerificarAsync(CrearPdfFirmado(
            datos => FirmarConSello(datos, _firmante, emisorSello, DateTimeOffset.UtcNow)));

        nivel.Should().Be(NivelConfianzaDocumental.FirmaValidaSinRevocacion);
        firma.TieneSelloDeTiempo.Should().BeFalse();
        firma.CadenaConfiable.Should().BeTrue();
    }

    private async Task<(NivelConfianzaDocumental Nivel, FirmaPdfVerificada Firma)> VerificarAsync(byte[] pdf)
    {
        var servicio = new VerificadorFirmaPdfService(
            new AlmacenConfianzaFirmas(new X509Certificate2Collection(_raiz)), NullLogger<VerificadorFirmaPdfService>.Instance);

        var resultado = await servicio.VerificarAsync(pdf);

        resultado.EsExitoso.Should().BeTrue();
        return (resultado.Valor.Nivel, resultado.Valor.Firmas.Should().ContainSingle().Subject);
    }

    /// <summary>
    /// Cambia el /ByteRange de un PDF firmado, sin mover ningún byte, y vuelve a firmar lo que ese rango abarca:
    /// la firma verifica y solo cambia lo que cubre.
    /// </summary>
    private byte[] FirmarConOtroRango(Func<int[], int[]> cambiar, bool firmar = true)
    {
        var pdf = CrearPdfFirmado(datos => Firmar(datos, _firmante));
        var declarado = Regex.Match(Encoding.Latin1.GetString(pdf), @"/ByteRange\s*(\[[^\]]*\] *)").Groups[1];
        var original = Regex.Matches(declarado.Value, @"\d+")
            .Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        original.Should().HaveCount(4);

        var rango = cambiar(original);
        var nuevo = $"[{string.Join(' ', rango)}]".PadRight(declarado.Length);
        nuevo.Length.Should().Be(declarado.Length, "el rango nuevo tiene que caber donde estaba el anterior");
        Encoding.ASCII.GetBytes(nuevo).CopyTo(pdf, declarado.Index);
        if (!firmar) return pdf;

        byte[] datos = [.. pdf.AsSpan(rango[0], rango[1]), .. pdf.AsSpan(rango[2], rango[3])];
        // El literal conserva su sitio y su tamaño: «<», la firma, relleno de ceros y «>».
        var interior = original[2] - original[1] - 2;
        var firma = Convert.ToHexString(Firmar(datos, _firmante)).PadRight(interior, '0');
        Encoding.ASCII.GetBytes(firma).CopyTo(pdf, original[1] + 1);
        return pdf;
    }

    private static byte[] CrearPdfFirmado(Func<byte[], byte[]> firmar)
    {
        using var documento = new PdfDocument();
        var pagina = documento.AddPage();
        using (var graficos = XGraphics.FromPdfPage(pagina))
        {
            graficos.DrawString("Documento oficial de prueba", new XFont(EmbeddedFontResolver.NombreFuente, 12),
                XBrushes.Black, new XPoint(50, 50));
        }

        DigitalSignatureHandler.ForDocument(documento, new FirmanteDePrueba(firmar),
            new DigitalSignatureOptions { Rectangle = new XRect(50, 100, 200, 50) });

        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    private static byte[] Firmar(byte[] datos, X509Certificate2 certificado) =>
        CrearCms(datos, certificado).Encode();

    private static SignedCms CrearCms(byte[] datos, X509Certificate2 certificado)
    {
        var cms = new SignedCms(new ContentInfo(datos), detached: true);
        cms.ComputeSignature(new CmsSigner(certificado) { IncludeOption = X509IncludeOption.EndCertOnly });
        return cms;
    }

    private X509Certificate2 EmitirFirmanteCaducado() => Emitir(
        _raiz, "CN=Firmante caducado de prueba", DateTimeOffset.UtcNow.AddDays(-400), DateTimeOffset.UtcNow.AddDays(-30));

    private static X509Certificate2 EmitirEmisorDeSellos(X509Certificate2 raiz) => Emitir(
        raiz, "CN=Emisor de sellos de prueba", DateTimeOffset.UtcNow.AddDays(-400), DateTimeOffset.UtcNow.AddDays(400),
        new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, critical: true));

    private static byte[] FirmarConSello(
        byte[] datos, X509Certificate2 certificado, X509Certificate2 emisorSello, DateTimeOffset fecha)
    {
        var cms = CrearCms(datos, certificado);
        var firmante = cms.SignerInfos[0];
        firmante.AddUnsignedAttribute(new AsnEncodedData(
            new Oid("1.2.840.113549.1.9.16.2.14"), CrearSello(firmante.GetSignature(), emisorSello, fecha)));
        return cms.Encode();
    }

    /// <summary>Sello RFC 3161 sobre el valor de una firma, con el atributo signingCertificateV2 que exige el formato.</summary>
    private static byte[] CrearSello(byte[] firma, X509Certificate2 emisor, DateTimeOffset fecha)
    {
        var informacion = new Rfc3161TimestampTokenInfo(
            new Oid("1.2.3.4"), new Oid("2.16.840.1.101.3.4.2.1"), SHA256.HashData(firma), new byte[] { 1 }, fecha);

        var identificador = new AsnWriter(AsnEncodingRules.DER);
        using (identificador.PushSequence())
        using (identificador.PushSequence())
        using (identificador.PushSequence())
        {
            identificador.WriteOctetString(SHA256.HashData(emisor.RawData));
        }

        var firmanteSello = new CmsSigner(emisor) { IncludeOption = X509IncludeOption.EndCertOnly };
        firmanteSello.SignedAttributes.Add(
            new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), identificador.Encode()));
        var cms = new SignedCms(
            new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), informacion.Encode()), detached: false);
        cms.ComputeSignature(firmanteSello);
        return cms.Encode();
    }

    private static X509Certificate2 CrearRaiz(string subject)
    {
        using var clave = RSA.Create(2048);
        var peticion = new CertificateRequest(subject, clave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        peticion.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        peticion.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return peticion.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-5), DateTimeOffset.UtcNow.AddYears(5));
    }

    private static X509Certificate2 Emitir(
        X509Certificate2 emisor, string subject, DateTimeOffset desde, DateTimeOffset hasta,
        params X509Extension[] extensiones)
    {
        using var clave = RSA.Create(2048);
        var peticion = new CertificateRequest(subject, clave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        peticion.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        foreach (var extension in extensiones) peticion.CertificateExtensions.Add(extension);
        using var publico = peticion.Create(emisor, desde, hasta, RandomNumberGenerator.GetBytes(8));
        return publico.CopyWithPrivateKey(clave);
    }

    private sealed class FirmanteDePrueba(Func<byte[], byte[]> firmar) : IDigitalSigner
    {
        public string CertificateName => "Firmante de prueba";

        public Task<int> GetSignatureSizeAsync() => Task.FromResult(8192);

        public Task<byte[]> GetSignatureAsync(Stream stream)
        {
            var datos = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(datos);
            return Task.FromResult(firmar(datos));
        }
    }
}
