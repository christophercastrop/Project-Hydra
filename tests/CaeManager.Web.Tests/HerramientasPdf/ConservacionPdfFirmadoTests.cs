using System.IO.Compression;
using System.Text;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Web.Tests.Firmas;
using FluentAssertions;
using PdfSharp.Pdf.IO;
using PdfDocument = PdfSharp.Pdf.PdfDocument;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>Qué PDF firmado se guarda con los bytes que llegaron y cuál se reescribe con aviso, como cualquier otro.</summary>
public sealed class ConservacionPdfFirmadoTests
{
    private const byte SeConserva = ProtocoloProcesoHerramientasPdf.IncorporadoConFirmaQueSeConserva;
    private const byte SeReescribe = ProtocoloProcesoHerramientasPdf.IncorporadoConFirma;

    private static byte Incorporar(byte[] pdf, bool esLaUnica = true)
    {
        using var destino = new PdfDocument();
        var estado = PdfSharpUnidorPdf.IncorporarSubida(destino, pdf, exigirPaginas: true, esLaUnica);
        destino.PageCount.Should().Be(1, "decidir si se conserva no cambia lo que se incorpora");
        return estado;
    }

    [Fact]
    public void Un_PDF_con_una_firma_integra_que_lo_cubre_entero_se_conserva_solo_si_es_el_unico()
    {
        var firmado = PdfFirmadoDePrueba.Crear();

        Incorporar(firmado).Should().Be(SeConserva);
        Incorporar(firmado, esLaUnica: false).Should().Be(SeReescribe);
        Incorporar(UnionSobrePdfRealTests.Pdf("Sin firma")).Should().Be(ProtocoloProcesoHerramientasPdf.Incorporado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Un_PDF_firmado_dos_veces_se_conserva(bool referenciasEnFlujo) =>
        Incorporar(VerificadorFirmaPdfCoberturaYSelloTests.CrearPdfFirmadoDosVeces(referenciasEnFlujo)).Should().Be(SeConserva);

    [Fact]
    public void Un_sello_de_tiempo_del_documento_integro_se_conserva()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(subFiltro: "/ETSI.RFC3161", firmar: VerificadorFirmaPdfCoberturaYSelloTests.SellarDocumento))
            .Should().Be(SeConserva);
        Incorporar(PdfFirmadoDePrueba.Crear(subFiltro: "/ETSI.RFC3161",
            firmar: datos => VerificadorFirmaPdfCoberturaYSelloTests.SellarDocumento([.. datos, 0]))).Should().Be(SeReescribe);
    }

    [Theory]
    [InlineData("/OpenAction [3 0 R /Fit]", "")]
    [InlineData("/OpenAction << /S /GoTo /D [3 0 R /Fit] >>", "")]
    [InlineData("", "/Annots [<< /Type /Annot /Subtype /Link /F 4 /Rect [0 0 9 9] /A << /S /URI /URI (https://ejemplo.test/a:b) >> >>]")]
    [InlineData("", "/Annots [<< /Type /Annot /Subtype /Link /Rect [0 0 9 9] /A << /S /URI /URI (www.ejemplo.test) >> >>]")]
    [InlineData("/StructTreeRoot << /Type /StructTreeRoot /K << /S /P /A << /O /Layout >> >> >>", "/Trans << /S /Fade >>")]
    public void Un_PDF_firmado_con_enlaces_y_destinos_corrientes_se_conserva(string catalogo, string pagina) =>
        Incorporar(PdfFirmadoDePrueba.Crear(catalogo, pagina)).Should().Be(SeConserva);

    [Fact]
    public void Decir_que_lleva_firma_no_basta()
    {
        Incorporar(UnionSobrePdfRealTests.ConCampoDeFirma(UnionSobrePdfRealTests.Pdf("Uno"))).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(firmar: _ => [])).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(firmar: _ => PdfFirmadoDePrueba.Firmar("otros bytes"u8.ToArray()))).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(subFiltro: "/Formato.Inventado")).Should().Be(SeReescribe);
    }

    [Fact]
    public void Un_byte_cambiado_despues_de_firmar_no_se_conserva()
    {
        var pdf = PdfFirmadoDePrueba.Crear();
        pdf[pdf.AsSpan().IndexOf("0 0 595 842"u8) + 4] = (byte)'4';

        Incorporar(pdf).Should().Be(SeReescribe);
    }

    [Fact]
    public void Lo_anadido_despues_de_la_ultima_firma_impide_conservarlo()
    {
        var firmado = PdfFirmadoDePrueba.Crear();

        Incorporar([.. firmado, .. "% nota\n"u8]).Should().Be(SeReescribe);
        Incorporar(ConActualizacion(firmado, "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>\nendobj\n"))
            .Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_firma_que_ningun_campo_usa_impide_conservarlo() =>
        Incorporar(PdfFirmadoDePrueba.Crear(objetos: "<< /Type /Sig /ByteRange [0 1 2 3] /Contents <00> >>")).Should().Be(SeReescribe);

    [Theory]
    [InlineData("/OpenAction << /S /JavaScript /JS (app.alert\\(1\\)) >>", "")]
    [InlineData("/OpenAction << /S /Java#53cript /J#53 (app.alert\\(1\\)) >>", "")]
    [InlineData("/OpenAction << /S /GoTo /D [3 0 R /Fit] /Next [<< /S /Named /N /Print >>] >>", "")]
    [InlineData("/Names << /JavaScript << /Names [(a) << >>] >> >>", "")]
    [InlineData("/Names << /EmbeddedFiles << /Names [(a) << >>] >> >>", "")]
    [InlineData("/Collection << /View /D >>", "")]
    [InlineData("/AF [6 0 R]", "")]
    [InlineData("/Perms << /X << /XFA (x) >> >>", "")]
    [InlineData("", "/AA << /O << /S /GoTo /D [3 0 R /Fit] >> >>")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /Launch >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /GoToR >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /SubmitForm >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /Inventada >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /URI /URI (file:///c:/x) >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /Link /A << /S /URI /URI (\\\\\\\\servidor\\\\x) >> >>]")]
    [InlineData("", "/Annots [<< /Subtype /FileAttachment >>]")]
    [InlineData("", "/Annots [<< /Subtype /RichMedia >>]")]
    [InlineData("", "/Resources << /XObject << /X << /Subtype /Form /Ref << /F (otro.pdf) >> >> >> >>")]
    public void Con_contenido_activo_o_adjuntos_se_reescribe_aunque_la_firma_sea_integra(string catalogo, string pagina) =>
        Incorporar(PdfFirmadoDePrueba.Crear(catalogo, pagina, objetos: "<< >>")).Should().Be(SeReescribe);

    [Fact]
    public void Un_objeto_activo_que_la_tabla_de_referencias_no_nombra_tambien_cuenta()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "90 0 obj\n<< /Titulo (Nada) >>\nendobj\n")).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "90 0 obj\n<< /S /Java#53cript >>\nendobj\n")).Should().Be(SeReescribe);

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << /Titulo (Nada) >>"))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << /JS (x) >>"))).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << >>", "/DecodeParms << /Predictor 12 >>")))
            .Should().Be(SeReescribe, "su texto no queda a la vista, así que no consta que no lleve nada");
    }

    [Fact]
    public void Un_PDF_firmado_cuya_estructura_no_se_puede_medir_no_se_conserva() =>
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos:
            "90 0 obj\n<< /Type /ObjStm /N 1 /First 4 /Filter /LZWDecode /Length 1 >>\nstream\nx\nendstream\nendobj\n"))
            .Should().Be(SeReescribe);

    private static string FlujoDeObjetos(string contenido, string claves = "")
    {
        using var comprimido = new MemoryStream();
        using (var zlib = new ZLibStream(comprimido, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Encoding.ASCII.GetBytes(contenido));
        return $"90 0 obj\n<< /Type /ObjStm /N 1 /First 5 /Filter /FlateDecode {claves} /Length {comprimido.Length} >>\nstream\n"
            + $"{Encoding.Latin1.GetString(comprimido.ToArray())}\nendstream\nendobj\n";
    }

    /// <summary>El PDF con una actualización incremental que sustituye su objeto 3.</summary>
    private static byte[] ConActualizacion(byte[] pdf, string objeto)
    {
        var texto = Encoding.Latin1.GetString(pdf);
        var anterior = texto[(texto.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0];
        return Encoding.Latin1.GetBytes($"{texto}{objeto}xref\n3 1\n{texto.Length:D10} 00000 n \n"
            + $"trailer\n<< /Size 6 /Root 1 0 R /Prev {anterior} >>\nstartxref\n{texto.Length + objeto.Length}\n%%EOF\n");
    }
}
