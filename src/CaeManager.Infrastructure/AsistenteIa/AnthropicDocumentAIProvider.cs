using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Infrastructure.Integraciones;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.AsistenteIa;

/// <summary>Extracción documental y OCR mediante Anthropic; falla de forma controlada sin credencial.</summary>
public class AnthropicDocumentAIProvider(
    HttpClient httpClient,
    IOptions<AnthropicOptions> opciones,
    ILogger<AnthropicDocumentAIProvider> logger,
    TimeProvider? reloj = null) : IDocumentAIProvider
{
    public const string CodigoProveedor = "anthropic";

    public string Codigo => CodigoProveedor;

    public CapacidadesProveedorIa Capacidades => CapacidadesProveedorIa.OcrImagenAEscaneado | CapacidadesProveedorIa.ExtraccionEstructurada;

    /// <summary>Inerte sin credencial: sin ApiKey configurada cada método ya devolvía un Result fallido, pero el router no lo sabía hasta después de haberlo elegido. Ahora no se elige.</summary>
    public bool EstaDisponible => !string.IsNullOrWhiteSpace(opciones.Value.ApiKey);

    private const string SystemPromptOcr =
        """
        Eres un sistema de OCR, no un asistente conversacional. Transcribe
        exactamente el texto que aparece en el documento o imagen, tal cual,
        sin traducir, resumir ni corregir errores. Responde únicamente con
        el texto transcrito, sin explicaciones ni comentarios. Si no
        contiene texto legible, responde con una cadena vacía.
        """;

    private const string SystemPromptEstructurado =
        """
        Eres un especialista en Coordinación de Actividades Empresariales
        (CAE) y Prevención de Riesgos Laborales (PRL) en España, actuando
        como sistema de extracción de datos, no como asistente conversacional.

        Se te proporciona el texto de un documento (ya extraído, digital o
        vía OCR) y el tipo de documento que se espera que sea.

        Tu única tarea es devolver un objeto JSON estricto, sin ningún texto
        adicional, sin explicaciones, sin bloques de código markdown — solo
        el objeto JSON, con exactamente estos campos:

        {"tipoDetectado": "...", "campos": {"fechaEmision": "YYYY-MM-DD" o ausente, "fechaVencimiento": "YYYY-MM-DD" o ausente, "tieneFirma": "true"/"false" o ausente, "nombreDocumento": "..." o ausente, "nombreEmpresa": "..." o ausente, "cifEmpresa": "..." o ausente, "rolEmpresa": "principal"/"subcontratada" o ausente, "nombreTrabajador": "..." o ausente, "documentoIdentidadTrabajador": "..." o ausente, "nombreEmpleador": "..." o ausente, "identificadorFiscalEmpleador": "..." o ausente, "tipoCertificacion": "..." o ausente, "articuloLey": "..." o ausente, "especificoPuestoTrabajo": "true"/"false" o ausente, "nombreDeCampo": "valor", ...}, "esDocumentoCae": true/false, "confianzaGeneral": 0-100, "notasValidacion": "..." o null}

        Reglas:
        - "fechaEmision"/"fechaVencimiento" (si aparecen explícitas, formato
          ISO YYYY-MM-DD) y "tieneFirma" ("true" si detectas una firma
          física/digital/electrónica, "false" si claramente no hay ninguna)
          son campos comunes a casi cualquier documento CAE — inclúyelos
          cuando puedas determinarlos.
        - Si el documento no indica una fecha de vencimiento explícita pero
          sí establece un periodo de vigencia contado desde la fecha de
          emisión (p. ej. "válido por 2 años"), calcula "fechaVencimiento"
          sumando ese periodo a "fechaEmision" — nunca inventes un periodo
          que no esté indicado en el texto.
        - "nombreDocumento": el título o denominación del documento tal
          como aparece en él (p. ej. "Certificado de formación en trabajos
          en altura"), no el nombre de archivo.
        - "nombreEmpresa"/"cifEmpresa": nombre e identificación fiscal de la
          empresa a la que pertenece o que emite el documento, si aparece —
          el CIF si es una sociedad, o el DNI o NIE cuando la empresa es un
          autónomo que trabaja a su propio nombre. Un DNI o NIE va en
          "cifEmpresa" solo si el documento presenta a esa persona como la
          empresa; si aparece como trabajadora, va en
          "documentoIdentidadTrabajador". "rolEmpresa":
          "principal" si el documento identifica a esa empresa como el
          cliente/contratista principal que encarga el trabajo,
          "subcontratada" si la identifica como subcontrata que presta el
          servicio — solo si el documento distingue explícitamente ese rol.
        - "nombreTrabajador"/"documentoIdentidadTrabajador": nombre
          completo y número de documento de identidad (DNI, NIE o
          pasaporte, tal cual aparece, sin normalizar el formato) del
          trabajador al que se refiere el documento, si aplica.
        - "nombreEmpleador"/"identificadorFiscalEmpleador": razón social e
          identificación fiscal de la empresa que el documento presenta
          como empleadora de ese trabajador (la empresa a la que
          pertenece), copiadas tal cual aparecen. No es empleadora la
          entidad que emite, firma o imparte (centro de formación,
          servicio de prevención, servicio médico, mutua, organismo
          público) ni el cliente o contratista principal para el que se
          presta el servicio, salvo que el documento diga que el
          trabajador es su empleado. Si el documento no dice quién es la
          empleadora, omite los dos campos: no la deduzcas. El número
          personal o de identidad del trabajador (por ejemplo, el número
          personal de un A1) nunca va en "identificadorFiscalEmpleador".
        - "tipoCertificacion": solo si el documento es una certificación o
          acreditación de formación (p. ej. "trabajo en altura", "espacios
          confinados", "plataformas elevadoras"), indica de qué tipo.
        - "articuloLey": artículo o normativa concreta (ley, real decreto,
          convenio) que el documento cubre o justifica, si se menciona
          explícitamente.
        - "especificoPuestoTrabajo": "true" si el documento de formación en
          riesgos laborales está redactado específicamente para el puesto
          de trabajo del técnico al que se refiere (no una formación
          genérica), "false" si es genérica o no se puede determinar el
          puesto concreto.
        - Además de los anteriores, "campos" contiene todos los demás
          datos relevantes que puedas extraer con certeza razonable
          (importes, números de referencia, coberturas, etc.), como pares
          clave/valor de texto — usa nombres de campo descriptivos en
          minúscula.
        - No inventes información. Si un dato no puede extraerse con
          certeza, no lo incluyas en "campos" y explica el motivo en
          "notasValidacion".
        - "esDocumentoCae": true si el documento es documentación de
          coordinación de actividades empresariales o de prevención de
          riesgos laborales de una empresa, un trabajador, un vehículo o una
          máquina; false si no lo es (por ejemplo, una imagen de la firma de
          un correo, publicidad o un documento sin relación con la
          coordinación). Decide por el contenido, aunque el tipo esperado
          diga otra cosa.
        - confianzaGeneral: tu nivel de confianza global en esta extracción, 0-100.
        - Responde únicamente con el objeto JSON.
        """;

    public async Task<Result<TextoExtraccionDto>> ExtraerTextoAsync(
        byte[] contenidoArchivo, string nombreArchivo, CancellationToken cancellationToken = default, Action<decimal>? alCobrarSinResultado = null)
    {
        var config = opciones.Value;

        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return Result.Fallo<TextoExtraccionDto>(Error.Crear(
                "DocumentAIProvider.NoConfigurado", "La lectura automática por IA no está disponible ahora mismo."));
        }

        var bloqueArchivo = EsPdf(nombreArchivo)
            ? new BloqueContenido("document", new FuenteArchivo("base64", "application/pdf", Convert.ToBase64String(contenidoArchivo)), null)
            : new BloqueContenido("image", new FuenteArchivo("base64", DetectarTipoImagen(contenidoArchivo), Convert.ToBase64String(contenidoArchivo)), null);

        var solicitud = new SolicitudAnthropic(
            config.Para(RutasAnthropic.Ocr).Modelo,
            config.MaxTokensRespuesta,
            ConfiguracionSalidaAnthropic.De(config.Para(RutasAnthropic.Ocr).Esfuerzo),
            SystemPromptOcr + PromptDocumental.ReglasDeAislamientoTranscripcion,
            [
                new MensajeAnthropic("user",
                [
                    bloqueArchivo,
                    new BloqueContenido("text", null, "Transcribe el texto de este documento.")
                ])
            ]);

        // Una página en blanco no es un fallo: la instrucción pide justo una cadena vacía.
        var respuesta = await EnviarAsync(solicitud, "DocumentAIProvider", cancellationToken, alCobrarSinResultado, admiteTextoVacio: true);
        if (respuesta.EsFallido)
            return Result.Fallo<TextoExtraccionDto>(respuesta.Error);

        var coste = CalcularCoste(respuesta.Valor.TokensEntrada, respuesta.Valor.TokensSalida);
        return Result.Exito(new TextoExtraccionDto(respuesta.Valor.Texto.Trim(), coste, respuesta.Valor.ModeloExacto, respuesta.Valor.RequestId));
    }

    private static bool EsPdf(string nombreArchivo) => nombreArchivo.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<Result<ExtraccionEstructuradaDto>> ExtraerEstructuradoAsync(
        string texto, string tipoEsperado, CancellationToken cancellationToken = default, Action<decimal>? alCobrarSinResultado = null)
    {
        var config = opciones.Value;

        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear(
                "DocumentAIProvider.NoConfigurado", "La extracción automática por IA no está disponible ahora mismo."));
        }

        var solicitud = new SolicitudAnthropic(
            config.Para(RutasAnthropic.ExtraccionEstructurada).Modelo,
            config.MaxTokensRespuesta,
            ConfiguracionSalidaAnthropic.De(config.Para(RutasAnthropic.ExtraccionEstructurada).Esfuerzo),
            SystemPromptEstructurado + PromptDocumental.ReglasDeAislamiento,
            [
                new MensajeAnthropic("user",
                [
                    new BloqueContenido("text", null, PromptDocumental.ConstruirMensajeUsuario(tipoEsperado, texto))
                ])
            ]);

        var respuesta = await EnviarAsync(solicitud, "DocumentAIProvider", cancellationToken, alCobrarSinResultado);
        if (respuesta.EsFallido)
            return Result.Fallo<ExtraccionEstructuradaDto>(respuesta.Error);

        var costeEstimado = CalcularCoste(respuesta.Valor.TokensEntrada, respuesta.Valor.TokensSalida);
        var extraccion = ParsearEstructurado(respuesta.Valor.Texto, costeEstimado, respuesta.Valor.ModeloExacto, respuesta.Valor.RequestId);
        if (extraccion.EsFallido)
            AvisarDelCobro(costeEstimado, alCobrarSinResultado);

        return extraccion;
    }

    /// <summary>Coste orientativo, solo para auditoría (ver Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md § 4.2) — nunca se usa para decidir enrutado.</summary>
    private decimal CalcularCoste(int tokensEntrada, int tokensSalida) => opciones.Value.CosteEstimado(tokensEntrada, tokensSalida);

    /// <summary>Un cero calculado (respuesta sin tokens declarados, tarifa a cero) no prueba que no se cobrara: no se comunica.</summary>
    private static void AvisarDelCobro(decimal coste, Action<decimal>? alCobrarSinResultado)
    {
        if (coste > 0m)
            alCobrarSinResultado?.Invoke(coste);
    }

    private void AvisarDelCobro(RespuestaAnthropic? cuerpo, Action<decimal>? alCobrarSinResultado) =>
        AvisarDelCobro(CalcularCoste(cuerpo?.Usage?.TokensEntrada ?? 0, cuerpo?.Usage?.TokensSalida ?? 0), alCobrarSinResultado);

    /// <param name="admiteTextoVacio">Solo la lectura de texto: con parada normal, una respuesta sin texto es un resultado.</param>
    private async Task<Result<RespuestaConUso>> EnviarAsync(
        SolicitudAnthropic solicitud, string prefijoError, CancellationToken cancellationToken, Action<decimal>? alCobrarSinResultado,
        bool admiteTextoVacio = false)
    {
        using var peticion = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(solicitud)
        };
        peticion.Headers.Add("x-api-key", opciones.Value.ApiKey);
        peticion.Headers.Add("anthropic-version", "2023-06-01");

        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(
                peticion, reloj ?? TimeProvider.System, cancellationToken, plazo: PlazosAnthropic.Documentos);

            if (!respuesta.IsSuccessStatusCode)
            {
                logger.LogError(
                    "La API de Anthropic devolvió {StatusCode} ({Correlacion}).", (int)respuesta.StatusCode, CorrelacionRespuestaIa.Describir(respuesta));
                return Result.Fallo<RespuestaConUso>(Error.Crear(prefijoError + RespuestaHttpAnthropic.SufijoDeError(respuesta.StatusCode), "No pudimos procesar el documento automáticamente."));
            }

            var cuerpo = await respuesta.Content.LeerJsonAsync<RespuestaAnthropic>(cancellationToken);

            if (ParadaRespuestaAnthropic.EsIncompleta(cuerpo?.StopReason))
            {
                logger.LogWarning(
                    "La API de Anthropic no completó la lectura del documento ({Correlacion}). Motivo de parada {MotivoParada}.",
                    CorrelacionRespuestaIa.Describir(respuesta), ParadaRespuestaAnthropic.ParaRegistro(cuerpo?.StopReason));

                AvisarDelCobro(cuerpo, alCobrarSinResultado);
                return Result.Fallo<RespuestaConUso>(Error.Crear(
                    $"{prefijoError}.RespuestaIncompleta", "No pudimos procesar el documento automáticamente."));
            }

            var texto = cuerpo?.Content?.FirstOrDefault(c => c?.Type == "text")?.Text;

            // Vacío de verdad: el modelo terminó y mandó su contenido, sin texto. Un «content» que falta, es nulo o trae
            // otra cosa no dice que la página esté en blanco: es una respuesta que no se entiende.
            var terminoSinTexto = cuerpo is { StopReason: ParadaRespuestaAnthropic.FinDeTurno, Content: { } contenido }
                && contenido.All(c => c is { Type: "text", Text: not null });
            if (string.IsNullOrWhiteSpace(texto) && !(admiteTextoVacio && terminoSinTexto))
            {
                AvisarDelCobro(cuerpo, alCobrarSinResultado);
                return Result.Fallo<RespuestaConUso>(Error.Crear($"{prefijoError}.RespuestaVacia", "No pudimos procesar el documento automáticamente."));
            }

            // El modelo exacto sale de la respuesta, no de config.Modelo: es lo
            // único que dice qué versión atendió esta llamada en concreto (ver
            // AuditoriaExtraccionIa.ModeloExacto). request-id/x-request-id
            // identifica la petición en el lado de Anthropic para diagnóstico,
            // sin copiar el cuerpo (ver CorrelacionRespuestaIa).
            return Result.Exito(new RespuestaConUso(
                texto ?? string.Empty, cuerpo?.Usage?.TokensEntrada ?? 0, cuerpo?.Usage?.TokensSalida ?? 0, cuerpo?.Model, CorrelacionRespuestaIa.Describir(respuesta)));
        }
        catch (Exception ex) when (RespuestaHttpAnthropic.EsTiempoAgotado(ex, cancellationToken))
        {
            logger.LogWarning(
                "Tiempo agotado al leer un documento con la API de Anthropic (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<RespuestaConUso>(Error.Crear(prefijoError + RespuestaHttpAnthropic.SufijoDeError(ex), "No pudimos procesar el documento automáticamente."));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                "Respuesta ilegible de la API de Anthropic al leer un documento (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<RespuestaConUso>(Error.Crear($"{prefijoError}.RespuestaInvalida", "No pudimos procesar el documento automáticamente."));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(
                "Fallo de red al contactar la API de Anthropic (modelo {Modelo}). {Diagnostico}",
                solicitud.Model, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<RespuestaConUso>(Error.Crear($"{prefijoError}.ErrorRed", "No pudimos procesar el documento automáticamente."));
        }
    }

    /// <summary>
    /// Igual red de seguridad que el resto de servicios de Anthropic: el
    /// modelo a veces envuelve el JSON en un bloque de código markdown pese
    /// a la instrucción. <paramref name="costeEstimado"/> ya se ha incurrido
    /// al llegar aquí: si no se puede interpretar, quien llama lo comunica
    /// aparte (ver <see cref="IDocumentAIProvider.ExtraerTextoAsync"/>).
    /// </summary>
    private Result<ExtraccionEstructuradaDto> ParsearEstructurado(string texto, decimal costeEstimado, string? modeloExacto, string? requestId)
    {
        var inicio = texto.IndexOf('{');
        var fin = texto.LastIndexOf('}');

        if (inicio < 0 || fin < inicio)
        {
            logger.LogWarning("La respuesta de extracción estructurada no contenía un objeto JSON reconocible.");
            return Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear(
                "DocumentAIProvider.RespuestaInvalida", "No pudimos interpretar el resultado de la extracción automática."));
        }

        var json = texto[inicio..(fin + 1)];

        ExtraccionEstructuradaJson? extraido;
        CamposLeidos campos;
        bool? esDocumentoCae;
        try
        {
            extraido = JsonSerializer.Deserialize<ExtraccionEstructuradaJson>(json, JsonOpciones);
            if (extraido is null)
            {
                return Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear(
                    "DocumentAIProvider.RespuestaInvalida", "No pudimos interpretar el resultado de la extracción automática."));
            }

            ExigirPropiedadesUnicas(json);
            campos = LeerCampos(extraido.Campos);
            esDocumentoCae = LeerBooleano(extraido.EsDocumentoCae);
        }
        // Un escape Unicode incompleto no falla al deserializar un JsonElement, sino al leer su texto, y lo hace con
        // InvalidOperationException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            var error = Error.Crear(
                "DocumentAIProvider.RespuestaInvalida", "No pudimos interpretar el resultado de la extracción automática.");
            logger.LogWarning(
                "No se pudo deserializar el resultado de la extracción estructurada. {CodigoError}. {Diagnostico}",
                error.Codigo, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<ExtraccionEstructuradaDto>(error);
        }

        if (campos.SinTexto + campos.Contradictorios > 0)
            logger.LogWarning(
                "La extracción estructurada omite {SinTexto} campos sin un valor de texto utilizable y {Contradictorios} repetidos con valores distintos.",
                campos.SinTexto, campos.Contradictorios);

        return Result.Exito(new ExtraccionEstructuradaDto(
            extraido.TipoDetectado, campos.Valores, Math.Clamp(extraido.ConfianzaGeneral, 0, 100), extraido.NotasValidacion,
            costeEstimado, modeloExacto, requestId, EsDocumentoCae: esDocumentoCae));
    }

    /// <summary>
    /// El serializador se queda en silencio con la última propiedad repetida, así que unos <c>campos</c> o una
    /// <c>confianzaGeneral</c> duplicados taparían a los primeros. Una respuesta así no se puede interpretar. Se
    /// compara sin mayúsculas, como lee el serializador las propiedades de este nivel.
    /// </summary>
    private static void ExigirPropiedadesUnicas(string json)
    {
        using var documento = JsonDocument.Parse(json);
        var vistas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (documento.RootElement.EnumerateObject().Any(p => !vistas.Add(p.Name)))
            throw new JsonException("La respuesta repite una propiedad.");
    }

    private static string DetectarTipoImagen(byte[] contenido)
    {
        if (contenido.Length >= 8 && contenido[0] == 0x89 && contenido[1] == 0x50 && contenido[2] == 0x4E && contenido[3] == 0x47)
            return "image/png";
        if (contenido.Length >= 3 && contenido[0] == 0xFF && contenido[1] == 0xD8)
            return "image/jpeg";
        return "image/jpeg";
    }

    private static readonly JsonSerializerOptions JsonOpciones = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// La indicación «es CAE» es nueva en el contrato: un valor con otra forma (texto, número) no debe tumbar la
    /// extracción entera de los demás consumidores, así que se lee como elemento y lo que no sea un booleano claro es null.
    /// </summary>
    private static bool? LeerBooleano(JsonElement? valor) => valor?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String when bool.TryParse(valor.Value.GetString(), out var leido) => leido,
        _ => null,
    };

    /// <summary>
    /// El prompt pide texto en cada campo, pero nada lo impone: un número, un booleano, una lista o un objeto en un
    /// solo campo no debe tumbar la extracción entera (ya pagada) ni descartar los demás campos válidos. Pero tampoco
    /// se convierte en texto, porque un consumidor lo daría por leído: «12.5» sería una fecha, «12345678.9» el
    /// documento de identidad de otra persona y «false» un nombre. Solo vale el texto y, en los campos de sí o no, el
    /// booleano. Lo demás se omite, como si el campo no constara, igual que un campo repetido con valores distintos,
    /// aunque cambien las mayúsculas del nombre: elegir uno sería inventar (una firma contradictoria no es evidencia
    /// de firma).
    /// El registro dice cuántos campos se omiten y por qué, nunca la clave ni el contenido: la clave también la
    /// escribe el modelo y puede ser un nombre o un documento de identidad.
    /// </summary>
    private static CamposLeidos LeerCampos(JsonElement? crudos)
    {
        var campos = new Dictionary<string, string?>();
        if (crudos is not { } objeto)
            return new CamposLeidos(campos, 0, 0);
        if (objeto.ValueKind != JsonValueKind.Object)
            throw new JsonException("El miembro de campos no es un objeto.");

        var leidos = objeto.EnumerateObject()
            .Select(p => (Nombre: p.Name, Lectura: LeerCampo(p.Name, p.Value)))
            .ToLookup(c => c.Nombre, StringComparer.OrdinalIgnoreCase);
        var sinTexto = 0;
        var contradictorios = 0;
        foreach (var campo in leidos)
        {
            if (campo.Select(c => c.Lectura).Distinct().Count() > 1)
                contradictorios++;
            else if (campo.First().Lectura is { Legible: true } lectura)
                foreach (var (nombre, _) in campo)
                    campos[nombre] = lectura.Texto;
            else
                sinTexto++;
        }

        return new CamposLeidos(campos, sinTexto, contradictorios);
    }

    private sealed record CamposLeidos(IReadOnlyDictionary<string, string?> Valores, int SinTexto, int Contradictorios);

    private static (bool Legible, string? Texto) LeerCampo(string nombre, JsonElement valor) => valor.ValueKind switch
    {
        JsonValueKind.String => (true, valor.GetString()),
        JsonValueKind.Null => (true, null),
        JsonValueKind.True when CamposDeSiONo.Contains(nombre) => (true, "true"),
        JsonValueKind.False when CamposDeSiONo.Contains(nombre) => (true, "false"),
        _ => (false, null),
    };

    /// <summary>Los campos que el prompt pide como "true"/"false".</summary>
    private static readonly HashSet<string> CamposDeSiONo =
        new(StringComparer.OrdinalIgnoreCase) { "tieneFirma", "especificoPuestoTrabajo" };

    private sealed record ExtraccionEstructuradaJson(
        string? TipoDetectado, JsonElement? Campos, int ConfianzaGeneral, string? NotasValidacion,
        JsonElement? EsDocumentoCae = null);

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
        [property: JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FuenteArchivo? Source,
        [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text);

    private sealed record FuenteArchivo(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("media_type")] string MediaType,
        [property: JsonPropertyName("data")] string Data);

    private sealed record RespuestaAnthropic(
        [property: JsonPropertyName("content")] IReadOnlyList<BloqueContenidoAnthropic?>? Content,
        [property: JsonPropertyName("usage")] UsoAnthropic? Usage,
        // El modelo resuelto que atendió la llamada — puede diferir del alias
        // pedido en la solicitud. Ver AuditoriaExtraccionIa.ModeloExacto.
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("stop_reason")] string? StopReason = null);

    private sealed record BloqueContenidoAnthropic(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text);

    private sealed record UsoAnthropic(
        [property: JsonPropertyName("input_tokens")] int TokensEntrada,
        [property: JsonPropertyName("output_tokens")] int TokensSalida);

    private sealed record RespuestaConUso(string Texto, int TokensEntrada, int TokensSalida, string? ModeloExacto = null, string? RequestId = null);
}
