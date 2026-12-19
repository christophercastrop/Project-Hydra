using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>Red simulada, certificado autofirmado y log capturado para las pruebas de los clientes de verificación oficial.</summary>
internal static class VerificacionOficialApoyo
{
    private const string Soap = "http://schemas.xmlsoap.org/soap/envelope/";

    /// <summary>Autofirmado y creado aquí: ninguna prueba unitaria usa un certificado de la máquina.</summary>
    public static X509Certificate2 CrearCertificado()
    {
        using var clave = RSA.Create(2048);
        var solicitud = new CertificateRequest("CN=Certificado ficticio de pruebas", clave, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return solicitud.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public static string Sobre(string contenido) =>
        $"""<?xml version="1.0" encoding="UTF-8"?><env:Envelope xmlns:env="{Soap}"><env:Body>{contenido}</env:Body></env:Envelope>""";

    public static string Fault(string detalle) =>
        Sobre($"<env:Fault><faultcode>env:Server</faultcode><faultstring>texto del organismo</faultstring>{detalle}</env:Fault>");
}

internal sealed record PeticionSoapVista(HttpMethod Metodo, Uri Uri, string? SoapAction, string? TipoContenido, string Cuerpo);

internal sealed class ManejadorSoapFalso : HttpMessageHandler
{
    private Func<CancellationToken, Task<HttpResponseMessage>> _respuesta =
        _ => throw new InvalidOperationException("La prueba no esperaba ninguna llamada.");

    public List<PeticionSoapVista> Peticiones { get; } = [];

    public void Responder(HttpStatusCode codigo, string cuerpo) => _respuesta = _ => Task.FromResult(
        new HttpResponseMessage(codigo) { Content = new StringContent(cuerpo, Encoding.UTF8, "text/xml") });

    /// <summary>Un cuerpo con su <c>Content-Type</c> tal cual, para los multipart.</summary>
    public void ResponderConTipo(HttpStatusCode codigo, string tipo, string cuerpo) => _respuesta = _ =>
    {
        var contenido = new ByteArrayContent(Encoding.UTF8.GetBytes(cuerpo));
        contenido.Headers.Add("Content-Type", tipo);
        return Task.FromResult(new HttpResponseMessage(codigo) { Content = contenido });
    };

    public void Redirigir(string destino) => _respuesta = _ =>
    {
        var respuesta = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent(string.Empty) };
        respuesta.Headers.Location = new Uri(destino);
        return Task.FromResult(respuesta);
    };

    public void Colgar() => _respuesta = async ct =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    };

    public void Fallar(Exception excepcion) => _respuesta = _ => throw excepcion;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Peticiones.Add(new PeticionSoapVista(
            request.Method,
            request.RequestUri!,
            request.Headers.TryGetValues("SOAPAction", out var accion) ? accion.Single() : null,
            request.Content?.Headers.ContentType?.ToString(),
            request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
        return await _respuesta(cancellationToken);
    }
}

internal sealed class RegistroCapturado<T> : ILogger<T>
{
    private readonly List<string> _entradas = [];

    public string Todo => string.Join('\n', _entradas);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _entradas.Add($"{formatter(state, exception)} {exception}");
}
