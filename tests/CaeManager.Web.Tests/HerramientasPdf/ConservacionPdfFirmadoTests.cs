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

    /// <summary>Sin plazo de reloj: lo que aquí se decide no depende de lo cargada que esté la máquina.</summary>
    private static byte Incorporar(byte[] pdf, bool esLaUnica = true, PresupuestoLecturaPdf? presupuesto = null)
    {
        using var destino = new PdfDocument();
        var estado = PdfSharpUnidorPdf.IncorporarSubida(destino, pdf, exigirPaginas: true, esLaUnica, comprobar => comprobar(), presupuesto);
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

    [Theory]
    [InlineData("stream \n")]
    [InlineData("stream\r")]
    public void Un_flujo_con_un_principio_que_cada_lector_situa_en_un_sitio_no_se_conserva(string principio)
    {
        var flujo = FlujoDeObjetos("91 0 << /Titulo (Nada) >>");

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: flujo.Replace("stream\n", "stream\r\n").Replace("endstream\r\n", "endstream\n")))
            .Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: flujo.Replace(">>\nstream\n", $">>\n{principio}"))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Un_flujo_de_objetos_se_lee_aunque_su_diccionario_sea_muy_largo()
    {
        var relleno = $"/Relleno ({new string('x', 40_000)})";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << /Titulo (Nada) >>", relleno))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << /JS (x) >>", relleno))).Should().Be(SeReescribe);
    }

    [Theory]
    [InlineData("/Filter /FlateDecode", "/Filter /LZWDecode")]
    [InlineData("/Filter /FlateDecode", "/Filter [/FlateDecode /FlateDecode]")]
    [InlineData("/Filter /FlateDecode", "/Filter 92 0 R")]
    [InlineData("/Filter /FlateDecode", "/Filter /FlateDecode /Filter /LZWDecode")]
    [InlineData("/Filter /FlateDecode", "/Filter /FlateDecode /DecodeParms 92 0 R")]
    [InlineData("/Filter /FlateDecode", "/Filter /FlateDecode /F (otro)")]
    [InlineData("/N 1", "/N 92 0 R")]
    [InlineData("/N 1", "/N 2")]
    [InlineData("/N 1", "")]
    [InlineData("/First 5", "/First 3")]
    [InlineData("/First 5", "/First 92 0 R")]
    [InlineData("/Length ", "/Length 1")]
    [InlineData("/Length ", "/Otra ")]
    [InlineData("/Length ", "/Length 92 0 R /Otra ")]
    public void Un_flujo_de_objetos_que_otro_lector_podria_leer_de_otra_manera_no_se_conserva(string clave, string cambio) =>
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 << /Titulo (Nada) >>").Replace(clave, cambio)))
            .Should().Be(SeReescribe);

    [Fact]
    public void Un_flujo_de_objetos_lo_es_aunque_no_lo_diga()
    {
        string Sin(string contenido) => FlujoDeObjetos(contenido).Replace("/Type /ObjStm", "");

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Sin("91 0 << /Titulo (Nada) >>"))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Sin("91 0 << /JS (x) >>"))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Un_flujo_de_objetos_en_un_PDF_cifrado_no_se_da_por_leido()
    {
        const string flujo = "90 0 obj\n<< /Type /ObjStm /N 1 /First 5 /Length 11 >>\nstream\n91 0 (Nada)\nendstream\nendobj\n";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: flujo)).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "92 0 obj\n<< /Encrypt 93 0 R >>\nendobj\n")).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "92 0 obj\n<< /Encrypt 93 0 R >>\nendobj\n" + flujo)).Should().Be(SeReescribe);
    }

    /// <summary>El texto escondido no lleva «obj», para que solo lo pueda parar adónde apunta la tabla.</summary>
    [Theory]
    [InlineData("tabla")]
    [InlineData("comprimida")]
    [InlineData("predictor 1")]
    [InlineData("predictor 2")]
    [InlineData("predictor 3")]
    [InlineData("predictor 4")]
    [InlineData("sin tipo")]
    public void Una_tabla_que_apunta_dentro_de_otra_cosa_impide_conservarlo(string forma)
    {
        // Lo suelto va justo detrás del objeto 5 y sus posiciones se cuentan desde ahí.
        var antes = Encoding.Latin1.GetString(PdfFirmadoDePrueba.Crear(sueltos: "% aqui\n")).IndexOf("% aqui", StringComparison.Ordinal);
        const string suelto = "90 0 obj\n<< /Titulo (Nada) >>\nendobj\n";

        string Con(int posicion) => suelto + (forma == "tabla"
            ? $"xref\n90 1\n{posicion:D10} 00000 n \ntrailer\n<< /Size 91 >>\n"
            : TablaComprimida(posicion, forma));

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(antes))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(antes + suelto.IndexOf("Nada", StringComparison.Ordinal)))).Should().Be(SeReescribe);
    }

    private static string TablaComprimida(int posicion, string forma)
    {
        byte[] fila = [(byte)(posicion >> 16), (byte)(posicion >> 8), (byte)posicion];
        var conPredictor = forma.StartsWith("predictor", StringComparison.Ordinal);
        byte[] datos = forma == "sin tipo" ? fila : conPredictor ? ConPredictor(forma[^1] - '0', [1, .. fila]) : [1, .. fila];
        using var comprimido = new MemoryStream();
        using (var zlib = new ZLibStream(comprimido, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(datos);
        var claves = conPredictor ? "/DecodeParms << /Predictor 12 /Columns 4 >>" : "";
        return $"95 0 obj\n<< /Type /XRef /Size 96 /W [{(forma == "sin tipo" ? 0 : 1)} 3 0] /Index [90 1] /Filter /FlateDecode {claves} "
            + $"/Length {comprimido.Length} >>\nstream\n{Encoding.Latin1.GetString(comprimido.ToArray())}\nendstream\nendobj\n";
    }

    /// <summary>
    /// Dos filas filtradas como las de un PNG: la primera, sin filtro, nombra el objeto 1, que está en 9; la segunda guarda su
    /// diferencia con lo de la izquierda (1), lo de arriba (2), la media de los dos (3) o el más parecido de los tres (4).
    /// </summary>
    private static byte[] ConPredictor(int filtro, byte[] fila)
    {
        byte[] anterior = [1, 0, 0, 9];
        var datos = new List<byte> { 0, 1, 0, 0, 9, (byte)filtro };
        for (var i = 0; i < fila.Length; i++)
        {
            int izquierda = i > 0 ? fila[i - 1] : 0, arriba = anterior[i], diagonal = i > 0 ? anterior[i - 1] : 0;
            var estimado = izquierda + arriba - diagonal;
            var previsto = filtro switch
            {
                1 => izquierda,
                2 => arriba,
                3 => (izquierda + arriba) / 2,
                _ => new[] { izquierda, arriba, diagonal }.MinBy(v => Math.Abs(estimado - v)),
            };
            datos.Add((byte)(fila[i] - previsto));
        }

        return [.. datos];
    }

    [Theory]
    [InlineData("/Length ", "/Length 1")]
    [InlineData("/Length ", "/Otra ")]
    [InlineData("/Length ", "/DecodeParms << /Predictor 12 /Columns 4 >> /Length ")]
    [InlineData("[1 3 0]", "[1 2 0]")]
    [InlineData("[1 3 0]", "[0 0 0]")]
    public void Una_tabla_comprimida_que_otro_lector_podria_leer_de_otra_manera_no_se_conserva(string clave, string cambio)
    {
        var tabla = TablaComprimida(9, "comprimida");

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: tabla)).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: tabla.Replace(clave, cambio))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_tabla_con_predictor_y_sin_comprimir_no_se_conserva()
    {
        string Con(string claves, byte[] datos) => $"95 0 obj\n<< /Type /XRef /Size 96 /W [1 3 0] /Index [90 2] {claves} /Length {datos.Length} >>\n"
            + $"stream\n{Encoding.Latin1.GetString(datos)}endstream\nendobj\n";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con("", [1, 0, 0, 9, 1, 0, 0, 9]))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con("/DecodeParms << /Predictor 12 /Columns 4 >>", ConPredictor(2, [1, 0, 0, 9]))))
            .Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_tabla_comprimida_tambien_remite_a_otras()
    {
        var tabla = TablaComprimida(9, "comprimida");

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: tabla.Replace("/Size", "/Prev 9 /Size"))).Should().Be(SeReescribe);
    }

    [Theory]
    [InlineData("0000000009 00000 n\n0000000009 00000 n \n")]
    [InlineData("0000000009 00000 n  \n0000000009 00000 n \n")]
    [InlineData("9 0 n 9 0 n %0000000\n")]
    [InlineData("00000000009 0000 n \n0000000009 00000 n \n")]
    [InlineData("000000009 000000 n \n0000000009 00000 n \n")]
    public void Una_tabla_cuyas_filas_no_miden_lo_que_dice_la_norma_no_se_conserva(string filas)
    {
        string Con(string texto) => $"xref\n1 2\n{texto}trailer\n<< >>\n";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con("0000000009 00000 n \n0000000009 00000 n \n"))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(filas))).Should().Be(SeReescribe);
    }

    [Fact]
    public void La_palabra_trailer_dentro_de_otra_no_impide_conservarlo()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "90 0 obj\n(Seguro del semitrailer y de los trailers)\nendobj\n")).Should().Be(SeConserva);
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "90 0 obj\n(trailer<< /Root 9 0 R >>)\nendobj\n")).Should().Be(SeReescribe);
    }

    [Theory]
    [InlineData("startxref\n9\n%%EOF\n")]
    [InlineData("xref\n0 0\ntrailer\n<< /Prev 9 >>\n")]
    [InlineData("xref\n0 0\ntrailer\n<< /XRefStm 9 >>\n")]
    [InlineData("xref\n0 0\ntrailer\n<< /Prev 90 0 R >>\n")]
    [InlineData("xref\n0 2\n0000000000 65535 f \ntrailer\n<< >>\n")]
    public void Una_tabla_que_remite_a_lo_que_no_es_otra_impide_conservarlo(string sueltos)
    {
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: "startxref\n0\n%%EOF\nxref\n0 0\ntrailer\n<< >>\n")).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: sueltos)).Should().Be(SeReescribe);
    }

    /// <summary>Cuenta pasos y no tiempo: el resultado es el mismo en cualquier máquina.</summary>
    [Theory]
    [InlineData("blancos")]
    [InlineData("comentarios")]
    [InlineData("comentarios a medias")]
    [InlineData("numeros")]
    [InlineData("longitudes")]
    public void El_trabajo_de_leer_un_archivo_crece_como_su_tamano(string forma)
    {
        var (pequeno, tamanoPequeno) = Pasos(1_000);
        var veces = 1_000L * (10 << 20) / tamanoPequeno;
        var (grande, tamanoGrande) = Pasos((int)veces);

        tamanoGrande.Should().BeInRange(9 << 20, 11 << 20, "precondición: el tamaño mayor que se puede subir");
        ((double)grande / tamanoGrande).Should().BeLessThan(1.5 * pequeno / tamanoPequeno);

        (long Pasos, long Tamano) Pasos(int veces)
        {
            var pdf = Encoding.Latin1.GetBytes("%PDF-1.7\n" + Forma(forma, veces, desde: 9));
            var presupuesto = new PresupuestoLecturaPdf(long.MaxValue);
            LectorObjetosPdf.LeerTodos(pdf, _ => { }, 1_000_000, 1 << 20, presupuesto).Should().BeTrue("se lee entero");
            return (presupuesto.Gastado, pdf.Length);
        }
    }

    /// <summary>Lo último que se hace es comprobar la firma: con un paso menos de los que cuesta todo, no se llega al final.</summary>
    [Fact]
    public void Un_archivo_se_conserva_solo_si_todo_lo_que_hay_que_comprobar_cabe_en_el_presupuesto()
    {
        var pdf = PdfFirmadoDePrueba.Crear();
        var suficiente = new PresupuestoLecturaPdf();
        Incorporar(pdf, presupuesto: suficiente).Should().Be(SeConserva, "control");

        Incorporar(pdf, presupuesto: new PresupuestoLecturaPdf(suficiente.Gastado)).Should().Be(SeConserva);
        Incorporar(pdf, presupuesto: new PresupuestoLecturaPdf(suficiente.Gastado - 1)).Should().Be(SeReescribe);

        var soloLeer = new PresupuestoLecturaPdf();
        ContenidoActivoPdf.PuedeLlevar(pdf, soloLeer).Should().BeFalse("precondición");
        (suficiente.Gastado - soloLeer.Gastado).Should().BeGreaterThan(pdf.Length / 2, "situar la firma y comprobarla también gastan");
    }

    /// <summary>Un archivo que se puede subir, lleno de valores pequeños: solo en flujos de objetos, o también en claro.</summary>
    [Theory]
    [InlineData("/A", 0)]
    [InlineData("[]", 150)]
    [InlineData("<</A 1>>", 150)]
    public void El_presupuesto_es_uno_para_todo_el_archivo_y_se_deja_en_cuanto_se_agota(string valor, int enClaro)
    {
        string Valores(int bytes) => $"[{string.Concat(Enumerable.Repeat(valor, bytes / valor.Length))}]";
        var pdf = Encoding.Latin1.GetBytes("%PDF-1.7\n"
            + string.Concat(Enumerable.Repeat(FlujoDeObjetos("91 0 " + Valores(1_000_000)), 30))
            + string.Concat(Enumerable.Repeat($"90 0 obj\n{Valores(64_000)}\nendobj\n", enClaro)));
        pdf.Length.Should().BeLessThan(10 << 20, "precondición");
        var presupuesto = new PresupuestoLecturaPdf();

        ContenidoActivoPdf.PuedeLlevar(pdf, presupuesto).Should().BeTrue("lo que no se ha leído no se da por bueno");
        presupuesto.Gastado.Should().BeInRange(PresupuestoLecturaPdf.Maximo, PresupuestoLecturaPdf.Maximo + (20 << 20));
    }

    private static string Forma(string forma, int veces, int desde)
    {
        const string objeto = "1 0 obj\n<< >>\nendobj\n";
        // Cada fila de la tabla apunta a un sitio distinto de lo que hay antes del primer objeto, y desde todos se llega a él.
        string Con(string trozo, int dentro) =>
            string.Concat(Enumerable.Repeat(trozo, veces)) + objeto + $"xref\n1 {veces}\n"
            + string.Concat(Enumerable.Range(0, veces).Select(i => $"{desde + i * trozo.Length + dentro:D10} 00000 n \n")) + "trailer\n<< >>\n";

        return forma switch
        {
            "blancos" => Con(" ", 0),
            "comentarios" => Con("%a \n", 0),
            "comentarios a medias" => Con("%a \n", 2),
            "numeros" => $"1 0 obj\n[{string.Concat(Enumerable.Repeat("1 ", veces))}]\nendobj\n",
            _ => string.Concat(Enumerable.Repeat("1 0 obj\n11\nendobj\n", veces))
                + string.Concat(Enumerable.Repeat("2 0 obj\n<< /Type /ObjStm /N 1 /First 4 /Length 1 0 R >>\nstream\n3 0 (Nada) \nendstream\nendobj\n", veces)),
        };
    }

    [Fact]
    public void Un_PDF_firmado_grande_y_corriente_se_conserva()
    {
        var datos = new byte[9 << 20];
        new Random(1).NextBytes(datos);
        var imagen = Encoding.Latin1.GetString(datos).Replace("obj", "abj");

        var presupuesto = new PresupuestoLecturaPdf();

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: $"90 0 obj\n<< /Length {imagen.Length} >>\nstream\n{imagen}\nendstream\nendobj\n"),
            presupuesto: presupuesto).Should().Be(SeConserva);
        presupuesto.Gastado.Should().BeLessThan(PresupuestoLecturaPdf.Maximo / 2, "queda margen de sobra");
    }

    [Theory]
    [InlineData("91 0 << >> /JS (x)", 5, 1)]
    [InlineData("91 0 92 0 << >>", 10, 1)]
    [InlineData("91 0 (a) (b) 92", 5, 1)]
    public void Un_flujo_de_objetos_con_algo_que_su_cabecera_no_nombra_no_se_conserva(string contenido, int primero, int cuantos)
    {
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 % nota\n << >> \n"))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos(contenido, primero: primero, cuantos: cuantos))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_firma_con_mas_de_un_firmante_no_se_conserva()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(firmar: datos => PdfFirmadoDePrueba.Firmar(datos, firmantes: 1))).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(firmar: datos => PdfFirmadoDePrueba.Firmar(datos, firmantes: 2))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_firma_con_una_contrafirma_no_se_conserva() =>
        Incorporar(PdfFirmadoDePrueba.Crear(firmar: datos => PdfFirmadoDePrueba.Firmar(datos, conContrafirma: true)))
            .Should().Be(SeReescribe);

    [Fact]
    public void Los_campos_que_comparten_una_lista_de_hijos_no_la_recorren_cada_vez()
    {
        const int campos = 4_000;
        var hijos = $"[{string.Concat(Enumerable.Repeat("4 0 R ", 1_000_000))}]";

        Incorporar(PdfFirmadoDePrueba.Crear(
            campos: string.Join(' ', Enumerable.Range(7, campos).Select(i => $"{i} 0 R")),
            objetos: [hijos, .. Enumerable.Repeat("<< /T (Grupo) /Kids 6 0 R >>", campos)])).Should().Be(SeConserva);
    }

    [Fact]
    public void Lo_que_no_se_comprueba_en_su_plazo_se_reescribe()
    {
        using var destino = new PdfDocument();
        PdfSharpUnidorPdf.IncorporarSubida(destino, PdfFirmadoDePrueba.Crear(), exigirPaginas: true, esLaUnica: true, enPlazo: _ => null)
            .Should().Be(SeReescribe);
        destino.PageCount.Should().Be(1);

        var fin = new ManualResetEventSlim(); // Sin liberar: el hilo puede llegar a él después de que acabe la prueba.
        ConservacionPdfFirmado.EnPlazo(() => { fin.Wait(); return true; }, TimeSpan.FromMilliseconds(10)).Should().BeNull();
        fin.Set();
        ConservacionPdfFirmado.EnPlazo(() => true, Timeout.InfiniteTimeSpan).Should().BeTrue();
        ConservacionPdfFirmado.EnPlazo(() => false, Timeout.InfiniteTimeSpan).Should().BeFalse();
    }

    [Fact]
    public void Una_firma_con_mas_certificados_de_los_que_hacen_falta_no_se_conserva()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(digitosFirma: 100_000, firmar: datos => PdfFirmadoDePrueba.Firmar(datos, otrosCertificados: 49)))
            .Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(digitosFirma: 100_000, firmar: datos => PdfFirmadoDePrueba.Firmar(datos, otrosCertificados: 50)))
            .Should().Be(SeReescribe);
    }

    [Fact]
    public void Un_sello_de_tiempo_con_mas_certificados_de_los_que_hacen_falta_no_se_conserva()
    {
        Incorporar(ConCertificados(49)).Should().Be(SeConserva, "control");
        Incorporar(ConCertificados(50)).Should().Be(SeReescribe);

        static byte[] ConCertificados(int otros) => PdfFirmadoDePrueba.Crear(subFiltro: "/ETSI.RFC3161", digitosFirma: 100_000,
            firmar: datos => PdfFirmadoDePrueba.ConOtrosCertificados(VerificadorFirmaPdfCoberturaYSelloTests.SellarDocumento(datos), otros));
    }

    [Fact]
    public void Un_archivo_con_mas_firmas_de_las_que_se_comprueban_se_reescribe()
    {
        byte[] Con(int campos) => PdfFirmadoDePrueba.Crear(
            campos: string.Join(' ', Enumerable.Range(6, campos).Select(i => $"{i} 0 R")),
            objetos: [.. Enumerable.Range(6, campos).Select(i => $"<< /FT /Sig /T (Otro{i}) /V 5 0 R >>")]);

        Incorporar(Con(49)).Should().Be(SeConserva, "control");
        Incorporar(Con(50)).Should().Be(SeReescribe);
    }

    [Fact]
    public void Las_letras_obj_en_los_datos_de_una_imagen_no_impiden_conservarlo()
    {
        const string datos = "\u0001obj x7obj\u009A obj Entrega de 3 objetos\nobjeto";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: $"90 0 obj\n<< /Length {datos.Length} >>\nstream\n{datos}\nendstream\nendobj\n"))
            .Should().Be(SeConserva);
    }

    [Fact]
    public void La_longitud_de_un_flujo_de_objetos_puede_estar_en_otro_objeto()
    {
        var flujo = FlujoDeObjetos("91 0 << /Titulo (Nada) >>");
        var longitud = flujo.Split("/Length ")[1].Split(' ')[0];

        string Con(string valor) => flujo.Replace($"/Length {longitud}", "/Length 92 0 R") + $"92 0 obj\n{valor}\nendobj\n";

        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(longitud))).Should().Be(SeConserva);
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con("9999"))).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(longitud) + "92 0 obj\n9999\nendobj\n"))
            .Should().Be(SeReescribe, "todos los valores que tenga ese objeto tienen que cuadrar");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: Con(longitud) + FlujoDeObjetos("92 0 9999"))).Should().Be(SeReescribe);
    }

    [Fact]
    public void Un_objeto_de_un_flujo_que_empieza_dentro_de_otro_no_se_conserva()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 92 8 (uno)   (dos)", primero: 10, cuantos: 2)))
            .Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: FlujoDeObjetos("91 0 92 5 (uno (dos))", primero: 10, cuantos: 2)))
            .Should().Be(SeReescribe);
    }

    [Theory]
    [InlineData("90 0 obj\n<< /Titulo (91 0 obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0 %\nobj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0.obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0\u00FFobj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0\u00A0obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91\u000B0 obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0 %\robj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91 0e0 obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91+0 obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (9+ obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (91\u00800 obj << /JS 1 >> endobj) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /S /JavaScript\u00FF /JS\u00FF (x) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /JS\u0080 (x) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /JS\u000B (x) >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /S /JavaScri#7Zt >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo /Nada# >>\nendobj\n")]
    [InlineData("% 91 0 obj << /JS 1 >> endobj\n")]
    [InlineData("90 0 obj\n<< /Length 32 >>\nstream\n91 0 obj << /JS 1 >> endobj     \nendstream\nendobj\n")]
    [InlineData("90 0 obj\n(trailer << /Root << >> >>)\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo (Nada) >>\n")]
    [InlineData("90 0 obj\n<< /Titulo (Nada) >>\notracosa\n")]
    [InlineData("90 0 obj\n<< /Titulo >>\nendobj\n")]
    [InlineData("90 0 obj\n<< /Titulo inventado >>\nendobj\n")]
    [InlineData("algo que no es un objeto\n")]
    public void Lo_que_no_se_lee_con_certeza_impide_conservarlo(string sueltos) =>
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: sueltos)).Should().Be(SeReescribe);

    [Theory]
    [InlineData("<< /S /URI /URI (file://servidor/x) >>")]
    [InlineData("<< /S /URI /URI (//servidor/x) >>")]
    [InlineData("<< /S /URI /URI ( //servidor/x) >>")]
    [InlineData("<< /S /URI /URI <66696C653A2F2F78> >>")]
    [InlineData("<< /S /URI /URI (fil\\145\\072//x) >>")]
    [InlineData("<< /S /URI /URI 91 0 R >>")]
    [InlineData("<< /Type /X /F (servidor) >>")]
    [InlineData("<< /Type /X /F 91 0 R >>")]
    [InlineData("<< /AF [91 0 R] >>")]
    [InlineData("/JavaScript")]
    public void Un_objeto_suelto_se_mira_igual_que_los_demas(string objeto) =>
        Incorporar(PdfFirmadoDePrueba.Crear(sueltos: $"90 0 obj\n{objeto}\nendobj\n")).Should().Be(SeReescribe);

    [Fact]
    public void Una_base_que_cambia_adonde_llevan_los_enlaces_impide_conservarlo() =>
        Incorporar(PdfFirmadoDePrueba.Crear("/URI << /Base (file://servidor/recurso/) >>",
            "/Annots [<< /Subtype /Link /A << /S /URI /URI (parte.exe) >> >>]")).Should().Be(SeReescribe);

    [Fact]
    public void Lo_que_va_delante_de_la_cabecera_o_detras_del_final_impide_conservarlo_aunque_este_firmado()
    {
        Incorporar(PdfFirmadoDePrueba.Crear(cola: "\n")).Should().Be(SeConserva, "control");
        Incorporar(PdfFirmadoDePrueba.Crear(cola: "PK\u0003\u0004\u0014")).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(cola: $"%{new string('x', 2000)}\n")).Should().Be(SeReescribe);
        Incorporar(PdfFirmadoDePrueba.Crear(principio: "% nota\n")).Should().Be(SeReescribe);
    }

    [Fact]
    public void Cada_firma_se_comprueba_aunque_otra_la_comparta_un_segundo_campo()
    {
        const string rota = "<< /Type /Sig /SubFilter /ETSI.CAdES.detached /ByteRange [0 1 3 4] /Contents <00> >>";

        Incorporar(PdfFirmadoDePrueba.Crear(campos: "6 0 R", objetos: "<< /FT /Sig /T (Otro) /V 5 0 R >>")).Should().Be(SeConserva, "control");
        // El tercer campo hereda su tipo del padre: su firma no se puede situar.
        Incorporar(PdfFirmadoDePrueba.Crear(campos: "6 0 R 7 0 R", objetos:
            ["<< /FT /Sig /T (Otro) /V 5 0 R >>", "<< /FT /Sig /T (Padre) /Kids [8 0 R] >>", "<< /T (Hijo) /Parent 7 0 R /V 9 0 R >>", rota]))
            .Should().Be(SeReescribe);
    }

    [Fact]
    public void Una_firma_anterior_cuyo_hueco_no_es_el_suyo_impide_conservarlo()
    {
        // Firma de verdad «%PDF-» y «7\n», y deja fuera un hueco que no es su /Contents.
        var otra = Convert.ToHexString(PdfFirmadoDePrueba.Firmar("%PDF-7\n"u8.ToArray()));

        Incorporar(PdfFirmadoDePrueba.Crear(campos: "6 0 R", objetos:
            ["<< /FT /Sig /T (Otro) /V 7 0 R >>", $"<< /Type /Sig /SubFilter /ETSI.CAdES.detached /ByteRange [0 5 7 2] /Contents <{otra}> >>"]))
            .Should().Be(SeReescribe);
    }

    private static string FlujoDeObjetos(string contenido, string claves = "", int primero = 5, int cuantos = 1)
    {
        using var comprimido = new MemoryStream();
        using (var zlib = new ZLibStream(comprimido, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Encoding.ASCII.GetBytes(contenido));
        return $"90 0 obj\n<< /Type /ObjStm /N {cuantos} /First {primero} /Filter /FlateDecode {claves} /Length {comprimido.Length} >>\nstream\n"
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
