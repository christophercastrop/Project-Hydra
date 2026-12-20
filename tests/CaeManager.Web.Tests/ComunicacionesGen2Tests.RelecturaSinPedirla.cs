using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Queries.ObtenerFormatosRequeridosCentro;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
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
        var (escenario, actual, cambiar) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-correo textarea").InputAsync(new ChangeEventArgs { Value = "Estoy escribiendo" });
        var editor = cut.FindComponent<CaeManager.Web.Features.Comunicaciones.Components.ComposerBar>().Instance;
        var lecturas = DetallesPedidos(mediador, actual()!.Id);
        var pintado = cut.FindComponent<CabeceraConversacion>().Instance.Detalle;
        var alertas = mediador.Enviados.OfType<ObtenerAlertaCriticaQuery>().Count();
        // Cada lectura devuelve otro objeto con el mismo contenido, como la base.
        cambiar(actual()! with { });

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        DetallesPedidos(mediador, actual()!.Id).Should().Be(lecturas + 1);
        cut.FindComponent<CaeManager.Web.Features.Comunicaciones.Components.ComposerBar>().Instance
            .Should().BeSameAs(editor, "el hilo no ha cambiado: no hay nada que volver a pintar");
        cut.FindComponent<CabeceraConversacion>().Instance.Detalle.Should().BeSameAs(pintado);
        mediador.Enviados.OfType<ObtenerAlertaCriticaQuery>().Should().HaveCount(alertas);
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
    public async Task Una_denegacion_del_hilo_abierto_lo_cierra_sin_volver_a_preguntar()
    {
        var (escenario, actual, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        var id = actual()!.Id;
        var lecturas = 0;
        escenario.Interceptar = p => p is not ObtenerConversacionPorIdQuery ? null
            : ++lecturas == 1 ? Task.FromResult<object?>(null)
            : Task.FromException<object?>(new InvalidOperationException("sin conexión"));

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        lecturas.Should().Be(1, "repetir la pregunta podría fallar y dejar a la vista un hilo ya denegado");
        cut.FindAll(".bandeja-centro-titulo h2").Should().BeEmpty();
        cut.FindComponents<UnifiedTimeline>().Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain(id.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Releer_un_hilo_que_ha_cambiado_no_desmonta_la_nota_interna_ni_la_respuesta_a_medias(bool fallaLaPrimeraLectura)
    {
        var (escenario, actual, cambiar) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-correo textarea").InputAsync(new ChangeEventArgs { Value = "Respuesta a medias" });
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Nota a medias" });
        var nota = cut.FindComponent<ComposerNotaInterna>().Instance;
        var respuesta = cut.FindComponent<ComposerBar>().Instance;
        int AlertasPedidas() => mediador.Enviados.OfType<ObtenerAlertaCriticaQuery>().Count();
        var alertas = AlertasPedidas();
        cambiar(actual()! with { Prioridad = PrioridadConversacion.Urgente });
        if (fallaLaPrimeraLectura)
        {
            var lecturas = 0;
            var anterior = escenario.Interceptar;
            escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery && ++lecturas == 1
                ? Task.FromException<object?>(new InvalidOperationException("sin conexión"))
                : anterior(p);
        }

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        cut.FindComponent<ComposerBar>().Instance.Should().BeSameAs(respuesta);
        cut.FindComponent<CabeceraConversacion>().Instance.Detalle.Prioridad.Should().Be(PrioridadConversacion.Urgente);
        cut.FindComponent<ComposerNotaInterna>().Instance.Should().BeSameAs(nota);
        nota.TieneTextoSinGuardar.Should().BeTrue();
        respuesta.Texto.Should().Be("Respuesta a medias");
        AlertasPedidas().Should().Be(alertas + 1, "un mensaje nuevo puede haber traído una alerta crítica");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Elegir_otro_Centro_mientras_se_revisa_el_hilo_deja_solo_lo_del_ultimo(bool cambiaElCliente)
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var conversacion = escenario.Conversaciones[0];
        var centroSurId = Guid.NewGuid();
        Func<object, Task<object?>?> centros = p => p switch
        {
            ObtenerCentrosParaSelectorQuery => Ya(new List<CentroSelectorDto>
            {
                new(CentroNorteId, "Centro Norte", ClienteRefrielectric.RazonSocial, ClienteRefrielectric.RazonSocial),
                new(centroSurId, "Centro Sur", ClienteRefrielectric.RazonSocial, ClienteRefrielectric.RazonSocial)
            }),
            ObtenerFormatosRequeridosCentroQuery q => Ya(q.CentroId == centroSurId ? "SUR" : "NORTE"),
            _ => null
        };
        var hilo = escenario.Interceptar;
        escenario.Interceptar = p => centros(p) ?? hilo(p);
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        cut.WaitForAssertion(() => cut.FindAll(".composer-correo-prellenados select").Should().ContainSingle());
        var enCurso = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? enCurso.Task : centros(p);
        var aviso = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => DetallesPedidos(mediador, conversacion.Id).Should().Be(2));

        var norte = cut.Find(".composer-correo-prellenados select").ChangeAsync(new ChangeEventArgs { Value = CentroNorteId.ToString() });
        var sur = cut.Find(".composer-correo-prellenados select").ChangeAsync(new ChangeEventArgs { Value = centroSurId.ToString() });
        var despues = cambiaElCliente ? DetalleConEbro(conversacion) : DetalleDe(conversacion);
        cambiar(despues);
        enCurso.SetResult(despues);
        await Task.WhenAll(aviso, norte, sur);

        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be(cambiaElCliente ? "" : "SUR");
        Services.GetRequiredService<ToastService>().Mensajes
            .Count(m => m.Mensaje.StartsWith("La conversación se ha actualizado mientras"))
            .Should().Be(cambiaElCliente ? 1 : 0, "solo avisa la petición vigente");
    }

    [Fact]
    public async Task Elegir_un_Centro_del_Cliente_empresarial_anterior_con_el_contexto_ya_cambiado_no_llega_al_borrador()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var conversacion = escenario.Conversaciones[0];
        var fichaNueva = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fichasNuevas = 0;
        var hilo = escenario.Interceptar;
        escenario.Interceptar = p =>
        {
            switch (p)
            {
                case ObtenerClientePorIdQuery q when q.Id == ClienteEbro.Id:
                    fichasNuevas++;
                    return fichaNueva.Task;
                case ObtenerCentrosParaSelectorQuery q:
                    return Ya(q.ClienteId == ClienteEbro.Id
                        ? new List<CentroSelectorDto> { new(Guid.NewGuid(), "Centro Ebro", ClienteEbro.RazonSocial, ClienteEbro.RazonSocial) }
                        : [new(CentroNorteId, "Centro Norte", ClienteRefrielectric.RazonSocial, ClienteRefrielectric.RazonSocial)]);
                case ObtenerFormatosRequeridosCentroQuery:
                    return Ya("NORTE");
                default:
                    return hilo(p);
            }
        };
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        cut.WaitForAssertion(() => cut.FindAll(".composer-correo-prellenados select").Should().ContainSingle());
        cambiar(DetalleConEbro(conversacion));
        var aviso = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => fichasNuevas.Should().Be(1, "el detalle nuevo ya está puesto y espera su contexto"));

        var eleccion = cut.Find(".composer-correo-prellenados select").ChangeAsync(new ChangeEventArgs { Value = CentroNorteId.ToString() });
        fichaNueva.SetResult(FichaDeEbro());
        await Task.WhenAll(aviso, eleccion);

        mediador.Enviados.OfType<ObtenerFormatosRequeridosCentroQuery>().Should().ContainSingle("control: la elección se llegó a pedir");
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes
            .Should().ContainSingle(m => m.Mensaje.StartsWith("La conversación se ha actualizado mientras"));
    }

    [Fact]
    public async Task Salir_de_la_pagina_durante_la_revision_del_hilo_no_empieza_otra_carga()
    {
        var (escenario, actual, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        var enCurso = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = actual()!.Id;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? enCurso.Task : null;
        var aviso = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => DetallesPedidos(mediador, id).Should().Be(2));
        var enviadas = mediador.Enviados.Count;

        await cut.Instance.DisposeAsync();
        enCurso.SetException(new OperationCanceledException());
        await aviso;

        mediador.Enviados.Should().HaveCount(enviadas);
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty("la persona ya está en otra página y nada ha fallado");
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
