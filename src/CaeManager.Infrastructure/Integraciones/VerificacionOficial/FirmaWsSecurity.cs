using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>
/// Sobre SOAP con el <c>Body</c> firmado según WS-Security, como el ejemplo del apartado 6 del manual WSCIDCEA 1.1 (TGSS).
///
/// <para>
/// <b>Contradicción del manual.</b> El texto dice que la firma es XAdES-BES, pero su ejemplo es una firma XML corriente con
/// el certificado X.509 en un <c>KeyIdentifier</c>, sin <c>QualifyingProperties</c>, que es lo que define a XAdES. Se sigue
/// el ejemplo.
/// </para>
///
/// <para>
/// <b>Dos diferencias con el ejemplo.</b> Usa RSA-SHA256 y SHA-256 donde el ejemplo lleva SHA-1, que el texto no exige. Y
/// omite los <c>InclusiveNamespaces</c>, que son opcionales en la canonicalización exclusiva y van declarados en la propia
/// firma. El entorno de pruebas contestó a este sobre con normalidad el 2026-12-19, igual que con SHA-1; no consta que ese
/// entorno compruebe la firma, así que no demuestra que la aplicación de datos reales la acepte.
/// </para>
/// </summary>
internal static class FirmaWsSecurity
{
    public static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    public static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";

    // Solo tiene que ser único dentro del mensaje, y cada mensaje lleva un Body y una firma.
    private const string IdCuerpo = "cuerpo-firmado";

    private const string TipoX509 = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-x509-token-profile-1.0#X509v3";
    private const string CodificacionBase64 = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary";

    /// <param name="operacion">El contenido del <c>Body</c>, con su prefijo de espacio de nombres declarado.</param>
    /// <param name="certificado">Certificado RSA con clave privada.</param>
    public static byte[] CrearSobreFirmado(XElement operacion, X509Certificate2 certificado)
    {
        using var clave = certificado.GetRSAPrivateKey()
            ?? throw new ArgumentException("La firma necesita un certificado RSA con clave privada.", nameof(certificado));

        var soap = TransporteSoapPruebas.Soap;
        var sobre = new XElement(soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "soapenv", soap.NamespaceName),
            new XElement(soap + "Header",
                new XElement(Wsse + "Security", new XAttribute(XNamespace.Xmlns + "wsse", Wsse.NamespaceName))),
            new XElement(soap + "Body",
                new XAttribute(XNamespace.Xmlns + "wsu", Wsu.NamespaceName),
                new XAttribute(Wsu + "Id", IdCuerpo),
                operacion));

        var documento = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using (var lector = sobre.CreateReader())
            documento.Load(lector);

        var raiz = documento.DocumentElement!;
        var seguridad = raiz["Header", soap.NamespaceName]!["Security", Wsse.NamespaceName]!;
        var firma = new FirmaDelCuerpo(documento, raiz["Body", soap.NamespaceName]!) { SigningKey = clave };
        firma.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        firma.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;

        var referencia = new Reference("#" + IdCuerpo) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        referencia.AddTransform(new XmlDsigExcC14NTransform());
        firma.AddReference(referencia);

        firma.KeyInfo = new KeyInfo();
        firma.KeyInfo.AddClause(new KeyInfoNode(CrearReferenciaAlCertificado(documento, certificado)));
        firma.ComputeSignature();
        seguridad.AppendChild(documento.ImportNode(firma.GetXml(), deep: true));

        return Encoding.UTF8.GetBytes(documento.OuterXml);
    }

    private static XmlElement CrearReferenciaAlCertificado(XmlDocument documento, X509Certificate2 certificado)
    {
        var referencia = documento.CreateElement("wsse", "SecurityTokenReference", Wsse.NamespaceName);
        var identificador = documento.CreateElement("wsse", "KeyIdentifier", Wsse.NamespaceName);
        identificador.SetAttribute("EncodingType", CodificacionBase64);
        identificador.SetAttribute("ValueType", TipoX509);
        identificador.InnerText = Convert.ToBase64String(certificado.RawData);
        referencia.AppendChild(identificador);
        return referencia;
    }

    /// <summary><see cref="SignedXml"/> solo busca atributos <c>Id</c> sin espacio de nombres; aquí la referencia es a <c>wsu:Id</c>.</summary>
    private sealed class FirmaDelCuerpo(XmlDocument documento, XmlElement cuerpo) : SignedXml(documento)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) => idValue == IdCuerpo ? cuerpo : null;
    }
}