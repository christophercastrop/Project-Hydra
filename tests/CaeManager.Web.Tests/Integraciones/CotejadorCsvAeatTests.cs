using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CaeManager.Infrastructure.Integraciones.VerificacionOficial;
using FluentAssertions;
using static CaeManager.Web.Tests.Integraciones.VerificacionOficialApoyo;
using Desenlace = CaeManager.Infrastructure.Integraciones.VerificacionOficial.DesenlaceVerificacionOficial;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>El cliente CotejoInternetV1 de la AEAT contra respuestas simuladas escritas según la guía 1.00, con sus CSV de ejemplo.</summary>
public class CotejadorCsvAeatTests
{
    private const string Csv = "8SAXDBA76DD26B9J";
    private const string CsvSustituto = "TA5KHH2FQB9SDTZA";
    private const string Esquemas = "https://www3.agenciatributaria.gob.es/static_files/common/internet/dep/aduanas/es/aeat/kata/apli/ws/";
    private static readonly byte[] Original = Encoding.ASCII.GetBytes("%PDF-1.5 original ficticio");

    private readonly ManejadorSoapFalso _red = new();
    private readonly RegistroCapturado<CotejadorCsvAeat> _registro = new();

    private async Task<ResultadoVerificacionOficial> Cotejar(string? csv = Csv, bool conSello = false)
    {
        var tipo = conSello ? TipoCertificadoAeat.Sello : TipoCertificadoAeat.Personal;
        using var cotejador = new CotejadorCsvAeat(tipo, _red, TimeSpan.FromSeconds(20), _registro);
        return await cotejador.CotejarAsync(csv, CancellationToken.None);
    }

    private static string Respuesta(string codigo, string documento = "", string extra = "") => Sobre(
        $"""<cot:cotejoResponse xmlns:cot="{Esquemas}cotejo_response_int_V1.xsd">{documento}<cot:mensajeSalida><cot:codigo>{codigo}</cot:codigo><cot:descripcion>texto</cot:descripcion>{extra}</cot:mensajeSalida></cot:cotejoResponse>""");

    private static string Documento(string huella, string algoritmo, string? binario = null) =>
        $"<cot:documento><cot:huella>{huella}</cot:huella><cot:algoritmo>{algoritmo}</cot:algoritmo><cot:binario>{binario ?? Convert.ToBase64String(Original)}</cot:binario></cot:documento>";

    private static string Sha1() => Convert.ToHexString(SHA1.HashData(Original));

    [Fact]
    public async Task Un_CSV_correcto_devuelve_el_original_si_su_huella_cuadra()
    {
        foreach (var documento in new[]
        {
            Documento(Sha1(), "SHA-1"),
            Documento(Sha1().ToLowerInvariant(), "SHA1"),
            Documento(Convert.ToHexString(MD5.HashData(Original)), "MD5"),
        })
        {
            _red.Responder(HttpStatusCode.OK, Respuesta("1", documento));

            var resultado = await Cotejar();

            resultado.Desenlace.Should().Be(Desenlace.Encontrado);
            resultado.DocumentoOriginal.Should().Equal(Original);
        }
    }

    [Fact]
    public async Task Un_correcto_que_no_cuadra_consigo_mismo_no_es_interpretable_ni_entrega_el_binario()
    {
        foreach (var documento in new[]
        {
            Documento("58628AFEE2CACCF36B2DECC9FDC7687905E4E864", "SHA-1"),
            Documento(Sha1(), "MD5"),
            Documento(Sha1(), "SHA-256"),
            Documento(Sha1(), "SHA-1", "esto no es base64"),
            Documento(Convert.ToHexString(SHA1.HashData([])), "SHA-1", string.Empty),
            Documento(Sha1(), "SHA-1") + Documento(Sha1(), "SHA-1"),
            $"<cot:documento><cot:huella>{Sha1()}</cot:huella><cot:algoritmo>SHA-1</cot:algoritmo></cot:documento>",
            string.Empty,
        })
        {
            _red.Responder(HttpStatusCode.OK, Respuesta("1", documento));

            var resultado = await Cotejar();

            resultado.Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable, "se recibió {0}", documento);
            resultado.DocumentoOriginal.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("2", nameof(Desenlace.PeticionInvalida))]
    [InlineData("3", nameof(Desenlace.CodigoInexistente))]
    [InlineData("4", nameof(Desenlace.CaducadoOAnulado))]
    [InlineData("5", nameof(Desenlace.NoCotejable))]
    [InlineData("6", nameof(Desenlace.ServicioNoDisponible))]
    [InlineData("7", nameof(Desenlace.ServicioNoDisponible))]
    [InlineData("8", nameof(Desenlace.PeticionInvalida))]
    [InlineData("100", nameof(Desenlace.ServicioNoDisponible))]
    [InlineData("9", nameof(Desenlace.RespuestaNoInterpretable))]
    public async Task Cada_codigo_de_resultado_se_traduce_y_el_desconocido_no_se_adivina(string codigo, string esperado)
    {
        _red.Responder(HttpStatusCode.OK, Respuesta(codigo));

        var resultado = await Cotejar();

        resultado.Desenlace.ToString().Should().Be(esperado);
        resultado.CodigoOrganismo.Should().Be(codigo);
        resultado.DocumentoOriginal.Should().BeNull();
    }

    [Fact]
    public async Task Un_anulado_da_el_CSV_que_lo_sustituye_solo_si_tiene_forma_de_CSV()
    {
        _red.Responder(HttpStatusCode.OK, Respuesta("4", extra: $"<cot:csvSustituto>{CsvSustituto}</cot:csvSustituto>"));
        var resultado = await Cotejar("6MZY426SB6CYKXD6");
        resultado.Desenlace.Should().Be(Desenlace.CaducadoOAnulado);
        resultado.CsvSustituto.Should().Be(CsvSustituto);
        resultado.ToString().Should().NotContain(CsvSustituto, "el texto de un resultado puede acabar en un log");

        _red.Responder(HttpStatusCode.OK, Respuesta("4", extra: "<cot:csvSustituto/>"));
        (await Cotejar()).Should().Be(new ResultadoVerificacionOficial(Desenlace.CaducadoOAnulado, "4"));

        _red.Responder(HttpStatusCode.OK, Respuesta("4", extra: "<cot:csvSustituto>no es un CSV</cot:csvSustituto>"));
        (await Cotejar()).Should().Be(new ResultadoVerificacionOficial(Desenlace.RespuestaNoInterpretable, "4"));
    }

    [Fact]
    public async Task Un_Fault_una_redireccion_o_una_caida_nunca_son_un_CSV_inexistente()
    {
        _red.Responder(HttpStatusCode.InternalServerError, Fault("<detail>Superado el número de accesos fallidos</detail>"));
        (await Cotejar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);
        _registro.Todo.Should().Contain("No se sabe interpretar", "superar el límite diario de la AEAT no puede quedar sin rastro");

        _red.Redirigir("https://otro.example/servicio");
        (await Cotejar()).Desenlace.Should().Be(Desenlace.RespuestaNoInterpretable);

        _red.Responder(HttpStatusCode.ServiceUnavailable, Respuesta("3"));
        (await Cotejar()).Desenlace.Should().Be(Desenlace.ServicioNoDisponible);

        _red.Peticiones.Should().HaveCount(3);
        _registro.Todo.Should().Contain("CotejoInternetV1").And.NotContain(Csv).And.NotContain("accesos fallidos");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("8SAXDBA76DD26B9")]
    [InlineData("8SAXDBA76DD26B9JA")]
    [InlineData("8saxdba76dd26b9j")]
    [InlineData("8SAXDBA76DD26B9Ñ")]
    [InlineData(Csv + "\n")]
    public async Task Un_CSV_mal_formado_no_llega_a_enviarse(string? csv)
    {
        (await Cotejar(csv)).Desenlace.Should().Be(Desenlace.PeticionInvalida);
        _red.Peticiones.Should().BeEmpty("cada acceso fallido cuenta para el límite diario de la AEAT");
    }

    /// <summary>El constructor público es el que monta la conexión real: sin redirecciones y con el certificado.</summary>
    [Fact]
    public void Un_certificado_sin_clave_privada_se_rechaza_al_construir_el_cliente()
    {
        using var completo = CrearCertificado();
        using var soloPublico = X509CertificateLoader.LoadCertificate(completo.RawData);

        var sinClave = () => new CotejadorCsvAeat(soloPublico, TipoCertificadoAeat.Personal, _registro);

        sinClave.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task La_peticion_va_al_host_de_pruebas_de_cada_tipo_de_certificado()
    {
        _red.Responder(HttpStatusCode.OK, Respuesta("3"));

        await Cotejar();
        await Cotejar(conSello: true);

        _red.Peticiones.Select(p => p.Uri).Should().Equal(
            new Uri("https://prewww1.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP"),
            new Uri("https://prewww10.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP"));

        _red.Peticiones.Should().OnlyContain(p => p.SoapAction == "\"\"", "su WSDL declara soapAction vacío");

        XNamespace peticion = Esquemas + "cotejo_request_int_V1.xsd";
        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        var contenido = XDocument.Parse(_red.Peticiones[0].Cuerpo).Root!.Element(soap + "Body")!.Elements().Should().ContainSingle().Subject;
        contenido.Name.Should().Be(peticion + "peticionDocumento");
        var csv = contenido.Elements().Should().ContainSingle().Subject;
        csv.Name.Should().Be(peticion + "CSV");
        csv.Value.Should().Be(Csv);
    }

    /// <summary>
    /// Toda dirección escrita en la carpeta tiene que estar en esta lista: los tres entornos de prueba y los espacios de
    /// nombres XML, que son identificadores a los que nadie llama (el de la AEAT usa un host de producción). Una dirección
    /// nueva, sea o no de producción, la pone en rojo. No observa una dirección montada a trozos ni una que llegue de fuera.
    /// </summary>
    [Fact]
    public void El_codigo_solo_contiene_las_direcciones_de_prueba_y_los_espacios_de_nombres()
    {
        string[] admitidas =
        [
            "https://ws.seg-social.gob.es/AFHS_Dummy_Pro",
            "https://prewww1.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP",
            "https://prewww10.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP",
            Esquemas,
            "http://webservice.afhs.prosa.segsocial.es/",
            "http://schemas.xmlsoap.org/soap/envelope/",
            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd",
            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd",
            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-x509-token-profile-1.0#X509v3",
            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary",
        ];

        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent;
        raiz.Should().NotBeNull("el test necesita la raíz del repositorio (CaeManager.slnx)");

        var carpeta = Path.Combine(raiz!.FullName, "src", "CaeManager.Infrastructure", "Integraciones", "VerificacionOficial");
        var direcciones = Directory.EnumerateFiles(carpeta, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"https?://[^\s""<>]+", RegexOptions.IgnoreCase).Select(m => m.Value))
            .Distinct();

        direcciones.Should().BeEquivalentTo(admitidas);
    }
}
