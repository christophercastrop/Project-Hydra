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
/// persistir ahí.
/// Nunca lanza: quien llama decide su resultado después de pedir el código.
/// </summary>
internal static class CodigoErrorGraph
{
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
                        && deGraph.ValueKind == JsonValueKind.String => deGraph.GetString(),
                    // El texto de «error» solo vale si tiene forma de código: una frase de un intermediario no va al log.
                    JsonValueKind.String when error.GetString() is { Length: <= 128 } deEntra
                        && deEntra.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') => deEntra,
                    _ => null,
                };
                if (codigo is { Length: > 0 })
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
}
