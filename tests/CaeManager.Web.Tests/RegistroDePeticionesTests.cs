using System.Collections.Concurrent;
using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace CaeManager.Web.Tests;

/// <summary>
/// La línea por petición, tal como la deja su configuración. Se lee con la plantilla de Serilog, sin
/// <see cref="FormatoDeTextoDelRegistro"/>, que tiene sus propias pruebas.
/// </summary>
public class RegistroDePeticionesTests
{
    [Theory]
    [InlineData("/uno%0Ados", "/unodos")]
    [InlineData("/uno%0D%0Ados", "/unodos")]
    [InlineData("/uno%E2%80%A8dos", "/unodos")]
    [InlineData("/uno%09dos", "/unodos")]
    [InlineData("/informaci%C3%B3n", "/información")]
    [InlineData("/documentos", "/documentos")]
    public async Task Cada_peticion_ocupa_una_sola_linea_y_conserva_metodo_ruta_y_codigo(string pedida, string registrada)
    {
        var lineas = await PedirAsync(pedida, _ => { });

        lineas.Should().ContainSingle().Which.Should()
            .MatchRegex($@"\[INF\] HTTP GET {registrada} responded 404 in [0-9.]+ ms\n$");
        lineas[0].Count(c => c is '\n' or '\r' or '\u2028' or '\t').Should().Be(1, "solo el salto que cierra la línea");
    }

    [Fact]
    public async Task La_linea_sigue_llevando_el_Tenant_y_el_usuario()
    {
        var tenant = Guid.NewGuid();
        var usuario = Guid.NewGuid().ToString();
        var eventos = new Eventos();

        await PedirAsync("/documentos", app => app.Use((contexto, siguiente) =>
        {
            contexto.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario)], "prueba"));
            return siguiente(contexto);
        }), tenant, eventos);

        var propiedades = eventos.Todos.Should().ContainSingle().Subject.Properties;
        propiedades["TenantId"].Should().Be(new ScalarValue(tenant));
        propiedades["UsuarioId"].Should().Be(new ScalarValue(usuario));
        propiedades["StatusCode"].Should().Be(new ScalarValue(404));
        propiedades.Should().ContainKey("Elapsed");
    }

    [Fact]
    public async Task Una_peticion_que_acaba_en_500_sale_como_error_y_con_la_ruta_pedida()
    {
        var lineas = await PedirAsync("/uno%0Ados", app =>
        {
            app.UseExceptionHandler(error => error.Run(_ => Task.CompletedTask));
            app.Run(_ => throw new InvalidOperationException("fallo simulado"));
        });

        lineas.Should().ContainSingle(l => l.Contains(" responded ", StringComparison.Ordinal))
            .Which.Should().MatchRegex(@"^\[ERR\] HTTP GET /unodos responded 500 in [0-9.]+ ms\n$");
    }

    private static async Task<List<string>> PedirAsync(
        string ruta, Action<WebApplication> pasos, Guid? tenantId = null, Eventos? eventos = null)
    {
        eventos ??= new Eventos();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var registro = new LoggerConfiguration()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning).WriteTo.Sink(eventos).CreateLogger();
        builder.Services.AddSerilog(registro);
        builder.Services.AddScoped<ITenantActual>(_ => new TenantFijo(tenantId));

        await using var app = builder.Build();
        app.UseSerilogRequestLogging(opciones =>
        {
            RegistroDePeticiones.Configurar(opciones);
            opciones.Logger = registro; // Sin esto usaría Log.Logger, que es estático y lo comparten las demás pruebas.
        });
        pasos(app);
        await app.StartAsync();
        using var cliente = new HttpClient
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()),
        };
        using (await cliente.GetAsync(ruta)) { }
        // Parar espera a que cierre la petición, que es cuando se escribe su línea.
        await app.StopAsync();

        var formato = new MessageTemplateTextFormatter("[{Level:u3}] {Message:lj}\n{Exception}");
        return eventos.Todos.Select(e =>
        {
            using var texto = new StringWriter();
            formato.Format(e, texto);
            return texto.ToString();
        }).ToList();
    }

    private sealed class Eventos : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Todos { get; } = new();
        public void Emit(LogEvent logEvent) => Todos.Enqueue(logEvent);
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
