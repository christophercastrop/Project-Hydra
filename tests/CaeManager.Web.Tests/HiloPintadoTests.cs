using System.Runtime.ExceptionServices;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

public class HiloPintadoTests
{
    /// <summary>
    /// Dos dibujados sin confirmar, como con un navegador lento: confirmar el primero no dice nada del segundo, que trae la
    /// respuesta que quien pulsa Enviar todavía no ha visto.
    /// </summary>
    [Fact]
    public async Task Con_dos_dibujados_pendientes_confirmar_el_primero_solo_da_por_visto_el_primero()
    {
        await using var servicios = new ServiceCollection().BuildServiceProvider();
        await using var navegador = new NavegadorLento(servicios);
        var primero = Hilo();
        var segundo = Hilo();
        var pintados = new List<ConversacionDetalleDto>();
        var hilo = navegador.Montar();

        await navegador.Dispatcher.InvokeAsync(async () =>
        {
            await hilo.SetParametersAsync(Parametros(primero));
            await hilo.SetParametersAsync(Parametros(segundo));
        });
        navegador.SinConfirmar.Should().HaveCount(2, "control: los dos lotes van de camino");
        pintados.Should().BeEmpty("nada ha llegado a la pantalla");

        await navegador.ConfirmarElSiguienteAsync();
        pintados.Should().Equal(primero);

        await navegador.ConfirmarElSiguienteAsync();
        pintados.Should().Equal(primero, segundo);

        ParameterView Parametros(ConversacionDetalleDto detalle) => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(HiloPintado.Detalle)] = detalle,
            [nameof(HiloPintado.OnPintado)] = (Action<ConversacionDetalleDto>)pintados.Add
        });
    }

    private static ConversacionDetalleDto Hilo() => new(
        Guid.NewGuid(), null, null, "Asunto", EstadoConversacion.Abierta, null, null, DateTime.UtcNow, [], [], [], []);

#pragma warning disable BL0006 // Solo aquí: hace falta un Renderer propio para retener la confirmación de cada lote.
    /// <summary>bUnit confirma cada lote al momento; aquí lo confirma la prueba.</summary>
    private sealed class NavegadorLento(IServiceProvider servicios) : Renderer(servicios, NullLoggerFactory.Instance)
    {
        public Queue<TaskCompletionSource> SinConfirmar { get; } = new();

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public IComponent Montar()
        {
            var componente = InstantiateComponent(typeof(HiloPintado));
            AssignRootComponentId(componente);
            return componente;
        }

        public Task ConfirmarElSiguienteAsync() => Dispatcher.InvokeAsync(() => SinConfirmar.Dequeue().SetResult());

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            var confirmacion = new TaskCompletionSource();
            SinConfirmar.Enqueue(confirmacion);
            return confirmacion.Task;
        }

        protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();
    }
#pragma warning restore BL0006
}