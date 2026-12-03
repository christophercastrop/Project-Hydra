using System.Net;
using System.Text.Json;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// <c>/_blazor</c> solo acepta WebSocket (<see cref="TransporteBlazor.SoloWebSocket"/>; decisión del 2026-12-01
/// tras la PR #36): la negociación anuncia solo WebSockets y el servidor rechaza abrir el transporte por sondeo largo o
/// por SSE. No cubre el <c>POST /_blazor?id=</c> de envío sobre una conexión negociada y sin transporte: el framework no
/// consulta ahí los transportes admitidos, no arranca el hub y lo acota el cupo de <c>LimitadorConexionesBlazor</c>. Monta un host
/// mínimo en el bucle local con la misma composición que <c>Program.cs</c> (que <c>Program.cs</c> la usa lo vigila
/// <c>ProteccionCircuitosBlazorEnProgramTests</c>), sin base de datos ni el resto de la aplicación.
/// </summary>
public sealed class TransporteBlazorSoloWebSocketTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _cliente;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddAntiforgery();

        _app = builder.Build();
        _app.UseAntiforgery();
        _app.MapRazorComponents<ComponenteDePrueba>()
            .AddInteractiveServerRenderMode()
            .Finally(TransporteBlazor.SoloWebSocket);
        await _app.StartAsync();

        var direccion = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _cliente = new HttpClient { BaseAddress = new Uri(direccion) };
    }

    public async Task DisposeAsync()
    {
        _cliente?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    [Fact]
    public async Task La_negociacion_de_blazor_solo_anuncia_WebSockets()
    {
        var negociacion = await Negociar();

        negociacion.Transportes.Should().Equal(["WebSockets"],
            "con sondeo largo o SSE cada pestaña ocupa dos peticiones y el limitador no cuenta conexiones vivas");
    }

    [Fact]
    public async Task El_sondeo_largo_se_rechaza()
    {
        var negociacion = await Negociar();

        using var respuesta = await _cliente!.GetAsync($"/_blazor?id={negociacion.Token}");

        respuesta.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await respuesta.Content.ReadAsStringAsync()).Should().Contain("LongPolling transport not supported");
    }

    [Fact]
    public async Task Los_eventos_enviados_por_el_servidor_se_rechazan()
    {
        var negociacion = await Negociar();
        using var peticion = new HttpRequestMessage(HttpMethod.Get, $"/_blazor?id={negociacion.Token}");
        peticion.Headers.Accept.ParseAdd("text/event-stream");

        using var respuesta = await _cliente!.SendAsync(peticion, HttpCompletionOption.ResponseHeadersRead);

        respuesta.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await respuesta.Content.ReadAsStringAsync()).Should().Contain("ServerSentEvents transport not supported");
    }

    private async Task<(string Token, string[] Transportes)> Negociar()
    {
        using var respuesta = await _cliente!.PostAsync("/_blazor/negotiate?negotiateVersion=1", content: null);
        respuesta.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await respuesta.Content.ReadAsStringAsync());
        var token = json.RootElement.GetProperty("connectionToken").GetString()!;
        var transportes = json.RootElement.GetProperty("availableTransports").EnumerateArray()
            .Select(t => t.GetProperty("transport").GetString()!)
            .ToArray();
        return (token, transportes);
    }

    // MapRazorComponents pide un componente raíz; nunca se renderiza en estas pruebas.
    private sealed class ComponenteDePrueba : ComponentBase;
}
