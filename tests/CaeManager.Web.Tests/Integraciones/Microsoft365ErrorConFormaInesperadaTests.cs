using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CaeManager.Application.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Entra manda <c>error</c> como texto y Graph como objeto. Ninguna forma legal pero inesperada del cuerpo de un error
/// impide que quien llama reciba el resultado que corresponde al estado HTTP.
/// </summary>
public class Microsoft365ErrorConFormaInesperadaTests
{
    private const string DeEntra = """{"error":"invalid_grant","error_description":"AADSTS70000: token revocado."}""";

    private static readonly BuzonGraph Compartido = new("compartido@ejemplo.test", EsCompartido: true);
    private static readonly BuzonGraph Propio = new("buzon@ejemplo.test", EsCompartido: false);

    [Theory]
    [InlineData(DeEntra, "invalid_grant")]
    [InlineData("""{"error":{"code":"ErrorItemNotFound"}}""", "ErrorItemNotFound")]
    [InlineData("""{"error":"User persona@ejemplo.test not found"}""", "desconocido")]
    [InlineData("""{"error":"34600000000"}""", "desconocido")]
    [InlineData("""{"error":"persona_ejemplo"}""", "desconocido")]
    [InlineData("""{"error":{"code":"User persona@ejemplo.test not found"}}""", "desconocido")]
    [InlineData("""{"error":{"code":"34600000000"}}""", "desconocido")]
    [InlineData("""{"error":{"code":""}}""", "desconocido")]
    [InlineData("""{"error":""}""", "desconocido")]
    [InlineData("""{"error":null}""", "desconocido")]
    [InlineData("""{"error":401}""", "desconocido")]
    [InlineData("""{"error":["invalid_grant"]}""", "desconocido")]
    [InlineData("""{"error":{"code":401}}""", "desconocido")]
    [InlineData("""{"error":{"code":null}}""", "desconocido")]
    [InlineData("""{"error":"\ud800"}""", "desconocido")]
    [InlineData("""{"error":{"code":"\ud800"}}""", "desconocido")]
    [InlineData("""["error"]""", "desconocido")]
    [InlineData("\"error\"", "desconocido")]
    [InlineData("null", "desconocido")]
    public void El_codigo_se_extrae_sin_lanzar_sea_cual_sea_la_forma(string cuerpo, string codigo) =>
        CodigoErrorGraph.Extraer(cuerpo).Should().Be(codigo);

    [Fact]
    public async Task Un_400_de_Entra_es_un_rechazo_de_la_credencial()
    {
        var cliente = Cliente(HttpStatusCode.BadRequest, DeEntra);

        var refresco = await cliente.RefrescarTokensAsync("refresco", CancellationToken.None);
        var aplicacion = await cliente.ObtenerTokenAplicacionAsync(Guid.NewGuid().ToString(), CancellationToken.None);

        refresco.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorAutenticacion");
        aplicacion.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorAutenticacion");
    }

    [Fact]
    public async Task Un_429_con_el_error_en_texto_conserva_la_espera_pedida()
    {
        var cliente = Cliente(HttpStatusCode.TooManyRequests, DeEntra, TimeSpan.FromSeconds(120));

        var refresco = await cliente.RefrescarTokensAsync("refresco", CancellationToken.None);
        var aplicacion = await cliente.ObtenerTokenAplicacionAsync(Guid.NewGuid().ToString(), CancellationToken.None);
        var identidad = await cliente.ObtenerIdentidadBuzonAsync("token", Compartido, CancellationToken.None);

        refresco.Error.ReintentarTras.Should().Be(TimeSpan.FromSeconds(120));
        aplicacion.Error.ReintentarTras.Should().Be(TimeSpan.FromSeconds(120));
        identidad.Error.ReintentarTras.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData("x-desconocido")]
    [InlineData("utf-8; charset=x-desconocido")]
    public async Task Un_juego_de_caracteres_desconocido_no_impide_leer_el_error(string charset)
    {
        var refresco = await Cliente(HttpStatusCode.TooManyRequests, DeEntra, TimeSpan.FromSeconds(120), charset)
            .RefrescarTokensAsync("refresco", CancellationToken.None);
        var respuesta = await Cliente(HttpStatusCode.BadRequest, DeEntra, charset: charset)
            .EnviarRespuestaAsync("token", Propio, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, CancellationToken.None);
        var mensaje = await Cliente(HttpStatusCode.NotFound, """{"error":{"code":"ErrorItemNotFound"}}""", charset: charset)
            .ObtenerMensajeAsync("token", Compartido, "mensaje-1", CancellationToken.None);

        refresco.Error.ReintentarTras.Should().Be(TimeSpan.FromSeconds(120));
        respuesta.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorEnvio");
        mensaje.Error.Codigo.Should().Be(CodigosErrorMicrosoft365.MensajeNoEncontrado);
    }

    /// <summary>Estas llamadas no capturan una excepción al leer el código: saldría hacia quien llama.</summary>
    [Fact]
    public async Task Un_rechazo_con_el_error_en_texto_sigue_siendo_un_Result()
    {
        var cliente = Cliente(HttpStatusCode.BadRequest, DeEntra);

        var respuesta = await cliente.EnviarRespuestaAsync("token", Propio, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, CancellationToken.None);
        var renovacion = await cliente.RenovarSuscripcionAsync("token", "suscripcion-1", CancellationToken.None);
        var borrado = await cliente.EliminarSuscripcionAsync("token", "suscripcion-1", CancellationToken.None);

        respuesta.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorEnvio");
        renovacion.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorSuscripcion");
        borrado.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorSuscripcion");
    }

    private static Microsoft365GraphClient Cliente(HttpStatusCode estado, string cuerpo, TimeSpan? espera = null, string charset = "utf-8") => new(
        new HttpClient(new Respuesta(estado, cuerpo, espera, charset)),
        Options.Create(new Microsoft365GraphOptions { ClientId = "cliente", ClientSecret = "secreto" }),
        NullLogger<Microsoft365GraphClient>.Instance);

    private sealed class Respuesta(HttpStatusCode estado, string cuerpo, TimeSpan? espera, string charset) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (LecturaDelDestinoGraph.Es(request)) return Task.FromResult(LecturaDelDestinoGraph.Respuesta());

            var respuesta = new HttpResponseMessage(estado) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(cuerpo)) };
            respuesta.Content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}").Should().BeTrue();
            if (espera is { } valor)
                respuesta.Headers.RetryAfter = new RetryConditionHeaderValue(valor);
            return Task.FromResult(respuesta);
        }
    }
}
