using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Comercial.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Comercial;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Web.Api.Comercial;
using CaeManager.Web.Api.Integraciones;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

public class WebhooksAutenticacionHttpTests
{
    private const string Secreto = "secreto_solo_fixture_http_72941";
    private const string SecretoAjeno = "secreto_ajeno_fixture_http_86352";
    private const string HexValido = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string HexInvalido = "gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg";

    [Theory]
    [InlineData("POST", "token+con/igual=")]
    [InlineData("POST", "Validation: Testing client application reachability for subscription Request-Id: 25f8b8e2")]
    [InlineData("POST", "<script>alert('x')</script>")]
    [InlineData("GET", "<script>alert('x')</script>")]
    public async Task Validacion_graph_responde_antes_de_leer_el_cuerpo(string metodo, string token)
    {
        var resultado = await EnviarAsync("microsoft365", "ausente",
            "validationToken=" + Uri.EscapeDataString(token), new HttpMethod(metodo));

        // Eco intacto: escapar el token rompería la validación de Graph. El
        // marcado no se ejecuta porque es text/plain con nosniff.
        resultado.Estado.Should().Be(HttpStatusCode.OK);
        resultado.TipoContenido.Should().Be("text/plain");
        resultado.Nosniff.Should().Be("nosniff");
        resultado.Cuerpo.Should().Be(token);
        resultado.Llamadas.Should().BeEmpty();
        resultado.Logs.Should().NotContain(token);
    }

    [Fact]
    public async Task Validacion_graph_decodifica_el_formato_de_graph_y_admite_1024_caracteres()
    {
        // Graph codifica los espacios como '+' y los ':' como %3a.
        var resultado = await EnviarAsync("microsoft365", "ausente",
            "validationToken=Validation%3a+Testing+client+application+reachability");
        resultado.Estado.Should().Be(HttpStatusCode.OK);
        resultado.Cuerpo.Should().Be("Validation: Testing client application reachability");

        var limite = new string('a', 1024);
        resultado = await EnviarAsync("microsoft365", "ausente", "validationToken=" + limite);
        resultado.Estado.Should().Be(HttpStatusCode.OK);
        resultado.Cuerpo.Should().Be(limite);
    }

    [Fact]
    public async Task Validacion_graph_rechaza_token_demasiado_largo()
    {
        var token = new string('a', 1025);
        var resultado = await EnviarAsync("microsoft365", "ausente", "validationToken=" + token);

        resultado.Estado.Should().Be(HttpStatusCode.BadRequest);
        resultado.Llamadas.Should().BeEmpty();
        resultado.Logs.Should().NotContain(token);
    }

    [Theory]
    [InlineData("validationToken=uno&validationToken=dos")]
    [InlineData("validationToken=")]
    [InlineData("validationToken=+++")]
    public async Task Validacion_graph_rechaza_token_largo_repetido_o_vacio_sin_efectos(string consulta)
    {
        var resultado = await EnviarAsync("microsoft365", "ausente", consulta);

        resultado.Estado.Should().Be(HttpStatusCode.BadRequest);
        resultado.Llamadas.Should().BeEmpty();
        resultado.Logs.Should().NotContain(consulta);
    }

    [Theory]
    [InlineData("whatsapp", "ausente")]
    [InlineData("whatsapp", "erronea")]
    [InlineData("microsoft365", "ausente")]
    [InlineData("microsoft365", "erronea")]
    [InlineData("stripe", "ausente")]
    [InlineData("stripe", "erronea")]
    public async Task Credencial_ausente_o_erronea_rechaza_sin_efectos_ni_secretos_en_logs(
        string proveedor, string credencial)
    {
        var resultado = await EnviarAsync(proveedor, credencial);

        resultado.Estado.Should().Be(HttpStatusCode.Unauthorized);
        resultado.Llamadas.Should().NotContain("Agregar");
        resultado.Llamadas.Should().NotContain("SaveChangesAsync");
        resultado.Llamadas.Should().NotContain("Despertar");
        resultado.Llamadas.Should().NotContain("get_Tenants");
        resultado.Llamadas.Should().NotContain("ParticionarPorPhoneNumberId");
        resultado.Llamadas.Should().NotContain("ResolverPorPhoneNumberIdAsync");
        resultado.Llamadas.Should().NotContain("AmbitoTenantAntesDeVerificar");
        resultado.Llamadas.Contains("LeerCuerpo").Should().Be(proveedor == "microsoft365" || credencial != "ausente");
        if (proveedor == "microsoft365")
            resultado.Llamadas.Count(x => x == "VerificarAsync").Should().Be(credencial == "ausente" ? 0 : 1);
        resultado.Logs.Should().NotContain(Secreto).And.NotContain(SecretoAjeno);
        // La excepción del SDK de Stripe no se registra: ni su mensaje ni su traza.
        resultado.Logs.Should().NotContain("Stripe.StripeException").And.NotContain("   at ");
    }

    [Theory]
    [InlineData("whatsapp", "md5=0123")]
    [InlineData("whatsapp", "sha256=0123")]
    [InlineData("whatsapp", "sha256=" + HexInvalido)]
    [InlineData("whatsapp", "sha512=" + HexValido)]
    [InlineData("stripe", "t=1,v0=0123")]
    [InlineData("stripe", "t=1,v1=0123")]
    [InlineData("stripe", "t=1,v1=" + HexInvalido)]
    [InlineData("stripe", "t=invalido,v1=" + HexValido)]
    [InlineData("stripe", "v1=" + HexValido)]
    [InlineData("stripe", "t=1,v1=" + HexValido + ",sin-valor")]
    [InlineData("stripe", "t=1,v0=" + HexValido)]
    public async Task Firma_malformada_rechaza_antes_de_leer_o_consultar(string proveedor, string firma)
    {
        var resultado = await EnviarAsync(proveedor, "ausente", firmaForzada: firma);

        resultado.Estado.Should().Be(HttpStatusCode.Unauthorized);
        resultado.Llamadas.Should().BeEmpty();
        resultado.Logs.Should().NotContain(firma);
    }

    [Theory]
    [InlineData("""{"value":[{"subscriptionId":"subscription_fixture"}]}""", false)]
    [InlineData("""{"value": [""", false)]
    [InlineData($$"""{"value":[{"subscriptionId":"subscription_fixture","resource":"~","clientState":"{{Secreto}}"}]}""", true)]
    public async Task Graph_sin_clientState_o_con_json_invalido_no_consulta_ni_persiste(string payload, bool utf8Invalido)
    {
        var cuerpo = Encoding.UTF8.GetBytes(payload);
        if (utf8Invalido)
            cuerpo[Array.IndexOf(cuerpo, (byte)'~')] = 0xff;

        var resultado = await EnviarAsync("microsoft365", "ausente", cuerpoForzado: cuerpo);

        resultado.Estado.Should().Be(HttpStatusCode.Unauthorized);
        resultado.Llamadas.Should().Equal("LeerCuerpo");
    }

    [Theory]
    [InlineData("whatsapp", HttpStatusCode.OK)]
    [InlineData("microsoft365", HttpStatusCode.Accepted)]
    [InlineData("stripe", HttpStatusCode.OK)]
    public async Task Credencial_valida_alcanza_la_rama_posterior_a_la_autenticacion(
        string proveedor, HttpStatusCode esperado)
    {
        var resultado = await EnviarAsync(proveedor, "valida");

        resultado.Estado.Should().Be(esperado);
        resultado.Llamadas.Should().Contain("LeerCuerpo");
        resultado.Llamadas.Should().NotContain("AmbitoTenantAntesDeVerificar");
        if (proveedor != "stripe")
        {
            resultado.Llamadas.Count(x => x == "Agregar").Should().Be(1);
            resultado.Llamadas.Count(x => x == "SaveChangesAsync").Should().Be(1);
        }
        if (proveedor == "whatsapp")
            resultado.Llamadas.Count(x => x == "Despertar").Should().Be(1);
        if (proveedor == "microsoft365")
            resultado.Llamadas.Count(x => x == "VerificarAsync").Should().Be(1);
        resultado.Logs.Should().NotContain(Secreto);
    }

    private static async Task<(HttpStatusCode Estado, string[] Llamadas, string Logs, string? TipoContenido, string Cuerpo, string? Nosniff)> EnviarAsync(
        string proveedor, string credencial, string? consulta = null, HttpMethod? metodo = null,
        string? firmaForzada = null, byte[]? cuerpoForzado = null)
    {
        var llamadas = new ConcurrentQueue<string>();
        var logs = new CapturaLogs();
        var tenantId = Guid.NewGuid();
        var conexionId = Guid.NewGuid();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddSingleton(Options.Create(new WhatsAppCloudApiOptions { AppSecret = Secreto }));
        builder.Services.AddSingleton<IEventoWebhookRepository>(Crear<IEventoWebhookRepository>(llamadas, (_, _) => null));
        builder.Services.AddSingleton<IUnitOfWork>(Crear<IUnitOfWork>(llamadas, (_, _) => Task.FromResult(1)));
        builder.Services.AddSingleton<ISenalIngestaWhatsApp>(Crear<ISenalIngestaWhatsApp>(llamadas, (_, _) => null));
        builder.Services.AddSingleton<IWhatsAppCloudApiClient>(Crear<IWhatsAppCloudApiClient>(llamadas,
            (metodo, _) => metodo == "ParticionarPorPhoneNumberId"
                ? new FragmentoWebhookWhatsAppDto[] { new("linea_fixture", "{}") }
                : throw new InvalidOperationException(metodo)));
        builder.Services.AddSingleton<IWebhookWhatsAppTenantResolver>(Crear<IWebhookWhatsAppTenantResolver>(llamadas,
            (_, _) => Task.FromResult(new VerificacionWebhookWhatsAppDto(true, tenantId, conexionId))));
        // El resolver criptográfico de Graph se prueba aparte: aquí se observa que el
        // endpoint respeta su resultado antes de persistir o establecer el Tenant.
        builder.Services.AddSingleton<IWebhookTenantResolver>(Crear<IWebhookTenantResolver>(llamadas,
            (_, argumentos) =>
            {
                // Ningún ámbito de Tenant puede estar abierto antes de verificar.
                if (AmbitoTenantExplicito.TenantIdActual is not null)
                    llamadas.Enqueue("AmbitoTenantAntesDeVerificar");
                return Task.FromResult(new VerificacionWebhookDto(
                    (string)argumentos![1]! == Secreto, tenantId));
            }));
        builder.Services.AddSingleton(Options.Create(new Microsoft365GraphOptions()));
        builder.Services.AddHttpClient<IMicrosoft365GraphClient, Microsoft365GraphClient>();
        builder.Services.AddSingleton<ITenantsQueryContext>(Crear<ITenantsQueryContext>(llamadas,
            (metodo, _) => throw new InvalidOperationException($"Consulta prematura: {metodo}")));
        builder.Services.AddSingleton<IPaymentProvider>(servicios => new StripePaymentProvider(
            Options.Create(new StripeOptions { ApiKey = "sk_test_falsa", WebhookSecret = Secreto }),
            servicios.GetRequiredService<ILogger<StripePaymentProvider>>()));
        builder.Services.AddSingleton<ITransaccionDeComando>(Crear<ITransaccionDeComando>(llamadas,
            (metodo, _) => throw new InvalidOperationException($"Transacción prematura: {metodo}")));
        builder.Services.AddSingleton<IBloqueoSuscripcionStripe>(Crear<IBloqueoSuscripcionStripe>(llamadas,
            (metodo, _) => throw new InvalidOperationException($"Candado prematuro: {metodo}")));
        builder.Services.AddSingleton<IDescarteCambiosPendientes>(Crear<IDescarteCambiosPendientes>(llamadas,
            (metodo, _) => throw new InvalidOperationException($"Descarte prematuro: {metodo}")));
        builder.Services.AddSingleton<IProcesadorWebhookSuscripcion, ProcesadorWebhookSuscripcion>();
        await using var app = builder.Build();
        app.Use(async (contexto, siguiente) =>
        {
            contexto.Request.EnableBuffering();
            var cuerpo = contexto.Request.Body;
            contexto.Response.OnStarting(() =>
            {
                if (cuerpo.Position > 0)
                    llamadas.Enqueue("LeerCuerpo");
                return Task.CompletedTask;
            });
            await siguiente(contexto);
        });
        app.MapWebhookWhatsAppEndpoints();
        app.MapWebhookMicrosoft365Endpoints();
        app.MapWebhookStripeEndpoints();
        await app.StartAsync();
        try
        {
            var direccion = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(direccion) };
            var payload = proveedor == "stripe"
                ? """{"id":"evt_http","object":"event","type":"customer.updated","data":{"object":{"id":"cus_http","object":"customer"}}}"""
                : "{}";
            if (proveedor == "microsoft365")
            {
                var notificacion = new
                {
                    clientState = credencial == "ausente" ? null : credencial == "valida" ? Secreto : SecretoAjeno,
                    subscriptionId = "subscription_fixture"
                };
                payload = JsonSerializer.Serialize(new { value = new[] { notificacion } });
            }
            var ruta = proveedor == "stripe" ? "/api/comercial/webhooks/stripe/"
                : proveedor == "microsoft365" ? $"/api/integraciones/webhooks/microsoft365/{conexionId}"
                : "/api/integraciones/webhooks/whatsapp/";
            if (consulta is not null)
            {
                ruta += "?" + consulta;
                payload = "cuerpo no válido";
            }
            metodo ??= HttpMethod.Post;
            using var peticion = new HttpRequestMessage(metodo, ruta);
            if (cuerpoForzado is not null)
            {
                peticion.Content = new ByteArrayContent(cuerpoForzado);
                peticion.Content.Headers.Add("Content-Type", "application/json");
            }
            else if (metodo == HttpMethod.Post)
                peticion.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            var cabeceraFirma = proveedor == "stripe" ? "Stripe-Signature" : "X-Hub-Signature-256";
            if (firmaForzada is not null)
                peticion.Headers.Add(cabeceraFirma, firmaForzada);
            else if (proveedor != "microsoft365" && credencial != "ausente")
            {
                var secretoFirma = credencial == "valida" ? Secreto : SecretoAjeno;
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var contenidoFirmado = proveedor == "stripe" ? $"{timestamp}.{payload}" : payload;
                var firma = Convert.ToHexString(HMACSHA256.HashData(
                    Encoding.UTF8.GetBytes(secretoFirma), Encoding.UTF8.GetBytes(contenidoFirmado))).ToLowerInvariant();
                peticion.Headers.Add(cabeceraFirma, proveedor == "stripe"
                    ? $"t={timestamp},v1={new string('0', 64)},v0=fixture,v1={firma}"
                    : $"sha256={firma}");
            }
            using var respuesta = await http.SendAsync(peticion);
            return (respuesta.StatusCode, llamadas.ToArray(), string.Join('\n', logs.Mensajes),
                respuesta.Content.Headers.ContentType?.MediaType, await respuesta.Content.ReadAsStringAsync(),
                respuesta.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) ? string.Join(',', nosniff) : null);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static T Crear<T>(ConcurrentQueue<string> llamadas, Func<string, object?[]?, object?> ejecutar)
        where T : class
    {
        var resultado = DispatchProxy.Create<T, Espia>();
        var espia = (Espia)(object)resultado;
        espia.Llamadas = llamadas;
        espia.Ejecutar = ejecutar;
        return resultado;
    }

    public class Espia : DispatchProxy
    {
        public ConcurrentQueue<string> Llamadas { get; set; } = null!;
        public Func<string, object?[]?, object?> Ejecutar { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var nombre = targetMethod!.Name;
            Llamadas.Enqueue(nombre);
            return Ejecutar(nombre, args);
        }
    }

    private sealed class CapturaLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Mensajes { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturaLogger(Mensajes);
        public void Dispose() { }

        private sealed class CapturaLogger(ConcurrentQueue<string> mensajes) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => mensajes.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }
}
