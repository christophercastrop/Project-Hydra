using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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
/// El verificador consulta la revocación con un plazo, y tanto su consulta como el servidor de prueba necesitan hilos del grupo
/// compartido: no corre a la vez que otras pruebas, que pueden tenerlo ocupado.
/// </summary>
[CollectionDefinition(nameof(ConsultaDeRevocacionConPlazo), DisableParallelization = true)]
public class ConsultaDeRevocacionConPlazo;

/// <summary>
/// El verificador completo sobre PDF firmados en la propia prueba, sin salir de la máquina ni base de datos. Salvo donde se
/// dice, los certificados no publican puntos de revocación, así que una firma confiable queda en «revocación no comprobada».
/// </summary>
[Collection(nameof(ConsultaDeRevocacionConPlazo))]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task En_un_PDF_firmado_dos_veces_la_ultima_firma_cubre_todo_y_la_anterior_no_lleva_motivo(
        bool referenciasEnFlujo)
    {
        var pdf = AnadirSegundaFirma(
            CrearPdfFirmado(datos => Firmar(datos, _firmante)), _firmante, referenciasEnFlujo);

        var resultado = await CrearServicio().VerificarAsync(pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Nivel.Should().Be(NivelConfianzaDocumental.FirmaValidaSinRevocacion);
        resultado.Valor.Firmas.Should().HaveCount(2);
        resultado.Valor.Firmas.Should().OnlyContain(f =>
            f.Estado == EstadoFirmaPdf.Valida && f.CadenaConfiable && f.MotivoInvalidez == null);
        resultado.Valor.Firmas.Select(f => f.CubreDocumentoCompleto).Should().Equal(false, true);
    }

    [Fact]
    public async Task Si_la_ultima_firma_no_es_confiable_la_anterior_dice_que_no_cubre_el_documento()
    {
        using var otraRaiz = CrearRaiz("CN=Raiz no admitida de prueba");
        using var ajeno = Emitir(
            otraRaiz, "CN=Firmante ajeno de prueba", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pdf = AnadirSegundaFirma(
            CrearPdfFirmado(datos => Firmar(datos, _firmante)), ajeno, referenciasEnFlujo: false);

        var resultado = await CrearServicio().VerificarAsync(pdf);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Nivel.Should().Be(NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable);
        resultado.Valor.Firmas.Select(f => f.CadenaConfiable).Should().Equal(true, false);
        resultado.Valor.Firmas.Select(f => f.CubreDocumentoCompleto).Should().Equal(false, true);
        resultado.Valor.Firmas[0].MotivoInvalidez.Should().Be("La firma no cubre el documento completo.");
    }

    /// <summary>El emisor del sello ya ha caducado hoy: su cadena se comprueba en la fecha del sello.</summary>
    [Fact]
    public async Task Un_sello_de_emisor_admitido_situa_la_firma_en_la_fecha_del_sello()
    {
        using var caducado = EmitirFirmanteCaducado();
        using var emisorSello = EmitirEmisorDeSellos(_raiz, diasHastaCaducar: -100);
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

    /// <summary>
    /// Verificar una firma solo consulta la revocación de certificados que ya encadenan con una raíz admitida. El certificado
    /// de quien firma lleva las tres direcciones que puede llevar: la de su emisor, la de la lista de revocados y la de OCSP.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, "CN=Raiz admitida de prueba")]
    [InlineData(false, true, "CN=Raiz admitida de prueba")]
    [InlineData(true, false, "CN=Raiz admitida de prueba")]
    [InlineData(true, true, "CN=Raiz admitida de prueba")]
    public async Task Un_certificado_de_emisor_no_admitido_se_verifica_sin_salir_a_la_red(
        bool conSuEmisor, bool enElSello, string emisor = "CN=Raiz no admitida de prueba")
    {
        using var servidor = new ServidorQueCuenta();
        using var otraRaiz = CrearRaiz(emisor);
        using var conDirecciones = enElSello
            ? Emitir(otraRaiz, "CN=Con direcciones", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1),
                [.. servidor.Direcciones(), new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, critical: true)])
            : Emitir(otraRaiz, "CN=Con direcciones", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1),
                servidor.Direcciones());

        var (_, firma) = await VerificarAsync(CrearPdfFirmado(datos =>
        {
            var firmado = enElSello
                ? FirmarConSello(datos, _firmante, conDirecciones, DateTimeOffset.UtcNow)
                : Firmar(datos, conDirecciones);
            return conSuEmisor ? ConCertificado(firmado, otraRaiz) : firmado;
        }));

        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CadenaConfiable.Should().Be(enElSello);
        firma.TieneSelloDeTiempo.Should().BeFalse();
        servidor.Peticiones.Should().Be(0);
    }

    /// <summary>La fecha del sello queda fuera de la validez de la raíz admitida, antes o después.</summary>
    [Theory]
    [InlineData(-6)]
    [InlineData(6)]
    public async Task Un_sello_fechado_fuera_de_la_validez_de_la_raiz_se_verifica_sin_salir_a_la_red(int anios)
    {
        using var servidor = new ServidorQueCuenta();
        using var otraRaiz = CrearRaiz("CN=Raiz admitida de prueba", aniosDeValidez: 20);
        using var emisorSello = Emitir(otraRaiz, "CN=Con direcciones", DateTimeOffset.UtcNow.AddYears(-10), DateTimeOffset.UtcNow.AddYears(10),
            [.. servidor.Direcciones(), new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, critical: true)]);

        var (_, firma) = await VerificarAsync(CrearPdfFirmado(
            datos => FirmarConSello(datos, _firmante, emisorSello, DateTimeOffset.UtcNow.AddYears(anios))));

        firma.CadenaConfiable.Should().BeTrue();
        firma.TieneSelloDeTiempo.Should().BeFalse();
        servidor.Peticiones.Should().Be(0);
    }

    [Fact]
    public async Task La_revocacion_de_un_certificado_de_emisor_admitido_se_consulta()
    {
        using var servidor = new ServidorQueCuenta();
        using var firmante = Emitir(
            _raiz, "CN=Con direcciones", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), servidor.Direcciones());

        var (nivel, firma) = await VerificarAsync(CrearPdfFirmado(datos => Firmar(datos, firmante)));

        servidor.Peticiones.Should().BePositive();
        nivel.Should().Be(NivelConfianzaDocumental.FirmaValidaSinRevocacion, "el servidor de prueba no responde nada útil");
        firma.CadenaConfiable.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_lista_de_revocados_a_mano_decide_si_el_certificado_esta_en_ella(bool revocado)
    {
        using var servidor = new ServidorQueCuenta();
        using var firmante = Emitir(
            _raiz, "CN=Con direcciones", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), servidor.Direcciones());
        var lista = new CertificateRevocationListBuilder();
        if (revocado)
            lista.AddEntry(firmante, DateTimeOffset.UtcNow.AddHours(-2));
        servidor.Revocados = lista.Build(_raiz, 1, DateTimeOffset.UtcNow.AddDays(1), HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1, DateTimeOffset.UtcNow.AddHours(-1));

        var (nivel, firma) = await VerificarAsync(CrearPdfFirmado(datos => Firmar(datos, firmante)));

        firma.CadenaConfiable.Should().Be(!revocado);
        firma.MotivoInvalidez.Should().Be(revocado ? "El certificado del firmante está revocado." : null);
        nivel.Should().Be(revocado ? NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable : NivelConfianzaDocumental.FirmaValida);
    }

    private static byte[] ConCertificado(byte[] firma, X509Certificate2 certificado)
    {
        var cms = new SignedCms();
        cms.Decode(firma);
        cms.AddCertificate(certificado);
        return cms.Encode();
    }

    /// <summary>
    /// Un servidor web en la propia máquina que cuenta las veces que lo llaman. Responde «no encontrado», salvo a la lista de
    /// revocados si la tiene.
    /// </summary>
    private sealed class ServidorQueCuenta : IDisposable
    {
        private readonly TcpListener _escucha = new(IPAddress.Loopback, 0);
        private readonly string _direccion;
        private int _peticiones;

        public ServidorQueCuenta()
        {
            _escucha.Start();
            // En Linux, .NET guarda en disco cada lista de revocados por emisor y dirección, también de una ejecución a otra. Los puertos
            // se repiten y la raíz de prueba conserva el nombre con otra clave: sin una dirección única se usaría la lista guardada por
            // otra prueba en vez de descargar la de esta.
            _direccion = $"http://127.0.0.1:{((IPEndPoint)_escucha.LocalEndpoint).Port}/{Guid.NewGuid():N}";
            _ = AtenderAsync();
        }

        /// <summary>Quien llama lo hace antes de que acabe la verificación, así que su conexión está atendida o en cola.</summary>
        public int Peticiones => Volatile.Read(ref _peticiones) + (_escucha.Pending() ? 1 : 0);

        public byte[]? Revocados { get; set; }

        public X509Extension[] Direcciones() =>
        [
            new X509AuthorityInformationAccessExtension([$"{_direccion}/ocsp"], [$"{_direccion}/emisor"]),
            CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([$"{_direccion}/revocados"]),
        ];

        private async Task AtenderAsync()
        {
            try
            {
                while (true)
                {
                    using var conexion = await _escucha.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _peticiones);
                    var flujo = conexion.GetStream();
                    var peticion = new byte[4096];
                    var leidos = await flujo.ReadAsync(peticion);
                    var cuerpo = Encoding.ASCII.GetString(peticion, 0, leidos).Contains("/revocados", StringComparison.Ordinal) ? Revocados : null;
                    await flujo.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {(cuerpo is null ? "404 Not Found" : "200 OK")}\r\nContent-Length: {cuerpo?.Length ?? 0}\r\nConnection: close\r\n\r\n"));
                    await flujo.WriteAsync(cuerpo ?? []);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // Se ha dejado de escuchar.
            }
        }

        public void Dispose() => _escucha.Dispose();
    }

    private VerificadorFirmaPdfService CrearServicio() => new(
        new AlmacenConfianzaFirmas(new X509Certificate2Collection(_raiz)), new LocalizadorFirmasPdfDePrueba(), NullLogger<VerificadorFirmaPdfService>.Instance);

    private async Task<(NivelConfianzaDocumental Nivel, FirmaPdfVerificada Firma)> VerificarAsync(byte[] pdf)
    {
        var resultado = await CrearServicio().VerificarAsync(pdf);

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

    /// <summary>
    /// Segunda firma en una actualización incremental, que es como se firma un PDF ya firmado: los bytes anteriores
    /// no cambian y detrás van el catálogo con los dos campos, la firma, su campo y las referencias, en tabla o en
    /// flujo (PDF 1.5).
    /// </summary>
    private static byte[] AnadirSegundaFirma(byte[] pdf, X509Certificate2 certificado, bool referenciasEnFlujo)
    {
        var texto = Encoding.Latin1.GetString(pdf);
        var numeroRaiz = Regex.Match(texto, @"/Root (\d+) 0 R").Groups[1].Value;
        var siguiente = int.Parse(Regex.Match(texto, @"/Size (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        var referenciasAnteriores = Regex.Match(texto, @"startxref\s+(\d+)").Groups[1].Value;
        var catalogo = Regex.Match(texto, $@"\n{numeroRaiz} 0 obj\n(.*?)\nendobj", RegexOptions.Singleline).Groups[1].Value;
        var catalogoNuevo = Regex.Replace(catalogo, @"/Fields\[([^\]]*)\]", $"/Fields[$1 {siguiente + 1} 0 R]");
        catalogoNuevo.Should().NotBe(catalogo);

        const int digitosFirma = 8192;
        var rangoVacio = $"/ByteRange[{new string(' ', 44)}]";
        var salida = new StringBuilder(texto).Append('\n');
        var posiciones = new List<int>();
        void Objeto(string numero, string contenido)
        {
            posiciones.Add(salida.Length);
            salida.Append(CultureInfo.InvariantCulture, $"{numero} 0 obj\n{contenido}\nendobj\n");
        }

        Objeto(numeroRaiz, catalogoNuevo);
        Objeto($"{siguiente}", "<</Type/Sig/Filter/Adobe.PPKLite/SubFilter/ETSI.CAdES.detached"
            + $"/Contents<{new string('0', digitosFirma)}>{rangoVacio}>>");
        Objeto($"{siguiente + 1}", $"<</FT/Sig/T(Signature2)/V {siguiente} 0 R>>");

        var posicionReferencias = salida.Length;
        var claves = $"/Root {numeroRaiz} 0 R/Prev {referenciasAnteriores}";
        if (referenciasEnFlujo)
        {
            posiciones.Add(posicionReferencias);
            var entradas = string.Concat(posiciones.Select(p => $"01{p:X8}00"));
            salida.Append(CultureInfo.InvariantCulture,
                $"{siguiente + 2} 0 obj\n<</Type/XRef/Size {siguiente + 3}{claves}/W[1 4 1]"
                + $"/Index[{numeroRaiz} 1 {siguiente} 3]/Length {entradas.Length / 2}>>\nstream\n"
                + $"{Encoding.Latin1.GetString(Convert.FromHexString(entradas))}\nendstream\nendobj\n");
        }
        else
        {
            salida.Append(CultureInfo.InvariantCulture,
                $"xref\n{numeroRaiz} 1\n{posiciones[0]:D10} 00000 n \n{siguiente} 2\n{posiciones[1]:D10} 00000 n \n"
                + $"{posiciones[2]:D10} 00000 n \ntrailer\n<</Size {siguiente + 2}{claves}>>\n");
        }
        salida.Append(CultureInfo.InvariantCulture, $"startxref\n{posicionReferencias}\n%%EOF\n");

        var resultado = Encoding.Latin1.GetBytes(salida.ToString());
        var inicioContents = salida.ToString().IndexOf("/Contents<", posiciones[1], StringComparison.Ordinal) + "/Contents".Length;
        var finContents = inicioContents + digitosFirma + 2;
        var rango = $"/ByteRange[{$"0 {inicioContents} {finContents} {resultado.Length - finContents}".PadRight(44)}]";
        Encoding.ASCII.GetBytes(rango).CopyTo(resultado, finContents);

        byte[] datos = [.. resultado.AsSpan(0, inicioContents), .. resultado.AsSpan(finContents)];
        Encoding.ASCII.GetBytes(Convert.ToHexString(Firmar(datos, certificado))).CopyTo(resultado, inicioContents + 1);
        return resultado;
    }

    /// <summary>Con un certificado de una raíz propia: las dos firmas son íntegras y la segunda cubre el archivo entero.</summary>
    internal static byte[] CrearPdfFirmadoDosVeces(bool referenciasEnFlujo)
    {
        using var certificado = CrearRaiz("CN=Firmante de prueba");
        return AnadirSegundaFirma(CrearPdfFirmado(datos => Firmar(datos, certificado)), certificado, referenciasEnFlujo);
    }

    /// <summary>Sello RFC 3161 sobre los bytes que cubre, como el de un sello de tiempo del documento.</summary>
    internal static byte[] SellarDocumento(byte[] datos)
    {
        using var raiz = CrearRaiz("CN=Raiz de sellos de prueba");
        using var emisor = EmitirEmisorDeSellos(raiz);
        return CrearSello(datos, emisor, DateTimeOffset.UtcNow);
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

    private static X509Certificate2 EmitirEmisorDeSellos(X509Certificate2 raiz, int diasHastaCaducar = 400) => Emitir(
        raiz, "CN=Emisor de sellos de prueba", DateTimeOffset.UtcNow.AddDays(-400), DateTimeOffset.UtcNow.AddDays(diasHastaCaducar),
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

    private static X509Certificate2 CrearRaiz(string subject, int aniosDeValidez = 5)
    {
        using var clave = RSA.Create(2048);
        var peticion = new CertificateRequest(subject, clave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        peticion.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        peticion.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return peticion.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-aniosDeValidez), DateTimeOffset.UtcNow.AddYears(aniosDeValidez));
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
