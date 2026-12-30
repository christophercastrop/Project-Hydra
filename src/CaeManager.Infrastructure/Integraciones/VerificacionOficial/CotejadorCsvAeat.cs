using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>La AEAT publica un host distinto según el tipo de certificado con el que se entra.</summary>
internal enum TipoCertificadoAeat
{
    Personal,
    Sello,
}

/// <summary>
/// Cliente del servicio CotejoInternetV1 de la AEAT (guía 1.00), solo contra su entorno de pruebas: con el CSV, la AEAT
/// devuelve el documento original y su huella. No está conectado al producto.
///
/// <para>
/// La AEAT limita los accesos fallidos por día y al superarlo «devuelve excepción», sin publicar su forma: un
/// <c>Fault</c> suyo es una respuesta no interpretable, nunca un CSV inexistente.
/// </para>
/// </summary>
internal sealed partial class CotejadorCsvAeat : IDisposable
{
    // shortcut: la guía no publica el tamaño máximo de un documento; 30 MB de XML son unos 22 MB de binario. Subirlo si la
    // prueba real o un documento legítimo lo superan.
    public const long TamanoMaximoRespuesta = 30 * 1024 * 1024;

    // Identificadores de los esquemas, no direcciones a las que se llame.
    private static readonly XNamespace Peticion = EsquemasAeat + "cotejo_request_int_V1.xsd";
    private static readonly XNamespace Respuesta = EsquemasAeat + "cotejo_response_int_V1.xsd";
    private const string EsquemasAeat = "https://www3.agenciatributaria.gob.es/static_files/common/internet/dep/aduanas/es/aeat/kata/apli/ws/";

    private const string Operacion = "CotejoInternetV1";

    private readonly Uri _destino;
    private readonly TransporteSoapPruebas _transporte;

    /// <param name="certificado">Certificado con clave privada que identifica la conexión. Es de quien llama, que lo libera.</param>
    /// <param name="tipo">Tipo de ese certificado: decide el host.</param>
    /// <param name="logger">Registro de fallos técnicos, sin datos del documento.</param>
    public CotejadorCsvAeat(X509Certificate2 certificado, TipoCertificadoAeat tipo, ILogger<CotejadorCsvAeat> logger)
        : this(tipo, TransporteSoapPruebas.CrearManejador(certificado), TransporteSoapPruebas.LimiteDeTiempo, logger)
    {
    }

    /// <summary>Para las pruebas: con un manejador simulado en vez de la red.</summary>
    internal CotejadorCsvAeat(TipoCertificadoAeat tipo, HttpMessageHandler manejador, TimeSpan limite, ILogger<CotejadorCsvAeat> logger)
    {
        _destino = tipo switch
        {
            TipoCertificadoAeat.Personal => EntornosPruebasOficiales.AeatCertificadoPersonal,
            TipoCertificadoAeat.Sello => EntornosPruebasOficiales.AeatCertificadoSello,
            _ => throw new ArgumentOutOfRangeException(nameof(tipo)),
        };
        _transporte = new TransporteSoapPruebas(manejador, TamanoMaximoRespuesta, limite, logger);
    }

    /// <param name="csv">Dieciséis letras mayúsculas o cifras.</param>
    /// <param name="cancellationToken">Cancelación de quien llama: se propaga, no se convierte en un resultado.</param>
    public async Task<ResultadoVerificacionOficial> CotejarAsync(string? csv, CancellationToken cancellationToken)
    {
        if (csv is null || !FormatoCsv().IsMatch(csv))
            return new(DesenlaceVerificacionOficial.PeticionInvalida);

        var soap = TransporteSoapPruebas.Soap;
        var sobre = new XElement(soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "soapenv", soap.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "cot", Peticion.NamespaceName),
            new XElement(soap + "Header"),
            new XElement(soap + "Body",
                new XElement(Peticion + "peticionDocumento", new XElement(Peticion + "CSV", csv))));

        var respuesta = await _transporte.EnviarAsync(
            _destino, Encoding.UTF8.GetBytes(sobre.ToString(SaveOptions.DisableFormatting)), Operacion, cancellationToken);

        return respuesta.Contenido is { } contenido
            ? _transporte.AvisarSiNoSeInterpreta(Interpretar(contenido), Operacion)
            : new(respuesta.Fallo);
    }

    public void Dispose() => _transporte.Dispose();

    /// <summary>Códigos del apartado 3.3.3. Uno que no esté en la guía no se adivina.</summary>
    private static ResultadoVerificacionOficial Interpretar(XElement contenido)
    {
        var mensaje = contenido.Name == Respuesta + "cotejoResponse"
            ? TransporteSoapPruebas.ElementoUnico(contenido, Respuesta + "mensajeSalida")
            : null;
        var codigo = TransporteSoapPruebas.TextoUnico(mensaje, Respuesta + "codigo");
        if (codigo is null || !FormatoCodigoResultado().IsMatch(codigo))
            return new(DesenlaceVerificacionOficial.RespuestaNoInterpretable);

        return codigo switch
        {
            "1" => InterpretarDocumento(contenido, codigo),
            "4" => InterpretarAnulado(mensaje!, codigo),
            "2" or "8" => new(DesenlaceVerificacionOficial.PeticionInvalida, codigo),
            "3" => new(DesenlaceVerificacionOficial.CodigoInexistente, codigo),
            "5" => new(DesenlaceVerificacionOficial.NoCotejable, codigo),
            "6" or "7" or "100" => new(DesenlaceVerificacionOficial.ServicioNoDisponible, codigo),
            _ => new(DesenlaceVerificacionOficial.RespuestaNoInterpretable, codigo),
        };
    }

    /// <summary>Un sustituto que no tiene forma de CSV no se entrega ni se calla: la respuesta no es la que describe la guía.</summary>
    private static ResultadoVerificacionOficial InterpretarAnulado(XElement mensaje, string codigo)
    {
        if (!mensaje.Elements(Respuesta + "csvSustituto").Any())
            return new(DesenlaceVerificacionOficial.CaducadoOAnulado, codigo);

        return TransporteSoapPruebas.TextoUnico(mensaje, Respuesta + "csvSustituto") switch
        {
            "" => new(DesenlaceVerificacionOficial.CaducadoOAnulado, codigo),
            { } sustituto when FormatoCsv().IsMatch(sustituto) => new(DesenlaceVerificacionOficial.CaducadoOAnulado, codigo, sustituto),
            _ => new(DesenlaceVerificacionOficial.RespuestaNoInterpretable, codigo),
        };
    }

    private static ResultadoVerificacionOficial InterpretarDocumento(XElement contenido, string codigo)
    {
        var documento = TransporteSoapPruebas.ElementoUnico(contenido, Respuesta + "documento");
        var huella = TransporteSoapPruebas.TextoUnico(documento, Respuesta + "huella");
        var algoritmo = TransporteSoapPruebas.TextoUnico(documento, Respuesta + "algoritmo");
        var binario = LeerBase64(TransporteSoapPruebas.TextoUnico(documento, Respuesta + "binario"));

        return binario is { Length: > 0 } && huella is not null && CalcularHuella(algoritmo, binario) is { } calculada
            && string.Equals(Convert.ToHexString(calculada), huella, StringComparison.OrdinalIgnoreCase)
                ? new(DesenlaceVerificacionOficial.Encontrado, codigo, DocumentoOriginal: binario)
                : new(DesenlaceVerificacionOficial.RespuestaNoInterpretable, codigo);
    }

    private static byte[]? LeerBase64(string? texto)
    {
        try
        {
            return texto is null ? null : Convert.FromBase64String(texto);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // SHA-1 y MD5 son los que declara la AEAT. Aquí solo detectan un binario truncado o cambiado dentro de la respuesta: la
    // autenticidad la da la conexión TLS con la AEAT, no esta huella. La guía escribe «SHA1» en la tabla y «SHA-1» en el ejemplo.
    private static byte[]? CalcularHuella(string? algoritmo, byte[] binario) => algoritmo switch
    {
        "SHA-1" or "SHA1" => SHA1.HashData(binario),
        "MD5" => MD5.HashData(binario),
        _ => null,
    };

    [GeneratedRegex(@"^[A-Z0-9]{16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoCsv();

    [GeneratedRegex(@"^[0-9]{1,3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoCodigoResultado();
}