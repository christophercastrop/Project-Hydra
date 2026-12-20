using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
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
    public async Task Si_no_se_puede_comprobar_el_acceso_la_pantalla_lo_dice_y_el_aviso_siguiente_lo_intenta_de_nuevo()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();
        CambiosSinCargar(cut).Should().BeEmpty();

        alcance.Falla = true;
        await llegar();

        await Task.Delay(300);
        alcance.Invalidaciones.Should().Be(1, "nadie reintenta por su cuenta");
        CambiosSinCargar(cut).Should().ContainSingle().Which.TextContent.Should().Contain("No se han podido cargar los últimos cambios.");

        alcance.Falla = false;
        await llegar();
        cut.Markup.Should().Contain(Posterior);
        CambiosSinCargar(cut).Should().BeEmpty("lo leído ya cubre el aviso que falló");
    }

    [Theory]
    [InlineData(typeof(ObtenerConversacionPorIdQuery))]
    [InlineData(typeof(ObtenerConversacionesQuery))]
    [InlineData(typeof(CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector.ObtenerTrabajadoresParaSelectorQuery))]
    public async Task Si_falla_la_propia_lectura_se_conserva_lo_que_habia_y_Actualizar_la_completa(Type consulta)
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        alcance.ConsultaQueFalla = consulta;
        await llegar();

        AsuntosVisibles(cut).Should().ContainSingle("la lista que se veía se queda");
        cut.FindComponents<ComposerNotaInterna>().Should().ContainSingle("el hilo que se veía también");
        if (consulta != typeof(ObtenerConversacionesQuery))
            cut.Markup.Should().NotContain(Posterior, "si el hilo no se leyó entero, no se enseña a medias");
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty("quien avisa es la banda");
        CambiosSinCargar(cut).Should().ContainSingle();

        alcance.ConsultaQueFalla = null;
        await CambiosSinCargar(cut).Single().QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        alcance.Invalidaciones.Should().Be(2, "«Actualizar» también comprueba el acceso");
        cut.Markup.Should().Contain(Posterior);
        CambiosSinCargar(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task Al_abrir_otra_conversacion_se_retira_lo_que_faltaba_por_leer_de_la_anterior()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();
        alcance.ConsultaQueFalla = typeof(ObtenerConversacionPorIdQuery);
        await llegar();
        CambiosSinCargar(cut).Should().ContainSingle();

        var enVuelo = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        alcance.Retenida = enVuelo.Task;
        var abrir = cut.InvokeAsync(() => (Task)typeof(Bandeja).GetMethod("SeleccionarConversacionAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(cut.Instance, [Guid.NewGuid()])!);

        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().BeEmpty());
        enVuelo.SetResult(null);
        await abrir;
    }

    [Fact]
    public async Task Un_mensaje_que_llega_durante_una_lectura_que_falla_se_lee_al_terminar()
    {
        var (cut, alcance, llegar) = await HiloAbiertoAsync();
        var enVuelo = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        alcance.Retenida = enVuelo.Task;

        var primero = llegar();
        alcance.Retenida = null;
        await llegar();
        alcance.Invalidaciones.Should().Be(1, "el segundo espera a que termine el primero");

        enVuelo.SetException(new InvalidOperationException("Fallo de lectura provocado por el test."));
        await primero;

        alcance.Invalidaciones.Should().Be(2);
        cut.Markup.Should().Contain(Posterior);
        CambiosSinCargar(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirarse_la_seleccion_de_organizacion_lo_pendiente_de_la_anterior_se_descarta()
    {
        var seleccion = new SeleccionQueSeRetira();
        Services.AddScoped<ITenantActual>(_ => seleccion);
        var (cut, alcance, llegar) = await HiloAbiertoAsync();
        alcance.Falla = true;
        await llegar();
        CambiosSinCargar(cut).Should().ContainSingle();
        alcance.Falla = false;

        seleccion.Retirar();
        cut.WaitForAssertion(() => CambiosSinCargar(cut).Should().BeEmpty());

        await llegar();
        alcance.Invalidaciones.Should().Be(1, "un aviso de la organización anterior ya no se atiende");
        cut.Markup.Should().NotContain(Posterior);
    }

    [Fact]
    public async Task Un_aviso_ya_entregado_no_se_atiende_si_la_seleccion_se_retira_antes_de_su_turno()
    {
        var seleccion = new SeleccionQueSeRetira();
        Services.AddScoped<ITenantActual>(_ => seleccion);
        var (cut, alcance, llegar) = await HiloAbiertoAsync();

        // Con el despachador ocupado, el aviso queda en la cola; la selección se retira antes de que le toque.
        var aviso = Task.CompletedTask;
        await cut.InvokeAsync(() =>
        {
            var entrega = new Thread(() => aviso = llegar());
            entrega.Start();
            entrega.Join();
            aviso.IsCompleted.Should().BeFalse("el aviso espera su turno");
            seleccion.Retirar();
        });
        await aviso;

        alcance.Invalidaciones.Should().Be(0);
        cut.Markup.Should().NotContain(Posterior);
    }

    [Fact]
    public async Task Si_la_seleccion_se_retira_con_una_lectura_en_vuelo_su_respuesta_no_se_pinta()
    {
        var seleccion = new SeleccionQueSeRetira();
        Services.AddScoped<ITenantActual>(_ => seleccion);
        var (cut, alcance, llegar) = await HiloAbiertoAsync();
        var enVuelo = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        alcance.Retenida = enVuelo.Task;

        var aviso = llegar();
        seleccion.Retirar();
        enVuelo.SetResult(null);
        await aviso;

        cut.FindComponents<ComposerNotaInterna>().Should().ContainSingle("una respuesta de otra organización no decide lo que se ve");
        CambiosSinCargar(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_que_ya_no_vale_el_mensaje_no_se_ensena_ni_cuenta_como_fallo()
    {
        var coordenada = new CoordenadaQueCambia();
        var (cut, alcance, llegar) = await HiloAbiertoAsync(coordenada);

        coordenada.HaySeleccionada = true;
        await llegar();

        alcance.Invalidaciones.Should().Be(1);
        cut.Markup.Should().NotContain(Posterior).And.NotContain("persona.nueva@ejemplo.test");
        CambiosSinCargar(cut).Should().BeEmpty("denegar no es un fallo");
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
            if (p is ObtenerConversacionPorIdQuery && alcance.Retenida is { } retenida) return retenida;
            if (alcance.ConsultaQueFalla == p.GetType()) throw new InvalidOperationException("Fallo de lectura provocado por el test.");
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

    private static IReadOnlyList<AngleSharp.Dom.IElement> CambiosSinCargar(IRenderedComponent<Bandeja> cut) =>
        cut.FindAll(".banda-accion:has([data-testid=cambios-sin-cargar])");

    private sealed class SeleccionQueSeRetira : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = TenantActivo;
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            TenantId = TenantOtro;
            TenantSeleccionadoRetirado?.Invoke(TenantActivo);
        }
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

        public void Minuto() => _minuto!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromMinutes(1))
                return base.CreateTimer(callback, state, dueTime, period);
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
