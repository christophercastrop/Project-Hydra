using CaeManager.Application.Common;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// DN-K, D1 (a): la lectura por Vega en segundo plano se fusiona inactiva. El hosted service exige su interruptor propio
/// (<c>LecturaVegaAdjunto:Activa</c>) además de la puerta compartida con F-05 (<c>ExtraccionDocumentoAdjunto:Activa</c>):
/// con cualquiera de las dos apagada no pide el liderazgo ni abre ningún ámbito, así que no enumera Tenants ni consulta
/// adjuntos pendientes. La primera vuelta del bucle corre de forma síncrona hasta la espera del temporizador, de modo
/// que basta con arrancar <c>ExecuteAsync</c> y cancelarlo después.
/// </summary>
public class LecturaVegaAdjuntosHostedServiceTests
{
    /// <summary>
    /// El líder falso ejecuta el trabajo, así que un ámbito creado prueba que se llegó a enumerar Tenants: con el paso
    /// encendido se crea uno (y la fábrica lanza, lo que el ciclo registra y absorbe); apagado o sin tope, ninguno.
    /// </summary>
    [Theory]
    [InlineData(false, true, 10, 0)]
    [InlineData(true, false, 10, 0)]
    [InlineData(false, false, 10, 0)]
    [InlineData(true, true, null, 0)]
    [InlineData(true, true, 0, 0)]
    [InlineData(true, true, 10, 1)]
    public async Task Solo_pide_el_liderazgo_con_el_interruptor_propio_su_tope_y_la_puerta_de_F05(
        bool interruptorPropio, bool puertaF05, int? tope, int llamadasEsperadas)
    {
        var lider = new LiderQueEjecuta();
        var ambitos = new FabricaDeAmbitosQueNoSeUsa();
        var servicio = new HostedServiceExpuesto(
            ambitos, lider,
            Options.Create(new LecturaVegaAdjuntoOptions { Activa = interruptorPropio, TopeDiarioPorTenant = tope }),
            Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = puertaF05 }));

        using var cancelacion = new CancellationTokenSource();
        var ejecucion = servicio.Ejecutar(cancelacion.Token);
        await cancelacion.CancelAsync();
        await FluentActions.Awaiting(() => ejecucion).Should().ThrowAsync<OperationCanceledException>();

        lider.Llamadas.Should().Be(llamadasEsperadas);
        ambitos.Creados.Should().Be(llamadasEsperadas, "solo con todo encendido y un tope válido se enumeran Tenants");
    }

    [Fact]
    public void Por_defecto_el_interruptor_propio_esta_apagado_y_sin_tope()
    {
        var porDefecto = new LecturaVegaAdjuntoOptions();
        porDefecto.Activa.Should().BeFalse();
        porDefecto.TopeDiarioPorTenant.Should().BeNull("la cifra la fija Chris antes del encendido");
        new LecturaVegaAdjuntoOptions { Activa = true }.PuedeLeer.Should().BeFalse("sin tope falla cerrado");
        new LecturaVegaAdjuntoOptions { Activa = true, TopeDiarioPorTenant = 1 }.PuedeLeer.Should().BeTrue();
        LecturaVegaAdjuntoOptions.SeccionConfiguracion.Should().Be("LecturaVegaAdjunto");
    }

    private sealed class HostedServiceExpuesto(
        IServiceScopeFactory ambitoFactory, IEleccionLiderService eleccionLider,
        IOptions<LecturaVegaAdjuntoOptions> opcionesLectura, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones)
        : LecturaVegaAdjuntosHostedService(
            ambitoFactory, eleccionLider, opcionesLectura, opciones, NullLogger<LecturaVegaAdjuntosHostedService>.Instance)
    {
        public Task Ejecutar(CancellationToken cancellationToken) => ExecuteAsync(cancellationToken);
    }

    /// <summary>Cuenta las peticiones de liderazgo y ejecuta el trabajo, como si esta réplica fuera la líder.</summary>
    private sealed class LiderQueEjecuta : IEleccionLiderService
    {
        public int Llamadas { get; private set; }

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            Llamadas++;
            await trabajo(cancellationToken);
            return true;
        }
    }

    /// <summary>Cuenta los ámbitos pedidos y lanza: la prueba no llega a enumerar Tenants reales.</summary>
    private sealed class FabricaDeAmbitosQueNoSeUsa : IServiceScopeFactory
    {
        public int Creados { get; private set; }

        public IServiceScope CreateScope()
        {
            Creados++;
            throw new InvalidOperationException("La prueba no abre ámbitos reales.");
        }
    }
}
