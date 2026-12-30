using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>
/// Cliente del servicio WSCIDCEA de la TGSS (manual 1.1, 2026-10-01), solo contra su aplicación de pruebas: envía un PDF, su
/// código CEA y su fecha, y la TGSS contesta si el fichero es idéntico al original. No está conectado al producto.
/// </summary>
internal sealed partial class VerificadorCeaTgss : IDisposable
{
    private const string Operacion = "consultarDocumentoDummy";

    /// <summary>La respuesta es una palabra o un error breve.</summary>
    public const long TamanoMaximoRespuesta = 1024 * 1024;

    private static readonly XNamespace Servicio = "http://webservice.afhs.prosa.segsocial.es/";

    private readonly X509Certificate2 _certificado;
    private readonly TransporteSoapPruebas _transporte;

    /// <param name="certificado">Certificado RSA con clave privada: identifica la conexión y firma el mensaje. Es de quien llama, que lo libera.</param>
    /// <param name="logger">Registro de fallos técnicos, sin datos del documento.</param>
    public VerificadorCeaTgss(X509Certificate2 certificado, ILogger<VerificadorCeaTgss> logger)
        : this(certificado, TransporteSoapPruebas.CrearManejador(certificado), TransporteSoapPruebas.LimiteDeTiempo, logger)
    {
    }

    /// <summary>Para las pruebas: con un manejador simulado en vez de la red.</summary>
    internal VerificadorCeaTgss(X509Certificate2 certificado, HttpMessageHandler manejador, TimeSpan limite, ILogger<VerificadorCeaTgss> logger)
    {
        _certificado = certificado;
        _transporte = new TransporteSoapPruebas(manejador, TamanoMaximoRespuesta, limite, logger);
    }

    /// <param name="pdf">El fichero, byte a byte como se recibió.</param>
    /// <param name="cea">Código CEA: seis grupos de cinco letras mayúsculas o cifras separados por guiones.</param>
    /// <param name="fecha">Fecha de alta del documento, <c>dd/MM/yyyy</c>.</param>
    /// <param name="cancellationToken">Cancelación de quien llama: se propaga, no se convierte en un resultado.</param>
    public async Task<ResultadoVerificacionOficial> VerificarAsync(byte[] pdf, string? cea, string? fecha, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        if (pdf.Length == 0 || cea is null || !FormatoCea().IsMatch(cea)
            || !DateOnly.TryParseExact(fecha, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return new(DesenlaceVerificacionOficial.PeticionInvalida);
        }

        // Los hijos van sin espacio de nombres: el XSD no declara elementFormDefault.
        var sobre = FirmaWsSecurity.CrearSobreFirmado(
            new XElement(Servicio + Operacion,
                new XAttribute(XNamespace.Xmlns + "web", Servicio.NamespaceName),
                new XElement("archivo", Convert.ToBase64String(pdf)),
                new XElement("codigo", cea),
                new XElement("fecha", fecha)),
            _certificado);

        var respuesta = await _transporte.EnviarAsync(EntornosPruebasOficiales.Tgss, sobre, Operacion, cancellationToken);
        return respuesta.Contenido is { } contenido
            ? _transporte.AvisarSiNoSeInterpreta(Interpretar(contenido), Operacion)
            : new(respuesta.Fallo);
    }

    public void Dispose() => _transporte.Dispose();

    private static ResultadoVerificacionOficial Interpretar(XElement contenido)
    {
        if (contenido.Name == TransporteSoapPruebas.Soap + "Fault")
            return InterpretarFault(contenido);

        var retorno = contenido.Name == Servicio + (Operacion + "Response") ? TransporteSoapPruebas.TextoUnico(contenido, Operacion) : null;
        return new(retorno switch
        {
            "OK" => DesenlaceVerificacionOficial.Coincide,
            "KO" => DesenlaceVerificacionOficial.NoCoincide,
            _ => DesenlaceVerificacionOficial.RespuestaNoInterpretable,
        });
    }

    /// <summary>
    /// El XSD de <c>ExcepcionWS</c> tiene <c>codigo</c> y <c>codIncidencia</c>, y el manual no dice en cuál va el código de su
    /// tabla: se mira en los dos, y si traen dos códigos distintos no se elige uno.
    /// </summary>
    private static ResultadoVerificacionOficial InterpretarFault(XElement fault)
    {
        var excepcion = TransporteSoapPruebas.ElementoUnico(
            TransporteSoapPruebas.ElementoUnico(fault, "detail"), Servicio + "ExcepcionWS");
        var codigos = new[] { "codigo", "codIncidencia" }
            .Select(campo => TransporteSoapPruebas.TextoUnico(excepcion, campo))
            .Where(valor => valor is not null && FormatoCodigoError().IsMatch(valor))
            .Distinct()
            .ToArray();

        return codigos is [var codigo]
            ? new(TraducirCodigo(codigo!), codigo)
            : new(DesenlaceVerificacionOficial.RespuestaNoInterpretable);
    }

    /// <summary>
    /// Tabla del apartado 7. 1913 («el código de verificación introducido no coincide») queda como no interpretable a
    /// propósito: el manual no dice con qué no coincide, y leerlo como <c>KO</c> afirmaría algo del fichero.
    /// </summary>
    private static DesenlaceVerificacionOficial TraducirCodigo(string codigo) => codigo switch
    {
        "1905" or "1906" or "1907" or "1908" or "1924" => DesenlaceVerificacionOficial.PeticionInvalida, // Fecha.
        "1910" or "1911" or "1912" or "1922" => DesenlaceVerificacionOficial.PeticionInvalida,           // Formato del CEA.
        "1920" or "1921" => DesenlaceVerificacionOficial.PeticionInvalida,                               // Sin documento o no es PDF.
        "1914" or "1917" => DesenlaceVerificacionOficial.CodigoInexistente,
        "1916" => DesenlaceVerificacionOficial.CaducadoOAnulado,
        "1915" or "1918" => DesenlaceVerificacionOficial.ServicioNoDisponible,                           // Error general o de búsqueda.
        _ => DesenlaceVerificacionOficial.RespuestaNoInterpretable,
    };

    [GeneratedRegex(@"^[A-Z0-9]{5}(-[A-Z0-9]{5}){5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoCea();

    [GeneratedRegex(@"^[0-9]{4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FormatoCodigoError();
}