using CaeManager.Application.Common;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Integraciones;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.AsistenteIa;

/// <summary>
/// Lectura por IA de documentos PDF de Empresa (ITA, RNT/TC2, y cualquier
/// otro tipo de documento con lectura IA activa) para extraer el listado de
/// trabajadores dados de alta — ver DeteccionTrabajadoresService, que la
/// usa para detectar altas/bajas de personal (Fase 36). Reutiliza
/// <see cref="AnthropicOptions"/> (misma ApiKey/modelo que el asistente de
/// chat): sin ApiKey configurada, queda inerte igual que
/// AnthropicAsistenteIaService — la subida del documento sigue funcionando,
/// solo sin detección automática. El PDF se envía como bloque de contenido
/// "document" (soportado nativamente por los modelos Claude actuales, sin
/// necesidad de convertirlo a imágenes por página).
/// </summary>
public class AnthropicExtraccionTrabajadoresIaService(
    HttpClient httpClient,
    IOptions<AnthropicOptions> opciones,
    ILogger<AnthropicExtraccionTrabajadoresIaService> logger,
    TimeProvider? reloj = null) : IExtraccionTrabajadoresIaService, ILecturaDeTrabajadoresDePago
{
    private const string CodigoProveedor = AnthropicDocumentAIProvider.CodigoProveedor;

    private const string SystemPrompt =
        """
        Eres un sistema de extracción de datos, no un asistente conversacional.

        Se te proporciona un documento oficial español de Seguridad Social
        (por ejemplo un ITA — Informe de Trabajadores en Alta, o un RNT/TC2 —
        Relación Nominal de Trabajadores) que contiene un listado de
        trabajadores dados de alta en una empresa.

        Tu única tarea es extraer ese listado y devolverlo en formato JSON
        estricto, sin ningún texto adicional, sin explicaciones, sin bloques
        de código markdown — solo el array JSON.

        Formato exacto de salida (un array JSON, nada más):
        [{"nombre": "...", "apellidos": "...", "dni": "..."}]

        Reglas:
        - nombre y apellidos: tal como aparecen en el documento.
        - dni: el número de DNI/NIE tal como aparece, sin espacios, en mayúsculas.
        - Si el documento no contiene ningún trabajador identificable, devuelve un array vacío: []
        - No inventes datos que no estén en el documento.
        - No incluyas ningún trabajador cuyo DNI no puedas leer con certeza razonable.
        """ + PromptDocumental.ReglasDeAislamientoArchivoAdjunto;

    /// <summary>Solo el resultado, para quien mide el modelo. La aplicación usa <see cref="LeerAsync"/>, que trae el coste.</summary>
    public async Task<Result<IReadOnlyList<TrabajadorExtraidoDto>>> ExtraerAsync(
        byte[] contenidoPdf, CancellationToken cancellationToken = default, Guid? documentoId = null) =>
        (await LeerAsync(contenidoPdf, cancellationToken)).Resultado;

    public async Task<LecturaDeTrabajadoresDePago> LeerAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default)
    {
        var config = opciones.Value;

        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return Fallida(Error.Crear(
                "ExtraccionTrabajadores.NoConfigurado", "La lectura automática por IA no está disponible ahora mismo."));
        }

        var solicitud = new SolicitudAnthropic(
            config.Para(RutasAnthropic.Trabajadores).Modelo,
            config.MaxTokensRespuesta,
            ConfiguracionSalidaAnthropic.De(config.Para(RutasAnthropic.Trabajadores).Esfuerzo),
            SystemPrompt,
            [
                new MensajeAnthropic("user",
                [
                    new BloqueContenido("document", new FuenteDocumento("base64", "application/pdf", Convert.ToBase64String(contenidoPdf)), null),
                    new BloqueContenido("text", null, "Extrae el listado de trabajadores de este documento, siguiendo exactamente el formato indicado.")
                ])
            ]);

        using var peticion = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(solicitud)
        };
        peticion.Headers.Add("x-api-key", config.ApiKey);
        peticion.Headers.Add("anthropic-version", "2023-06-01");

        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(
                peticion, reloj ?? TimeProvider.System, cancellationToken, plazo: PlazosAnthropic.Trabajadores);

            if (!respuesta.IsSuccessStatusCode)
            {
                logger.LogError(
                    "La API de Anthropic devolvió {StatusCode} al extraer trabajadores ({Correlacion}).", (int)respuesta.StatusCode, CorrelacionRespuestaIa.Describir(respuesta));

                return Fallida(Error.Crear(
                    "ExtraccionTrabajadores" + RespuestaHttpAnthropic.SufijoDeError(respuesta.StatusCode), "No pudimos leer el documento automáticamente."));
            }

            var cuerpo = await respuesta.Content.LeerJsonAsync<RespuestaAnthropic>(cancellationToken);

            if (ParadaRespuestaAnthropic.EsIncompleta(cuerpo?.StopReason))
            {
                logger.LogWarning(
                    "La API de Anthropic no completó la extracción de trabajadores ({Correlacion}). Motivo de parada {MotivoParada}.",
                    CorrelacionRespuestaIa.Describir(respuesta), ParadaRespuestaAnthropic.ParaRegistro(cuerpo?.StopReason));

                return Fallida(Error.Crear(
                    "ExtraccionTrabajadores.RespuestaIncompleta", "No pudimos leer el documento automáticamente."), cuerpo, respuesta);
            }

            var texto = cuerpo?.Content?.FirstOrDefault(c => c?.Type == "text")?.Text;

            if (string.IsNullOrWhiteSpace(texto))
            {
                return Fallida(Error.Crear(
                    "ExtraccionTrabajadores.RespuestaVacia", "No pudimos leer el documento automáticamente."), cuerpo, respuesta);
            }

            return Leida(ParsearListado(texto), cuerpo, respuesta);
        }
        catch (Exception ex) when (RespuestaHttpAnthropic.EsTiempoAgotado(ex, cancellationToken))
        {
            logger.LogWarning(
                "Tiempo agotado al extraer trabajadores con la API de Anthropic (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Fallida(Error.Crear(
                "ExtraccionTrabajadores" + RespuestaHttpAnthropic.SufijoDeError(ex), "No pudimos leer el documento automáticamente."));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                "Respuesta ilegible de la API de Anthropic al extraer trabajadores (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Fallida(Error.Crear(
                "ExtraccionTrabajadores.RespuestaInvalida", "No pudimos leer el documento automáticamente."));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(
                "Fallo de red al contactar la API de Anthropic para extracción de trabajadores (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Fallida(Error.Crear(
                "ExtraccionTrabajadores.ErrorRed", "No pudimos leer el documento automáticamente."));
        }
    }

    /// <summary>Con respuesta, el coste es de los tokens que declara, sirviera o no.</summary>
    private LecturaDeTrabajadoresDePago Leida(
        Result<IReadOnlyList<TrabajadorExtraidoDto>> resultado, RespuestaAnthropic? cuerpo, HttpResponseMessage respuesta) =>
        new(resultado, CodigoProveedor,
            cuerpo?.Usage is { } uso ? opciones.Value.CosteEstimado(uso.TokensEntrada, uso.TokensSalida) : null,
            cuerpo?.Model, CorrelacionRespuestaIa.Describir(respuesta));

    private LecturaDeTrabajadoresDePago Fallida(Error error, RespuestaAnthropic? cuerpo, HttpResponseMessage respuesta) =>
        Leida(Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(error), cuerpo, respuesta);

    private static LecturaDeTrabajadoresDePago Fallida(Error error) =>
        new(Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(error), CodigoProveedor);

    /// <summary>
    /// El modelo, pese a la instrucción, a veces envuelve el JSON en un
    /// bloque de código markdown — se busca el primer '[' y el último ']'
    /// como red de seguridad antes de intentar deserializar.
    /// </summary>
    private Result<IReadOnlyList<TrabajadorExtraidoDto>> ParsearListado(string texto)
    {
        var inicio = texto.IndexOf('[');
        var fin = texto.LastIndexOf(']');

        if (inicio < 0 || fin < inicio)
        {
            logger.LogWarning("La respuesta de extracción de trabajadores no contenía un array JSON reconocible.");
            return Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(Error.Crear(
                "ExtraccionTrabajadores.RespuestaInvalida", "No pudimos interpretar el resultado de la lectura automática."));
        }

        var json = texto[inicio..(fin + 1)];

        try
        {
            var extraidos = JsonSerializer.Deserialize<List<TrabajadorExtraidoJson>>(json, JsonOpciones) ?? [];

            // Saltarse el nulo daría por completa una lista a la que puede faltarle gente.
            if (extraidos.Any(e => e is null))
                throw new JsonException("La lista de trabajadores tiene un elemento nulo.");

            IReadOnlyList<TrabajadorExtraidoDto> resultado = extraidos
                .Where(e => !string.IsNullOrWhiteSpace(e.Dni))
                .Select(e => new TrabajadorExtraidoDto(e.Nombre ?? string.Empty, e.Apellidos ?? string.Empty, e.Dni!.Trim()))
                .ToList();

            return Result.Exito(resultado);
        }
        catch (JsonException ex)
        {
            var error = Error.Crear(
                "ExtraccionTrabajadores.RespuestaInvalida", "No pudimos interpretar el resultado de la lectura automática.");
            logger.LogWarning(
                "No se pudo deserializar el resultado de la extracción de trabajadores. {CodigoError}. {Diagnostico}",
                error.Codigo, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(error);
        }
    }

    private static readonly JsonSerializerOptions JsonOpciones = new(JsonSerializerDefaults.Web);

    private sealed record TrabajadorExtraidoJson(string? Nombre, string? Apellidos, string? Dni);

    private sealed record SolicitudAnthropic(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("output_config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfiguracionSalidaAnthropic? OutputConfig,
        [property: JsonPropertyName("system")] string System,
        [property: JsonPropertyName("messages")] IReadOnlyList<MensajeAnthropic> Messages);

    private sealed record MensajeAnthropic(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] IReadOnlyList<BloqueContenido> Content);

    // Un bloque lleva `source` (documento o imagen) o `text`, nunca los dos. El que no aplica se
    // omite: la API rechaza con 400 un miembro que no es del tipo del bloque, aunque valga null.
    private sealed record BloqueContenido(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FuenteDocumento? Source,
        [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text);

    private sealed record FuenteDocumento(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("media_type")] string MediaType,
        [property: JsonPropertyName("data")] string Data);

    private sealed record RespuestaAnthropic(
        [property: JsonPropertyName("content")] IReadOnlyList<BloqueContenidoAnthropic?>? Content,
        [property: JsonPropertyName("stop_reason")] string? StopReason = null,
        [property: JsonPropertyName("usage")] UsoAnthropic? Usage = null,
        [property: JsonPropertyName("model")] string? Model = null);

    private sealed record UsoAnthropic(
        [property: JsonPropertyName("input_tokens")] int TokensEntrada,
        [property: JsonPropertyName("output_tokens")] int TokensSalida);

    private sealed record BloqueContenidoAnthropic(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text);
}
