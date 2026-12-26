using System.Net;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

public class AnthropicRegistroM9Tests
{
    private const string Correo = "persona@ejemplo.test";
    private const string Modelo = "modelo-de-prueba";
    private const string PeticionId = "req_m9_prueba";
    private static readonly JsonSerializerOptions JsonOpciones = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(nameof(AnthropicAsistenteIaService), "Fallo de red al contactar la API de Anthropic")]
    [InlineData(nameof(AnthropicDecisionesCerradasService), "Fallo de red al contactar Anthropic para una decisión cerrada")]
    [InlineData(nameof(AnthropicDeteccionGestionCorreoService), "Fallo de red al contactar la API de Anthropic para detección de gestión en correo")]
    [InlineData(nameof(AnthropicDeteccionIntencionCaeService), "Fallo de red al contactar la API de Anthropic para detección de intención CAE")]
    [InlineData(nameof(AnthropicDeteccionRelevanciaCaeService), "Fallo de red al contactar la API de Anthropic para detección de relevancia CAE")]
    [InlineData(nameof(AnthropicDeteccionVisitaCorreoService), "Fallo de red al contactar la API de Anthropic para detección de visita en correo")]
    [InlineData(nameof(AnthropicDocumentAIProvider), "Fallo de red al contactar la API de Anthropic")]
    [InlineData(nameof(AnthropicExtraccionTrabajadoresIaService), "Fallo de red al contactar la API de Anthropic para extracción de trabajadores")]
    [InlineData(nameof(AnthropicRedaccionRespuestaIaService), "Fallo al redactar una respuesta sugerida con la API de Anthropic")]
    public async Task El_fallo_de_red_conserva_la_operacion_y_el_modelo(string adaptador, string texto)
    {
        var registro = await LlamarAsync(adaptador, () => throw new HttpRequestException(Correo));

        registro.Nivel.Should().Be(LogLevel.Error);
        registro.Contenido.Should().StartWith($"{texto} (modelo {Modelo}).")
            .And.Contain($"Modelo={Modelo}").And.Contain("Diagnostico=HttpRequestException");
    }

    public static TheoryData<string, string, string, string> ParadasIncompletas()
    {
        (string Adaptador, string Texto)[] adaptadores =
        [
            (nameof(AnthropicDecisionesCerradasService), "La decisión cerrada se descarta por incompleta"),
            (nameof(AnthropicDeteccionGestionCorreoService), "La API de Anthropic no completó la detección de gestión en correo"),
            (nameof(AnthropicDeteccionIntencionCaeService), "La API de Anthropic no completó la detección de intención CAE"),
            (nameof(AnthropicDeteccionRelevanciaCaeService), "La API de Anthropic no completó la detección de relevancia CAE"),
            (nameof(AnthropicDeteccionVisitaCorreoService), "La API de Anthropic no completó la detección de visita en correo"),
            (nameof(AnthropicDocumentAIProvider), "La API de Anthropic no completó la lectura del documento"),
            (nameof(AnthropicExtraccionTrabajadoresIaService), "La API de Anthropic no completó la extracción de trabajadores"),
            (nameof(AnthropicRedaccionRespuestaIaService), "La API de Anthropic no completó la respuesta sugerida"),
        ];
        var casos = new TheoryData<string, string, string, string>();
        foreach (var (adaptador, texto) in adaptadores)
        {
            casos.Add(adaptador, texto, Correo, "desconocida");
            casos.Add(adaptador, texto, "max_tokens", "max_tokens");
        }
        return casos;
    }

    [Theory]
    [MemberData(nameof(ParadasIncompletas))]
    public async Task La_parada_incompleta_conserva_el_id_y_registra_el_motivo_depurado(
        string adaptador, string texto, string motivoParada, string motivoRegistrado)
    {
        var registro = await LlamarAsync(adaptador, () => Respuesta(motivoParada, "texto del modelo que debe quedar fuera"));

        registro.Nivel.Should().Be(LogLevel.Warning);
        registro.Contenido.Should().StartWith($"{texto} (request-id={PeticionId}).")
            .And.Contain($"Correlacion=request-id={PeticionId}")
            .And.Contain($"MotivoParada={motivoRegistrado}")
            .And.NotContain("texto del modelo que debe quedar fuera");
    }

    [Theory]
    [InlineData("end_turn", "end_turn")]
    [InlineData("stop_sequence", "stop_sequence")]
    [InlineData("max_tokens", "max_tokens")]
    [InlineData("refusal", "refusal")]
    [InlineData("pause_turn", "pause_turn")]
    [InlineData("tool_use", "tool_use")]
    [InlineData("model_context_window_exceeded", "model_context_window_exceeded")]
    [InlineData("MAX_TOKENS", "desconocida")]
    [InlineData("", "desconocida")]
    [InlineData(null, "ausente")]
    public void Para_registro_solo_conserva_los_motivos_conocidos(string? motivoParada, string esperado)
    {
        ParadaRespuestaAnthropic.ParaRegistro(motivoParada).Should().Be(esperado);
    }

    [Theory]
    [InlineData(nameof(AnthropicDeteccionGestionCorreoService), """{"confianza":{}}""", "detección de gestión en correo", "DeteccionGestionCorreo", typeof(DeteccionConConfianza), "$.confianza")]
    [InlineData(nameof(AnthropicDeteccionIntencionCaeService), """{"confianza":{}}""", "detección de intención CAE", "DeteccionIntencionCae", typeof(DeteccionConConfianza), "$.confianza")]
    [InlineData(nameof(AnthropicDeteccionRelevanciaCaeService), """{"confianza":{}}""", "detección de relevancia CAE", "DeteccionRelevanciaCae", typeof(DeteccionConConfianza), "$.confianza")]
    [InlineData(nameof(AnthropicDeteccionVisitaCorreoService), """{"confianza":{}}""", "detección de visita en correo", "DeteccionVisitaCorreo", typeof(DeteccionConConfianza), "$.confianza")]
    [InlineData(nameof(AnthropicDocumentAIProvider), """{"campos":{"persona@ejemplo.test":x}}""", "extracción estructurada", "DocumentAIProvider", typeof(ExtraccionConCampos), "$.campos")]
    [InlineData(nameof(AnthropicExtraccionTrabajadoresIaService), """[{"nombre":{}}]""", "extracción de trabajadores", "ExtraccionTrabajadores", typeof(List<TrabajadorConNombre>), "$[0].nombre")]
    public async Task Un_json_invalido_conserva_el_codigo_estable_y_excluye_el_error_del_lector(
        string adaptador, string json, string operacion, string prefijo, Type tipo, string fragmentoDelError)
    {
        var errorDelLector = Assert.IsType<JsonException>(Record.Exception(() =>
        {
            _ = JsonSerializer.Deserialize(json, tipo, JsonOpciones);
        }));
        errorDelLector.Path.Should().Be(fragmentoDelError);
        errorDelLector.Message.Should().Contain(fragmentoDelError);

        var registro = await LlamarAsync(adaptador, () => Respuesta("end_turn", json));

        registro.Nivel.Should().Be(LogLevel.Warning);
        registro.Contenido.Should().StartWith($"No se pudo deserializar el resultado de la {operacion}.")
            .And.Contain($"CodigoError={prefijo}.RespuestaInvalida").And.Contain("Diagnostico=JsonException")
            .And.NotContain(errorDelLector.Message).And.NotContain(fragmentoDelError).And.NotContain(Correo);
    }

    [Theory]
    [InlineData("Tiempo agotado al decidir con Anthropic", typeof(OperationCanceledException))]
    [InlineData("La resiliencia rechazó la decisión cerrada con Anthropic", typeof(Polly.CircuitBreaker.BrokenCircuitException))]
    [InlineData("Respuesta de decisión cerrada no válida", typeof(JsonException))]
    public async Task Decisiones_cerradas_depura_los_demas_fallos(string texto, Type tipo)
    {
        Exception fallo = tipo == typeof(OperationCanceledException) ? new OperationCanceledException(Correo)
            : tipo == typeof(Polly.CircuitBreaker.BrokenCircuitException) ? new Polly.CircuitBreaker.BrokenCircuitException(Correo)
            : new JsonException(Correo);
        var registro = await LlamarAsync(nameof(AnthropicDecisionesCerradasService), () => throw fallo);

        registro.Nivel.Should().Be(LogLevel.Warning);
        registro.Contenido.Should().StartWith($"{texto} (modelo {Modelo}).")
            .And.Contain($"Modelo={Modelo}").And.Contain($"Diagnostico={tipo.Name}");
    }

    private static async Task<EntradaDeRegistro> LlamarAsync(string adaptador, Func<HttpResponseMessage> responder)
    {
        var config = new AnthropicOptions { ApiKey = "clave-de-prueba-sin-red", Modelo = Modelo, AgenteActivo = true };
        config.Rutas[RutasAnthropic.RespuestaSugerida] = new RutaAnthropicOptions { Modelo = Modelo };
        var opciones = Options.Create(config);
        using var http = new HttpClient(new TransporteSimulado(responder));

        return adaptador switch
        {
            nameof(AnthropicAsistenteIaService) => await CapturarAsync<AnthropicAsistenteIaService>(r =>
                Fallo(new AnthropicAsistenteIaService(http, opciones, r)
                    .PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta de prueba")], CancellationToken.None))),
            nameof(AnthropicDecisionesCerradasService) => await CapturarAsync<AnthropicDecisionesCerradasService>(r =>
                Fallo(new AnthropicDecisionesCerradasService(http, opciones, r).ClasificarOrdenAsync("Consulta de prueba"))),
            nameof(AnthropicDeteccionGestionCorreoService) => await CapturarAsync<AnthropicDeteccionGestionCorreoService>(r =>
                Fallo(new AnthropicDeteccionGestionCorreoService(http, opciones, r).DetectarAsync("Correo de prueba", [], []))),
            nameof(AnthropicDeteccionIntencionCaeService) => await CapturarAsync<AnthropicDeteccionIntencionCaeService>(r =>
                Fallo(new AnthropicDeteccionIntencionCaeService(http, opciones, r).DetectarAsync("Conversación de prueba"))),
            nameof(AnthropicDeteccionRelevanciaCaeService) => await CapturarAsync<AnthropicDeteccionRelevanciaCaeService>(r =>
                Fallo(new AnthropicDeteccionRelevanciaCaeService(http, opciones, r).DetectarAsync([new(string.Empty, "Conversación de prueba")]))),
            nameof(AnthropicDeteccionVisitaCorreoService) => await CapturarAsync<AnthropicDeteccionVisitaCorreoService>(r =>
                Fallo(new AnthropicDeteccionVisitaCorreoService(http, opciones, r).DetectarAsync("Correo de prueba", [], new DateOnly(2026, 12, 7)))),
            nameof(AnthropicDocumentAIProvider) => await CapturarAsync<AnthropicDocumentAIProvider>(r =>
                Fallo(new AnthropicDocumentAIProvider(http, opciones, r).ExtraerEstructuradoAsync("Texto de prueba", "Formación"))),
            nameof(AnthropicExtraccionTrabajadoresIaService) => await CapturarAsync<AnthropicExtraccionTrabajadoresIaService>(r =>
                Fallo(new AnthropicExtraccionTrabajadoresIaService(http, opciones, r).ExtraerAsync([1, 2, 3]))),
            nameof(AnthropicRedaccionRespuestaIaService) => await CapturarAsync<AnthropicRedaccionRespuestaIaService>(r =>
                Fallo(new AnthropicRedaccionRespuestaIaService(http, opciones, r).RedactarAsync("Asunto de prueba", "Correo de prueba"))),
            _ => throw new ArgumentOutOfRangeException(nameof(adaptador), adaptador, "Adaptador de IA desconocido."),
        };
    }

    private static async Task<bool> Fallo<T>(Task<Result<T>> tarea) => (await tarea).EsFallido;

    private static async Task<EntradaDeRegistro> CapturarAsync<T>(Func<ILogger<T>, Task<bool>> llamar)
    {
        var registro = new RegistroQueCapturaTodo<T>();
        (await llamar(registro)).Should().BeTrue();
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        return registro.Entradas.Should().ContainSingle().Subject;
    }

    private static HttpResponseMessage Respuesta(string parada, string texto)
    {
        var json = JsonSerializer.Serialize(new { stop_reason = parada, content = new[] { new { type = "text", text = texto } } });
        var respuesta = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        respuesta.Headers.Add("request-id", PeticionId);
        return respuesta;
    }

    // Estos tipos reproducen la propiedad cuyo convertidor falla en el lector de cada adaptador.
    private sealed record DeteccionConConfianza(int Confianza);
    // Misma forma que lee el proveedor: los campos como JsonElement, para que un valor que no sea texto no falle
    // (ver AnthropicParadaRespuestaTests); solo un JSON mal formado llega aquí como error del lector.
    private sealed record ExtraccionConCampos(JsonElement? Campos);
    private sealed record TrabajadorConNombre(string? Nombre);

    private sealed class TransporteSimulado(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder());
    }
}
