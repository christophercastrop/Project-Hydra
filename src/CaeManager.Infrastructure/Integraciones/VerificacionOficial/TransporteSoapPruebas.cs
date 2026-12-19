using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>El elemento que traía el <c>Body</c>, o por qué no lo hay.</summary>
internal readonly record struct RespuestaSoap(XElement? Contenido, DesenlaceVerificacionOficial Fallo)
{
    /// <summary>Sin el XML: puede llevar el documento de un tercero, y el texto que genera un record acabaría en un log.</summary>
    public override string ToString() => Contenido is null ? $"Sin contenido: {Fallo}" : "Con contenido";
}

/// <summary>
/// Envío SOAP 1.1 con certificado de cliente y lectura defensiva de la respuesta: sin redirecciones, con límite de tiempo y
/// de tamaño, sin DTD ni resolución externa. El log solo lleva la operación, el código HTTP y el tipo de error: nunca el
/// código del documento, su contenido ni el cuerpo de la respuesta.
/// </summary>
internal sealed class TransporteSoapPruebas : IDisposable
{
    public static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";

    // shortcut: ninguna de las dos guías publica tiempos de respuesta; medirlo con la primera prueba real.
    public static readonly TimeSpan LimiteDeTiempo = TimeSpan.FromSeconds(60);

    /// <summary>Tope de la RFC 2046 para el separador de un multipart.</summary>
    private const int LongitudMaximaSeparador = 70;

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly long _tamanoMaximo;

    public TransporteSoapPruebas(HttpMessageHandler manejador, long tamanoMaximo, TimeSpan limite, ILogger logger)
    {
        _http = new HttpClient(manejador, disposeHandler: true) { Timeout = limite, MaxResponseContentBufferSize = tamanoMaximo };
        _logger = logger;
        _tamanoMaximo = tamanoMaximo;
    }

    /// <summary>
    /// Un 3xx no se sigue: llevaría el documento y el certificado a un destino que no es el entorno de pruebas. El
    /// certificado se presenta siempre, aunque no case con los emisores que anuncie el servidor: si se omitiera en
    /// silencio, un rechazo no diría por qué.
    /// </summary>
    public static SocketsHttpHandler CrearManejador(X509Certificate2 certificado)
    {
        ArgumentNullException.ThrowIfNull(certificado);
        if (!certificado.HasPrivateKey)
            throw new ArgumentException("El certificado de cliente no trae clave privada.", nameof(certificado));

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions =
            {
                ClientCertificates = [certificado],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => certificado,
            },
        };
    }

    public async Task<RespuestaSoap> EnviarAsync(Uri destino, byte[] sobre, string operacion, CancellationToken cancellationToken)
    {
        using var peticion = new HttpRequestMessage(HttpMethod.Post, destino) { Content = new ByteArrayContent(sobre) };
        peticion.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        // Los WSDL de los dos organismos declaran soapAction="".
        peticion.Headers.TryAddWithoutValidation("SOAPAction", "\"\"");

        HttpResponseMessage respuesta;
        try
        {
            respuesta = await _http.SendAsync(peticion, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("El entorno de pruebas no respondió a tiempo en {Operacion}.", operacion);
            return Falla(DesenlaceVerificacionOficial.ServicioNoDisponible);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            _logger.LogWarning("El entorno de pruebas devolvió una respuesta más grande que el tope en {Operacion}.", operacion);
            return Falla(DesenlaceVerificacionOficial.RespuestaNoInterpretable);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("El entorno de pruebas no está disponible en {Operacion} ({TipoError}).", operacion, ex.HttpRequestError);
            return Falla(DesenlaceVerificacionOficial.ServicioNoDisponible);
        }

        using (respuesta)
        {
            var leida = await InterpretarAsync(respuesta, cancellationToken);
            if (leida.Contenido is null)
                _logger.LogWarning("El entorno de pruebas respondió {CodigoHttp} en {Operacion}; se trata como {Desenlace}.", (int)respuesta.StatusCode, operacion, leida.Fallo);
            return leida;
        }
    }

    /// <summary>
    /// Deja rastro de un sobre SOAP bien formado que el cliente no ha sabido interpretar (un <c>Fault</c> desconocido, un código
    /// fuera de la guía). Del organismo solo se escribe su código, que los clientes ya han reducido a unas pocas cifras.
    /// </summary>
    public ResultadoVerificacionOficial AvisarSiNoSeInterpreta(ResultadoVerificacionOficial resultado, string operacion)
    {
        if (resultado.Desenlace == DesenlaceVerificacionOficial.RespuestaNoInterpretable)
            _logger.LogWarning("No se sabe interpretar la respuesta SOAP de {Operacion} (código del organismo: {CodigoOrganismo}).", operacion, resultado.CodigoOrganismo ?? "ninguno");
        return resultado;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>El texto del único hijo con ese nombre; nulo si falta, se repite o no es un elemento de texto.</summary>
    public static string? TextoUnico(XElement? padre, XName nombre) =>
        ElementoUnico(padre, nombre) is { HasElements: false } elemento ? elemento.Value.Trim() : null;

    public static XElement? ElementoUnico(XElement? padre, XName nombre) =>
        padre?.Elements(nombre).Take(2).ToArray() is [var unico] ? unico : null;

    private static RespuestaSoap Falla(DesenlaceVerificacionOficial motivo) => new(null, motivo);

    private async Task<RespuestaSoap> InterpretarAsync(HttpResponseMessage respuesta, CancellationToken cancellationToken)
    {
        switch (respuesta.StatusCode)
        {
            case HttpStatusCode.OK:
                return await LeerContenidoAsync(respuesta, cancellationToken) is { } contenido
                    ? new RespuestaSoap(contenido, default)
                    : Falla(DesenlaceVerificacionOficial.RespuestaNoInterpretable);

            // SOAP 1.1 envía sus Fault con 500: solo ahí el cuerpo de un error dice algo. Un 500 con un resultado dentro se
            // contradice, y uno sin sobre SOAP es una avería corriente.
            case HttpStatusCode.InternalServerError:
                return await LeerContenidoAsync(respuesta, cancellationToken) switch
                {
                    null => Falla(DesenlaceVerificacionOficial.ServicioNoDisponible),
                    var fault when fault.Name == Soap + "Fault" => new RespuestaSoap(fault, default),
                    _ => Falla(DesenlaceVerificacionOficial.RespuestaNoInterpretable),
                };

            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests:
            case > HttpStatusCode.InternalServerError:
                return Falla(DesenlaceVerificacionOficial.ServicioNoDisponible);

            default:
                return Falla(DesenlaceVerificacionOficial.RespuestaNoInterpretable);
        }
    }

    private async Task<XElement?> LeerContenidoAsync(HttpResponseMessage respuesta, CancellationToken cancellationToken)
    {
        try
        {
            await using var flujo = await AbrirSobreAsync(respuesta.Content, cancellationToken);
            if (flujo is null)
                return null;

            using var lector = XmlReader.Create(flujo, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = _tamanoMaximo,
            });

            var sobre = XDocument.Load(lector).Root;
            return sobre?.Name == Soap + "Envelope" && ElementoUnico(sobre, Soap + "Body")?.Elements().Take(2).ToArray() is [var unico]
                ? unico
                : null;
        }
        // IOException e InvalidDataException: un multipart cortado o fuera de los límites del lector.
        catch (Exception ex) when (ex is XmlException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// El flujo del sobre, venga suelto o en MTOM: la TGSS contesta en <c>multipart/related</c> aunque se le escriba en
    /// <c>text/xml</c>. Solo se admite una parte, la del XML: ninguna respuesta conocida trae adjuntos, y con uno detrás el
    /// sobre ya no sería todo el mensaje. Lo que siga al separador de cierre se ignora, como manda la RFC 2046.
    /// </summary>
    private async Task<Stream?> AbrirSobreAsync(HttpContent contenido, CancellationToken cancellationToken)
    {
        var tipo = contenido.Headers.ContentType;
        if (!string.Equals(tipo?.MediaType, "multipart/related", StringComparison.OrdinalIgnoreCase))
            return await contenido.ReadAsStreamAsync(cancellationToken);

        var separador = Parametro(tipo!, "boundary");
        if (separador is not { Length: > 0 and <= LongitudMaximaSeparador })
            return null;

        await using var flujo = await contenido.ReadAsStreamAsync(cancellationToken);
        var partes = new MultipartReader(separador, flujo) { BodyLengthLimit = _tamanoMaximo };
        if (await partes.ReadNextSectionAsync(cancellationToken) is not { } parte || !EsXmlSinCodificar(parte))
            return null;

        // «start» dice cuál es la parte del sobre: si nombra otra, el sobre no ha llegado.
        if (Parametro(tipo!, "start") is { } raiz
            && (!parte.Headers!.TryGetValue("Content-ID", out var identificador) || identificador.ToString() != raiz))
            return null;

        var sobre = new MemoryStream();
        await parte.Body.CopyToAsync(sobre, cancellationToken);
        if (await partes.ReadNextSectionAsync(cancellationToken) is not null)
            return null;

        sobre.Position = 0;
        return sobre;
    }

    private static string? Parametro(MediaTypeHeaderValue tipo, string nombre) =>
        tipo.Parameters.FirstOrDefault(p => string.Equals(p.Name, nombre, StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');

    private static bool EsXmlSinCodificar(MultipartSection parte) =>
        MediaTypeHeaderValue.TryParse(parte.ContentType, out var tipo)
        && string.Equals(tipo.MediaType, "application/xop+xml", StringComparison.OrdinalIgnoreCase)
        && (!parte.Headers!.TryGetValue("Content-Transfer-Encoding", out var codificacion)
            || codificacion.ToString().ToLowerInvariant() is "binary" or "8bit" or "7bit");
}