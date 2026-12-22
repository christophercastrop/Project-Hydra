using System.Text.Json;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Extrae solo el código de error de un cuerpo de respuesta de error de
/// Microsoft Graph (<c>{"error":{"code":"...","message":"..."}}</c>) o de
/// Entra ID (<c>{"error":"invalid_grant","error_description":"..."}</c>)
/// — nunca el mensaje completo ni el cuerpo crudo. El mensaje de error de un
/// proveedor externo no está bajo control de Hydra: puede repetir
/// direcciones de correo, identificadores u otros fragmentos de la petición
/// que lo provocó (auditoría módulo 6). Los logs de aplicación no son un
/// canal protegido ni de retención corta, así que solo el código —diseñado
/// por Microsoft para ser estable y no sensible— se considera seguro de
/// persistir ahí. Y como el cuerpo puede no ser de Microsoft, solo se admite
/// lo que tiene forma de código (Graph) o es un código conocido (Entra).
/// Nunca lanza: quien llama decide su resultado después de pedir el código.
/// </summary>
internal static class CodigoErrorGraph
{
    // Los del punto de conexión de tokens. Es una lista cerrada, así que una forma parecida no basta para llegar al log.
    private static readonly HashSet<string> CodigosDeEntra = new(StringComparer.Ordinal)
    {
        "access_denied", "consent_required", "interaction_required", "invalid_client", "invalid_grant",
        "invalid_request", "invalid_resource", "invalid_scope", "login_required", "server_error",
        "temporarily_unavailable", "unauthorized_client", "unsupported_grant_type",
    };

    public static string Extraer(string cuerpoJson)
    {
        try
        {
            using var documento = JsonDocument.Parse(cuerpoJson);
            if (documento.RootElement.ValueKind == JsonValueKind.Object &&
                documento.RootElement.TryGetProperty("error", out var error))
            {
                var codigo = error.ValueKind switch
                {
                    JsonValueKind.Object when error.TryGetProperty("code", out var deGraph)
                        && deGraph.ValueKind == JsonValueKind.String
                        && deGraph.GetString() is { } texto && TieneFormaDeCodigo(texto) => texto,
                    JsonValueKind.String when error.GetString() is { } deEntra
                        && CodigosDeEntra.Contains(deEntra) => deEntra,
                    _ => null,
                };
                if (codigo is not null)
                    return codigo;
            }
        }
        // InvalidOperationException: un texto con un escape que no es UTF-16 válido.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Cuerpo no es JSON (p. ej. HTML de un proxy/gateway intermedio)
            // — se informa como desconocido en vez de propagar el cuerpo crudo.
        }

        return "desconocido";
    }

    // Una frase, un correo o un teléfono no la tienen.
    private static bool TieneFormaDeCodigo(string texto) =>
        texto is { Length: > 0 and <= 128 } && char.IsAsciiLetter(texto[0])
        && texto.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
