using System.Net;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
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
    private const string IdMensajeOrigen = "id-opaco-origen";
    private const string IdBorrador = "id-opaco-borrador";
    private const string IdCarpeta = "id-opaco-carpeta";
    private const string TextoPrivado = "Detalle privado del proveedor";

    public enum FalloGraph
    {
        Perfil, Respuesta, RespuestaConMarca, CabecerasBorrador, MensajeNuevo, ComprobacionConexion,
        BorradoBorrador, HistorialRed, HistorialTiempoAgotado, HistorialIlegible
    }

    [Theory]
    [InlineData(FalloGraph.Perfil, LogLevel.Error, "Fallo de red al leer el perfil", null)]
    [InlineData(FalloGraph.Respuesta, LogLevel.Error, "Fallo de red al enviar el correo", "MensajeId=" + IdMensajeOrigen)]
    [InlineData(FalloGraph.RespuestaConMarca, LogLevel.Error, "Fallo de red al responder al mensaje", "MensajeId=" + IdMensajeOrigen)]
    [InlineData(FalloGraph.CabecerasBorrador, LogLevel.Warning, "No se pudo leer el borrador de respuesta", "MensajeId=" + IdBorrador)]
    [InlineData(FalloGraph.MensajeNuevo, LogLevel.Error, "Fallo de red al enviar un mensaje nuevo", null)]
    [InlineData(FalloGraph.ComprobacionConexion, LogLevel.Error, "No se pudo comprobar la conexión", null)]
    [InlineData(FalloGraph.BorradoBorrador, LogLevel.Warning, "No se pudo eliminar el borrador huérfano", "MensajeId=" + IdBorrador)]
    [InlineData(FalloGraph.HistorialRed, LogLevel.Error, "Fallo de red al listar mensajes", "CarpetaId=" + IdCarpeta)]
    [InlineData(FalloGraph.HistorialTiempoAgotado, LogLevel.Error, "Microsoft Graph no respondió a tiempo al listar mensajes", "CarpetaId=" + IdCarpeta)]
    [InlineData(FalloGraph.HistorialIlegible, LogLevel.Error, "Microsoft Graph devolvió un historial ilegible", "CarpetaId=" + IdCarpeta)]
    public async Task El_fallo_de_Graph_registra_el_diagnostico_y_la_correlacion_sin_datos_personales(
        FalloGraph fallo, LogLevel nivel, string textoFijo, string? correlacion)
    {
        const string token = "token-de-prueba";
        var buzon = new BuzonGraph(DireccionBuzon, EsCompartido: true);
        var causa = new IOException(DireccionBuzon);
        Exception excepcion = fallo switch
        {
            FalloGraph.ComprobacionConexion => new InvalidOperationException(TextoPrivado, causa),
            FalloGraph.HistorialTiempoAgotado => new TaskCanceledException(TextoPrivado, causa),
            FalloGraph.HistorialIlegible => new JsonException(TextoPrivado, causa),
            _ => new HttpRequestException(TextoPrivado, causa)
        };

        var respuestas = new Queue<Func<HttpResponseMessage>>();
        if (fallo is FalloGraph.Respuesta or FalloGraph.RespuestaConMarca or FalloGraph.CabecerasBorrador)
            respuestas.Enqueue(() => LecturaDelDestinoGraph.Respuesta());
        if (fallo is FalloGraph.CabecerasBorrador or FalloGraph.ComprobacionConexion or FalloGraph.BorradoBorrador)
            respuestas.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    $$"""{"id":"{{IdBorrador}}","conversationId":"id-opaco-hilo"}""", Encoding.UTF8, "application/json")
            });
        if (fallo != FalloGraph.ComprobacionConexion)
            respuestas.Enqueue(() => throw excepcion);
        if (fallo is FalloGraph.CabecerasBorrador or FalloGraph.ComprobacionConexion)
            respuestas.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        var registro = new RegistroQueCapturaTodo<Microsoft365GraphClient>();
        using var http = new HttpClient(new GraphFalso(() => respuestas.Dequeue()()));
        var graph = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()), registro);
        var cancelacion = CancellationToken.None;
        Task<bool> ComprobarConexion(CancellationToken _) => fallo switch
        {
            FalloGraph.ComprobacionConexion => throw excepcion,
            FalloGraph.BorradoBorrador => Task.FromResult(false),
            _ => Task.FromResult(true)
        };

        Result resultado = fallo switch
        {
            FalloGraph.Perfil => await graph.ObtenerBuzonEmailAsync(token, cancelacion),
            FalloGraph.Respuesta or FalloGraph.RespuestaConMarca or FalloGraph.CabecerasBorrador =>
                await graph.EnviarRespuestaAsync(token, buzon, IdMensajeOrigen, LecturaDelDestinoGraph.Destino, "cuerpo", null, cancelacion,
                    contenidoIaRevisada: fallo != FalloGraph.Respuesta),
            FalloGraph.MensajeNuevo or FalloGraph.ComprobacionConexion or FalloGraph.BorradoBorrador =>
                await graph.EnviarNuevoMensajeAsync(token, buzon, [DireccionBuzon], "asunto", "cuerpo", null,
                    ComprobarConexion, cancelacion),
            _ => await graph.ListarMensajesAsync(token, buzon, IdCarpeta, 10, 0, cancelacion)
        };

        resultado.EsFallido.Should().BeTrue();
        respuestas.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(DireccionBuzon, Uri.EscapeDataString(DireccionBuzon), TextoPrivado);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == nivel && e.Contenido.Contains(textoFijo)).Which;
        entrada.Contenido.Should().Contain($"Diagnostico={excepcion.GetType().Name}").And.Contain(nameof(IOException));
        if (correlacion is not null)
            entrada.Contenido.Should().Contain(correlacion);
    }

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
    public async Task Control_positivo_un_error_http_al_eliminar_la_suscripcion_registra_el_codigo_de_Graph_y_el_identificador()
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
