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
    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 1)]
    public async Task Solo_pide_el_liderazgo_con_el_interruptor_propio_y_la_puerta_de_F05_encendidos(
        bool interruptorPropio, bool puertaF05, int llamadasEsperadas)
    {
        var lider = new LiderContado();
        var ambitos = new FabricaDeAmbitosQueNoSeUsa();
        var servicio = new HostedServiceExpuesto(
            ambitos, lider,
            Options.Create(new LecturaVegaAdjuntoOptions { Activa = interruptorPropio }),
            Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = puertaF05 }));

        using var cancelacion = new CancellationTokenSource();
        var ejecucion = servicio.Ejecutar(cancelacion.Token);
        await cancelacion.CancelAsync();
        await FluentActions.Awaiting(() => ejecucion).Should().ThrowAsync<OperationCanceledException>();

        lider.Llamadas.Should().Be(llamadasEsperadas);
        ambitos.Creados.Should().Be(0, "el líder falso no ejecuta el trabajo y, apagado, ni siquiera se le llama");
    }

    [Fact]
    public void Por_defecto_el_interruptor_propio_esta_apagado()
    {
        new LecturaVegaAdjuntoOptions().Activa.Should().BeFalse();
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

    /// <summary>Cuenta las peticiones de liderazgo y no ejecuta el trabajo: aquí solo importa si se llega a pedir.</summary>
    private sealed class LiderContado : IEleccionLiderService
    {
        public int Llamadas { get; private set; }

        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            Llamadas++;
            return Task.FromResult(false);
        }
    }

    private sealed class FabricaDeAmbitosQueNoSeUsa : IServiceScopeFactory
    {
        public int Creados { get; private set; }

        public IServiceScope CreateScope()
        {
            Creados++;
            throw new InvalidOperationException("Con el paso apagado no se abre ningún ámbito.");
        }
    }
}
