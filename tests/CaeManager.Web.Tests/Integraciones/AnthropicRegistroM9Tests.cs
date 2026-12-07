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

    [Theory]
    [InlineData(nameof(AnthropicDecisionesCerradasService), "La decisión cerrada se descarta por incompleta")]
    [InlineData(nameof(AnthropicDeteccionGestionCorreoService), "La API de Anthropic no completó la detección de gestión en correo")]
    [InlineData(nameof(AnthropicDeteccionIntencionCaeService), "La API de Anthropic no completó la detección de intención CAE")]
    [InlineData(nameof(AnthropicDeteccionRelevanciaCaeService), "La API de Anthropic no completó la detección de relevancia CAE")]
    [InlineData(nameof(AnthropicDeteccionVisitaCorreoService), "La API de Anthropic no completó la detección de visita en correo")]
    [InlineData(nameof(AnthropicDocumentAIProvider), "La API de Anthropic no completó la lectura del documento")]
    [InlineData(nameof(AnthropicExtraccionTrabajadoresIaService), "La API de Anthropic no completó la extracción de trabajadores")]
    [InlineData(nameof(AnthropicRedaccionRespuestaIaService), "La API de Anthropic no completó la respuesta sugerida")]
    public async Task La_parada_incompleta_conserva_el_id_y_excluye_el_texto_de_la_respuesta(string adaptador, string texto)
    {
        var registro = await LlamarAsync(adaptador, () => Respuesta(Correo, "texto del modelo que debe quedar fuera"));

        registro.Nivel.Should().Be(LogLevel.Warning);
        registro.Contenido.Should().StartWith($"{texto} (request-id={PeticionId}).")
            .And.Contain($"Correlacion=request-id={PeticionId}")
            .And.NotContain("texto del modelo que debe quedar fuera");
    }

    [Theory]
    [InlineData(nameof(AnthropicDeteccionGestionCorreoService), """{"items":{}}""", "detección de gestión en correo", "DeteccionGestionCorreo")]
    [InlineData(nameof(AnthropicDeteccionIntencionCaeService), """{"confianza":{}}""", "detección de intención CAE", "DeteccionIntencionCae")]
    [InlineData(nameof(AnthropicDeteccionRelevanciaCaeService), """{"confianza":{}}""", "detección de relevancia CAE", "DeteccionRelevanciaCae")]
    [InlineData(nameof(AnthropicDeteccionVisitaCorreoService), """{"confianza":{}}""", "detección de visita en correo", "DeteccionVisitaCorreo")]
    [InlineData(nameof(AnthropicDocumentAIProvider), """{"campos":{"persona@ejemplo.test":{}}}""", "extracción estructurada", "DocumentAIProvider")]
    [InlineData(nameof(AnthropicExtraccionTrabajadoresIaService), """[{"nombre":{}}]""", "extracción de trabajadores", "ExtraccionTrabajadores")]
    public async Task Un_json_invalido_conserva_el_codigo_estable(string adaptador, string json, string operacion, string prefijo)
    {
        var registro = await LlamarAsync(adaptador, () => Respuesta("end_turn", json));

        registro.Nivel.Should().Be(LogLevel.Warning);
        registro.Contenido.Should().StartWith($"No se pudo deserializar el resultado de la {operacion}.")
            .And.Contain($"CodigoError={prefijo}.RespuestaInvalida").And.Contain("Diagnostico=JsonException");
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
                Fallo(new AnthropicDeteccionRelevanciaCaeService(http, opciones, r).DetectarAsync("Conversación de prueba"))),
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

    private sealed class TransporteSimulado(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder());
    }
}
