using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.Timeout;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Adaptador concreto de WhatsApp Cloud API (graph.facebook.com). A
/// diferencia de <see cref="Microsoft365GraphClient"/> no hay flujo OAuth:
/// cada llamada lleva el System User token de larga duración de la línea
/// (LineaWhatsApp.TokenAcceso), que el administrador pega al dar de alta la
/// línea y solo cambia cuando lo rota a mano en Meta.
/// </summary>
public class WhatsAppCloudApiClient(
    HttpClient httpClient,
    IOptions<WhatsAppCloudApiOptions> opciones,
    ILogger<WhatsAppCloudApiClient> logger,
    TimeProvider? reloj = null) : IWhatsAppCloudApiClient
{
    private const string BaseGraphMeta = "https://graph.facebook.com";

    private readonly TimeProvider _reloj = reloj ?? TimeProvider.System;

    /// <summary>
    /// Meta no respondió dentro del plazo al descargar un adjunto. En un envío el resultado es
    /// <see cref="EnvioIncierto"/>.
    /// </summary>
    private static readonly Error ErrorTiempoAgotado =
        Error.Crear(CodigosErrorWhatsApp.TiempoAgotado, "Meta no respondió a tiempo.");

    /// <summary>
    /// Hosts propios de Meta bajo los que puede llegar la URL de lookaside
    /// del salto 2 de <see cref="DescargarMediaAsync"/> (auditoría módulo 6):
    /// esa URL sale de un campo JSON de la respuesta de metadatos, no de una
    /// constante — sin esta comprobación, un metadato inesperado convertiría
    /// el cliente en un SSRF que además manda el Bearer token a quien sea.
    /// </summary>
    private static readonly string[] HostsPermitidosMedia =
        [".fbsbx.com", ".facebook.com", ".fbcdn.net", ".cdninstagram.com", ".whatsapp.net"];

    /// <summary>
    /// Manejador primario del cliente HTTP: sin seguimiento automático de
    /// redirecciones (S-C-3), defensa en profundidad. La comprobación de host de
    /// <see cref="EsHostDeMediaPermitido"/> solo cubre la URL que devuelve
    /// Meta; si el HttpClient siguiera un 3xx, la petición iría a un destino que
    /// nadie ha validado. Una respuesta 3xx llega al código como respuesta no
    /// exitosa y se trata como error controlado (ver
    /// <see cref="DescargarMediaAsync"/>). Sin cookies, como el manejador por
    /// defecto de IHttpClientFactory: este cliente lo comparten todas las líneas.
    /// </summary>
    public static SocketsHttpHandler CrearManejadorSinRedirecciones() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // Mismo reciclado de conexiones (DNS) que aplica IHttpClientFactory
        // a su manejador por defecto.
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };

    public IReadOnlyList<string> ExtraerPhoneNumberIds(string payloadJson)
    {
        var resultado = new List<string>();

        try
        {
            using var documento = JsonDocument.Parse(payloadJson);
            foreach (var value in EnumerarValues(documento))
            {
                if (value.TryGetProperty("metadata", out var metadata) &&
                    metadata.TryGetProperty("phone_number_id", out var pni) &&
                    pni.GetString() is { Length: > 0 } id &&
                    !resultado.Contains(id))
                {
                    resultado.Add(id);
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning("El cuerpo del webhook de WhatsApp no es JSON válido y se descarta. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }

        return resultado;
    }

    public IReadOnlyList<FragmentoWebhookWhatsAppDto> ParticionarPorPhoneNumberId(string payloadJson)
    {
        var fragmentos = new List<FragmentoWebhookWhatsAppDto>();

        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(payloadJson);
        }
        catch (JsonException ex)
        {
            logger.LogWarning("El cuerpo del webhook de WhatsApp no es JSON válido y se descarta. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return fragmentos;
        }

        using var _ = documento;
        if (!documento.RootElement.TryGetProperty("entry", out var entradas) || entradas.ValueKind != JsonValueKind.Array)
            return fragmentos;

        foreach (var phoneNumberId in ExtraerPhoneNumberIds(payloadJson))
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var propiedad in documento.RootElement.EnumerateObject())
                {
                    if (!propiedad.NameEquals("entry"))
                    {
                        writer.WritePropertyName(propiedad.Name);
                        propiedad.Value.WriteTo(writer);
                        continue;
                    }

                    writer.WritePropertyName("entry");
                    writer.WriteStartArray();
                    foreach (var entrada in entradas.EnumerateArray())
                    {
                        if (!entrada.TryGetProperty("changes", out var cambios) || cambios.ValueKind != JsonValueKind.Array)
                            continue;

                        var cambiosDeLaLinea = cambios.EnumerateArray()
                            .Where(cambio => EsCambioDeLaLinea(cambio, phoneNumberId))
                            .ToList();
                        if (cambiosDeLaLinea.Count == 0)
                            continue;

                        writer.WriteStartObject();
                        foreach (var propiedadEntrada in entrada.EnumerateObject())
                        {
                            if (propiedadEntrada.NameEquals("changes"))
                            {
                                writer.WritePropertyName("changes");
                                writer.WriteStartArray();
                                foreach (var cambio in cambiosDeLaLinea)
                                    cambio.WriteTo(writer);
                                writer.WriteEndArray();
                                continue;
                            }

                            writer.WritePropertyName(propiedadEntrada.Name);
                            propiedadEntrada.Value.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }

            fragmentos.Add(new FragmentoWebhookWhatsAppDto(phoneNumberId, Encoding.UTF8.GetString(buffer.ToArray())));
        }

        return fragmentos;
    }

    private static bool EsCambioDeLaLinea(JsonElement cambio, string phoneNumberId) =>
        cambio.TryGetProperty("value", out var value) &&
        value.TryGetProperty("metadata", out var metadata) &&
        metadata.TryGetProperty("phone_number_id", out var pni) &&
        pni.GetString() == phoneNumberId;

    public NotificacionWhatsAppDto ExtraerNotificacion(string payloadJson, string phoneNumberId)
    {
        var mensajes = new List<MensajeEntranteWhatsAppDto>();
        var estados = new List<EstadoMensajeWhatsAppDto>();

        using var documento = JsonDocument.Parse(payloadJson);
        foreach (var value in EnumerarValues(documento))
        {
            if (!value.TryGetProperty("metadata", out var metadata) ||
                metadata.TryGetProperty("phone_number_id", out var pni) is false ||
                pni.GetString() != phoneNumberId)
            {
                continue;
            }

            var nombresPerfil = ExtraerNombresPerfil(value);

            if (value.TryGetProperty("messages", out var listaMensajes) && listaMensajes.ValueKind == JsonValueKind.Array)
            {
                foreach (var mensaje in listaMensajes.EnumerateArray())
                {
                    var dto = MapearMensaje(mensaje, nombresPerfil);
                    if (dto is not null) mensajes.Add(dto);
                }
            }

            if (value.TryGetProperty("statuses", out var listaEstados) && listaEstados.ValueKind == JsonValueKind.Array)
            {
                foreach (var estado in listaEstados.EnumerateArray())
                {
                    var wamid = estado.TryGetProperty("id", out var idEstado) ? idEstado.GetString() : null;
                    var literal = estado.TryGetProperty("status", out var st) ? st.GetString() : null;
                    if (wamid is null || literal is null) continue;

                    string? error = null;
                    if (estado.TryGetProperty("errors", out var errores) && errores.ValueKind == JsonValueKind.Array)
                    {
                        var primero = errores.EnumerateArray().FirstOrDefault();
                        if (primero.ValueKind == JsonValueKind.Object)
                            error = primero.TryGetProperty("title", out var titulo) ? titulo.GetString() : null;
                    }

                    estados.Add(new EstadoMensajeWhatsAppDto(wamid, literal, error));
                }
            }
        }

        return new NotificacionWhatsAppDto(phoneNumberId, mensajes, estados);
    }

    public async Task<Result<string?>> EnviarTextoAsync(
        string tokenAcceso, string phoneNumberId, string telefonoDestino, string texto, CancellationToken cancellationToken)
    {
        var url = $"{BaseGraphMeta}/{opciones.Value.VersionApi}/{phoneNumberId}/messages";
        using var peticion = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new
            {
                messaging_product = "whatsapp",
                recipient_type = "individual",
                to = telefonoDestino,
                type = "text",
                text = new { preview_url = false, body = texto },
            }),
        };
        peticion.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenAcceso);

        // Desde aquí no se atiende a la cancelación: cortada a medias no se sabría si salió, y la acota el plazo HTTP.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(
                peticion, _reloj, CancellationToken.None, leerCuerpoDeExito: false);
            if (!respuesta.IsSuccessStatusCode)
            {
                var (codigo, subcodigo, tipo, idTraza) = await DiagnosticoErrorMetaAsync(respuesta.Content, CancellationToken.None);
                logger.LogError(
                    "Meta devolvió {StatusCode} al enviar WhatsApp por la línea {PhoneNumberId} (código {CodigoMeta}, subcódigo {SubcodigoMeta}, tipo {TipoMeta}, fbtrace_id {FbtraceId}).",
                    (int)respuesta.StatusCode, phoneNumberId, codigo, subcodigo, tipo, idTraza);
                return Result.Fallo<string?>(ReintentoSinRepetirEnvios.EsRespuestaIncierta(respuesta.StatusCode)
                    ? EnvioIncierto.WhatsApp
                    : Error.Crear("Integraciones.WhatsApp.ErrorEnvio", "No pudimos enviar el mensaje de WhatsApp."));
            }

            // Meta ya lo aceptó: sin identificador sigue enviado. Darlo por fallido invitaría a mandarlo otra vez.
            var wamid = await LeerWamidAsync(respuesta.Content, CancellationToken.None);
            if (wamid is null)
                logger.LogWarning(
                    "Meta aceptó un WhatsApp por la línea {PhoneNumberId}, pero no se pudo leer su identificador: no se podrá seguir su entrega.",
                    phoneNumberId);
            return Result.Exito(wamid);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al enviar WhatsApp por la línea {PhoneNumberId}. {Diagnostico}",
                phoneNumberId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string?>(ReintentoSinRepetirEnvios.FalloAntesDeEnviar(ex)
                ? Error.Crear(CodigosErrorWhatsApp.ErrorRed, "No pudimos conectar con Meta.")
                : EnvioIncierto.WhatsApp);
        }
        // Aquí no se atiende a ningún token: cualquier cancelación viene del transporte, y el mensaje pudo salir.
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutRejectedException)
        {
            logger.LogError("Meta no respondió a tiempo al enviar WhatsApp por la línea {PhoneNumberId}: no se sabe si salió. {Diagnostico}",
                phoneNumberId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string?>(EnvioIncierto.WhatsApp);
        }
    }

    /// <summary>La respuesta de Meta a un envío no llega a 1 KB.</summary>
    private const long MaximoBytesDeEnvioAceptado = 64 * 1024;

    /// <summary>
    /// El identificador de un envío aceptado (messages[0].id), o null si el cuerpo no llega entero, no lo trae o trae uno
    /// que no se puede guardar en el Mensaje.
    /// </summary>
    private async Task<string?> LeerWamidAsync(HttpContent contenido, CancellationToken cancellationToken)
    {
        try
        {
            ReadOnlyMemory<byte> cuerpo = await contenido.LeerConPlazoAsync(MaximoBytesDeEnvioAceptado, _reloj, cancellationToken);
            // Analizado como bytes, JsonDocument no admite el preámbulo UTF-8.
            if (cuerpo.Span.StartsWith(Encoding.UTF8.Preamble))
                cuerpo = cuerpo[Encoding.UTF8.Preamble.Length..];
            using var documento = JsonDocument.Parse(cuerpo);
            return documento.RootElement.ValueKind == JsonValueKind.Object &&
                   documento.RootElement.TryGetProperty("messages", out var mensajes) &&
                   mensajes.ValueKind == JsonValueKind.Array &&
                   mensajes.GetArrayLength() > 0 &&
                   mensajes[0].ValueKind == JsonValueKind.Object &&
                   mensajes[0].TryGetProperty("id", out var id) &&
                   id.ValueKind == JsonValueKind.String &&
                   id.GetString() is { Length: <= Mensaje.LongitudMaximaMensajeExternoId } wamid &&
                   !string.IsNullOrWhiteSpace(wamid) &&
                   // PostgreSQL no guarda el carácter nulo: el Mensaje fallaría con el envío ya hecho.
                   !wamid.Contains('\0')
                ? wamid
                : null;
        }
        // InvalidOperationException: un texto que no es UTF-8 o UTF-16 válido. Una cancelación que no pidió quien llama
        // tampoco convierte en fallo un envío que Meta ya aceptó.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException
                                   || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested
                                   || TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            return null;
        }
    }

    // Los mensajes de Meta pueden repetir el número o el texto del envío. Solo se leen códigos y tokens de diagnóstico.
    private static async Task<(int? Codigo, int? Subcodigo, string? Tipo, string? IdTraza)> DiagnosticoErrorMetaAsync(
        HttpContent contenido, CancellationToken cancellationToken)
    {
        try
        {
            using var flujo = await contenido.ReadAsStreamAsync(cancellationToken);
            using var documento = await JsonDocument.ParseAsync(flujo, cancellationToken: cancellationToken);
            if (documento.RootElement.ValueKind == JsonValueKind.Object
                && documento.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
                return (CodigoMeta(error, "code"), CodigoMeta(error, "error_subcode"),
                    TokenMeta(error, "type"), TokenMeta(error, "fbtrace_id"));
        }
        // InvalidOperationException: un texto con un escape que no es UTF-16 válido.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Una respuesta de un proxy puede no ser JSON. En ese caso basta con el estado HTTP.
        }

        return (null, null, null, null);
    }

    private static int? CodigoMeta(JsonElement error, string campo) =>
        error.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.Number
        && valor.TryGetInt32(out var codigo) ? codigo : null;

    private static string? TokenMeta(JsonElement error, string campo) =>
        error.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.String
        && valor.GetString() is { Length: > 0 and <= 128 } token && char.IsAsciiLetter(token[0])
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? token
            : null;

    public async Task<Result<MediaDescargadoWhatsAppDto>> DescargarMediaAsync(
        string tokenAcceso, string mediaId, CancellationToken cancellationToken)
    {
        try
        {
            // Salto 1: metadatos del media → URL efímera (~5 min) de lookaside.
            using var peticionMeta = new HttpRequestMessage(
                HttpMethod.Get, $"{BaseGraphMeta}/{opciones.Value.VersionApi}/{mediaId}");
            peticionMeta.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenAcceso);

            using var respuestaMeta = await httpClient.EnviarConPlazoDeCuerpoAsync(peticionMeta, _reloj, cancellationToken);
            if (!respuestaMeta.IsSuccessStatusCode)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(ErrorDeDescarga(
                    respuestaMeta.StatusCode, "No pudimos localizar el archivo adjunto en Meta."));

            using var metadatos = JsonDocument.Parse(await respuestaMeta.Content.ReadAsStringAsync(cancellationToken));
            var urlEfimera = metadatos.RootElement.TryGetProperty("url", out var url) ? url.GetString() : null;
            var tipoContenido = metadatos.RootElement.TryGetProperty("mime_type", out var mime)
                ? mime.GetString()
                : null;
            long? tamanoDeclarado = null;
            if (metadatos.RootElement.TryGetProperty("file_size", out var tamano))
            {
                if (tamano.ValueKind != JsonValueKind.Number || !tamano.TryGetInt64(out var bytes) || bytes < 0)
                    return Result.Fallo<MediaDescargadoWhatsAppDto>(MediaIncompleto);
                tamanoDeclarado = bytes;
            }
            if (tamanoDeclarado > LimitesMediaWhatsApp.TamanoMaximoBytes)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                    "Integraciones.WhatsApp.MediaDemasiadoGrande", "El adjunto supera el tamaño máximo admitido."));
            if (string.IsNullOrWhiteSpace(urlEfimera))
                return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                    "Integraciones.WhatsApp.ErrorMedia", "Meta no devolvió la URL del adjunto."));

            if (!EsHostDeMediaPermitido(urlEfimera))
            {
                logger.LogError("Meta devolvió una URL de media con un host no permitido para {MediaId}.", mediaId);
                return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                    "Integraciones.WhatsApp.ErrorMedia", "No pudimos descargar el archivo adjunto de Meta."));
            }

            // Salto 2: la URL de lookaside exige el mismo Bearer.
            using var peticionBinario = new HttpRequestMessage(HttpMethod.Get, urlEfimera);
            peticionBinario.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenAcceso);

            using var respuestaBinario = await httpClient.EnviarConPlazoDeCuerpoAsync(
                peticionBinario, _reloj, cancellationToken, leerCuerpoDeExito: false);
            if ((int)respuestaBinario.StatusCode is >= 300 and < 400)
            {
                // Redirección no seguida (ver CrearManejadorSinRedirecciones): el
                // destino no pasó por EsHostDeMediaPermitido. Solo el código, nunca
                // el Location ni la URL (llevan identificadores de media).
                logger.LogWarning(
                    "Meta respondió con una redirección ({Codigo}) al descargar el media {MediaId}; no se sigue.",
                    (int)respuestaBinario.StatusCode, mediaId);
                return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                    "Integraciones.WhatsApp.ErrorMedia", "No pudimos descargar el archivo adjunto de Meta."));
            }

            if (!respuestaBinario.IsSuccessStatusCode)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(ErrorDeDescarga(
                    respuestaBinario.StatusCode, "No pudimos descargar el archivo adjunto de Meta."));

            if (respuestaBinario.StatusCode != HttpStatusCode.OK || respuestaBinario.Content.Headers.ContentRange is not null)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(MediaIncompleto);

            // El file_size de los metadatos ya se comprobó arriba, pero es un
            // dato declarado por Meta, no una garantía sobre los bytes reales
            // — se vuelve a acotar mientras se copia, en vez de confiar solo
            // en el metadato (auditoría módulo 6).
            var contenido = await respuestaBinario.Content.LeerConPlazoAsync(
                LimitesMediaWhatsApp.TamanoMaximoBytes, _reloj, cancellationToken);
            if (contenido is null)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                    "Integraciones.WhatsApp.MediaDemasiadoGrande", "El adjunto supera el tamaño máximo admitido."));

            if (tamanoDeclarado.HasValue && contenido.LongLength != tamanoDeclarado.Value)
                return Result.Fallo<MediaDescargadoWhatsAppDto>(MediaIncompleto);

            return Result.Exito(new MediaDescargadoWhatsAppDto(
                contenido, tipoContenido ?? "application/octet-stream"));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al descargar el adjunto {MediaId} de Meta. {Diagnostico}",
                mediaId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MediaDescargadoWhatsAppDto>(Error.Crear(
                CodigosErrorWhatsApp.ErrorRed, "No pudimos conectar con Meta."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Meta no respondió a tiempo al descargar el adjunto {MediaId}. {Diagnostico}",
                mediaId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MediaDescargadoWhatsAppDto>(ErrorTiempoAgotado);
        }
    }

    private static readonly Error MediaIncompleto = Error.Crear(
        CodigosErrorWhatsApp.Transitorio, "Meta devolvió el adjunto incompleto.");

    private static Error ErrorDeDescarga(HttpStatusCode estado, string mensaje) =>
        estado is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)estado is >= 500 and < 600
            ? Error.Crear(CodigosErrorWhatsApp.Transitorio, mensaje)
            : Error.Crear("Integraciones.WhatsApp.ErrorMedia", mensaje);

    /// <summary>HTTPS y host propio de Meta (por sufijo, ver <see cref="HostsPermitidosMedia"/>) — nunca se sigue una URL de otro origen con el Bearer token de la línea.</summary>
    private static bool EsHostDeMediaPermitido(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        HostsPermitidosMedia.Any(sufijo => uri.Host.EndsWith(sufijo, StringComparison.OrdinalIgnoreCase));

    /// <summary>entry[].changes[].value de una notificación — el sobre común de todos los webhooks de Meta.</summary>
    private static IEnumerable<JsonElement> EnumerarValues(JsonDocument documento)
    {
        if (!documento.RootElement.TryGetProperty("entry", out var entradas) ||
            entradas.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var entrada in entradas.EnumerateArray())
        {
            if (!entrada.TryGetProperty("changes", out var cambios) || cambios.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var cambio in cambios.EnumerateArray())
            {
                if (cambio.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object)
                    yield return value;
            }
        }
    }

    /// <summary>contacts[] trae wa_id → profile.name; los mensajes solo traen el wa_id en "from".</summary>
    private static Dictionary<string, string> ExtraerNombresPerfil(JsonElement value)
    {
        var nombres = new Dictionary<string, string>();

        if (!value.TryGetProperty("contacts", out var contactos) || contactos.ValueKind != JsonValueKind.Array)
            return nombres;

        foreach (var contacto in contactos.EnumerateArray())
        {
            var waId = contacto.TryGetProperty("wa_id", out var id) ? id.GetString() : null;
            var nombre = contacto.TryGetProperty("profile", out var perfil) &&
                         perfil.TryGetProperty("name", out var n)
                ? n.GetString()
                : null;
            if (waId is not null && nombre is not null)
                nombres[waId] = nombre;
        }

        return nombres;
    }

    private static MensajeEntranteWhatsAppDto? MapearMensaje(JsonElement mensaje, Dictionary<string, string> nombresPerfil)
    {
        var wamid = mensaje.TryGetProperty("id", out var id) ? id.GetString() : null;
        var waId = mensaje.TryGetProperty("from", out var from) ? from.GetString() : null;
        var tipo = mensaje.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (wamid is null || waId is null || tipo is null) return null;

        var fechaUtc = mensaje.TryGetProperty("timestamp", out var ts) &&
                       long.TryParse(ts.GetString(), out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
            : DateTime.UtcNow;

        string? texto = null, mediaId = null, nombreArchivo = null, tipoContenido = null;

        switch (tipo)
        {
            case "text":
                texto = mensaje.TryGetProperty("text", out var cuerpoTexto) &&
                        cuerpoTexto.TryGetProperty("body", out var body)
                    ? body.GetString()
                    : null;
                break;
            case "image" or "document":
                if (mensaje.TryGetProperty(tipo, out var media))
                {
                    mediaId = media.TryGetProperty("id", out var mid) ? mid.GetString() : null;
                    tipoContenido = media.TryGetProperty("mime_type", out var mime) ? mime.GetString() : null;
                    nombreArchivo = media.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
                    texto = media.TryGetProperty("caption", out var caption) ? caption.GetString() : null;
                }
                break;
        }

        // wa_id llega sin el prefijo + (34686543364) — se normaliza a E.164.
        var telefono = waId.StartsWith('+') ? waId : $"+{waId}";
        nombresPerfil.TryGetValue(waId, out var nombrePerfil);

        return new MensajeEntranteWhatsAppDto(
            wamid, telefono, nombrePerfil, tipo, texto, mediaId, nombreArchivo, tipoContenido, fechaUtc);
    }
}
