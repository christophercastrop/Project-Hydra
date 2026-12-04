using System.Reflection;
using System.Security.Claims;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// <see cref="FiltroUnCircuitoPorConexion"/>: una conexión de <c>/_blazor</c> enlaza como mucho un circuito. Que las
/// <c>HubOptions</c> del <c>ComponentHub</c> real llevan el filtro lo fija <see cref="OpcionesCircuitosBlazorTests"/> (que
/// el manejador de SignalR las use es el mismo supuesto que el resto de esas opciones; ningún test abre una conexión real);
/// aquí, su comportamiento y que los métodos que vigila siguen existiendo en el hub del framework.
/// </summary>
public class FiltroUnCircuitoPorConexionTests
{
    private readonly FiltroUnCircuitoPorConexion _filtro = new();

    [Theory]
    [InlineData(FiltroUnCircuitoPorConexion.IniciarCircuito, "circuito-a")]
    [InlineData(FiltroUnCircuitoPorConexion.ConectarCircuito, true)]
    [InlineData(FiltroUnCircuitoPorConexion.ReanudarCircuito, "circuito-a")]
    public async Task ConnectCircuit_en_una_conexion_con_circuito_enlazado_se_rechaza_sin_llegar_al_hub(string primero, object resultadoPrimero)
    {
        var conexion = new ConexionDePrueba();
        (await Invocar(conexion, primero, resultadoPrimero)).Llamado.Should().BeTrue();

        var segundo = await Invocar(conexion, FiltroUnCircuitoPorConexion.ConectarCircuito, true);

        segundo.Llamado.Should().BeFalse("el hub enlazaría otro circuito y dejaría el anterior retenido sin caducar");
        segundo.Resultado.Should().Be(false);
        conexion.Cortada.Should().BeTrue("igual que StartCircuit en el framework, la conexión se corta");
    }

    [Fact]
    public async Task El_primer_ConnectCircuit_de_la_conexion_llega_al_hub()
    {
        var conexion = new ConexionDePrueba();

        var invocacion = await Invocar(conexion, FiltroUnCircuitoPorConexion.ConectarCircuito, true);

        invocacion.Llamado.Should().BeTrue();
        invocacion.Resultado.Should().Be(true);
        conexion.Cortada.Should().BeFalse();
    }

    [Theory]
    [InlineData(FiltroUnCircuitoPorConexion.ConectarCircuito, false)]
    [InlineData(FiltroUnCircuitoPorConexion.IniciarCircuito, null)]
    [InlineData(FiltroUnCircuitoPorConexion.ReanudarCircuito, null)]
    [InlineData(FiltroUnCircuitoPorConexion.ReanudarCircuito, "")]
    public async Task Un_intento_que_no_enlaza_circuito_no_bloquea_el_siguiente(string primero, object? resultadoPrimero)
    {
        var conexion = new ConexionDePrueba();
        await Invocar(conexion, primero, resultadoPrimero);

        var segundo = await Invocar(conexion, FiltroUnCircuitoPorConexion.ConectarCircuito, true);

        segundo.Llamado.Should().BeTrue("si la reconexión devuelve false, el cliente puede reanudar en la misma conexión");
        conexion.Cortada.Should().BeFalse();
    }

    [Fact]
    public async Task El_resto_de_invocaciones_del_circuito_pasan_y_no_cuentan_como_enlace()
    {
        var conexion = new ConexionDePrueba();
        (await Invocar(conexion, FiltroUnCircuitoPorConexion.ConectarCircuito, true)).Llamado.Should().BeTrue();

        (await Invocar(conexion, "OnRenderCompleted", null)).Llamado.Should().BeTrue();
        (await Invocar(conexion, "BeginInvokeDotNetFromJS", null)).Llamado.Should().BeTrue();
        conexion.Cortada.Should().BeFalse();

        var otraConexion = new ConexionDePrueba();
        (await Invocar(otraConexion, "OnRenderCompleted", null)).Llamado.Should().BeTrue();
        (await Invocar(otraConexion, FiltroUnCircuitoPorConexion.ConectarCircuito, true)).Llamado.Should().BeTrue();
    }

    [Fact]
    public async Task La_marca_es_de_la_conexion_y_no_del_filtro()
    {
        var primera = new ConexionDePrueba();
        await Invocar(primera, FiltroUnCircuitoPorConexion.ConectarCircuito, true);

        var segunda = new ConexionDePrueba();
        var invocacion = await Invocar(segunda, FiltroUnCircuitoPorConexion.ConectarCircuito, true);

        invocacion.Llamado.Should().BeTrue("la misma instancia del filtro sirve a todas las conexiones del proceso");
        segunda.Cortada.Should().BeFalse();
    }

    [Theory]
    [InlineData(FiltroUnCircuitoPorConexion.IniciarCircuito, typeof(ValueTask<string>))]
    [InlineData(FiltroUnCircuitoPorConexion.ConectarCircuito, typeof(ValueTask<bool>))]
    [InlineData(FiltroUnCircuitoPorConexion.ReanudarCircuito, typeof(ValueTask<string>))]
    public void El_ComponentHub_del_framework_conserva_los_metodos_que_vigila_el_filtro(string metodo, Type devuelve)
    {
        var hubReal = typeof(CircuitOptions).Assembly.GetType("Microsoft.AspNetCore.Components.Server.ComponentHub", throwOnError: true)!;

        var encontrados = hubReal.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == metodo).ToList();

        encontrados.Should().ContainSingle("si el framework renombra o sobrecarga el método, el filtro deja de verlo");
        encontrados[0].ReturnType.Should().Be(devuelve, "el filtro decide si hubo enlace por lo que devuelve");
    }

    private async Task<(bool Llamado, object? Resultado)> Invocar(ConexionDePrueba conexion, string metodo, object? resultadoDelHub)
    {
        var llamado = false;
        var contexto = new HubInvocationContext(
            conexion,
            new ServiceCollection().AddLogging().BuildServiceProvider(),
            new HubDePrueba(),
            typeof(HubDePrueba).GetMethod(metodo)!,
            Array.Empty<object?>());

        var resultado = await _filtro.InvokeMethodAsync(contexto, _ =>
        {
            llamado = true;
            return ValueTask.FromResult(resultadoDelHub);
        });

        return (llamado, resultado);
    }

    // Solo aporta los MethodInfo: el filtro decide por el nombre del método, y el resultado lo pone la prueba.
    private sealed class HubDePrueba : Hub
    {
        public string? StartCircuit() => null;
        public bool ConnectCircuit() => false;
        public string? ResumeCircuit() => null;
        public void OnRenderCompleted() { }
        public void BeginInvokeDotNetFromJS() { }
    }

    private sealed class ConexionDePrueba : HubCallerContext
    {
        public bool Cortada { get; private set; }
        public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => new(new ClaimsIdentity());
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Cortada = true;
    }
}
