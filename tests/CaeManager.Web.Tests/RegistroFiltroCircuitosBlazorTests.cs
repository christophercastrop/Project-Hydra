using System.Reflection;
using System.Security.Claims;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Xunit;
using HubDeBlazorSimulado = Microsoft.AspNetCore.Components.Server.ComponentHub;

namespace CaeManager.Web.Tests;

/// <summary>
/// El filtro se registra en las <c>HubOptions</c> globales, pero Blazor configura las de su propio hub
/// (<c>AddHubOptions&lt;ComponentHub&gt;</c>), y <c>HubConnectionHandler</c> usa entonces las del hub. Aquí se comprueba,
/// con el mismo registro que <c>Program.cs</c> (<see cref="RegistroFiltroCircuitosBlazor.AddFiltroCircuitosBlazor"/>,
/// que el test de arquitectura exige en <c>Program.cs</c>) y el de Blazor, que el filtro llega a las opciones del
/// <c>ComponentHub</c> real del framework y es el que actúa. Sin host ni base de datos.
/// </summary>
public sealed class RegistroFiltroCircuitosBlazorTests
{
    [Fact]
    public async Task El_filtro_registrado_como_en_Program_llega_a_las_HubOptions_del_ComponentHub_real()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        // Los pone el host; las opciones de circuito de Blazor los necesitan para construirse.
        servicios.AddSingleton<IWebHostEnvironment, EntornoDePrueba>();
        servicios.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        servicios.AddRazorComponents().AddInteractiveServerComponents();
        servicios.AddFiltroCircuitosBlazor();
        await using var raiz = servicios.BuildServiceProvider();

        servicios.Should().ContainSingle(d => d.ServiceType == typeof(FiltroCircuitosBlazor))
            .Which.Lifetime.Should().Be(ServiceLifetime.Singleton, "lleva los secretos emitidos de todas las conexiones");

        var filtros = FiltrosDelHubDeBlazorReal(raiz);
        filtros.Should().ContainSingle("solo se registra este filtro");

        // El elemento es la fábrica que AddFilter<T> deja en la lista; al invocarlo resuelve el filtro del contenedor.
        // Un ConnectCircuit con un secreto que el filtro no emitió se rechaza sin llegar al hub: lo hace este filtro.
        var hubInvocado = false;
        var resultado = await filtros[0].InvokeMethodAsync(
            new HubInvocationContext(new ConexionDePrueba(), raiz, new HubDeBlazorSimulado(),
                typeof(HubDeBlazorSimulado).GetMethod(nameof(HubDeBlazorSimulado.ConnectCircuit))!, ["desconocido"]),
            _ =>
            {
                hubInvocado = true;
                return new ValueTask<object?>(true);
            });

        resultado.Should().Be(false);
        hubInvocado.Should().BeFalse("el filtro de las HubOptions del ComponentHub es FiltroCircuitosBlazor");
    }

    /// <summary>
    /// <c>IOptions&lt;HubOptions&lt;ComponentHub&gt;&gt;</c> del tipo real (interno del framework; en este ensamblado el
    /// nombre lo ocupa el doble de prueba) y su lista de filtros, que es interna en <c>HubOptions</c>.
    /// </summary>
    private static List<IHubFilter> FiltrosDelHubDeBlazorReal(IServiceProvider raiz)
    {
        var hubReal = typeof(CircuitOptions).Assembly.GetType(FiltroCircuitosBlazor.NombreDelHubDeBlazor, throwOnError: true)!;
        hubReal.Should().NotBe(typeof(HubDeBlazorSimulado));
        var tipoOpciones = typeof(IOptions<>).MakeGenericType(typeof(HubOptions<>).MakeGenericType(hubReal));
        var opciones = (HubOptions)tipoOpciones.GetProperty(nameof(IOptions<HubOptions>.Value))!
            .GetValue(raiz.GetRequiredService(tipoOpciones))!;

        var propiedad = typeof(HubOptions).GetProperty("HubFilters", BindingFlags.Instance | BindingFlags.NonPublic);
        propiedad.Should().NotBeNull("si el framework la renombra, este test debe fallar, no pasar en vacío");
        return (List<IHubFilter>?)propiedad!.GetValue(opciones) ?? [];
    }

    private sealed class EntornoDePrueba : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = "Testing";
    }

    private sealed class ConexionDePrueba : HubCallerContext
    {
        public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity());
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
