using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CaeManager.Infrastructure.Integraciones.VerificacionOficial;
using FluentAssertions;
using static CaeManager.Web.Tests.Integraciones.VerificacionOficialApoyo;
using Desenlace = CaeManager.Infrastructure.Integraciones.VerificacionOficial.DesenlaceVerificacionOficial;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// El cliente WSCIDCEA de la TGSS contra respuestas simuladas escritas según el manual 1.1. No sale a la red: lo que el
/// servicio conteste de verdad (y si admite la firma con SHA-256) solo lo dice <see cref="VerificacionOficialEntornoRealTests"/>.
/// </summary>
public sealed class VerificadorCeaTgssTests : IDisposable
{
    private const string Cea = "Z4MTG-WWAQQ-M4B5X-KOE2O-5YOTG-YQTOL";
    private const string Fecha = "29/10/2025";
    private const string Servicio = "http://webservice.afhs.prosa.segsocial.es/";
    private const string Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4 documento ficticio");

    private readonly X509Certificate2 _certificado = CrearCertificado();
    private readonly ManejadorSoapFalso _red = new();
    private readonly RegistroCapturado<VerificadorCeaTgss> _registro = new();

    public void Dispose() => _certificado.Dispose();

    private async Task<ResultadoVerificacionOficial> Verificar(
        string? cea = Cea, string? fecha = Fecha, byte[]? pdf = null, TimeSpan? limite = null, CancellationToken cancellationToken = default)
    {
        using var verificador = new VerificadorCeaTgss(_certificado, _red, limite ?? TimeSpan.FromSeconds(20), _registro);
        return await verificador.VerificarAsync(pdf ?? Pdf, cea, fecha, cancellationToken);
    }

    private static string Retorno(string valor) => Sobre(
        $"""<s:consultarDocumentoDummyResponse xmlns:s="{Servicio}"><consultarDocumentoDummy>{valor}</consultarDocumentoDummy></s:consultarDocumentoDummyResponse>""");

    private static string Excepcion(string campos) =>
        Fault($"""<detail><s:ExcepcionWS xmlns:s="{Servicio}">{campos}</s:ExcepcionWS></detail>""");

    [Theory]
    [InlineData("OK", nameof(Desenlace.Coincide))]
    [InlineData("KO", nameof(Desenlace.NoCoincide))]
    [InlineData("ok", nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData("OKKO", nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData("", nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData("<otro>OK</otro>", nameof(Desenlace.RespuestaNoInterpretable))]
    public async Task Solo_los_dos_retornos_del_manual_dicen_algo_del_fichero(string retorno, string esperado)
    {
        _red.Responder(HttpStatusCode.OK, Retorno(retorno));

        (await Verificar()).Desenlace.ToString().Should().Be(esperado);
    }

    // Cabeceras y forma como las devolvió el entorno de pruebas de la TGSS el 2026-12-19.
    private const string Separador = "MIMEBoundary_2cf18a28e76fcfcec5c0d2ad2f6aa28f069235d8acb5d2ec";
    private const string TipoMtom =
        $"multipart/related; boundary=\"{Separador}\"; type=\"application/xop+xml\"; start=\"<0.3cf18a28@apache.org>\"; start-info=\"text/xml\"";
    private const string CabecerasMtom =
        "Content-Type: application/xop+xml; charset=utf-8; type=\"text/xml\"\r\nContent-Transfer-Encoding: binary\r\nContent-ID: <0.3cf18a28@apache.org>";
    private const string Cierre = $"--{Separador}--\r\n";

    private static string Parte(string contenido, string cabeceras = CabecerasMtom) => $"--{Separador}\r\n{cabeceras}\r\n\r\n{contenido}\r\n";

    [Theory]
    [InlineData("OK", nameof(Desenlace.Coincide))]
    [InlineData("KO", nameof(Desenlace.NoCoincide))]
    public async Task Una_respuesta_MTOM_como_las_de_la_TGSS_se_lee_igual_que_una_suelta(string retorno, string esperado)
    {
        _red.ResponderConTipo(HttpStatusCode.OK, TipoMtom, Parte(Retorno(retorno)) + Cierre);

        (await Verificar()).Desenlace.ToString().Should().Be(esperado);
        _registro.Todo.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Fault_en_MTOM_conserva_su_codigo()
    {
        _red.ResponderConTipo(HttpStatusCode.InternalServerError, TipoMtom, Parte(Excepcion("<codigo>1914</codigo>")) + Cierre);

        (await Verificar()).Should().Be(new ResultadoVerificacionOficial(Desenlace.CodigoInexistente, "1914"));
    }

    [Fact]
    public async Task Un_MTOM_con_otra_forma_no_es_interpretable_aunque_diga_OK()
    {
        var ok = Parte(Retorno("OK"));
        var conDtd = Retorno("&r;").Replace("?><env", "?><!DOCTYPE env:Envelope [<!ENTITY r \"OK\">]><env", StringComparison.Ordinal);
        conDtd.Should().Contain("<!DOCTYPE");
        var separadorLargo = new string('a', 71);

        foreach (var (caso, tipo, cuerpo) in new[]
        {
            ("sin separador", "multipart/related; type=\"application/xop+xml\"", ok + Cierre),
            ("separador vacío", "multipart/related; boundary=\"\"", ok + Cierre),
            ("separador más largo que el de la RFC", $"multipart/related; boundary=\"{separadorLargo}\"",
                (ok + Cierre).Replace(Separador, separadorLargo, StringComparison.Ordinal)),
            ("otro separador", "multipart/related; boundary=\"otro\"", ok + Cierre),
            ("sin partes", TipoMtom, Cierre),
            ("con un adjunto", TipoMtom, ok + Parte("%PDF-1.4", "Content-Type: application/pdf") + Cierre),
            ("cortado dentro de la parte", TipoMtom, ok.TrimEnd()),
            ("cortado antes de la segunda", TipoMtom, ok + $"--{Separador}\r\n"),
            ("parte que no es XML", TipoMtom, Parte(Retorno("OK"), CabecerasMtom.Replace("application/xop+xml", "text/html", StringComparison.Ordinal)) + Cierre),
            ("parte sin tipo", TipoMtom, Parte(Retorno("OK"), "Content-ID: <0.3cf18a28@apache.org>") + Cierre),
            ("parte codificada", TipoMtom, Parte(Retorno("OK"), CabecerasMtom.Replace("binary", "base64", StringComparison.Ordinal)) + Cierre),
            ("cabecera sin dos puntos", TipoMtom, Parte(Retorno("OK"), CabecerasMtom + "\r\nsin dos puntos") + Cierre),
            ("la raíz declarada es otra parte", TipoMtom, Parte(Retorno("OK"), CabecerasMtom.Replace("0.3cf18a28", "1.3cf18a28", StringComparison.Ordinal)) + Cierre),
            ("la raíz declarada no está identificada", TipoMtom, Parte(Retorno("OK"), "Content-Type: application/xop+xml") + Cierre),
            ("DTD", TipoMtom, Parte(conDtd) + Cierre),
        })
        {
            _red.ResponderConTipo(HttpStatusCode.OK, tipo, cuerpo);

            (await Verificar()).Should().Be(new ResultadoVerificacionOficial(Desenlace.RespuestaNoInterpretable), "el caso era: {0}", caso);
        }
    }

    [Theory]
    [InlineData("1905", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1906", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1907", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1908", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1910", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1911", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1912", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1913", nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData("1914", nameof(Desenlace.CodigoInexistente))]
    [InlineData("1915", nameof(Desenlace.ServicioNoDisponible))]
    [InlineData("1916", nameof(Desenlace.CaducadoOAnulado))]
    [InlineData("1917", nameof(Desenlace.CodigoInexistente))]
    [InlineData("1918", nameof(Desenlace.ServicioNoDisponible))]
    [InlineData("1920", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1921", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1922", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1924", nameof(Desenlace.PeticionInvalida))]
    [InlineData("1999", nameof(Desenlace.RespuestaNoInterpretable))]
    public async Task Cada_codigo_de_ExcepcionWS_se_traduce_venga_en_el_campo_que_venga(string codigo, string esperado)
    {
        foreach (var campo in new[] { "codigo", "codIncidencia" })
        {
            _red.Responder(HttpStatusCode.InternalServerError, Excepcion($"<{campo}>{codigo}</{campo}><descripcion>texto</descripcion>"));

            var resultado = await Verificar();

            resultado.Desenlace.ToString().Should().Be(esperado, "el código venía en {0}", campo);
            resultado.CodigoOrganismo.Should().Be(codigo);
        }

        _registro.Todo.Contains($"código del organismo: {codigo}", StringComparison.Ordinal)
            .Should().Be(esperado == nameof(Desenlace.RespuestaNoInterpretable), "solo deja aviso lo que no se sabe interpretar");
    }

    [Fact]
    public async Task Un_Fault_que_no_se_sabe_leer_no_es_interpretable()
    {
        foreach (var fault in new[]
        {
            Excepcion("<codigo>1914</codigo><codIncidencia>1916</codIncidencia>"),
            Excepcion("<codigo>1914</codigo><codigo>1914</codigo>"),
            Excepcion("<descripcion>sin código</descripcion>"),
            Fault("<detail><otra><codigo>1914</codigo></otra></detail>"),
            Fault(string.Empty),
        })
        {
            _red.Responder(HttpStatusCode.InternalServerError, fault);

            (await Verificar()).Should().Be(new ResultadoVerificacionOficial(Desenlace.RespuestaNoInterpretable), "se recibió {0}", fault);
        }
    }

    [Theory]
    [InlineData(401, nameof(Desenlace.ServicioNoDisponible))]
    [InlineData(403, nameof(Desenlace.ServicioNoDisponible))]
    [InlineData(429, nameof(Desenlace.ServicioNoDisponible))]
    [InlineData(503, nameof(Desenlace.ServicioNoDisponible))]
    [InlineData(500, nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData(404, nameof(Desenlace.RespuestaNoInterpretable))]
    [InlineData(202, nameof(Desenlace.RespuestaNoInterpretable))]
    public async Task Un_KO_con_un_codigo_HTTP_que_no_es_200_nunca_es_no_coincide(int http, string esperado)
    {
        _red.Responder((HttpStatusCode)http, Retorno("KO"));

        (await Verificar()).Desenlace.ToString().Should().Be(esperado);
    }

    [Fact]
    public async Task Una_averia_o_un_cuerpo_ajeno_nunca_dicen_nada_del_documento()
    {
        _red.Responder(HttpStatusCode.InternalServerError, "<html><body>Error</body></html>");
        (await Verificar()).Desenlace.Should().Be(Desenlace.ServicioNoDisponible);

        _red.Responder(HttpStatusCode.OK, "<html><body>Mantenimiento</body></html>");
        (await Verificar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);

        _red.Responder(HttpStatusCode.OK, string.Empty);
        (await Verificar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);

        _red.Fallar(new HttpRequestException(HttpRequestError.SecureConnectionError, "detalle que no se registra"));
        (await Verificar()).Desenlace.Should().Be(Desenlace.ServicioNoDisponible);
        _registro.Todo.Should().NotContain("detalle que no se registra");
    }

    [Fact]
    public async Task Una_respuesta_con_DTD_se_rechaza_aunque_su_entidad_diga_OK()
    {
        var conDtd = Retorno("&r;").Replace("?><env", "?><!DOCTYPE env:Envelope [<!ENTITY r \"OK\">]><env", StringComparison.Ordinal);
        conDtd.Should().Contain("<!DOCTYPE");
        _red.Responder(HttpStatusCode.OK, conDtd);

        (await Verificar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);
    }

    [Fact]
    public async Task Una_respuesta_mayor_que_el_tope_se_rechaza_aunque_diga_OK()
    {
        _red.Responder(HttpStatusCode.OK, Retorno("OK") + new string(' ', (int)VerificadorCeaTgss.TamanoMaximoRespuesta));

        (await Verificar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);
        _registro.Todo.Should().Contain("más grande que el tope");
    }

    [Fact]
    public async Task Una_redireccion_no_se_sigue()
    {
        _red.Redirigir("https://otro.example/servicio");

        (await Verificar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);
        _red.Peticiones.Should().ContainSingle();

        using var manejador = TransporteSoapPruebas.CrearManejador(_certificado);
        manejador.AllowAutoRedirect.Should().BeFalse("el manejador real seguiría el 3xx por defecto");
        manejador.UseCookies.Should().BeFalse();
        manejador.SslOptions.LocalCertificateSelectionCallback!(this, "host", [], null, ["CN=otro emisor"]).Should().BeSameAs(_certificado);
    }

    [Fact]
    public async Task Agotar_el_tiempo_es_servicio_no_disponible_y_cancelar_se_propaga()
    {
        _red.Colgar();
        (await Verificar(limite: TimeSpan.FromMilliseconds(50))).Desenlace.Should().Be(Desenlace.ServicioNoDisponible);

        using var cancelacion = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var cancelada = () => Verificar(cancellationToken: cancelacion.Token);
        await cancelada.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(null, Fecha)]
    [InlineData("", Fecha)]
    [InlineData("Z4MTG-WWAQQ-M4B5X-KOE2O-5YOTG", Fecha)]
    [InlineData("Z4MTG-WWAQQ-M4B5X-KOE2O-5YOTG-YQTOL-AAAAA", Fecha)]
    [InlineData("z4mtg-wwaqq-m4b5x-koe2o-5yotg-yqtol", Fecha)]
    [InlineData("Z4MTGWWAQQM4B5XKOE2O5YOTGYQTOL", Fecha)]
    [InlineData(Cea + "\n", Fecha)]
    [InlineData(Cea, null)]
    [InlineData(Cea, "")]
    [InlineData(Cea, "2025-10-29")]
    [InlineData(Cea, "9/10/2025")]
    [InlineData(Cea, "31/02/2025")]
    [InlineData(Cea, " 29/10/2025")]
    public async Task Un_CEA_o_una_fecha_mal_formados_no_llegan_a_enviarse(string? cea, string? fecha)
    {
        (await Verificar(cea, fecha)).Desenlace.Should().Be(Desenlace.PeticionInvalida);
        _red.Peticiones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fichero_vacio_no_llega_a_enviarse()
    {
        (await Verificar(pdf: [])).Desenlace.Should().Be(Desenlace.PeticionInvalida);
        _red.Peticiones.Should().BeEmpty();
    }

    [Fact]
    public async Task La_peticion_va_al_entorno_de_pruebas_con_la_forma_del_WSDL()
    {
        _red.Responder(HttpStatusCode.OK, Retorno("OK"));

        await Verificar();

        var peticion = _red.Peticiones.Should().ContainSingle().Subject;
        peticion.Metodo.Should().Be(HttpMethod.Post);
        peticion.Uri.Should().Be(new Uri("https://ws.seg-social.gob.es/AFHS_Dummy_Pro"));
        peticion.SoapAction.Should().Be("\"\"");
        peticion.TipoContenido.Should().Be("text/xml; charset=utf-8");

        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace servicio = Servicio;
        var operacion = XDocument.Parse(peticion.Cuerpo).Root!.Element(soap + "Body")!.Elements().Should().ContainSingle().Subject;
        operacion.Name.Should().Be(servicio + "consultarDocumentoDummy");
        operacion.Elements().Select(e => (e.Name.ToString(), e.Value)).Should().Equal(
            ("archivo", Convert.ToBase64String(Pdf)), ("codigo", Cea), ("fecha", Fecha));
    }

    [Fact]
    public async Task La_firma_cubre_el_Body_y_deja_de_valer_si_se_altera()
    {
        _red.Responder(HttpStatusCode.OK, Retorno("OK"));
        await Verificar();
        var cuerpo = _red.Peticiones.Single().Cuerpo;

        FirmaValida(cuerpo).Should().BeTrue();

        foreach (var (original, alterado) in new[] { (Cea, "A" + Cea[1..]), (Fecha, "28/10/2025"), (Convert.ToBase64String(Pdf), "AAAA") })
        {
            var modificado = cuerpo.Replace(original, alterado, StringComparison.Ordinal);
            modificado.Should().NotBe(cuerpo);
            FirmaValida(modificado).Should().BeFalse("se cambió {0}", original);
        }
    }

    [Fact]
    public async Task La_firma_lleva_el_certificado_en_el_KeyIdentifier_y_usa_SHA256()
    {
        _red.Responder(HttpStatusCode.OK, Retorno("OK"));
        await Verificar();

        XNamespace wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
        XNamespace ds = "http://www.w3.org/2000/09/xmldsig#";
        var seguridad = XDocument.Parse(_red.Peticiones.Single().Cuerpo).Descendants(wsse + "Security").Single();
        var identificador = seguridad.Descendants(wsse + "KeyIdentifier").Single();
        Convert.FromBase64String(identificador.Value).Should().Equal(_certificado.RawData);
        ((string?)identificador.Attribute("ValueType")).Should().EndWith("#X509v3");
        ((string?)seguridad.Descendants(ds + "SignatureMethod").Single().Attribute("Algorithm")).Should().EndWith("#rsa-sha256");
        ((string?)seguridad.Descendants(ds + "DigestMethod").Single().Attribute("Algorithm")).Should().EndWith("#sha256");

        // Lo que fija el ejemplo del apartado 6 del manual y la verificación de la firma no distingue.
        const string exclusiva = "http://www.w3.org/2001/10/xml-exc-c14n#";
        seguridad.Parent!.Name.LocalName.Should().Be("Header");
        ((string?)identificador.Attribute("EncodingType")).Should().EndWith("#Base64Binary");
        ((string?)seguridad.Descendants(ds + "CanonicalizationMethod").Single().Attribute("Algorithm")).Should().Be(exclusiva);
        ((string?)seguridad.Descendants(ds + "Transform").Single().Attribute("Algorithm")).Should().Be(exclusiva);
    }

    [Fact]
    public async Task Un_certificado_que_no_puede_firmar_se_rechaza_sin_enviar_nada()
    {
        using var soloPublico = X509CertificateLoader.LoadCertificate(_certificado.RawData);
        var sinClave = () => new VerificadorCeaTgss(soloPublico, _registro);
        sinClave.Should().Throw<ArgumentException>();

        using var curva = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var eliptico = new CertificateRequest("CN=Ficticio EC", curva, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var verificador = new VerificadorCeaTgss(eliptico, _red, TimeSpan.FromSeconds(20), _registro);
        var sinRsa = () => verificador.VerificarAsync(Pdf, Cea, Fecha, CancellationToken.None);
        await sinRsa.Should().ThrowAsync<ArgumentException>();
        _red.Peticiones.Should().BeEmpty();
    }

    [Fact]
    public async Task El_log_no_lleva_ni_el_CEA_ni_el_cuerpo_de_la_respuesta()
    {
        _red.Responder(HttpStatusCode.ServiceUnavailable, Retorno("dato del tercero " + Cea));

        await Verificar();

        _registro.Todo.Should().Contain("503").And.NotContain(Cea).And.NotContain("dato del tercero").And.NotContain(Convert.ToBase64String(Pdf));
    }

    [Fact]
    public void El_texto_de_una_respuesta_SOAP_no_lleva_su_XML() =>
        new RespuestaSoap(new XElement("documento", "dato del tercero"), default).ToString().Should().NotContain("dato del tercero");

    /// <summary>Comprueba la firma como lo haría quien la recibe: con su propia búsqueda del <c>wsu:Id</c>, no con la del producto.</summary>
    private bool FirmaValida(string sobre)
    {
        var documento = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        documento.LoadXml(sobre);
        var firma = new FirmaPorWsuId(documento);
        firma.LoadXml((XmlElement)documento.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl).Cast<XmlNode>().Single());

        var referencia = firma.SignedInfo!.References.Cast<Reference>().Should().ContainSingle().Subject;
        firma.GetIdElement(documento, referencia.Uri![1..])!.LocalName.Should().Be("Body");
        return firma.CheckSignature(_certificado, verifySignatureOnly: true);
    }

    private sealed class FirmaPorWsuId(XmlDocument documento) : SignedXml(documento)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) =>
            document!.GetElementsByTagName("*").OfType<XmlElement>().Single(e => e.GetAttribute("Id", Wsu) == idValue);
    }
}
