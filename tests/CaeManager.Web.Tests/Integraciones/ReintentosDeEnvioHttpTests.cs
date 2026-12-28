using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Cuenta las peticiones que salen de los clientes de Microsoft Graph y WhatsApp tal como los registra
/// <c>AddInfrastructure</c>: un envío no se repite si el proveedor pudo aceptarlo. Solo se sustituyen el
/// manejador de red y las esperas.
/// </summary>
public class ReintentosDeEnvioHttpTests
{
    private const string Token = "token-de-prueba";
    private static readonly BuzonGraph Buzon = new("buzon@ejemplo.test", EsCompartido: false);

    public enum Envio { RespuestaGraph, BorradorGraph, EnvioDeBorradorGraph, TextoWhatsApp }

    [Theory]
    [InlineData(Envio.RespuestaGraph, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Envio.RespuestaGraph, HttpStatusCode.RequestTimeout)]
    [InlineData(Envio.BorradorGraph, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Envio.EnvioDeBorradorGraph, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Envio.EnvioDeBorradorGraph, HttpStatusCode.GatewayTimeout)]
    [InlineData(Envio.EnvioDeBorradorGraph, HttpStatusCode.RequestTimeout)]
    [InlineData(Envio.TextoWhatsApp, HttpStatusCode.RequestTimeout)]
    [InlineData(Envio.TextoWhatsApp, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Envio.TextoWhatsApp, HttpStatusCode.InternalServerError)]
    public async Task Un_envio_con_respuesta_ambigua_sale_una_sola_vez(Envio envio, HttpStatusCode estado)
    {
        var red = new Red((peticion, _, _) => Task.FromResult(EsElEnvio(envio, peticion)
            ? new HttpResponseMessage(estado)
            : Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        AfirmarIncierto(envio, resultado, red);
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(1);
    }

    [Theory]
    [InlineData(Envio.RespuestaGraph)]
    [InlineData(Envio.EnvioDeBorradorGraph)]
    [InlineData(Envio.TextoWhatsApp)]
    public async Task Un_envio_sin_respuesta_a_tiempo_sale_una_sola_vez(Envio envio)
    {
        var red = new Red(async (peticion, _, cancelacion) =>
        {
            if (EsElEnvio(envio, peticion))
                await Task.Delay(Timeout.Infinite, cancelacion);
            return Correcta(peticion);
        });
        await using var servicios = Componer(red, timeoutPorIntento: TimeSpan.FromSeconds(1));

        var resultado = await EnviarAsync(servicios, envio);

        AfirmarIncierto(envio, resultado, red);
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(1);
    }

    [Theory]
    [InlineData(Envio.RespuestaGraph)]
    [InlineData(Envio.EnvioDeBorradorGraph)]
    [InlineData(Envio.TextoWhatsApp)]
    public async Task Un_envio_cuya_conexion_se_corta_sin_saber_donde_sale_una_sola_vez(Envio envio)
    {
        var red = new Red((peticion, _, _) => EsElEnvio(envio, peticion)
            ? throw new HttpRequestException(HttpRequestError.ResponseEnded)
            : Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        AfirmarIncierto(envio, resultado, red);
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(1);
    }

    /// <summary>Una cancelación que nadie pidió, sea del tipo que sea, no dice si el mensaje salió.</summary>
    [Theory]
    [InlineData(Envio.RespuestaGraph)]
    [InlineData(Envio.EnvioDeBorradorGraph)]
    [InlineData(Envio.TextoWhatsApp)]
    public async Task Un_envio_que_cancela_el_transporte_es_incierto(Envio envio)
    {
        var red = new Red((peticion, _, _) => EsElEnvio(envio, peticion)
            ? throw new OperationCanceledException()
            : Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        AfirmarIncierto(envio, resultado, red);
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(1);
    }

    [Theory]
    [InlineData(Envio.RespuestaGraph, null)]
    [InlineData(Envio.TextoWhatsApp, null)]
    [InlineData(Envio.RespuestaGraph, HttpRequestError.ConnectionError)]
    [InlineData(Envio.TextoWhatsApp, HttpRequestError.ConnectionError)]
    [InlineData(Envio.RespuestaGraph, HttpRequestError.NameResolutionError)]
    [InlineData(Envio.RespuestaGraph, HttpRequestError.SecureConnectionError)]
    public async Task Un_envio_que_el_proveedor_no_llego_a_procesar_se_reintenta(Envio envio, HttpRequestError? falloPrevio)
    {
        Red? red = null;
        red = new Red((peticion, _, _) =>
        {
            if (EsLecturaDelDestino(peticion) || red!.Peticiones.Count(p => EsElEnvio(envio, p)) > 1)
                return Task.FromResult(Correcta(peticion));
            if (falloPrevio is { } fallo)
                throw new HttpRequestException(fallo);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        });
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        resultado.EsExitoso.Should().BeTrue();
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(2);
    }

    /// <summary>Si nunca se conectó, consta que no salió: se puede repetir y el borrador se borra.</summary>
    [Theory]
    [InlineData(Envio.RespuestaGraph)]
    [InlineData(Envio.EnvioDeBorradorGraph)]
    [InlineData(Envio.TextoWhatsApp)]
    public async Task Un_envio_que_no_llega_a_conectar_consta_como_no_enviado(Envio envio)
    {
        var red = new Red((peticion, _, _) => EsElEnvio(envio, peticion)
            ? throw new HttpRequestException(HttpRequestError.ConnectionError)
            : Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().EndWith(".ErrorRed");
        red.Peticiones.Any(p => p.Metodo == HttpMethod.Delete).Should().Be(envio == Envio.EnvioDeBorradorGraph);
    }

    /// <summary>
    /// Un 429 rechaza sin procesar: agotados los reintentos, consta que no salió. Si pide esperar más de lo que cabe en el
    /// plazo, no se espera: el tiempo agotado haría pasar por incierto lo que fue un rechazo.
    /// </summary>
    [Theory]
    [InlineData(Envio.RespuestaGraph, null, 3)]
    [InlineData(Envio.EnvioDeBorradorGraph, null, 3)]
    [InlineData(Envio.TextoWhatsApp, null, 3)]
    [InlineData(Envio.RespuestaGraph, 120, 1)]
    [InlineData(Envio.EnvioDeBorradorGraph, 120, 1)]
    [InlineData(Envio.TextoWhatsApp, 120, 1)]
    [InlineData(Envio.TextoWhatsApp, 1, 3)]
    [InlineData(Envio.TextoWhatsApp, 6, 1)]
    [InlineData(Envio.TextoWhatsApp, 120, 1, true)]
    public async Task Un_429_consta_como_no_enviado(Envio envio, int? segundosDeEspera, int intentos, bool comoFecha = false)
    {
        var red = new Red((peticion, _, _) =>
        {
            if (!EsElEnvio(envio, peticion))
                return Task.FromResult(Correcta(peticion));

            var rechazo = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            if (segundosDeEspera is { } segundos)
                rechazo.Headers.RetryAfter = comoFecha
                    ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(segundos))
                    : new RetryConditionHeaderValue(TimeSpan.FromSeconds(segundos));
            return Task.FromResult(rechazo);
        });
        await using var servicios = Componer(red);

        var resultado = await EnviarAsync(servicios, envio);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().EndWith(".ErrorEnvio");
        red.Peticiones.Count(p => EsElEnvio(envio, p)).Should().Be(intentos);
        red.Peticiones.Any(p => p.Metodo == HttpMethod.Delete).Should().Be(envio == Envio.EnvioDeBorradorGraph);
    }

    /// <summary>Crear el borrador no entrega nada. En la llamada que entrega, el borrador se deja: el correo pudo salir.</summary>
    private static void AfirmarIncierto(Envio envio, Result resultado, Red red)
    {
        resultado.EsFallido.Should().BeTrue();
        if (envio == Envio.BorradorGraph)
            resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorEnvio");
        else
            resultado.Error.Should().Be(envio == Envio.TextoWhatsApp ? EnvioIncierto.WhatsApp : EnvioIncierto.Correo);
        red.Peticiones.Should().NotContain(p => p.Metodo == HttpMethod.Delete);
    }

    [Fact]
    public async Task Una_lectura_de_Graph_con_503_se_reintenta()
    {
        var red = new Red((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await using var servicios = Componer(red);

        await servicios.GetRequiredService<Microsoft365GraphClient>().ObtenerBuzonEmailAsync(Token, CancellationToken.None);

        red.Peticiones.Should().HaveCount(3).And.OnlyContain(p => p.Metodo == HttpMethod.Get);
    }

    [Fact]
    public async Task Una_lectura_de_WhatsApp_con_503_se_reintenta()
    {
        var red = new Red((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await using var servicios = Componer(red);

        await servicios.GetRequiredService<IWhatsAppCloudApiClient>().DescargarMediaAsync(Token, "media-1", CancellationToken.None);

        red.Peticiones.Should().HaveCount(3).And.OnlyContain(p => p.Metodo == HttpMethod.Get);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_o_eliminar_una_suscripcion_conserva_su_reintento(bool renovar)
    {
        var red = new Red((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        }));
        await using var servicios = Componer(red);
        var graph = servicios.GetRequiredService<Microsoft365GraphClient>();

        if (renovar)
            await graph.RenovarSuscripcionAsync(Token, "suscripcion-1", CancellationToken.None);
        else
            await graph.EliminarSuscripcionAsync(Token, "suscripcion-1", CancellationToken.None);

        red.Peticiones.Should().HaveCount(3)
            .And.OnlyContain(p => p.Metodo == (renovar ? HttpMethod.Patch : HttpMethod.Delete));
    }

    [Fact]
    public async Task El_canje_de_tokens_conserva_su_reintento()
    {
        var red = new Red((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await using var servicios = Componer(red);

        await servicios.GetRequiredService<Microsoft365GraphClient>().RefrescarTokensAsync("refresco", CancellationToken.None);

        red.Peticiones.Should().HaveCount(3).And.OnlyContain(p => p.Metodo == HttpMethod.Post);
    }

    private static async Task<Result> EnviarAsync(IServiceProvider servicios, Envio envio)
    {
        var graph = servicios.GetRequiredService<Microsoft365GraphClient>();
        return envio switch
        {
            Envio.RespuestaGraph => await graph.EnviarRespuestaAsync(
                Token, Buzon, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, CancellationToken.None),
            Envio.BorradorGraph or Envio.EnvioDeBorradorGraph => await graph.EnviarNuevoMensajeAsync(
                Token, Buzon, ["destino@ejemplo.test"], "asunto", "cuerpo", null,
                _ => Task.FromResult(true), CancellationToken.None),
            _ => await servicios.GetRequiredService<IWhatsAppCloudApiClient>().EnviarTextoAsync(
                Token, "linea-1", "+34600000000", "texto", CancellationToken.None),
        };
    }

    private static bool EsElEnvio(Envio envio, (HttpMethod Metodo, string Ruta) peticion) =>
        peticion.Metodo == HttpMethod.Post && envio switch
        {
            Envio.RespuestaGraph => peticion.Ruta.EndsWith("/reply", StringComparison.Ordinal),
            Envio.BorradorGraph => peticion.Ruta.EndsWith("/me/messages", StringComparison.Ordinal),
            Envio.EnvioDeBorradorGraph => peticion.Ruta.EndsWith("/send", StringComparison.Ordinal),
            _ => peticion.Ruta.EndsWith("/linea-1/messages", StringComparison.Ordinal),
        };

    private static bool EsLecturaDelDestino((HttpMethod Metodo, string Ruta) peticion) =>
        peticion.Metodo == HttpMethod.Get && peticion.Ruta.EndsWith("/messages/origen", StringComparison.Ordinal);

    private static HttpResponseMessage Correcta((HttpMethod Metodo, string Ruta) peticion) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                EsLecturaDelDestino(peticion)
                    ? LecturaDelDestinoGraph.Json()
                : peticion.Ruta.EndsWith("/linea-1/messages", StringComparison.Ordinal)
                    ? """{"messages":[{"id":"wamid-1"}]}"""
                    : """{"id":"borrador-1","conversationId":"hilo-1"}""",
                Encoding.UTF8, "application/json"),
        };

    private static ServiceProvider Componer(Red red, TimeSpan? timeoutPorIntento = null)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
        }).Build();

        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(configuracion);
        servicios.AddApplication();
        servicios.AddInfrastructure(configuracion, new EntornoDeProduccion());

        // Los nombres son los que AddHttpClient<T> da a cada cliente tipado.
        foreach (var nombre in new[] { nameof(Microsoft365GraphClient), nameof(IWhatsAppCloudApiClient) })
            servicios.AddHttpClient(nombre).ConfigurePrimaryHttpMessageHandler(() => red);

        servicios.ConfigureAll<HttpStandardResilienceOptions>(opciones =>
        {
            opciones.Retry.Delay = TimeSpan.Zero;
            if (timeoutPorIntento is { } limite)
                opciones.AttemptTimeout.Timeout = limite;
        });

        return servicios.BuildServiceProvider();
    }

    private sealed class Red(
        Func<(HttpMethod Metodo, string Ruta), int, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Metodo, string Ruta)> Peticiones { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var peticion = (request.Method, request.RequestUri!.AbsolutePath);
            Peticiones.Add(peticion);
            return responder(peticion, Peticiones.Count, cancellationToken);
        }

        // La factoría libera su manejador primario; este es de la prueba y no tiene nada que liberar.
        protected override void Dispose(bool disposing) { }
    }

    private sealed class EntornoDeProduccion : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
