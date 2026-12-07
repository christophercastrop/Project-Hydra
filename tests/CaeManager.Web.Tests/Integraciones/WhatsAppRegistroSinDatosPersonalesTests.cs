using System.Net;
using CaeManager.Application.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

public class WhatsAppRegistroSinDatosPersonalesTests
{
    private const string Linea = "1234567890";
    private const string Destinatario = "+34900000001";
    private const string TextoPrivado = "Incidencia de Persona Sintética TEST0002B";
    private const string MensajeDeUsuario = "Aviso privado de Meta";

    [Theory]
    [InlineData(false, "Integraciones.WhatsApp.ErrorEnvio", "400")]
    [InlineData(true, "Integraciones.WhatsApp.ErrorRed", nameof(HttpRequestException))]
    public async Task El_fallo_de_envio_conserva_el_diagnostico_sin_datos_del_destinatario(
        bool falloDeRed, string codigo, string diagnostico)
    {
        var registro = new RegistroQueCapturaTodo<WhatsAppCloudApiClient>();
        using var http = new HttpClient(new MetaFalso(() => falloDeRed
            ? throw new HttpRequestException(TextoPrivado, new IOException(Destinatario))
            : new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent($$$"""{"error":{"code":131047,"error_subcode":2494010,"type":"OAuthException","fbtrace_id":"Aq4gYpTr3xS4","message":"{{{TextoPrivado}}} ({{{Destinatario}}})","error_user_msg":"{{{MensajeDeUsuario}}}"}}""")
            }));
        var cliente = new WhatsAppCloudApiClient(http, Options.Create(new WhatsAppCloudApiOptions()), registro);

        var resultado = await cliente.EnviarTextoAsync("token-de-prueba", Linea, Destinatario, TextoPrivado, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        registro.DebeEstarLimpioDeDatosPersonales(Destinatario, TextoPrivado, MensajeDeUsuario, "Cuerpo=");
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido;
        entrada.Should().Contain(Linea).And.Contain(diagnostico);
        if (falloDeRed)
            entrada.Should().Contain($"Diagnostico={nameof(HttpRequestException)}")
                .And.Contain(nameof(IOException)).And.Contain(nameof(WhatsAppCloudApiClient.EnviarTextoAsync));
        else
            entrada.Should().Contain("131047").And.Contain("2494010").And.Contain("OAuthException").And.Contain("Aq4gYpTr3xS4");
    }

    [Fact]
    public async Task Un_envio_exitoso_devuelve_el_identificador_del_mensaje()
    {
        var registro = new RegistroQueCapturaTodo<WhatsAppCloudApiClient>();
        using var http = new HttpClient(new MetaFalso(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"messages":[{"id":"wamid.prueba"}]}""")
        }));
        var cliente = new WhatsAppCloudApiClient(http, Options.Create(new WhatsAppCloudApiOptions()), registro);

        var resultado = await cliente.EnviarTextoAsync("token-de-prueba", Linea, Destinatario, TextoPrivado, CancellationToken.None);

        resultado.Valor.Should().Be("wamid.prueba");
        registro.Entradas.Should().BeEmpty();
    }

    private sealed class MetaFalso(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder());
    }
}
