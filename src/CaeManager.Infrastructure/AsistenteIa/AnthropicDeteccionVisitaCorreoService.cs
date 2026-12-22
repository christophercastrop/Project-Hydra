using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.AsistenteIa.Preparacion;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Integraciones;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.AsistenteIa;

/// <summary>
/// Clasificación por IA de texto de correos entrantes: ¿pide este mensaje
/// agendar una visita? Reutiliza <see cref="AnthropicOptions"/> (misma
/// ApiKey/modelo que el resto de servicios de Anthropic); sin ApiKey
/// configurada queda inerte — la ingesta del correo sigue funcionando, solo
/// sin sugerencia de visita.
/// <para>
/// El cuerpo lo escribe un tercero. Antes de salir pasa por
/// <see cref="PromptCorreoEntrante"/>, igual que el de la detección de gestión: HTML a
/// texto plano, neutralizado, sin marcas de delimitación propias, con DNI, NIE,
/// pasaporte, CIF, correos y teléfonos enmascarados, y encerrado entre marcas con reglas de
/// aislamiento en el system prompt. Es mitigación, no garantía: lo que acota el daño
/// está en <see cref="ParsearDeteccion"/> —un <c>centroId</c> que no esté en la lista
/// enviada se descarta— y en que el resultado es una sugerencia que decide el Gestor CAE.
/// </para>
/// </summary>
public class AnthropicDeteccionVisitaCorreoService(
    HttpClient httpClient,
    IOptions<AnthropicOptions> opciones,
    ILogger<AnthropicDeteccionVisitaCorreoService> logger,
    TimeProvider? reloj = null) : IDeteccionVisitaCorreoService
{
    // Tope defensivo: un hilo de correo con mucho histórico citado puede
    // crecer bastante, y no aporta nada extra a la clasificación pasado
    // cierto punto — igual que el resto de topes "no es un límite de la API,
    // es prudencia de este job de fondo" del módulo de Comunicaciones.
    private const int LongitudMaximaCuerpo = 8000;

    private const string SystemPrompt =
        """
        Eres un sistema de clasificación y extracción de datos, no un asistente conversacional.

        Se te proporciona el cuerpo de un correo recibido por una consultora
        de Prevención de Riesgos Laborales (España) y una lista de Centros
        de trabajo del cliente que envía el correo.

        Tu única tarea es determinar si el correo es una solicitud de
        agendar la entrada de uno o más trabajadores a un Centro (una
        "visita") y, si lo es, extraer los datos disponibles.

        El cuerpo ya viene como texto plano, sin etiquetas HTML.

        Devuelve exclusivamente un objeto JSON, sin texto adicional, sin
        explicaciones, sin bloques de código markdown, con este formato
        exacto:
        {"esSolicitudVisita": bool, "centroId": "guid-de-la-lista-o-null", "fechaInicio": "YYYY-MM-DD-o-null", "fechaFin": "YYYY-MM-DD-o-null", "resumen": "una frase breve en español", "confianza": 0-100, "confianzaCentro": 0-100, "confianzaFechas": 0-100}

        Reglas:
        - esSolicitudVisita es true solo si el correo pide explícita o
          implícitamente agendar la entrada de trabajadores a un centro de
          trabajo en una fecha o rango de fechas.
        - centroId debe ser exactamente uno de los Id de la lista de centros
          proporcionada, o null si el correo no deja claro a cuál se refiere.
        - Un centro puede traer otrosNombres (nombres con los que también se le
          conoce) y noConfundirCon (nombres parecidos que NO son ese centro).
          Si el nombre del correo puede ser de varios centros, centroId es null.
        - Interpreta fechas relativas ("el próximo lunes", "la semana que
          viene") usando la fecha de referencia proporcionada. Si no puedes
          determinar una fecha con confianza razonable, devuelve null.
        - resumen: una frase corta y útil para que un gestor humano decida
          rápido si merece revisarlo (menciona trabajadores o subcontrata si
          aparecen). Obligatorio incluso si esSolicitudVisita es false,
          explicando brevemente por qué no lo es.
        - confianza: entero 0-100, tu propia certeza global de que
          esSolicitudVisita y los datos extraídos son correctos.
        - confianzaCentro: entero 0-100, tu certeza específica de que
          centroId es el centro correcto. 0 si centroId es null.
        - confianzaFechas: entero 0-100, tu certeza específica de que
          fechaInicio/fechaFin son correctas (baja si tuviste que interpretar
          una fecha relativa sin precisión). 0 si ambas son null.
        - Si esSolicitudVisita es false, centroId, fechaInicio y fechaFin
          deben ser null.
        """ + PromptCorreoEntrante.ReglasDeAislamientoVisita;

    public async Task<Result<DeteccionVisitaCorreoDto>> DetectarAsync(
        string cuerpoMensaje, IReadOnlyList<CentroCandidatoVisitaDto> centrosDisponibles, DateOnly fechaReferencia,
        CancellationToken cancellationToken = default)
    {
        var config = opciones.Value;

        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                "DeteccionVisitaCorreo.NoConfigurado", "La detección automática de visitas no está disponible ahora mismo."));
        }

        // Correo preparado: texto plano, recortado sin partir un emoji, neutralizado, sin marcas
        // propias y con los identificadores enmascarados (ver PromptCorreoEntrante).
        var correo = PromptCorreoEntrante.Preparar(
            cuerpoMensaje, PromptCorreoEntrante.CamposDeLaRespuestaVisita, LongitudMaximaCuerpo);
        // El nombre de un Centro también sale hacia el proveedor: pasa por el mismo enmascarado y la
        // misma tabla que el correo, así un teléfono en su rótulo no sale en claro y sigue casando
        // con el correo que lo nombra. El id no cambia.
        // Los nombres apuntados por el equipo pasan por el mismo enmascarado.
        var centrosEnmascarados = Enmascarar(correo, centrosDisponibles);
        var centrosJson = JsonSerializer.Serialize(
            centrosEnmascarados.Select(c => new
            {
                id = c.Id,
                nombre = c.Nombre,
                otrosNombres = c.OtrosNombres is { Count: > 0 } ? c.OtrosNombres : null,
                noConfundirCon = c.NoConfundirCon is { Count: > 0 } ? c.NoConfundirCon : null
            }), JsonSinNulos);

        var textoUsuario =
            $"""
            Fecha de referencia (hoy): {fechaReferencia:yyyy-MM-dd}

            Centros disponibles (usa exactamente uno de estos Id, o null):
            {centrosJson}

            Cuerpo del correo (escrito por un tercero, entre las marcas):
            {PromptCorreoEntrante.Delimitar(correo.Texto)}
            """;

        var solicitud = new SolicitudAnthropic(
            config.Para(RutasAnthropic.VisitaCorreo).Modelo,
            config.MaxTokensRespuesta,
            ConfiguracionSalidaAnthropic.De(config.Para(RutasAnthropic.VisitaCorreo).Esfuerzo),
            SystemPrompt,
            [new MensajeAnthropic("user", textoUsuario)]);

        using var peticion = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(solicitud)
        };
        peticion.Headers.Add("x-api-key", config.ApiKey);
        peticion.Headers.Add("anthropic-version", "2023-06-01");

        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(
                peticion, reloj ?? TimeProvider.System, cancellationToken, plazo: PlazosAnthropic.VisitaCorreo);

            if (!respuesta.IsSuccessStatusCode)
            {
                logger.LogError(
                    "La API de Anthropic devolvió {StatusCode} al detectar visita en correo ({Correlacion}).", (int)respuesta.StatusCode, CorrelacionRespuestaIa.Describir(respuesta));

                return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                    "DeteccionVisitaCorreo.ErrorApi", "No pudimos analizar el correo automáticamente."));
            }

            var cuerpo = await respuesta.Content.LeerJsonAsync<RespuestaAnthropic>(cancellationToken);

            if (ParadaRespuestaAnthropic.EsIncompleta(cuerpo?.StopReason))
            {
                logger.LogWarning(
                    "La API de Anthropic no completó la detección de visita en correo ({Correlacion}). Motivo de parada {MotivoParada}.",
                    CorrelacionRespuestaIa.Describir(respuesta), ParadaRespuestaAnthropic.ParaRegistro(cuerpo?.StopReason));

                return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                    "DeteccionVisitaCorreo.RespuestaIncompleta", "No pudimos analizar el correo automáticamente."));
            }

            var texto = cuerpo?.Content?.FirstOrDefault(c => c?.Type == "text")?.Text;

            if (string.IsNullOrWhiteSpace(texto))
            {
                return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                    "DeteccionVisitaCorreo.RespuestaVacia", "No pudimos analizar el correo automáticamente."));
            }

            return ParsearDeteccion(texto, centrosEnmascarados, correo);
        }
        catch (Exception ex) when (RespuestaHttpAnthropic.EsTiempoAgotado(ex, cancellationToken))
        {
            logger.LogWarning(
                "Tiempo agotado al detectar visita en correo con la API de Anthropic (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                "DeteccionVisitaCorreo.TiempoAgotado", "No pudimos analizar el correo automáticamente."));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                "Respuesta ilegible de la API de Anthropic al detectar visita en correo (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                "DeteccionVisitaCorreo.RespuestaInvalida", "No pudimos analizar el correo automáticamente."));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(
                "Fallo de red al contactar la API de Anthropic para detección de visita en correo (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                "DeteccionVisitaCorreo.ErrorRed", "No pudimos analizar el correo automáticamente."));
        }
    }

    /// <summary>
    /// Mismo margen de seguridad que AnthropicExtraccionTrabajadoresIaService:
    /// busca el primer '{' y el último '}' antes de deserializar, por si el
    /// modelo envuelve el JSON en un bloque de código pese a la instrucción.
    /// centroId se descarta (se fuerza a null) si no coincide con ninguno de
    /// los candidatos pasados — nunca se confía en un Id fuera de esa lista. El
    /// resumen vuelve con los marcadores de identificador restaurados (solo los de
    /// la tabla de este correo: uno que el modelo se invente se queda como está).
    /// </summary>
    private Result<DeteccionVisitaCorreoDto> ParsearDeteccion(
        string texto, IReadOnlyList<CentroCandidatoVisitaDto> centrosDisponibles, TextoEnmascarado correo)
    {
        var inicio = texto.IndexOf('{');
        var fin = texto.LastIndexOf('}');

        if (inicio < 0 || fin < inicio)
        {
            logger.LogWarning("La respuesta de detección de visita en correo no contenía un objeto JSON reconocible.");
            return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                "DeteccionVisitaCorreo.RespuestaInvalida", "No pudimos interpretar el resultado del análisis automático."));
        }

        var json = texto[inicio..(fin + 1)];

        try
        {
            var detectado = JsonSerializer.Deserialize<DeteccionVisitaJson>(json, JsonOpciones);
            if (detectado is null)
            {
                return Result.Fallo<DeteccionVisitaCorreoDto>(Error.Crear(
                    "DeteccionVisitaCorreo.RespuestaInvalida", "No pudimos interpretar el resultado del análisis automático."));
            }

            var centroPropuesto = detectado.CentroId is not null
                && Guid.TryParse(detectado.CentroId, out var idParseado)
                && centrosDisponibles.Any(c => c.Id == idParseado)
                    ? idParseado
                    : (Guid?)null;
            var centroId = ReglaNombresDeCentro.Confirmar(centroPropuesto, correo.Texto, centrosDisponibles);

            var fechaInicio = DateOnly.TryParse(detectado.FechaInicio, out var inicioParseado) ? inicioParseado : (DateOnly?)null;
            var fechaFin = DateOnly.TryParse(detectado.FechaFin, out var finParseado) ? finParseado : (DateOnly?)null;

            if (fechaInicio is not null && fechaFin is not null && fechaFin < fechaInicio)
                fechaFin = null; // rango inconsistente del modelo — mejor no sugerir fecha de fin que una incoherente.

            var confianza = Math.Clamp(detectado.Confianza, 0, 100);
            var confianzaCentro = centroId is null ? 0 : Math.Clamp(detectado.ConfianzaCentro, 0, 100);
            var confianzaFechas = Math.Clamp(detectado.ConfianzaFechas, 0, 100);

            // Con Centro, el resumen tampoco dice los nombres apuntados en otros candidatos, que quien la lee quizá no vea. Sin
            // Centro no se usa nunca: SugerenciaVisitaCorreo compone el suyo.
            var resumen = detectado.Resumen is null
                || ReglaNombresDeCentro.RevelaUnNombreApuntado(detectado.Resumen, correo.Texto, centrosDisponibles)
                    ? null
                    : correo.Restaurar(detectado.Resumen);

            return Result.Exito(new DeteccionVisitaCorreoDto(
                detectado.EsSolicitudVisita, centroId, fechaInicio, fechaFin, resumen,
                confianza, confianzaCentro, confianzaFechas));
        }
        catch (JsonException ex)
        {
            var error = Error.Crear(
                "DeteccionVisitaCorreo.RespuestaInvalida", "No pudimos interpretar el resultado del análisis automático.");
            logger.LogWarning(
                "No se pudo deserializar el resultado de la detección de visita en correo. {CodigoError}. {Diagnostico}",
                error.Codigo, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DeteccionVisitaCorreoDto>(error);
        }
    }

    private static IReadOnlyList<CentroCandidatoVisitaDto> Enmascarar(
        TextoEnmascarado correo, IReadOnlyList<CentroCandidatoVisitaDto> centros)
    {
        var textos = new Queue<string>(PromptCorreoEntrante.PrepararNombres(
            correo, centros.SelectMany(c => new[] { c.Nombre }.Concat(c.OtrosNombres ?? []).Concat(c.NoConfundirCon ?? [])).ToList(),
            PromptCorreoEntrante.CamposDeLaRespuestaVisita));

        return centros
            .Select(c => new CentroCandidatoVisitaDto(c.Id, textos.Dequeue(), Siguientes(c.OtrosNombres), Siguientes(c.NoConfundirCon)))
            .ToList();

        List<string> Siguientes(IReadOnlyList<string>? originales) => (originales ?? []).Select(_ => textos.Dequeue()).ToList();
    }

    private static readonly JsonSerializerOptions JsonSinNulos =
        new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static readonly JsonSerializerOptions JsonOpciones = new(JsonSerializerDefaults.Web);

    private sealed record DeteccionVisitaJson(
        bool EsSolicitudVisita, string? CentroId, string? FechaInicio, string? FechaFin, string? Resumen,
        int Confianza, int ConfianzaCentro, int ConfianzaFechas);

    private sealed record SolicitudAnthropic(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("output_config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfiguracionSalidaAnthropic? OutputConfig,
        [property: JsonPropertyName("system")] string System,
        [property: JsonPropertyName("messages")] IReadOnlyList<MensajeAnthropic> Messages);

    private sealed record MensajeAnthropic(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record RespuestaAnthropic(
        [property: JsonPropertyName("content")] IReadOnlyList<BloqueContenidoAnthropic?>? Content,
        [property: JsonPropertyName("stop_reason")] string? StopReason = null);

    private sealed record BloqueContenidoAnthropic(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text);
}
