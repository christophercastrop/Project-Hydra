using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using CaeManager.Infrastructure.Firmas;
using PdfSharp.Pdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Decide si el único PDF de una subida se guarda con los bytes que llegaron, para no perder su firma digital, en vez de
/// reescribirlo como a los demás. Que el archivo diga estar firmado no basta. Tiene que cumplirse todo:
/// <list type="number">
/// <item>empieza por la cabecera de un PDF y se puede leer entero, hasta su último byte (<see cref="LectorObjetosPdf"/>);</item>
/// <item>cada diccionario de firma del archivo es el valor de un campo del formulario y su firma es íntegra: el resumen de los
/// bytes que cubre coincide y el hueco del rango es exactamente su <c>/Contents</c> (<see cref="CoberturaFirmaPdf"/>);</item>
/// <item>una de ellas cubre el archivo entero: nada se ha añadido después de la última firma;</item>
/// <item>no lleva contenido activo (<see cref="ContenidoActivoPdf"/>). Una firma íntegra no lo suple, porque cualquiera puede
/// firmar con un certificado propio.</item>
/// </list>
/// Ante cualquier duda dice que no, y el archivo se reescribe con aviso a quien lo sube. No dice que el firmante sea de
/// confianza ni que su certificado valga: eso es de <see cref="VerificadorFirmaPdfService"/>, que lo mira sobre lo guardado.
/// Solo corre en el proceso aparte (<see cref="ProcesoHerramientasPdf"/>), con su límite de memoria y de tiempo, y con un plazo propio (<see cref="EnPlazo"/>).
/// </summary>
internal static class ConservacionPdfFirmado
{
    private const string SelloDeTiempoDelDocumento = "/ETSI.RFC3161";
    private const string Contrafirma = "1.2.840.113549.1.9.6";

    /// <summary>Cada firma vuelve a recorrer el archivo que cubre: con más, no se comprueban.</summary>
    private const int MaximoFirmas = 50;
    private const int MaximoCertificadosPorFirma = 50;

    /// <summary>
    /// La última red. El trabajo lo limita <see cref="PresupuestoLecturaPdf"/>, que se agota mucho antes; esto es para lo que no
    /// se haya previsto, y deja el resto del plazo del proceso para reescribir el archivo.
    /// </summary>
    public static readonly TimeSpan Plazo = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Lo que responde <paramref name="comprobar"/>, o <c>null</c> si no acaba en el plazo. Entonces sigue en marcha hasta que
    /// termine el proceso, así que lo que esté usando no se puede volver a tocar.
    /// </summary>
    public static bool? EnPlazo(Func<bool> comprobar, TimeSpan plazo)
    {
        var respuesta = false;
        var hilo = new Thread(() => respuesta = comprobar()) { IsBackground = true };
        hilo.Start();
        return hilo.Join(plazo) ? respuesta : null;
    }

    /// <param name="documento">El documento abierto de <paramref name="pdf"/>, antes de modificarlo.</param>
    /// <param name="listarDiccionarios">Todos los de <paramref name="documento"/>, también los escritos dentro de otro objeto.</param>
    public static bool SePuedeConservar(
        byte[] pdf, PdfDocument documento, Func<IReadOnlyList<PdfDictionary>> listarDiccionarios, Func<PdfDictionary, bool> esDiccionarioDeFirma,
        PresupuestoLecturaPdf presupuesto)
    {
        try
        {
            var diccionarios = listarDiccionarios();
            return pdf.AsSpan().StartsWith(ProtocoloProcesoHerramientasPdf.CabeceraPdf)
                && !ContenidoActivoPdf.PuedeLlevar(pdf, presupuesto)
                && diccionarios.Count(EsCampoDeFirma) <= MaximoFirmas
                && FirmasIntegrasHastaElFinal(pdf, documento, diccionarios.Where(esDiccionarioDeFirma), presupuesto);
        }
        catch (Exception)
        {
            // Un archivo que no se deja comprobar se reescribe, como cualquier otro. También si no cabe en la memoria del
            // proceso: comprobarlo pide más que reescribirlo, y lo que se reservó para ello ya se ha soltado.
            return false;
        }
    }

    private static bool EsCampoDeFirma(PdfDictionary diccionario) =>
        diccionario.Elements.ContainsKey("/FT") && diccionario.Elements.GetName("/FT") == "/Sig";

    private static bool FirmasIntegrasHastaElFinal(
        byte[] pdf, PdfDocument documento, IEnumerable<PdfDictionary> diccionariosDeFirma, PresupuestoLecturaPdf presupuesto)
    {
        // Varios campos pueden compartir un valor: cada firma se comprueba una vez.
        var firmas = VerificadorFirmaPdfService.LocalizarFirmas(pdf, documento, presupuesto)
            .DistinctBy(firma => firma.Valor, ReferenceEqualityComparer.Instance).ToList();
        var situados = firmas.Select(firma => firma.Valor).ToHashSet(ReferenceEqualityComparer.Instance);

        // Un diccionario de firma que no es el valor de un campo no se ha podido situar, y no se da por comprobado.
        return firmas.Count > 0
            && diccionariosDeFirma.All(situados.Contains)
            && firmas.All(firma => firma.Alcance != AlcanceFirmaPdf.Incorrecto && EsIntegra(pdf, firma, presupuesto))
            && firmas.Any(firma => firma.Alcance == AlcanceFirmaPdf.DocumentoCompleto);
    }

    private static bool EsIntegra(byte[] pdf, VerificadorFirmaPdfService.FirmaLocalizada firma, PresupuestoLecturaPdf presupuesto)
    {
        if (firma.ContenidoCms is not { } contenido)
            return false;

        presupuesto.GastarSinInterpretar(pdf.Length + contenido.Length);
        var firmado = VerificadorFirmaPdfService.ExtraerRangoFirmado(pdf, firma.ByteRange);
        if (firma.SubFilter == SelloDeTiempoDelDocumento)
            return Rfc3161TimestampToken.TryDecode(contenido, out var sello, out _)
                && sello.AsSignedCms().Certificates.Count <= MaximoCertificadosPorFirma
                && sello.VerifySignatureForData(firmado, out _);
        if (!VerificadorFirmaPdfService.SubFiltersSoportados.Contains(firma.SubFilter))
            return false;

        // Lanza si la firma no corresponde a los bytes, si no hay firmante o si falta su certificado.
        var cms = new SignedCms(new ContentInfo(firmado), detached: true);
        cms.Decode(contenido);
        // Una firma de PDF lleva un solo firmante (perfil PAdES), y cada uno vuelve a recorrer lo firmado.
        if (cms.SignerInfos.Count != 1 || cms.Certificates.Count > MaximoCertificadosPorFirma)
            return false;
        // Una contrafirma no dice nada del archivo, y una que no se pueda comprobar haría que el verificador lo diera por manipulado.
        var firmante = cms.SignerInfos[0];
        if (firmante.UnsignedAttributes.Cast<CryptographicAttributeObject>().Any(atributo => atributo.Oid.Value == Contrafirma))
            return false;
        firmante.CheckSignature(verifySignatureOnly: true);
        return true;
    }
}
