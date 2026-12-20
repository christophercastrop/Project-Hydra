using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lo que la bandeja relee sola —un mensaje que llega o el minuto de los plazos— no se enseña con el alcance que el circuito
/// tenía memoizado. Quien perdió el acceso conserva lo que ya veía hasta ese momento, pero no recibe nada posterior.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private const string Posterior = "Contenido posterior a la revocación";

    [Fact]
    public async Task Un_mensaje_que_llega_tras_perder_el_acceso_no_se_ensena_y_cierra_el_hilo()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        alcance.Revocado = true;
        await llegar();

        cut.Markup.Should().NotContain(Posterior).And.NotContain("persona.nueva@ejemplo.test");
        cut.FindComponents<ComposerNotaInterna>().Should().BeEmpty("el hilo se cierra");
        AsuntosVisibles(cut).Should().BeEmpty("la lista también se relee con el alcance actual");
    }

    [Fact]
    public async Task Con_el_acceso_vigente_el_mensaje_que_llega_se_ensena()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        await llegar();

        alcance.Invalidaciones.Should().Be(1, "una comprobación por aviso, no una por consulta");
        cut.Markup.Should().Contain(Posterior);
        cut.FindComponents<ComposerNotaInterna>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_no_se_puede_comprobar_el_acceso_el_mensaje_que_llega_no_se_ensena()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        alcance.Falla = true;
        await llegar();

        alcance.Invalidaciones.Should().Be(1, "el instrumento: el aviso llegó a la comprobación");
        cut.Markup.Should().NotContain(Posterior).And.NotContain("persona.nueva@ejemplo.test");
        AsuntosVisibles(cut).Should().ContainSingle("lo que ya se veía se queda");
    }

    [Fact]
    public async Task El_mensaje_que_no_se_pudo_comprobar_se_ensena_al_recuperarse_sin_otro_aviso()
    {
        Services.AddSingleton<TimeProvider>(new RelojDelMinuto { EsperasCortas = true });
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        alcance.Falla = true;
        await llegar();
        alcance.Falla = false;

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(Posterior), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Los_reintentos_de_un_mensaje_son_un_numero_acotado_y_no_retienen_a_quien_publica()
    {
        Services.AddSingleton<TimeProvider>(new RelojDelMinuto { EsperasCortas = true });
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        alcance.Falla = true;
        await llegar();

        SpinWait.SpinUntil(() => alcance.Invalidaciones == 4, TimeSpan.FromSeconds(10)).Should().BeTrue("el primer intento y tres más");
        await Task.Delay(300);
        alcance.Invalidaciones.Should().Be(4);
        cut.Markup.Should().NotContain(Posterior);
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_que_ya_no_vale_el_mensaje_no_se_ensena_ni_se_reintenta()
    {
        Services.AddSingleton<TimeProvider>(new RelojDelMinuto { EsperasCortas = true });
        var coordenada = new CoordenadaQueCambia();
        var (cut, alcance, llegar) = await HiloAbiertoAsync(coordenada);

        coordenada.HaySeleccionada = true;
        await llegar();

        await Task.Delay(300);
        alcance.Invalidaciones.Should().Be(1, "lo memoizado se descarta, y no es un fallo que reintentar");
        cut.Markup.Should().NotContain(Posterior).And.NotContain("persona.nueva@ejemplo.test");
    }

    [Fact]
    public async Task El_hilo_se_lee_pegado_a_la_comprobacion_y_antes_que_la_lista()
    {
        var pedidas = new List<Type>();
        var (_, _, llegar) = await HiloAbiertoAsync(pedidas: pedidas);
        pedidas.Clear();

        await llegar();

        pedidas.First().Should().Be(typeof(ObtenerConversacionPorIdQuery));
        pedidas.Should().Contain(typeof(ObtenerConversacionesQuery));
    }

    [Fact]
    public async Task El_minuto_sigue_tras_una_cancelacion_que_no_es_la_de_la_pantalla()
    {
        var reloj = new RelojDelMinuto();
        Services.AddSingleton<TimeProvider>(reloj);
        var (cut, alcance, _) = await HiloAbiertoAsync();

        (alcance.FallaCancelando, alcance.Falla) = (true, true);
        reloj.Minuto();
        cut.WaitForAssertion(() => alcance.Invalidaciones.Should().Be(1));

        (alcance.Falla, alcance.Revocado) = (false, true);
        reloj.Minuto();
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().BeEmpty());
    }

    [Fact]
    public async Task El_minuto_de_los_plazos_relee_la_lista_con_el_alcance_actual_y_sigue_tras_un_fallo()
    {
        var reloj = new RelojDelMinuto();
        Services.AddSingleton<TimeProvider>(reloj);
        var (cut, alcance, _) = await HiloAbiertoAsync();

        alcance.Falla = true;
        reloj.Minuto();
        cut.WaitForAssertion(() => alcance.Invalidaciones.Should().Be(1));
        AsuntosVisibles(cut).Should().ContainSingle("sin poder comprobar el acceso la lista se queda como estaba");

        alcance.Falla = false;
        alcance.Revocado = true;
        reloj.Minuto();
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().BeEmpty());
    }

    private async Task<(IRenderedComponent<Bandeja> Cut, AlcanceMemorizadoDePrueba Alcance, Func<Task> Llegar)> HiloAbiertoAsync(
        ICoordenadaSesionPrivilegiada? coordenada = null, List<Type>? pedidas = null)
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var detalle = DetalleDe(conversacion);
        var alcance = AlcanceMemorizadoDePrueba.Registrar(Services, coordenada);
        var notificador = new NotificadorQueAvisa();
        Services.AddSingleton<INotificadorMensajesTiempoReal>(notificador);
        var escenario = new Escenario { Detalle = _ => alcance.Visible ? detalle : null };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = RenderizarConEmpresas(escenario, Responde(ConjuntoDeEmpresas(EmpresaActiva)));
        // Va después: RenderizarConEmpresas pone su propio interceptor, que se conserva.
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p =>
        {
            pedidas?.Add(p.GetType());
            if (p is ObtenerConversacionesQuery && !alcance.Visible) escenario.Conversaciones.Clear();
            return anterior?.Invoke(p);
        };
        await SeleccionarFila(cut, "Documentación pendiente");
        cut.FindComponents<ComposerNotaInterna>().Should().ContainSingle();

        return (cut, alcance, () =>
        {
            detalle = detalle with
            {
                Mensajes = [.. detalle.Mensajes, new(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo,
                    "persona.nueva@ejemplo.test", Posterior, DateTime.UtcNow, [], null, [])]
            };
            return notificador.PublicarAsync(new MensajeWhatsAppRecibidoEvent(TenantActivo, conversacion.Id));
        }
        );
    }

    private sealed class CoordenadaQueCambia : ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada { get; set; }
    }

    private sealed class NotificadorQueAvisa : INotificadorMensajesTiempoReal
    {
        private readonly List<Func<MensajeWhatsAppRecibidoEvent, Task>> _oyentes = [];

        public IDisposable Suscribir(Guid tenantId, Func<MensajeWhatsAppRecibidoEvent, Task> callback)
        {
            _oyentes.Add(callback);
            return new Baja();
        }

        public Task PublicarAsync(MensajeWhatsAppRecibidoEvent aviso, CancellationToken cancellationToken = default) =>
            Task.WhenAll(_oyentes.Select(o => o(aviso)));

        private sealed class Baja : IDisposable
        {
            public void Dispose() { }
        }
    }

    /// <summary>Entrega a mano el temporizador de un minuto de la bandeja; los demás son los del sistema.</summary>
    private sealed class RelojDelMinuto : TimeProvider
    {
        private Action? _minuto;

        /// <summary>Las esperas largas de una sola vez (los reintentos) vencen enseguida.</summary>
        public bool EsperasCortas { get; init; }

        public void Minuto() => _minuto!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromMinutes(1))
                return base.CreateTimer(callback, state,
                    EsperasCortas && dueTime >= TimeSpan.FromSeconds(1) ? TimeSpan.FromMilliseconds(20) : dueTime, period);
            _minuto = () => callback(state);
            return new Manual();
        }

        private sealed class Manual : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
