using System.Net;
using CaeManager.Application.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

public class Microsoft365GraphClientRegistroSinDatosPersonalesTests
{
    private const string DireccionBuzon = "persona@ejemplo.test";
    private const string IdSuscripcion = "suscripcion-de-prueba";
    private const string TextoPrivado = "Detalle privado del proveedor";

    [Fact]
    public async Task Un_fallo_de_red_al_listar_carpetas_no_registra_la_direccion_del_buzon_compartido()
    {
        var registro = new RegistroQueCapturaTodo<Microsoft365GraphClient>();
        using var http = new HttpClient(new GraphFalso(() =>
            throw new HttpRequestException(TextoPrivado, new IOException(DireccionBuzon))));
        var graph = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()), registro);

        var resultado = await graph.ListarCarpetasAsync(
            "token-de-prueba", new BuzonGraph(DireccionBuzon, EsCompartido: true), _ => Task.FromResult(true), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorRed");
        ComprobarRegistro(registro).Should().Contain("Fallo de red al listar carpetas del buzón vía Microsoft Graph.")
            .And.Contain($"Diagnostico={nameof(HttpRequestException)}").And.Contain(nameof(IOException));
    }

    [Fact]
    public async Task Un_error_http_al_eliminar_la_suscripcion_registra_el_codigo_de_Graph_y_el_identificador()
    {
        const string codigoGraph = "ErrorAccessDenied";
        var registro = new RegistroQueCapturaTodo<Microsoft365GraphClient>();
        using var http = new HttpClient(new GraphFalso(() => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent($$$"""{"error":{"code":"{{{codigoGraph}}}","message":"{{{TextoPrivado}}} ({{{DireccionBuzon}}})"}}""")
        }));
        var graph = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()), registro);

        var resultado = await graph.EliminarSuscripcionAsync("token-de-prueba", IdSuscripcion, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorSuscripcion");
        ComprobarRegistro(registro).Should().Contain("StatusCode=403").And.Contain($"CodigoError={codigoGraph}")
            .And.Contain($"SubscriptionId={IdSuscripcion}");
    }

    [Theory]
    [InlineData(false, "Integraciones.Microsoft365.ErrorRed", nameof(HttpRequestException), "Fallo de red al eliminar la suscripción")]
    [InlineData(true, CodigosErrorMicrosoft365.TiempoAgotado, nameof(TaskCanceledException), "Microsoft Graph no respondió a tiempo al eliminar la suscripción")]
    public async Task El_fallo_de_transporte_al_eliminar_la_suscripcion_conserva_el_identificador_y_el_diagnostico(
        bool tiempoAgotado, string codigo, string diagnostico, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<Microsoft365GraphClient>();
        var causa = new IOException(DireccionBuzon);
        using var http = new HttpClient(new GraphFalso(() => tiempoAgotado
            ? throw new TaskCanceledException(TextoPrivado, causa)
            : throw new HttpRequestException(TextoPrivado, causa)));
        var graph = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()), registro);

        var resultado = await graph.EliminarSuscripcionAsync("token-de-prueba", IdSuscripcion, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        ComprobarRegistro(registro).Should().Contain(textoFijo).And.Contain($"SubscriptionId={IdSuscripcion}")
            .And.Contain($"Diagnostico={diagnostico}").And.Contain(nameof(IOException));
    }

    private static string ComprobarRegistro(RegistroQueCapturaTodo<Microsoft365GraphClient> registro)
    {
        registro.DebeEstarLimpioDeDatosPersonales(DireccionBuzon, Uri.EscapeDataString(DireccionBuzon), TextoPrivado, "Cuerpo=");
        return registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido;
    }

    private sealed class GraphFalso(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder());
    }
}
