using System.Net;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Integraciones;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// La primera petición de toda respuesta: a quién se responde. El mensaje de origen lo escribió <see cref="Remitente"/> y, salvo que la
/// prueba diga otra cosa, no pide la respuesta en ninguna otra dirección.
/// </summary>
internal static class LecturaDelDestinoGraph
{
    public const string Remitente = "contacto@empresa.example";
    public const string Destinatarios = $$$"""toRecipients":[{"emailAddress":{"address":"{{{Remitente}}}"}}]""";
    public static readonly DestinoRespuesta Destino = new(Remitente);

    public static bool Es(HttpRequestMessage peticion) =>
        peticion.Method == HttpMethod.Get && peticion.RequestUri!.Query.Contains("select=from,replyTo", StringComparison.Ordinal);

    public static string Json(params string?[] responderA) =>
        JsonSerializer.Serialize(new { from = Direccion(Remitente), replyTo = responderA.Select(Direccion) });

    private static object Direccion(string? direccion) => new { emailAddress = new { address = direccion } };

    public static HttpResponseMessage Respuesta(params string?[] responderA) =>
        new(HttpStatusCode.OK) { Content = new StringContent(Json(responderA), Encoding.UTF8, "application/json") };
}
