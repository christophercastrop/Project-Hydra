using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// PDF de una página firmado de verdad, con un certificado propio que se crea aquí, escrito a mano para poder poner en él
/// cualquier objeto antes de firmarlo. La firma siempre es íntegra y cubre el archivo entero.
/// </summary>
internal static class PdfFirmadoDePrueba
{
    private static readonly string HuecoRango = new(' ', 44);

    private static readonly X509Certificate2 Certificado = CrearCertificado();

    /// <param name="catalogo">Claves que se añaden al catálogo.</param>
    /// <param name="pagina">Claves que se añaden a la página.</param>
    /// <param name="sueltos">Texto que se escribe entre los objetos y la tabla de referencias, sin que ella lo nombre.</param>
    /// <param name="campos">Campos del formulario que se añaden al de la firma.</param>
    /// <param name="principio">Texto que va delante de la cabecera.</param>
    /// <param name="cola">Texto que va detrás del último <c>%%EOF</c>, dentro de lo firmado.</param>
    /// <param name="digitosFirma">Cifras que se reservan para la firma.</param>
    /// <param name="objetos">Objetos que se añaden; el primero es el 6.</param>
    public static byte[] Crear(string catalogo = "", string pagina = "", string sueltos = "",
        string subFiltro = "/ETSI.CAdES.detached", Func<byte[], byte[]>? firmar = null, string campos = "",
        string principio = "", string cola = "", int digitosFirma = 8192, params string[] objetos)
    {
        string[] todos =
        [
            $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R {campos}] /SigFlags 3 >> {catalogo} >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] {pagina} >>",
            "<< /FT /Sig /T (Firma) /V 5 0 R >>",
            $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter {subFiltro} /Contents <{new string('0', digitosFirma)}> /ByteRange [{HuecoRango}] >>",
            .. objetos,
        ];

        var texto = new StringBuilder(principio + "%PDF-1.7\n");
        var posiciones = new List<int>();
        for (var i = 0; i < todos.Length; i++)
        {
            posiciones.Add(texto.Length);
            texto.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{todos[i]}\nendobj\n");
        }

        texto.Append(sueltos);
        var referencias = texto.Length;
        texto.Append(CultureInfo.InvariantCulture, $"xref\n0 {todos.Length + 1}\n0000000000 65535 f \n");
        foreach (var posicion in posiciones)
            texto.Append(CultureInfo.InvariantCulture, $"{posicion:D10} 00000 n \n");
        texto.Append(CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {todos.Length + 1} /Root 1 0 R >>\nstartxref\n{referencias}\n%%EOF\n{cola}");

        var completo = texto.ToString();
        var pdf = Encoding.Latin1.GetBytes(completo);
        var inicio = completo.IndexOf("/Contents <0", posiciones[4], StringComparison.Ordinal) + "/Contents ".Length;
        var fin = inicio + digitosFirma + 2;
        var rango = completo.IndexOf(HuecoRango, fin, StringComparison.Ordinal);
        Encoding.ASCII.GetBytes($"0 {inicio} {fin} {pdf.Length - fin}").CopyTo(pdf, rango);

        byte[] datos = [.. pdf.AsSpan(0, inicio), .. pdf.AsSpan(fin)];
        Encoding.ASCII.GetBytes(Convert.ToHexString((firmar ?? Firmar)(datos))).CopyTo(pdf, inicio + 1);
        return pdf;
    }

    public static byte[] Firmar(byte[] datos) => Firmar(datos, firmantes: 1);

    public static byte[] Firmar(byte[] datos, int firmantes = 1, int otrosCertificados = 0, bool conContrafirma = false)
    {
        var cms = new SignedCms(new ContentInfo(datos), detached: true);
        for (var i = 0; i < firmantes; i++)
            cms.ComputeSignature(new CmsSigner(i == 0 ? Certificado : CrearCertificado()) { IncludeOption = X509IncludeOption.EndCertOnly });
        if (conContrafirma)
            cms.SignerInfos[0].ComputeCounterSignature(new CmsSigner(CrearCertificado()) { IncludeOption = X509IncludeOption.None });
        return ConOtrosCertificados(cms.Encode(), otrosCertificados);
    }

    /// <summary>La misma firma, o el mismo sello, con certificados que no son de quien firma.</summary>
    public static byte[] ConOtrosCertificados(byte[] firma, int cuantos)
    {
        var cms = new SignedCms();
        cms.Decode(firma);
        using var clave = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        for (var i = 0; i < cuantos; i++)
        {
            using var otro = new CertificateRequest($"CN=Otro {i}", clave, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            cms.AddCertificate(otro);
        }

        return cms.Encode();
    }

    private static X509Certificate2 CrearCertificado()
    {
        using var clave = RSA.Create(2048);
        return new CertificateRequest("CN=Firmante de prueba", clave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
