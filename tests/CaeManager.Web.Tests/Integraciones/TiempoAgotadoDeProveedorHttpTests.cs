using System.Net;
using System.Text;
using CaeManager.Application.Comunicaciones;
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
/// Un tiempo de espera agotado de Microsoft Graph o de Meta termina en un <see cref="Result"/> fallido y no en una
/// excepción; la cancelación pedida por quien llama se sigue propagando. Los clientes son los que registra
/// <c>AddInfrastructure</c>, con su resiliencia real: solo se sustituyen el manejador de red y las esperas.
/// </summary>
public class TiempoAgotadoDeProveedorHttpTests
{
    private const string Token = "token-de-prueba";
    private const string TiempoAgotado = "Integraciones.Microsoft365.TiempoAgotado";
    private const string ErrorEnvio = "Integraciones.Microsoft365.ErrorEnvio";
    private const string TiempoAgotadoWhatsApp = "Integraciones.WhatsApp.TiempoAgotado";

    /// <summary>
    /// Plazo por intento de las pruebas que lo dejan vencer. Puede ser corto sin volverse inestable: las respuestas que
    /// no se retienen se completan en el acto, y la resiliencia solo corta lo que sigue esperando.
    /// </summary>
    private static readonly TimeSpan PlazoCorto = TimeSpan.FromMilliseconds(200);

    private static readonly BuzonGraph Buzon = new("buzon@ejemplo.test", EsCompartido: false);

    /// <summary>Cada petición a un proveedor que puede quedarse sin respuesta.</summary>
    public enum Llamada
    {
        TokenDeAplicacion,
        CanjeDeTokens,
        Perfil,
        IdentidadDelBuzon,
        Respuesta,
        CrearRespuestaConMarca,
        EnvioDeRespuestaConMarca,
        BorradorNuevo,
        EnvioDeBorradorNuevo,
        Mensaje,
        Adjunto,
        Carpetas,
        CarpetasHijas,
        Mensajes,
        CrearSuscripcion,
        RenovarSuscripcion,
        EliminarSuscripcion,
        Recibidos,
        TextoWhatsApp,
        MetadatosDeMedia,
        BinarioDeMedia,
    }

    public static TheoryData<Llamada> Todas() => new(Enum.GetValues<Llamada>());

    /// <summary>El plazo que vence es el del intento, en la resiliencia: llega como <c>TimeoutRejectedException</c>.</summary>
    [Theory]
    [MemberData(nameof(Todas))]
    public async Task Sin_respuesta_a_tiempo_devuelve_un_fallo_controlado(Llamada llamada)
    {
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLaLlamada(llamada, peticion))
                await Task.Delay(Timeout.Infinite, cancelacion);
            return Correcta(peticion);
        });
        await using var servicios = Componer(red, timeoutPorIntento: PlazoCorto);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None);

        AfirmarTiempoAgotado(llamada, resultado);
    }

    /// <summary>El plazo que vence es el de <c>HttpClient</c>: llega como <c>TaskCanceledException</c>.</summary>
    [Theory]
    [MemberData(nameof(Todas))]
    public async Task El_plazo_de_HttpClient_devuelve_el_mismo_fallo(Llamada llamada)
    {
        var red = new Red((peticion, _) => EsLaLlamada(llamada, peticion)
            ? throw new TaskCanceledException()
            : Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None);

        AfirmarTiempoAgotado(llamada, resultado);
    }

    [Theory]
    [MemberData(nameof(Todas))]
    public async Task La_cancelacion_pedida_por_quien_llama_se_propaga(Llamada llamada)
    {
        using var quienLlama = new CancellationTokenSource();
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLaLlamada(llamada, peticion))
            {
                await quienLlama.CancelAsync();
                await Task.Delay(Timeout.Infinite, cancelacion);
            }

            return Correcta(peticion);
        });
        await using var servicios = Componer(red);

        var llamar = () => LlamarAsync(servicios, llamada, quienLlama.Token);

        await llamar.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Si_no_da_tiempo_a_leer_la_marca_el_borrador_se_borra_y_no_se_envia()
    {
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLecturaDeLaMarca(peticion))
                await Task.Delay(Timeout.Infinite, cancelacion);
            return Correcta(peticion);
        });
        await using var servicios = Componer(red, timeoutPorIntento: PlazoCorto);

        var resultado = await LlamarAsync(servicios, Llamada.EnvioDeRespuestaConMarca, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErrorEnvio);
        red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"));
        red.Peticiones.Should().NotContain(p => p.Ruta.EndsWith("/send", StringComparison.Ordinal));
    }

    private static void AfirmarTiempoAgotado(Llamada llamada, Result resultado)
    {
        var (codigo, mensaje) = llamada is Llamada.TextoWhatsApp or Llamada.MetadatosDeMedia or Llamada.BinarioDeMedia
            ? (TiempoAgotadoWhatsApp, "Meta no respondió a tiempo.")
            : (TiempoAgotado, "Microsoft no respondió a tiempo.");

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        resultado.Error.Mensaje.Should().Be(mensaje);
    }

    private static async Task<Result> LlamarAsync(IServiceProvider servicios, Llamada llamada, CancellationToken cancelacion)
    {
        var graph = servicios.GetRequiredService<Microsoft365GraphClient>();
        var whatsApp = servicios.GetRequiredService<IWhatsAppCloudApiClient>();
        return llamada switch
        {
            Llamada.TokenDeAplicacion => await graph.ObtenerTokenAplicacionAsync(Guid.NewGuid().ToString(), cancelacion),
            Llamada.CanjeDeTokens => await graph.RefrescarTokensAsync("refresco", cancelacion),
            Llamada.Perfil => await graph.ObtenerBuzonEmailAsync(Token, cancelacion),
            Llamada.IdentidadDelBuzon => await graph.ObtenerIdentidadBuzonAsync(Token, Buzon, cancelacion),
            Llamada.Respuesta => await graph.EnviarRespuestaAsync(Token, Buzon, "origen", "cuerpo", null, cancelacion),
            Llamada.CrearRespuestaConMarca or Llamada.EnvioDeRespuestaConMarca => await graph.EnviarRespuestaAsync(
                Token, Buzon, "origen", "cuerpo", null, cancelacion, contenidoIaRevisada: true),
            Llamada.BorradorNuevo or Llamada.EnvioDeBorradorNuevo => await graph.EnviarNuevoMensajeAsync(
                Token, Buzon, ["destino@ejemplo.test"], "asunto", "cuerpo", null, _ => Task.FromResult(true), cancelacion),
            Llamada.Mensaje => await graph.ObtenerMensajeAsync(Token, Buzon, "mensaje-1", cancelacion),
            Llamada.Adjunto => await graph.ObtenerContenidoAdjuntoAsync(Token, Buzon, "mensaje-1", "adjunto-1", cancelacion),
            Llamada.Carpetas or Llamada.CarpetasHijas => await graph.ListarCarpetasAsync(
                Token, Buzon, _ => Task.FromResult(true), cancelacion),
            Llamada.Mensajes => await graph.ListarMensajesAsync(Token, Buzon, "carpeta-1", 10, 0, cancelacion),
            Llamada.CrearSuscripcion => await graph.CrearSuscripcionAsync(
                Token, Buzon, "https://ejemplo.test/aviso", "estado", cancelacion),
            Llamada.RenovarSuscripcion => await graph.RenovarSuscripcionAsync(Token, "suscripcion-1", cancelacion),
            Llamada.EliminarSuscripcion => await graph.EliminarSuscripcionAsync(Token, "suscripcion-1", cancelacion),
            Llamada.Recibidos => await graph.ListarRecibidosDesdeAsync(Token, Buzon, DateTime.UtcNow.AddHours(-1), cancelacion),
            Llamada.TextoWhatsApp => await whatsApp.EnviarTextoAsync(Token, "linea-1", "+34600000000", "texto", cancelacion),
            _ => await whatsApp.DescargarMediaAsync(Token, "media-1", cancelacion),
        };
    }

    private static bool EsLecturaDeLaMarca((HttpMethod Metodo, string Ruta) peticion) =>
        peticion.Metodo == HttpMethod.Get && peticion.Ruta.EndsWith("/messages/borrador-1", StringComparison.Ordinal);

    private static bool EsLaLlamada(Llamada llamada, (HttpMethod Metodo, string Ruta) peticion)
    {
        var (metodo, ruta) = peticion;
        bool Es(HttpMethod esperado, string final) => metodo == esperado && ruta.EndsWith(final, StringComparison.Ordinal);

        return llamada switch
        {
            Llamada.TokenDeAplicacion or Llamada.CanjeDeTokens => Es(HttpMethod.Post, "/oauth2/v2.0/token"),
            Llamada.Perfil => Es(HttpMethod.Get, "/v1.0/me"),
            Llamada.IdentidadDelBuzon => Es(HttpMethod.Get, "/mailFolders('Inbox')"),
            Llamada.Respuesta => Es(HttpMethod.Post, "/reply"),
            Llamada.CrearRespuestaConMarca => Es(HttpMethod.Post, "/createReply"),
            Llamada.EnvioDeRespuestaConMarca or Llamada.EnvioDeBorradorNuevo => Es(HttpMethod.Post, "/send"),
            Llamada.BorradorNuevo => Es(HttpMethod.Post, "/v1.0/me/messages"),
            Llamada.Mensaje => Es(HttpMethod.Get, "/messages/mensaje-1"),
            Llamada.Adjunto => Es(HttpMethod.Get, "/$value"),
            Llamada.Carpetas => Es(HttpMethod.Get, "/me/mailFolders"),
            Llamada.CarpetasHijas => Es(HttpMethod.Get, "/childFolders"),
            Llamada.Mensajes => Es(HttpMethod.Get, "/mailFolders/carpeta-1/messages"),
            Llamada.CrearSuscripcion => Es(HttpMethod.Post, "/subscriptions"),
            Llamada.RenovarSuscripcion => Es(HttpMethod.Patch, "/subscriptions/suscripcion-1"),
            Llamada.EliminarSuscripcion => Es(HttpMethod.Delete, "/subscriptions/suscripcion-1"),
            Llamada.Recibidos => Es(HttpMethod.Get, "/mailFolders('Inbox')/messages"),
            Llamada.TextoWhatsApp => Es(HttpMethod.Post, "/linea-1/messages"),
            Llamada.MetadatosDeMedia => Es(HttpMethod.Get, "/media-1"),
            _ => Es(HttpMethod.Get, "/binario-1"),
        };
    }

    private static HttpResponseMessage Correcta((HttpMethod Metodo, string Ruta) peticion)
    {
        var ruta = peticion.Ruta;
        var cuerpo =
            EsLecturaDeLaMarca(peticion)
                ? $$"""{"internetMessageHeaders":[{"name":"{{OrigenContenidoEnvio.NombreCabecera}}","value":"{{OrigenContenidoEnvio.ValorCabeceraIaRevisada}}"}]}"""
            : ruta.EndsWith("/mailFolders", StringComparison.Ordinal)
                ? """{"value":[{"id":"carpeta-1","displayName":"Entrada"}]}"""
            : ruta.EndsWith("/media-1", StringComparison.Ordinal)
                ? """{"url":"https://lookaside.fbsbx.com/binario-1","mime_type":"application/pdf"}"""
            : """{"id":"borrador-1","conversationId":"hilo-1"}""";

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
    }

    private static ServiceProvider Componer(Red red, TimeSpan? timeoutPorIntento = null)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["Integraciones:Microsoft365:ClientId"] = "cliente-de-prueba",
            ["Integraciones:Microsoft365:ClientSecret"] = "secreto-de-prueba",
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
        Func<(HttpMethod Metodo, string Ruta), CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Metodo, string Ruta)> Peticiones { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var peticion = (request.Method, request.RequestUri!.AbsolutePath);
            Peticiones.Add(peticion);
            return responder(peticion, cancellationToken);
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
