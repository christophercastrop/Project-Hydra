using System.Net;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Regla de reintento de los clientes que entregan mensajes (Microsoft Graph y
/// WhatsApp Cloud API): esta capa no repite un <c>POST</c> si el proveedor pudo
/// haberlo aceptado, porque el destinatario recibiría el mensaje dos veces.
/// Tampoco el alta de una suscripción, que quedaría duplicada.
///
/// La regla restringe la predeterminada de la biblioteca, no la sustituye: solo
/// puede quitar reintentos, nunca añadirlos. Un <c>POST</c> nuevo a cualquiera
/// de los dos proveedores nace restringido.
/// </summary>
internal static class ReintentoSinRepetirEnvios
{
    // El canje de tokens es un POST que no entrega nada a nadie: repetirlo no duplica.
    private const string HostDeTokens = "login.microsoftonline.com";

    /// <summary>
    /// Lo más que se espera para repetir un <c>POST</c> restringido tras un <c>429</c>, también el que solo crea un
    /// borrador o una suscripción. Una espera mayor podría agotar el plazo total, y ese tiempo agotado ocultaría que el
    /// proveedor lo rechazó: se devuelve el <c>429</c>. Dos esperas así caben en el plazo de los clientes que la usan
    /// (30 s por intento, 60 s en total); con un plazo más corto hay que bajarla.
    /// </summary>
    private static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(5);

    public static void Restringir(HttpRetryStrategyOptions reintento)
    {
        var esTransitorio = reintento.ShouldHandle;
        reintento.ShouldHandle = async argumentos =>
            await esTransitorio(argumentos).ConfigureAwait(false) &&
            (PuedeRepetirse(argumentos.Context.GetRequestMessage()) || NoLlegoAProcesarse(argumentos.Outcome));
    }

    // PATCH y DELETE fijan un estado (caducidad de una suscripción, borrado): repetirlos no duplica.
    private static bool PuedeRepetirse(HttpRequestMessage? peticion) =>
        peticion is not null &&
        (peticion.Method != HttpMethod.Post ||
         string.Equals(peticion.RequestUri?.Host, HostDeTokens, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// El <c>429</c> rechaza la petición sin procesarla, y con
    /// <see cref="FalloAntesDeEnviar"/> no se envió nada. Un 5xx, un 408, un
    /// timeout o una conexión cortada a medias no dicen si el envío se aceptó.
    /// </summary>
    private static bool NoLlegoAProcesarse(Outcome<HttpResponseMessage> resultado) =>
        (resultado.Result is { StatusCode: HttpStatusCode.TooManyRequests } rechazo && EsperaPedida(rechazo) <= EsperaMaxima) ||
        (resultado.Exception is HttpRequestException fallo && FalloAntesDeEnviar(fallo));

    private static TimeSpan EsperaPedida(HttpResponseMessage respuesta) =>
        respuesta.Headers.RetryAfter is { } espera
            ? espera.Delta ?? espera.Date - DateTimeOffset.UtcNow ?? TimeSpan.Zero
            : TimeSpan.Zero;

    /// <summary>Un fallo al resolver, conectar o negociar TLS ocurre antes de enviar nada.</summary>
    internal static bool FalloAntesDeEnviar(HttpRequestException fallo) =>
        fallo.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError;

    /// <summary>
    /// Un 408 o un 5xx no dicen si el proveedor aceptó el envío. Cualquier otro
    /// rechazo sí: no salió.
    /// </summary>
    internal static bool EsRespuestaIncierta(HttpStatusCode codigo) =>
        codigo == HttpStatusCode.RequestTimeout || (int)codigo >= 500;
}
