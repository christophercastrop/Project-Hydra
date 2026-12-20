using Bunit;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Lo que Comunicaciones relee al llegar un mensaje pasa por el coordinador y vuelve a mirar el hilo abierto.</summary>
public partial class ComunicacionesGen2Tests
{
    private (Escenario Escenario, Func<ConversacionDetalleDto?> Actual, Action<ConversacionDetalleDto?> Cambiar) HiloAbierto()
    {
        var escenario = new Escenario();
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        escenario.Conversaciones.Add(conversacion);
        ConversacionDetalleDto? detalle = DetalleDe(conversacion);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Task.FromResult<object?>(detalle) : null;
        return (escenario, () => detalle, d => detalle = d);
    }

    [Fact]
    public async Task Un_mensaje_de_otro_hilo_revisa_el_abierto_sin_desmontar_la_respuesta_a_medias()
    {
        var (escenario, actual, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-correo textarea").InputAsync(new ChangeEventArgs { Value = "Estoy escribiendo" });
        var editor = cut.FindComponent<CaeManager.Web.Features.Comunicaciones.Components.ComposerBar>().Instance;
        var lecturas = DetallesPedidos(mediador, actual()!.Id);

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        DetallesPedidos(mediador, actual()!.Id).Should().Be(lecturas + 1);
        cut.FindComponent<CaeManager.Web.Features.Comunicaciones.Components.ComposerBar>().Instance
            .Should().BeSameAs(editor, "el hilo no ha cambiado: no hay nada que volver a pintar");
    }

    [Fact]
    public async Task Un_mensaje_de_otro_hilo_cierra_el_abierto_si_la_persona_ya_no_lo_alcanza()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");

        cambiar(null);
        await RecibirMensajeAsync(cut, Guid.NewGuid());

        cut.WaitForAssertion(() => cut.FindAll(".bandeja-centro-titulo h2").Should().BeEmpty());
    }

    [Fact]
    public async Task Un_mensaje_que_llega_tras_perder_alcance_no_relee_ni_la_lista_ni_el_hilo()
    {
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        Services.AddScoped(_ => coordinador);
        var (escenario, _, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        var enviadas = mediador.Enviados.Count;

        lector.Huella = lector.Huella with { SinRecorte = false };
        coordinador.AnotarAviso();
        await RecibirMensajeAsync(cut, Guid.NewGuid());

        mediador.Enviados.Should().HaveCount(enviadas);
        coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado);
    }

    [Fact]
    public async Task El_minuto_de_los_plazos_relee_la_lista_por_el_coordinador()
    {
        var reloj = new RelojDelMinuto();
        Services.AddSingleton<TimeProvider>(reloj);
        var (coordinador, lector) = CoordinadorDePrueba.Crear();
        Services.AddScoped(_ => coordinador);
        var (escenario, _, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        int Listas() => mediador.Enviados.OfType<ObtenerConversacionesQuery>().Count();
        var antes = Listas();

        await cut.InvokeAsync(reloj.Disparar);
        cut.WaitForAssertion(() => Listas().Should().BeGreaterThan(antes));
        lector.Lecturas.Should().HaveCount(2);

        var trasElPrimero = Listas();
        lector.Huella = lector.Huella with { SinRecorte = false };
        await cut.InvokeAsync(reloj.Disparar);
        cut.WaitForAssertion(() => coordinador.Situacion.Should().Be(SituacionDeRelectura.Retirado));
        Listas().Should().Be(trasElPrimero);
    }

    /// <summary>Entrega el temporizador de un minuto para dispararlo a mano; los demás son los del sistema.</summary>
    private sealed class RelojDelMinuto : TimeProvider
    {
        private Action? _disparar;

        public void Disparar() => _disparar!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromMinutes(1)) return base.CreateTimer(callback, state, dueTime, period);
            _disparar = () => callback(state);
            return new Parado();
        }

        private sealed class Parado : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
