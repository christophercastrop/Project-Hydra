using CaeManager.Application.Common;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.Firmas;

/// <summary>
/// Verificación de firmas PAdES/PKCS#7 con la BCL de .NET — SignedCms para
/// el CMS detached, Rfc3161TimestampToken para el sello de tiempo y
/// X509Chain con almacén propio (<see cref="AlmacenConfianzaFirmas"/>) para
/// la confianza. Cero librerías de terceros (Project-Hydra-Negocio/tecnico/PLAN-FIRMA-DIGITAL-PDF.md § 3).
///
/// PDFsharp se usa solo para localizar el diccionario de firma y leer el
/// /ByteRange (enteros, sin ambigüedad — spike de LecturaFirmaPdfSpikeTests);
/// el CMS se extrae de los bytes crudos del /Contents de ese diccionario
/// (<see cref="LocalizadorContentsFirmaPdf"/>), para no depender de cómo
/// decodifique PdfString un literal hexadecimal binario.
///
/// Revocación (el riesgo nº1 del plan, § 4): OCSP/CRL en línea con timeout
/// duro; si no se puede comprobar, se degrada a "no disponible" — nunca una
/// excepción, que consumiría un intento de la cola por un problema de red
/// ajeno al documento. La lectura de las respuestas LTV embebidas en el PDF
/// (diccionario DSS) queda para la épica 2: la BCL no permite inyectar una
/// respuesta OCSP externa en X509Chain, así que soportarlo exige un parser
/// propio que hoy no compensa (los sellos de FNMT publican OCSP estable).
/// </summary>
public class VerificadorFirmaPdfService(
    AlmacenConfianzaFirmas almacenConfianza,
    ILogger<VerificadorFirmaPdfService> logger) : IVerificadorFirmaPdfService
{
    private static readonly TimeSpan TimeoutRevocacion = TimeSpan.FromSeconds(5);

    /// <summary>Cada sello puede costar una consulta de revocación en línea; una firma real lleva uno.</summary>
    private const int MaximoSellosPorFirma = 4;

    private const string OidSelloDeTiempo = "1.2.840.113549.1.9.16.2.14";
    private const string OidUsoSelladoDeTiempo = "1.3.6.1.5.5.7.3.8";
    private const string OidFechaFirmaDeclarada = "1.2.840.113549.1.9.5";
    private const string OidNumeroSerieSubject = "2.5.4.5";
    private const string OidIdentificadorOrganizacion = "2.5.4.97";
    private const string OidUnidadOrganizativa = "2.5.4.11";

    internal static readonly IReadOnlySet<string> SubFiltersSoportados = new HashSet<string>(StringComparer.Ordinal)
    {
        "/adbe.pkcs7.detached",
        "/ETSI.CAdES.detached",
    };

    /// <summary>DNI/NIE de persona física en el serialNumber del subject (con o sin prefijo eIDAS "IDCES-").</summary>
    private static readonly Regex PatronNifPersonaFisica = new(
        @"^(IDCES-)?([XYZ]?\d{7,8}[A-Z])$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>CIF de entidad (los organismos públicos empiezan por Q, S o P).</summary>
    private static readonly Regex PatronCifEntidad = new(
        @"^(VATES-)?([A-HJNP-SUVW]\d{7}[0-9A-J])$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// REC-186: contenidoPdf viene de ValidacionDocumentoOficialService
    /// sobre Documento.ArchivoUrl — un PDF que un tenant subió o renovó
    /// (CrearDocumentoCommand, RenovarDocumentoCommand), nunca contenido
    /// generado internamente por TALVEG. LocalizarFirmas abre con
    /// PdfReader.Open en modo Import antes de que este método pueda
    /// rechazar nada por otra vía. Mismo umbral reutilizado que los demás
    /// sitios de este incremento (ver PdfSharpClasificadorDocumentoService).
    /// </summary>
    private const int MaximoPaginasDocumento = 2000;

    public Task<Result<ResultadoVerificacionFirmasPdf>> VerificarAsync(
        byte[] contenidoPdf, CancellationToken cancellationToken = default)
    {
        // ANTES de LocalizarFirmas (que abre con PdfReader.Open) — ver el
        // doc-comment de MaximoPaginasDocumento. Se comprueba fuera del
        // try/catch de más abajo a propósito: así el Result.Fallo que
        // produce lleva un código distinto ("DemasiadasPaginas") del que
        // produce ese catch genérico ("ArchivoInvalido"), y esa diferencia
        // de código es la prueba de que el rechazo ocurrió aquí y no tras
        // un PdfReaderException capturado.
        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenidoPdf) is { } paginasDeclaradas &&
            paginasDeclaradas > MaximoPaginasDocumento)
        {
            logger.LogWarning(
                "PDF rechazado antes de abrir para verificar firmas: declara {PaginasDeclaradas} páginas, por encima del máximo de {MaximoPaginas} ({Bytes} bytes).",
                paginasDeclaradas, MaximoPaginasDocumento, contenidoPdf.Length);

            return Task.FromResult(Result.Fallo<ResultadoVerificacionFirmasPdf>(Error.Crear(
                "VerificadorFirmaPdf.DemasiadasPaginas",
                $"Este archivo declara más de {MaximoPaginasDocumento} páginas y no se puede procesar.")));
        }

        List<FirmaLocalizada> localizadas;
        try
        {
            localizadas = LocalizarFirmas(contenidoPdf);
        }
        catch (Exception ex)
        {
            logger.LogError("No se pudo leer el PDF para verificar firmas ({Bytes} bytes). {Diagnostico}", contenidoPdf.Length, DiagnosticoExcepcion.Describir(ex));
            return Task.FromResult(Result.Fallo<ResultadoVerificacionFirmasPdf>(Error.Crear(
                "VerificadorFirmaPdf.ArchivoInvalido", "No pudimos leer este archivo como PDF.")));
        }

        if (localizadas.Count == 0)
        {
            return Task.FromResult(Result.Exito(
                new ResultadoVerificacionFirmasPdf(
                    NivelConfianzaDocumental.SoloLectura, [], AparentaReimpresion(contenidoPdf))));
        }

        var verificadas = localizadas
            .Select((firma, indice) => VerificarFirma(contenidoPdf, firma, indice, cancellationToken))
            .ToList();
        var hayFirmaConfiableDelDocumentoCompleto = verificadas.Any(
            f => f.Estado == EstadoFirmaPdf.Valida && f.CubreDocumentoCompleto && f.CadenaConfiable);
        var firmas = verificadas
            .Select((firma, indice) => ConMotivoDeCobertura(
                firma, localizadas[indice].Alcance, hayFirmaConfiableDelDocumentoCompleto))
            .ToList();

        return Task.FromResult(Result.Exito(
            new ResultadoVerificacionFirmasPdf(CalcularNivel(contenidoPdf, localizadas, firmas), firmas)));
    }

    /// <summary>
    /// Una firma íntegra que no cubre el documento completo lo dice en su motivo. No se añade a la firma anterior
    /// de una serie legítima: la que se añadió después, de emisor confiable, ya cubre el archivo entero con la anterior dentro.
    /// </summary>
    private static FirmaPdfVerificada ConMotivoDeCobertura(
        FirmaPdfVerificada firma, AlcanceFirmaPdf alcance, bool hayFirmaConfiableDelDocumentoCompleto)
    {
        if (firma.Estado != EstadoFirmaPdf.Valida || firma.CubreDocumentoCompleto) return firma;
        if (alcance == AlcanceFirmaPdf.HastaUnaRevisionAnterior && hayFirmaConfiableDelDocumentoCompleto) return firma;

        return firma with
        {
            MotivoInvalidez = firma.MotivoInvalidez is null
                ? FirmaPdfVerificada.MotivoNoCubreDocumentoCompleto
                : $"{FirmaPdfVerificada.MotivoNoCubreDocumentoCompleto} {firma.MotivoInvalidez}",
        };
    }

    /// <summary>
    /// Agregación de Project-Hydra-Negocio/tecnico/PLAN-FIRMA-DIGITAL-PDF.md § 1: cualquier firma inválida
    /// es manipulación; la confianza se evalúa sobre la firma válida que
    /// llega más cerca del final del archivo, y solo si cubre el documento
    /// completo (<see cref="CoberturaFirmaPdf"/>) — lo que queda fuera del
    /// rango no está firmado por nadie, así que impide superar
    /// "íntegra pero no confiable".
    /// </summary>
    private static NivelConfianzaDocumental CalcularNivel(
        byte[] pdf, List<FirmaLocalizada> localizadas, List<FirmaPdfVerificada> firmas)
    {
        if (firmas.Any(f => f.Estado == EstadoFirmaPdf.Invalida))
            return NivelConfianzaDocumental.Manipulado;

        if (firmas.All(f => f.Estado == EstadoFirmaPdf.NoSoportada))
            return NivelConfianzaDocumental.SoloLectura;

        var indiceUltima = Enumerable.Range(0, localizadas.Count)
            .Where(i => firmas[i].Estado == EstadoFirmaPdf.Valida)
            .OrderByDescending(i => localizadas[i].ByteRange[2] + localizadas[i].ByteRange[3])
            .First();
        var ultima = firmas[indiceUltima];

        if (!ultima.CubreDocumentoCompleto || !ultima.CadenaConfiable)
            return NivelConfianzaDocumental.FirmaIntegraEmisorNoConfiable;

        return ultima.Revocacion == ComprobacionRevocacion.NoDisponible
            ? NivelConfianzaDocumental.FirmaValidaSinRevocacion
            : NivelConfianzaDocumental.FirmaValida;
    }

    private FirmaPdfVerificada VerificarFirma(
        byte[] pdf, FirmaLocalizada firma, int indice, CancellationToken cancellationToken)
    {
        if (!SubFiltersSoportados.Contains(firma.SubFilter))
        {
            return new FirmaPdfVerificada(
                indice, EstadoFirmaPdf.NoSoportada, CadenaConfiable: false, ComprobacionRevocacion.NoDisponible,
                EmisorCertificado: string.Empty, NumeroSerieCertificado: string.Empty, EsSelloDeOrgano: false,
                FirmanteNombre: null, FirmanteNif: null, FechaFirmaUtc: null, TieneSelloDeTiempo: false,
                CubreDocumentoCompleto: false,
                MotivoInvalidez: $"Formato de firma no soportado ({firma.SubFilter.TrimStart('/')}).");
        }

        if (firma.ContenidoCms is not { } contenidoCms)
        {
            return new FirmaPdfVerificada(
                indice, EstadoFirmaPdf.NoSoportada, CadenaConfiable: false, ComprobacionRevocacion.NoDisponible,
                EmisorCertificado: string.Empty, NumeroSerieCertificado: string.Empty, EsSelloDeOrgano: false,
                FirmanteNombre: null, FirmanteNif: null, FechaFirmaUtc: null, TieneSelloDeTiempo: false,
                CubreDocumentoCompleto: false,
                MotivoInvalidez: FirmaPdfVerificada.MotivoNoCubreDocumentoCompleto);
        }

        var cubreDocumentoCompleto = firma.Alcance == AlcanceFirmaPdf.DocumentoCompleto;
        SignedCms cms;
        try
        {
            cms = new SignedCms(new ContentInfo(ExtraerRangoFirmado(pdf, firma.ByteRange)), detached: true);
            cms.Decode(contenidoCms);
            cms.CheckSignature(verifySignatureOnly: true);
        }
        catch (CryptographicException ex)
        {
            logger.LogInformation(
                "Firma {Indice} inválida en verificación criptográfica. {Diagnostico}",
                indice, DiagnosticoExcepcion.Describir(ex));
            return new FirmaPdfVerificada(
                indice, EstadoFirmaPdf.Invalida, CadenaConfiable: false, ComprobacionRevocacion.NoDisponible,
                EmisorCertificado: string.Empty, NumeroSerieCertificado: string.Empty, EsSelloDeOrgano: false,
                FirmanteNombre: null, FirmanteNif: null, FechaFirmaUtc: null, TieneSelloDeTiempo: false,
                CubreDocumentoCompleto: cubreDocumentoCompleto,
                MotivoInvalidez: "El contenido firmado fue alterado después de la firma, o la firma es incorrecta.");
        }

        var firmante = cms.SignerInfos[0];
        var certificado = firmante.Certificate;
        if (certificado is null)
        {
            return new FirmaPdfVerificada(
                indice, EstadoFirmaPdf.Invalida, CadenaConfiable: false, ComprobacionRevocacion.NoDisponible,
                EmisorCertificado: string.Empty, NumeroSerieCertificado: string.Empty, EsSelloDeOrgano: false,
                FirmanteNombre: null, FirmanteNif: null, FechaFirmaUtc: null, TieneSelloDeTiempo: false,
                CubreDocumentoCompleto: cubreDocumentoCompleto,
                MotivoInvalidez: "La firma no incluye el certificado del firmante.");
        }

        var (fechaFirmaUtc, tieneSelloDeTiempo) = ExtraerFechaFirma(firmante, cms.Certificates, cancellationToken);
        var (cadenaConfiable, revocacion, motivoCadena) =
            EvaluarCadena(certificado, cms.Certificates, tieneSelloDeTiempo ? fechaFirmaUtc : null, cancellationToken);
        var (esSello, nombre, nif) = InterpretarFirmante(certificado);

        return new FirmaPdfVerificada(
            indice,
            EstadoFirmaPdf.Valida,
            cadenaConfiable,
            revocacion,
            certificado.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
            certificado.SerialNumber,
            esSello,
            nombre,
            nif,
            fechaFirmaUtc,
            tieneSelloDeTiempo,
            cubreDocumentoCompleto,
            motivoCadena);
    }

    /// <summary>
    /// Cadena en dos pasadas: primero sin salir a la red; si llega a una raíz
    /// del almacén, se repite con revocación en línea. Que el único problema
    /// sea no poder consultarla (OCSP/CRL caídos o sin publicar) no quita la
    /// confianza: queda "confiable pero sin poder comprobar revocación" — la
    /// degradación del plan § 4. La validez del certificado se evalúa en el momento de la
    /// firma solo cuando <paramref name="fechaFirmaVerificadaUtc"/> viene de
    /// un sello de tiempo RFC 3161 verificado y de emisor admitido (un certificado
    /// hoy caducado pudo firmar válidamente en su día — PAdES); el llamador debe pasar
    /// <c>null</c> cuando la fecha es solo el signingTime declarado por el
    /// propio firmante, para no dejarle retrofechar la firma a un momento en
    /// el que su certificado todavía parecía válido. Con <paramref name="usoExigido"/>
    /// la cadena tiene que servir además para ese uso (el emisor de un sello de tiempo).
    /// </summary>
    private (bool CadenaConfiable, ComprobacionRevocacion Revocacion, string? Motivo) EvaluarCadena(
        X509Certificate2 certificado,
        X509Certificate2Collection certificadosEmbebidos,
        DateTime? fechaFirmaVerificadaUtc,
        CancellationToken cancellationToken,
        string? usoExigido = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Un certificado que no publica dónde comprobar su revocación (sin
        // CRL Distribution Points ni OCSP en Authority Info Access) no puede
        // dar "comprobada" jamás — X509Chain lo dejaría pasar en silencio
        // (p. ej. una raíz autofirmada con ExcludeRoot) y parecería más
        // garantía de la que hay.
        var publicaRevocacion = PublicaPuntosDeRevocacion(certificado);

        // Primero sin red: las direcciones de revocación las escribe quien emite el certificado, y solo se consultan cuando la
        // cadena entera ya se ha comprobado y llega a una raíz del almacén.
        using var cadenaSinRed = CrearCadena(certificadosEmbebidos, fechaFirmaVerificadaUtc, X509RevocationMode.NoCheck, usoExigido);
        if (!cadenaSinRed.Build(certificado))
            return NoConfiable(cadenaSinRed);
        if (!publicaRevocacion)
            return (true, ComprobacionRevocacion.NoDisponible, null);

        using var cadenaEnLinea = CrearCadena(certificadosEmbebidos, fechaFirmaVerificadaUtc, X509RevocationMode.Online, usoExigido);
        if (cadenaEnLinea.Build(certificado))
            return (true, ComprobacionRevocacion.ComprobadaEnLinea, null);

        var soloFallaRevocacion = cadenaEnLinea.ChainStatus.All(s =>
            s.Status is X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation);
        return soloFallaRevocacion ? (true, ComprobacionRevocacion.NoDisponible, null) : NoConfiable(cadenaEnLinea);

        (bool, ComprobacionRevocacion, string?) NoConfiable(X509Chain cadena)
        {
            var estados = cadena.ChainStatus.Select(s => s.Status).ToList();
            logger.LogInformation(
                "Cadena no confiable para el certificado {Serie}: {Estados}",
                certificado.SerialNumber, string.Join(", ", estados));
            return (false, ComprobacionRevocacion.NoDisponible, estados.Contains(X509ChainStatusFlags.Revoked)
                ? "El certificado del firmante está revocado."
                : "La cadena del certificado no llega a ninguna CA del almacén de confianza.");
        }
    }

    private X509Chain CrearCadena(
        X509Certificate2Collection certificadosEmbebidos, DateTime? fechaFirmaVerificadaUtc, X509RevocationMode modo,
        string? usoExigido)
    {
        var cadena = new X509Chain();
        cadena.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        cadena.ChainPolicy.CustomTrustStore.AddRange(almacenConfianza.RaicesConfiables);
        cadena.ChainPolicy.ExtraStore.AddRange(certificadosEmbebidos);
        cadena.ChainPolicy.RevocationMode = modo;
        cadena.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        cadena.ChainPolicy.UrlRetrievalTimeout = TimeoutRevocacion;
        // La firma trae sus certificados intermedios; el que falte no se busca fuera, y la cadena queda como no confiable.
        cadena.ChainPolicy.DisableCertificateDownloads = true;
        if (usoExigido is not null)
            cadena.ChainPolicy.ApplicationPolicy.Add(new Oid(usoExigido));
        // Sin sello de tiempo verificado, se evalúa a fecha actual (default
        // de X509Chain) — nunca a la fecha que el propio firmante declaró.
        // Es un instante, no una hora para mostrar: se pasa marcado como UTC y
        // X509Chain lo convierte según su Kind, sin depender de la zona del servidor.
        if (fechaFirmaVerificadaUtc is { } fecha)
            cadena.ChainPolicy.VerificationTime = DateTime.SpecifyKind(fecha, DateTimeKind.Utc);
        return cadena;
    }

    /// <summary>
    /// La fecha certificada sale del sello de tiempo RFC 3161 (atributo no
    /// firmado) verificado contra la propia firma y emitido por una autoridad
    /// que encadena, para el uso de sellado de tiempo, con las raíces de
    /// <see cref="AlmacenConfianzaFirmas"/>. Su cadena se evalúa en la fecha
    /// del sello. A falta de un sello así, la fecha declarada por el firmante
    /// (signingTime) — que vale lo que valga la honestidad de quien firmó,
    /// por eso el flag va aparte.
    /// </summary>
    private (DateTime? FechaFirmaUtc, bool TieneSelloDeTiempo) ExtraerFechaFirma(
        SignerInfo firmante, X509Certificate2Collection certificadosFirma, CancellationToken cancellationToken)
    {
        var sellos = firmante.UnsignedAttributes.Cast<CryptographicAttributeObject>()
            .Where(atributo => atributo.Oid.Value == OidSelloDeTiempo)
            .SelectMany(atributo => atributo.Values.Cast<AsnEncodedData>())
            .Take(MaximoSellosPorFirma);
        foreach (var sello in sellos)
        {
            if (!Rfc3161TimestampToken.TryDecode(sello.RawData, out var token, out _)) continue;
            if (!token.VerifySignatureForSignerInfo(firmante, out var emisorSello) || emisorSello is null) continue;

            var fechaSelloUtc = token.TokenInfo.Timestamp.UtcDateTime;
            var certificados = new X509Certificate2Collection(token.AsSignedCms().Certificates);
            certificados.AddRange(certificadosFirma);
            if (EvaluarCadena(emisorSello, certificados, fechaSelloUtc, cancellationToken, OidUsoSelladoDeTiempo).CadenaConfiable)
                return (fechaSelloUtc, true);
        }

        // signingTime como atributo firmado (PAdES) o, en su defecto, no
        // firmado (lo emiten así algunos firmantes, PdfSharpDefaultSigner
        // incluido) — en ambos casos es fecha declarada, no certificada.
        foreach (var atributo in firmante.SignedAttributes.Cast<CryptographicAttributeObject>()
                     .Concat(firmante.UnsignedAttributes.Cast<CryptographicAttributeObject>()))
        {
            if (atributo.Oid.Value != OidFechaFirmaDeclarada) continue;
            foreach (var valor in atributo.Values)
            {
                if (valor is Pkcs9SigningTime declarada)
                    return (declarada.SigningTime.ToUniversalTime(), false);
            }
        }

        return (null, false);
    }

    /// <summary>
    /// Heurística sobre el subject del certificado, calibrable con
    /// certificados reales (plan, PR-6): un sello de órgano/entidad lleva
    /// CIF en el serialNumber u organizationIdentifier (eIDAS "VATES-"), o
    /// una OU que se declara sello; una persona física lleva DNI/NIE
    /// ("IDCES-"). El NIF de persona física NO se descarta aquí — la
    /// restricción RGPD (plan, PR-4) la aplica quien persiste, no quien
    /// verifica.
    /// </summary>
    private static (bool EsSelloDeOrgano, string? Nombre, string? Nif) InterpretarFirmante(X509Certificate2 certificado)
    {
        string? numeroSerie = null, identificadorOrganizacion = null;
        var unidades = new List<string>();
        foreach (var rdn in certificado.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            var oid = rdn.GetSingleElementType().Value;
            var valor = rdn.GetSingleElementValue();
            if (valor is null) continue;
            if (oid == OidNumeroSerieSubject) numeroSerie = valor;
            else if (oid == OidIdentificadorOrganizacion) identificadorOrganizacion = valor;
            else if (oid == OidUnidadOrganizativa) unidades.Add(valor);
        }

        var nombre = certificado.GetNameInfo(X509NameType.SimpleName, forIssuer: false);

        if (numeroSerie is not null && PatronNifPersonaFisica.Match(numeroSerie) is { Success: true } persona)
            return (false, nombre, persona.Groups[2].Value.ToUpperInvariant());

        var candidatoCif = numeroSerie ?? identificadorOrganizacion;
        if (candidatoCif is not null && PatronCifEntidad.Match(candidatoCif) is { Success: true } entidad)
            return (true, nombre, entidad.Groups[2].Value.ToUpperInvariant());

        if (identificadorOrganizacion is not null
            && PatronCifEntidad.Match(identificadorOrganizacion) is { Success: true } entidadPorOrganizacion)
            return (true, nombre, entidadPorOrganizacion.Groups[2].Value.ToUpperInvariant());

        var declaraSello = unidades.Any(u => u.Contains("sello", StringComparison.OrdinalIgnoreCase));
        return (declaraSello, nombre, null);
    }

    private const string OidCrlDistributionPoints = "2.5.29.31";
    private const string OidAuthorityInfoAccess = "1.3.6.1.5.5.7.1.1";

    private static bool PublicaPuntosDeRevocacion(X509Certificate2 certificado) =>
        certificado.Extensions.Cast<X509Extension>().Any(e =>
            e.Oid?.Value is OidCrlDistributionPoints or OidAuthorityInfoAccess);

    private static readonly byte[][] ProducersDeImpresion =
    [
        "Microsoft: Print To PDF"u8.ToArray(),
        "Microsoft Print to PDF"u8.ToArray(),
    ];

    /// <summary>
    /// Heurística sobre bytes crudos, solo para PDFs sin firma: un Producer
    /// de imprimir-a-PDF, o ninguna fuente embebida (páginas rasterizadas
    /// puras), delatan una reimpresión/escaneo — el original de la Sede
    /// llega firmado y con capa de texto. Calibrado con muestras reales.
    /// </summary>
    private static bool AparentaReimpresion(byte[] pdf)
    {
        if (ProducersDeImpresion.Any(p => Contiene(pdf, p))) return true;
        return !Contiene(pdf, "/Font"u8.ToArray());
    }

    private static bool Contiene(byte[] contenido, byte[] patron)
    {
        for (var i = 0; i <= contenido.Length - patron.Length; i++)
            if (contenido.AsSpan(i, patron.Length).SequenceEqual(patron)) return true;
        return false;
    }

    /// <param name="Valor">El diccionario de la firma; varios campos pueden compartirlo.</param>
    /// <param name="ContenidoCms"><c>null</c> si el rango o el /Contents no permiten comprobar la firma.</param>
    internal sealed record FirmaLocalizada(
        PdfDictionary Valor, int[] ByteRange, byte[]? ContenidoCms, string SubFilter, AlcanceFirmaPdf Alcance);

    // Cotas de saneamiento contra un PDF malicioso: ningún documento real
    // tiene miles de campos de firma ni una jerarquía /Kids de docenas de
    // niveles — un valor muy por encima de cualquier caso legítimo, para no
    // rechazar PDFs reales por casualidad.
    private const int ProfundidadMaximaCamposAcroForm = 32;
    private const int MaximoCamposAcroFormVisitados = 5_000;

    // Una firma CAdES/PAdES real (CMS/PKCS#7 detached) pesa de unos pocos KB
    // a, como mucho, unas pocas decenas de KB incluso con cadena completa
    // embebida. 2 MB es una cota generosa que sigue acotando la asignación.
    private const int TamanoMaximoContenidoCms = 2 * 1024 * 1024;

    /// <summary>
    /// AcroForm → Fields (recorriendo /Kids, con límite de profundidad y de
    /// nodos visitados) → campos /FT /Sig → /V. El /ByteRange se valida en
    /// aritmética `long` antes de usarse para nada: un PDF hostil puede
    /// declarar cualquier entero en ese array, y de ahí se deriva tamaño de
    /// asignaciones y offsets de `Array.Copy`. El /Contents se lee de sus
    /// bytes crudos (literal hexadecimal, con relleno de ceros que SignedCms
    /// ignora porque el DER declara su longitud). Una firma cuyo rango o cuyo
    /// /Contents no permiten comprobarla no se descarta ni invalida las
    /// demás: se devuelve sin contenido y se muestra como firma que no cubre
    /// el documento completo. Un campo de firma sin firmar (sin /V) no es una
    /// firma.
    /// </summary>
    private static List<FirmaLocalizada> LocalizarFirmas(byte[] pdf)
    {
        using var flujo = new MemoryStream(pdf);
        using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        return LocalizarFirmas(pdf, documento);
    }

    /// <param name="pdf">Los bytes de los que se abrió <paramref name="documento"/>.</param>
    /// <param name="presupuesto">Si hay un trabajo máximo, de dónde se gasta: un paso por elemento y el archivo entero por firma.</param>
    internal static List<FirmaLocalizada> LocalizarFirmas(byte[] pdf, PdfDocument documento, PresupuestoLecturaPdf? presupuesto = null)
    {
        var camposRaiz = documento.Internals.Catalog.Elements
            .GetDictionary("/AcroForm")?.Elements.GetArray("/Fields");
        if (camposRaiz is null) return [];

        var firmas = new List<FirmaLocalizada>();
        var visitados = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        // Varios campos pueden nombrar la misma lista: se recorre una vez.
        var listasVistas = new HashSet<PdfArray>(ReferenceEqualityComparer.Instance);
        var pendientes = new Stack<(PdfArray Campos, int Profundidad)>();
        pendientes.Push((camposRaiz, 0));

        while (pendientes.Count > 0)
        {
            var (campos, profundidad) = pendientes.Pop();
            if (profundidad > ProfundidadMaximaCamposAcroForm || !listasVistas.Add(campos)) continue;

            foreach (var elemento in campos)
            {
                presupuesto?.Gastar(1);
                if (visitados.Count > MaximoCamposAcroFormVisitados) return firmas;

                var campo = elemento is PdfReference referencia ? referencia.Value as PdfDictionary : elemento as PdfDictionary;
                if (campo is null || !visitados.Add(campo)) continue; // null o ya visitado (ciclo /Kids)

                if (campo.Elements.GetName("/FT") == "/Sig")
                {
                    var valorFirma = LeerONulo(() => campo.Elements.GetDictionary("/V"));
                    if (valorFirma is not null)
                    {
                        presupuesto?.GastarSinInterpretar(pdf.Length);
                        firmas.Add(LocalizarFirma(pdf, campo, valorFirma));
                    }
                }

                var kids = campo.Elements.GetArray("/Kids");
                if (kids is not null)
                    pendientes.Push((kids, profundidad + 1));
            }
        }

        return firmas;
    }

    private static FirmaLocalizada LocalizarFirma(byte[] pdf, PdfDictionary campo, PdfDictionary valorFirma)
    {
        var byteRange = LeerONulo(() => valorFirma.Elements.GetArray("/ByteRange")?.Elements.Items
            .OfType<PdfInteger>()
            .Select(item => item.Value)
            .ToArray()) ?? [];

        var posicionObjeto = (valorFirma.Reference ?? campo.Reference)?.Position ?? -1;
        var contents = LocalizadorContentsFirmaPdf.Localizar(
            pdf, posicionObjeto, valorDentroDelCampo: valorFirma.Reference is null);

        var contenidoCms = ByteRangeEsValido(byteRange, pdf.Length)
            ? LeerONulo(() => ExtraerContenidoCms(pdf, contents ?? (byteRange[0] + byteRange[1], byteRange[2])))
            : null;

        return new FirmaLocalizada(
            valorFirma,
            byteRange,
            contenidoCms,
            LeerONulo(() => valorFirma.Elements.GetName("/SubFilter")) ?? string.Empty,
            CoberturaFirmaPdf.Calcular(pdf.Length, byteRange, contents));
    }

    /// <summary>Frontera de excepción por campo: un elemento malformado no impide leer las demás firmas.</summary>
    private static T? LeerONulo<T>(Func<T?> leer) where T : class
    {
        try
        {
            return leer();
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Exactamente cuatro enteros no negativos, en aritmética `long` para no
    /// desbordar: primer tramo dentro del archivo, hueco sin solapar el
    /// primer tramo y de tamaño acotado, segundo tramo sin salirse del
    /// archivo. Solo dice si se puede calcular la firma sobre ese rango; si
    /// además cubre el documento lo decide <see cref="CoberturaFirmaPdf"/>.
    /// </summary>
    private static bool ByteRangeEsValido(int[] byteRange, int longitudPdf)
    {
        if (byteRange.Length != 4) return false;
        if (byteRange.Any(v => v < 0)) return false;

        long inicio1 = byteRange[0], longitud1 = byteRange[1], inicio2 = byteRange[2], longitud2 = byteRange[3];
        var finTramo1 = inicio1 + longitud1;
        var finTramo2 = inicio2 + longitud2;
        var tamanoHueco = inicio2 - finTramo1;

        return finTramo1 <= longitudPdf
            && inicio2 >= finTramo1
            && finTramo2 <= longitudPdf
            && tamanoHueco is >= 2 and <= TamanoMaximoContenidoCms;
    }

    private static byte[] ExtraerContenidoCms(byte[] pdf, (int Inicio, int Fin) contents)
    {
        if (contents.Fin - contents.Inicio > TamanoMaximoContenidoCms)
            throw new InvalidOperationException("El /Contents de la firma supera el tamaño máximo admitido.");
        var literal = Encoding.ASCII.GetString(pdf, contents.Inicio, contents.Fin - contents.Inicio).Trim();
        if (!literal.StartsWith('<') || !literal.EndsWith('>'))
            throw new InvalidOperationException("El /Contents de la firma no es un literal hexadecimal.");
        return Convert.FromHexString(literal[1..^1]);
    }

    internal static byte[] ExtraerRangoFirmado(byte[] pdf, int[] byteRange)
    {
        var rango = new byte[byteRange[1] + byteRange[3]];
        Array.Copy(pdf, byteRange[0], rango, 0, byteRange[1]);
        Array.Copy(pdf, byteRange[2], rango, byteRange[1], byteRange[3]);
        return rango;
    }
}
