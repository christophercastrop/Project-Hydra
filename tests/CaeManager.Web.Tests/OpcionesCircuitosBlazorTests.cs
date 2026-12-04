using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Valores de <see cref="CircuitOptions"/> y de las <c>HubOptions</c> del <c>ComponentHub</c> real tal como los deja la
/// composición de <c>Program.cs</c> (<see cref="OpcionesCircuitosBlazor"/>; que <c>Program.cs</c> la usa lo vigila
/// <c>ProteccionCircuitosBlazorEnProgramTests</c>). Relajar cualquiera exige cambiar este test.
/// </summary>
public class OpcionesCircuitosBlazorTests
{
    [Fact]
    public void Sin_configuracion_los_circuitos_quedan_con_los_valores_fijados()
    {
        using var proveedor = Componer(new Dictionary<string, string?>());

        var circuito = proveedor.GetRequiredService<IOptions<CircuitOptions>>().Value;

        circuito.DisconnectedCircuitMaxRetained.Should().Be(50, "la mitad del valor por defecto: el pool retenido es de todo el proceso");
        circuito.DisconnectedCircuitRetentionPeriod.Should().Be(TimeSpan.FromMinutes(3), "lo que dura la reconexión tras un corte de red");
        circuito.PersistedCircuitInMemoryMaxRetained.Should().Be(100, "una décima parte del valor por defecto, a ~1,8 MB por circuito");
        circuito.MaxBufferedUnacknowledgedRenderBatches.Should().Be(10);
    }

    [Fact]
    public void El_hub_de_Blazor_recibe_mensajes_de_32_KB_y_una_invocacion_a_la_vez()
    {
        using var proveedor = Componer(new Dictionary<string, string?>());

        var hub = OpcionesDelComponentHub(proveedor);

        hub.MaximumReceiveMessageSize.Should().Be(32 * 1024);
        hub.MaximumParallelInvocationsPerClient.Should().Be(1);
    }

    [Fact]
    public void El_hub_de_Blazor_lleva_el_filtro_de_un_circuito_por_conexion()
    {
        using var proveedor = Componer(new Dictionary<string, string?>());

        // HubFilters es interno de SignalR; es la lista que HubConnectionHandler<ComponentHub> recorre en cada invocación.
        var filtros = (IEnumerable<IHubFilter>?)typeof(HubOptions)
            .GetProperty("HubFilters", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(OpcionesDelComponentHub(proveedor));

        filtros.Should().NotBeNull().And.ContainSingle(f => f is FiltroUnCircuitoPorConexion,
            "sin él, ConnectCircuit enlaza varios circuitos en una sola conexión de /_blazor");
    }

    [Fact]
    public void La_configuracion_del_despliegue_sigue_mandando_en_los_circuitos_pero_no_en_el_hub()
    {
        using var proveedor = Componer(new Dictionary<string, string?>
        {
            ["Circuit:DisconnectedCircuitMaxRetained"] = "20",
            ["Circuit:DisconnectedCircuitRetentionMinutes"] = "1",
            ["Circuit:PersistedCircuitInMemoryMaxRetained"] = "30",
            ["Circuit:MaxBufferedUnacknowledgedRenderBatches"] = "5",
        });

        var circuito = proveedor.GetRequiredService<IOptions<CircuitOptions>>().Value;
        circuito.DisconnectedCircuitMaxRetained.Should().Be(20);
        circuito.DisconnectedCircuitRetentionPeriod.Should().Be(TimeSpan.FromMinutes(1));
        circuito.PersistedCircuitInMemoryMaxRetained.Should().Be(30);
        circuito.MaxBufferedUnacknowledgedRenderBatches.Should().Be(5);
        OpcionesDelComponentHub(proveedor).MaximumReceiveMessageSize.Should().Be(32 * 1024);
    }

    // La misma composición que Program.cs: AddInteractiveServerComponents con ConfigurarCircuito y AddHubOptions con
    // ConfigurarHub, que en Blazor configura HubOptions<ComponentHub> y no las globales.
    private static ServiceProvider Componer(Dictionary<string, string?> valores)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(valores).Build();
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(configuracion);
        servicios.AddSingleton<IWebHostEnvironment, EntornoDePrueba>();
        servicios.AddLogging();
        servicios.AddRazorComponents()
            .AddInteractiveServerComponents(opciones => OpcionesCircuitosBlazor.ConfigurarCircuito(opciones, configuracion))
            .AddHubOptions(OpcionesCircuitosBlazor.ConfigurarHub);
        return servicios.BuildServiceProvider();
    }

    // ComponentHub es interno del framework: se resuelve IOptions<HubOptions<ComponentHub>> por reflexión, que es lo que
    // lee HubConnectionHandler<ComponentHub>.
    private static HubOptions OpcionesDelComponentHub(IServiceProvider proveedor)
    {
        var hubReal = typeof(CircuitOptions).Assembly.GetType("Microsoft.AspNetCore.Components.Server.ComponentHub", throwOnError: true)!;
        var tipoOpciones = typeof(IOptions<>).MakeGenericType(typeof(HubOptions<>).MakeGenericType(hubReal));
        return (HubOptions)tipoOpciones.GetProperty(nameof(IOptions<HubOptions>.Value))!
            .GetValue(proveedor.GetRequiredService(tipoOpciones))!;
    }

    // Lo pide la configuración de los inicializadores JS de los circuitos; sin ficheros, no aporta ninguno.
    private sealed class EntornoDePrueba : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = "Production";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}
