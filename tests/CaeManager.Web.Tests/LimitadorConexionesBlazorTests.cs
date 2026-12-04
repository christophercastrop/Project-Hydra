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
    }

    [Fact]
    public async Task La_desconexion_por_encima_del_tope_recibe_429_sin_cuerpo_tambien_con_mayusculas_y_barra_final()
    {
        await using var servidor = await ServidorAsync(negociacionesPorMinuto: 100, conexionesSimultaneas: 20, desconexionesPorMinuto: 2);

        (await servidor.DesconectarAsync("a", "/_blazor/disconnect")).Should().Be(HttpStatusCode.OK);
        (await servidor.DesconectarAsync("a", "/_blazor/disconnect")).Should().Be(HttpStatusCode.OK);

        using var rechazo = await servidor.Cliente.SendAsync(Peticion(HttpMethod.Post, "/_blazor/disconnect", "a"));
        rechazo.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await rechazo.Content.ReadAsStringAsync()).Should().BeEmpty("el 429 no se reejecuta hacia /not-found");

        (await servidor.DesconectarAsync("a", "/_blazor/disconnect/")).Should().Be(HttpStatusCode.TooManyRequests,
            "la barra final no abre un cupo nuevo");
        (await servidor.DesconectarAsync("a", "/_BLAZOR/Disconnect")).Should().Be(HttpStatusCode.TooManyRequests,
            "el enrutado no distingue mayúsculas y el limitador tampoco");
        (await servidor.NegociarAsync("a")).Should().Be(HttpStatusCode.OK, "desconectar no gasta el cupo de conexiones nuevas");
        (await servidor.DesconectarAsync("b", "/_blazor/disconnect")).Should().Be(HttpStatusCode.OK, "el cupo es por usuario");
        (await servidor.DesconectarAsync(null, "/_blazor/disconnect")).Should().Be(HttpStatusCode.OK, "sin sesión, el cupo es el de la IP");
    }

    [Fact]
    public void Las_desconexiones_reparten_por_Actor_real_y_sin_sesion_por_IP()
    {
        using var limitador = PartitionedRateLimiter.Create<HttpContext, string>(LimitadorConexionesBlazor.ParticionDesconexiones);
        const string usuarioA = "0f0f0f0f-0000-0000-0000-00000000000a";

        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "203.0.113.7", usuarioA)).IsAcquired.Should().BeTrue();
        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "198.51.100.9", usuarioA)).IsAcquired.Should().BeFalse(
            "el mismo Actor real desde otra IP gasta el mismo cupo");
        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "203.0.113.7", "0f0f0f0f-0000-0000-0000-00000000000b"))
            .IsAcquired.Should().BeTrue("otro Actor real desde la misma IP tiene su propio cupo");

        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "203.0.113.7")).IsAcquired.Should().BeTrue();
        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "203.0.113.7")).IsAcquired.Should().BeFalse(
            "sin sesión, la misma IP gasta el mismo cupo");
        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "198.51.100.9")).IsAcquired.Should().BeTrue(
            "sin sesión, otra IP tiene su propio cupo");
        limitador.AttemptAcquire(Contexto("/_blazor/disconnect", "198.51.100.9", Guid.Empty.ToString())).IsAcquired.Should().BeFalse(
            "un Id vacío no es un Actor real: cuenta como su IP");
    }

    [Fact]
    public void Los_cupos_por_defecto_quedan_fijados_y_un_cupo_a_cero_no_es_valido()
    {
        var opciones = new OpcionesLimitadorBlazor();
        opciones.ConexionesSimultaneas.Should().Be(20);
        opciones.NegociacionesPorMinuto.Should().Be(60);
        opciones.DesconexionesPorMinuto.Should().Be(60);
        opciones.SonValidas().Should().BeTrue();

        new OpcionesLimitadorBlazor { ConexionesSimultaneas = 0 }.SonValidas().Should().BeFalse();
        new OpcionesLimitadorBlazor { NegociacionesPorMinuto = 0 }.SonValidas().Should().BeFalse();
        new OpcionesLimitadorBlazor { DesconexionesPorMinuto = -1 }.SonValidas().Should().BeFalse();
    }

    [Fact]
    public void La_clave_es_el_Actor_real_autenticado_y_nada_mas()
    {
        var id = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000a");
        LimitadorConexionesBlazor.ClaveDelActorReal(Usuario(id.ToString())).Should().Be(id.ToString("N"));
        LimitadorConexionesBlazor.ClaveDelActorReal(Usuario(id.ToString().ToUpperInvariant())).Should().Be(id.ToString("N"),
            "el mismo Id escrito de otra forma no abre otro cupo");
        LimitadorConexionesBlazor.ClaveDelActorReal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())])))
            .Should().BeNull("sin autenticar no hay Actor real");
        LimitadorConexionesBlazor.ClaveDelActorReal(Usuario("no-es-un-guid")).Should().BeNull();
        LimitadorConexionesBlazor.ClaveDelActorReal(null).Should().BeNull();
    }

    [Fact]
    public async Task Las_conexiones_abiertas_a_la_vez_por_encima_del_tope_reciben_429_y_al_cerrar_una_hay_hueco()
    {
        await using var servidor = await ServidorAsync(negociacionesPorMinuto: 100, conexionesSimultaneas: 2);

        var abiertas = new[] { servidor.ConectarAsync("a"), servidor.ConectarAsync("a") };
        await servidor.EsperarDentroAsync(2);

        using (var rechazo = await servidor.Cliente.SendAsync(Peticion(HttpMethod.Get, "/_blazor?id=prueba", "a")))
        {
            rechazo.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await rechazo.Content.ReadAsStringAsync()).Should().BeEmpty("el 429 de transporte tampoco se reejecuta hacia /not-found");
        }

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
            limitador.AttemptAcquire(Contexto("/_blazor?id=abc")).IsAcquired.Should().BeTrue("el transporte de una conexión ya negociada (WebSocket con id) no es conexión nueva");
            limitador.AttemptAcquire(Contexto("/_blazor/initializers")).IsAcquired.Should().BeTrue();
            limitador.AttemptAcquire(Contexto("/_blazor/disconnect")).IsAcquired.Should().BeTrue("desconectar tiene su propio cupo");
        }
    }

    private static DefaultHttpContext Contexto(string rutaYConsulta, string ip = "203.0.113.7", string? usuario = null)
    {
        var partes = rutaYConsulta.Split('?');
        var contexto = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .Configure<OpcionesLimitadorBlazor>(o =>
                {
                    o.NegociacionesPorMinuto = 1;
                    o.DesconexionesPorMinuto = 1;
                })
                .BuildServiceProvider(),
        };
        contexto.Request.Path = partes[0];
        contexto.Request.QueryString = partes.Length > 1 ? new QueryString("?" + partes[1]) : QueryString.Empty;
        contexto.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (usuario is not null)
            contexto.User = Usuario(usuario);
        return contexto;
    }

    private static ClaimsPrincipal Usuario(string id) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "Prueba"));

    private static HttpRequestMessage Negociacion(string? usuario, string ruta = "/_blazor/negotiate") =>
        Peticion(HttpMethod.Post, ruta, usuario);

    private static HttpRequestMessage Peticion(HttpMethod metodo, string ruta, string? usuario)
    {
        var peticion = new HttpRequestMessage(metodo, ruta);
        if (usuario is not null)
            peticion.Headers.Add(CabeceraUsuario, usuario);
        return peticion;
    }

    private static async Task<Servidor> ServidorAsync(int negociacionesPorMinuto, int conexionesSimultaneas, int desconexionesPorMinuto = 60)
    {
        var servidor = new Servidor();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<OpcionesLimitadorBlazor>(o =>
        {
            o.NegociacionesPorMinuto = negociacionesPorMinuto;
            o.ConexionesSimultaneas = conexionesSimultaneas;
            o.DesconexionesPorMinuto = desconexionesPorMinuto;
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

        public async Task<HttpStatusCode> DesconectarAsync(string? usuario, string ruta)
        {
            using var respuesta = await Cliente.SendAsync(Peticion(HttpMethod.Post, ruta, usuario));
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
