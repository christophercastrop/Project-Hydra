using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Limitador de <c>/_blazor</c> (<see cref="LimitadorConexionesBlazor"/>) montado como en <c>Program.cs</c>: limitador
/// global, rechazo común de <see cref="LimitadorExtension.RechazarAsync"/> y páginas de estado delante, sobre Kestrel.
/// El usuario lo fija un middleware de prueba antes del limitador, donde en la aplicación lo fija la cookie.
/// </summary>
public class LimitadorConexionesBlazorTests
{
    private const string CabeceraUsuario = "X-Usuario-Prueba";

    [Fact]
    public async Task La_negociacion_por_encima_del_tope_recibe_429_sin_cuerpo_y_otro_usuario_sigue()
    {
        await using var servidor = await ServidorAsync(negociacionesPorMinuto: 3, conexionesSimultaneas: 20);

        for (var i = 0; i < 3; i++)
            (await servidor.NegociarAsync("a")).Should().Be(HttpStatusCode.OK, $"la negociación {i + 1} de 3 entra");

        using var rechazo = await servidor.Cliente.SendAsync(Negociacion("a"));
        rechazo.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await rechazo.Content.ReadAsStringAsync()).Should().BeEmpty("el 429 no se reejecuta hacia /not-found");

        (await servidor.NegociarAsync("b")).Should().Be(HttpStatusCode.OK, "el cupo es por usuario");
        (await servidor.NegociarAsync(null)).Should().Be(HttpStatusCode.OK, "sin sesión, el cupo es el de la IP");
        (await servidor.NegociarAsync("a", ruta: "/_blazor/negotiate/")).Should().Be(HttpStatusCode.TooManyRequests,
            "la barra final no abre un cupo nuevo");
        (await servidor.NegociarAsync("a", ruta: "/_BLAZOR/Negotiate")).Should().Be(HttpStatusCode.TooManyRequests,
            "el enrutado no distingue mayúsculas y el limitador tampoco");

        for (var i = 0; i < 5; i++)
            (await servidor.Cliente.PostAsync("/_blazor/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.OK,
                "desconectar libera circuitos y nunca se limita");
    }

    [Fact]
    public async Task Las_conexiones_abiertas_a_la_vez_por_encima_del_tope_reciben_429_y_al_cerrar_una_hay_hueco()
    {
        await using var servidor = await ServidorAsync(negociacionesPorMinuto: 100, conexionesSimultaneas: 2);

        var abiertas = new[] { servidor.ConectarAsync("a"), servidor.ConectarAsync("a") };
        await servidor.EsperarDentroAsync(2);

        (await servidor.ConectarAsync("a")).Should().Be(HttpStatusCode.TooManyRequests);
        var otroUsuario = servidor.ConectarAsync("b");
        await servidor.EsperarDentroAsync(3);

        servidor.Liberar();
        (await Task.WhenAll(abiertas)).Should().AllSatisfy(estado => estado.Should().Be(HttpStatusCode.OK));
        (await otroUsuario).Should().Be(HttpStatusCode.OK);
        (await servidor.ConectarAsync("a")).Should().Be(HttpStatusCode.OK, "al terminar las conexiones se libera el permiso");
    }

    [Fact]
    public void Un_transporte_sin_id_cuenta_como_conexion_nueva_y_uno_con_id_no()
    {
        using var limitador = PartitionedRateLimiter.Create<HttpContext, string>(LimitadorConexionesBlazor.ParticionConexionesNuevas);

        limitador.AttemptAcquire(Contexto("/_blazor")).IsAcquired.Should().BeTrue();
        limitador.AttemptAcquire(Contexto("/_blazor")).IsAcquired.Should().BeFalse("saltarse la negociación no esquiva el cupo");
        limitador.AttemptAcquire(Contexto("/_blazor/negotiate")).IsAcquired.Should().BeFalse("la negociación gasta el mismo cupo");
        limitador.AttemptAcquire(Contexto("/_blazor?id=")).IsAcquired.Should().BeFalse("SignalR trata un id vacío como conexión nueva");
        limitador.AttemptAcquire(Contexto("/_blazor?id")).IsAcquired.Should().BeFalse();
        limitador.AttemptAcquire(Contexto("/_Blazor/")).IsAcquired.Should().BeFalse("ni mayúsculas ni barra final abren cupo");

        for (var i = 0; i < 3; i++)
        {
            limitador.AttemptAcquire(Contexto("/_blazor?id=abc")).IsAcquired.Should().BeTrue("el sondeo largo de una conexión ya negociada no es conexión nueva");
            limitador.AttemptAcquire(Contexto("/_blazor/initializers")).IsAcquired.Should().BeTrue();
        }
    }

    private static DefaultHttpContext Contexto(string rutaYConsulta)
    {
        var partes = rutaYConsulta.Split('?');
        var contexto = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .Configure<OpcionesLimiteCircuitos>(o => o.NegociacionesPorMinuto = 1)
                .BuildServiceProvider(),
        };
        contexto.Request.Path = partes[0];
        contexto.Request.QueryString = partes.Length > 1 ? new QueryString("?" + partes[1]) : QueryString.Empty;
        contexto.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        return contexto;
    }

    private static HttpRequestMessage Negociacion(string? usuario, string ruta = "/_blazor/negotiate")
    {
        var peticion = new HttpRequestMessage(HttpMethod.Post, ruta);
        if (usuario is not null)
            peticion.Headers.Add(CabeceraUsuario, usuario);
        return peticion;
    }

    private static async Task<Servidor> ServidorAsync(int negociacionesPorMinuto, int conexionesSimultaneas)
    {
        var servidor = new Servidor();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<OpcionesLimiteCircuitos>(o =>
        {
            o.NegociacionesPorMinuto = negociacionesPorMinuto;
            o.ConexionesSimultaneas = conexionesSimultaneas;
        });
        builder.Services.AddRateLimiter(opciones =>
        {
            opciones.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            opciones.OnRejected = LimitadorExtension.RechazarAsync;
            opciones.GlobalLimiter = LimitadorConexionesBlazor.Crear();
        });

        var app = builder.Build();
        app.UseStatusCodePagesWithReExecute("/not-found");
        app.Use((contexto, siguiente) =>
        {
            if (contexto.Request.Headers[CabeceraUsuario].ToString() is { Length: > 0 } nombre)
            {
                var id = nombre == "a" ? "0f0f0f0f-0000-0000-0000-00000000000a" : "0f0f0f0f-0000-0000-0000-00000000000b";
                contexto.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "Prueba"));
            }

            return siguiente();
        });
        app.UseRateLimiter();
        app.Map("/not-found", () => "pagina de no encontrado");
        app.MapPost("/_blazor/negotiate", () => "{}");
        app.MapPost("/_blazor/disconnect", () => "ok");
        app.MapGet("/_blazor", async () =>
        {
            Interlocked.Increment(ref servidor.Dentro);
            await servidor.Salida.Task;
            return "ok";
        });
        await app.StartAsync();

        servidor.App = app;
        var direccion = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        servidor.Cliente = new HttpClient { BaseAddress = new Uri(direccion) };
        return servidor;
    }

    private sealed class Servidor : IAsyncDisposable
    {
        public int Dentro;
        public TaskCompletionSource Salida { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WebApplication App { get; set; } = null!;
        public HttpClient Cliente { get; set; } = null!;

        public async Task<HttpStatusCode> NegociarAsync(string? usuario, string ruta = "/_blazor/negotiate")
        {
            using var respuesta = await Cliente.SendAsync(Negociacion(usuario, ruta));
            return respuesta.StatusCode;
        }

        public async Task<HttpStatusCode> ConectarAsync(string usuario)
        {
            using var peticion = new HttpRequestMessage(HttpMethod.Get, "/_blazor?id=prueba");
            peticion.Headers.Add(CabeceraUsuario, usuario);
            using var respuesta = await Cliente.SendAsync(peticion);
            return respuesta.StatusCode;
        }

        public async Task EsperarDentroAsync(int esperadas)
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Volatile.Read(ref Dentro) < esperadas)
                await Task.Delay(10, limite.Token);
        }

        public void Liberar() => Salida.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            Liberar();
            Cliente.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
