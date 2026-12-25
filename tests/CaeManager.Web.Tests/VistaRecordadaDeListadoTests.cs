using Microsoft.Extensions.Logging;
using Bunit;
using CaeManager.Application.Configuracion.Commands.GuardarVistaRecordada;
using CaeManager.Application.Configuracion.Commands.OlvidarVistaRecordada;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Domain.Common;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pieza compartida de la vista recordada (<see cref="VistaRecordadaDeListado"/>) con su enlace
/// «Restablecer vista» en <see cref="BarraFiltros"/>, sin ninguna página: cuándo restaura, cuándo manda
/// la URL, cuándo escribe (una vez por ráfaga, con el reloj en la mano), cuándo olvida, qué hace con lo
/// pendiente al salir y que ningún fallo llega al usuario. Lo que cada listado hace con la vista que
/// recibe se prueba en <c>VistaRecordadaEnListadosTests</c>.
/// </summary>
public class VistaRecordadaDeListadoTests : BunitContext
{
    private static readonly IReadOnlyList<string> ListaBlanca = ["cliente", "q", "estado", "agrupar", "orden"];

    private readonly MediadorDeVista _mediador = new();
    private readonly RelojManual _reloj = new();
    private readonly ConexionVistaRecordada _conexion = new();
    private readonly List<IReadOnlyDictionary<string, string?>> _aplicadas = [];
    private int _navegaciones;

    public VistaRecordadaDeListadoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton<TimeProvider>(_reloj);
        // Registro propio (M9): antes de resolver el primer servicio, que bUnit ya no admite registros después.
        Services.AddSingleton<ILogger<VistaRecordadaDeListado>>(_registroM9);
        Navegacion.LocationChanged += (_, _) => _navegaciones++;
    }

    private readonly CaeManager.Web.Tests.Email.RegistroQueCapturaTodo<VistaRecordadaDeListado> _registroM9 = new();

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private ToastService Toasts => Services.GetRequiredService<ToastService>();

    // ------------------------------------------------------------ dobles

    private sealed class MediadorDeVista : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];
        public string? Recordada { get; set; }
        public Func<Task<string?>>? Lectura { get; set; }
        public Func<Result> Escritura { get; set; } = Result.Exito;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            return request switch
            {
                ObtenerVistaRecordadaQuery => (Task<TResponse>)(object)(Lectura?.Invoke() ?? Task.FromResult(Recordada)),
                GuardarVistaRecordadaCommand or OlvidarVistaRecordadaCommand => Task.FromResult((TResponse)(object)Escritura()),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Un reloj que solo avanza cuando el test lo dice: el rebote se mide sin esperas reales.</summary>
    internal sealed class RelojManual : TimeProvider
    {
        private readonly List<Temporizador> _temporizadores = [];
        private TimeSpan _avance;

        /// <summary>La hora también avanza con <see cref="Avanzar"/>: la caducidad de una navegación anunciada se mide con ella.</summary>
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _avance;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var temporizador = new Temporizador(callback, state, dueTime);
            lock (_temporizadores)
                _temporizadores.Add(temporizador);
            return temporizador;
        }

        public void Avanzar(TimeSpan cuanto)
        {
            Temporizador[] vivos;
            lock (_temporizadores)
            {
                _avance += cuanto;
                vivos = [.. _temporizadores];
            }
            foreach (var temporizador in vivos)
                temporizador.Avanzar(cuanto);
        }

        private sealed class Temporizador(TimerCallback callback, object? state, TimeSpan vence) : ITimer
        {
            private TimeSpan _queda = vence;
            private bool _terminado;

            public void Avanzar(TimeSpan cuanto)
            {
                if (_terminado)
                    return;

                _queda -= cuanto;
                if (_queda > TimeSpan.Zero)
                    return;

                _terminado = true;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _queda = dueTime;
                return true;
            }

            public void Dispose() => _terminado = true;

            public ValueTask DisposeAsync()
            {
                _terminado = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Lo que hace un listado: la barra con el enlace y, junto a ella, la pieza.</summary>
    private sealed class Listado : ComponentBase
    {
        [Parameter] public ConexionVistaRecordada Conexion { get; set; } = default!;
        [Parameter] public IReadOnlyList<string> Contexto { get; set; } = [];
        [Parameter] public bool PiezaMontada { get; set; } = true;
        [Parameter] public bool Listo { get; set; } = true;
        [Parameter] public Func<IReadOnlyDictionary<string, string?>, Task> AlAplicar { get; set; } = default!;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<BarraFiltros>(0);
            builder.AddComponentParameter(1, nameof(BarraFiltros.Pastillas), (RenderFragment)(_ => { }));
            builder.AddComponentParameter(2, nameof(BarraFiltros.VistaRecordada), Conexion);
            builder.CloseComponent();

            if (!PiezaMontada)
                return;

            builder.OpenComponent<VistaRecordadaDeListado>(10);
            builder.AddComponentParameter(11, nameof(VistaRecordadaDeListado.Conexion), Conexion);
            builder.AddComponentParameter(12, nameof(VistaRecordadaDeListado.Pantalla), "Vehiculos");
            builder.AddComponentParameter(13, nameof(VistaRecordadaDeListado.ParametrosDeVista), ListaBlanca);
            builder.AddComponentParameter(14, nameof(VistaRecordadaDeListado.ParametrosDeContexto), Contexto);
            builder.AddComponentParameter(17, nameof(VistaRecordadaDeListado.ParametroDeBusqueda), "q");
            builder.AddComponentParameter(18, nameof(VistaRecordadaDeListado.ListoParaRestaurar), Listo);
            builder.AddComponentParameter(15, nameof(VistaRecordadaDeListado.OnAplicar),
                EventCallback.Factory.Create<IReadOnlyDictionary<string, string?>>(this, AlAplicar));
            builder.AddComponentParameter(16, nameof(VistaRecordadaDeListado.AlCambiar), EventCallback.Factory.Create(this, StateHasChanged));
            builder.CloseComponent();
        }
    }

    // ------------------------------------------------------------ ayudantes

    /// <summary>La página aplica como aplican los listados: toda la vista a la URL, en una navegación.</summary>
    private Task AplicarComoUnListado(IReadOnlyDictionary<string, string?> vista)
    {
        _aplicadas.Add(vista);
        Navegacion.ActualizarFiltrosEnUrl(vista);
        return Task.CompletedTask;
    }

    private IRenderedComponent<Listado> Montar(
        string ruta, IReadOnlyList<string>? contexto = null, Func<IReadOnlyDictionary<string, string?>, Task>? alAplicar = null,
        bool listo = true)
    {
        Navegacion.NavigateTo(ruta);
        _navegaciones = 0;
        return Render<Listado>(p => p
            .Add(l => l.Conexion, _conexion)
            .Add(l => l.Contexto, contexto ?? [])
            .Add(l => l.Listo, listo)
            .Add(l => l.AlAplicar, alAplicar ?? AplicarComoUnListado));
    }

    private string Consulta => new Uri(Navegacion.Uri).Query;

    private IReadOnlyList<object> Escrituras =>
        _mediador.Enviadas.Where(e => e is GuardarVistaRecordadaCommand or OlvidarVistaRecordadaCommand).ToList();

    /// <summary>Vence el rebote y deja correr lo que haya quedado en cola.</summary>
    private async Task VencerElReboteAsync(IRenderedComponent<Listado> cut)
    {
        _reloj.Avanzar(VistaRecordadaDeListado.Rebote);
        await cut.InvokeAsync(() => { });
    }

    private static AngleSharp.Dom.IElement? Restablecer(IRenderedComponent<Listado> cut) =>
        cut.FindAll("button.restablecer-vista-barra").SingleOrDefault();

    // ------------------------------------------------------------ restaurar

    [Fact]
    public async Task Sin_parametros_restaura_la_vista_recordada_en_una_navegacion_y_no_escribe()
    {
        _mediador.Recordada = """{"estado":"Vencido","orden":"matricula-desc","intruso":"x"}""";

        var cut = Montar("/vehiculos");

        var vista = _aplicadas.Should().ContainSingle("se restaura una vez").Subject;
        vista.Keys.Should().BeEquivalentTo(ListaBlanca, "la página recibe la vista entera: un valor por parámetro de la lista blanca, y nada de fuera");
        vista["estado"].Should().Be("Vencido");
        vista["orden"].Should().Be("matricula-desc");
        vista["q"].Should().BeNull("lo que la vista recordada no trae se quita");
        _navegaciones.Should().Be(1, "restaurar escribe la URL en una sola navegación");
        Consulta.Should().Be("?estado=Vencido&orden=matricula-desc");

        await VencerElReboteAsync(cut);
        Escrituras.Should().BeEmpty("restaurar no es un cambio del usuario");
    }

    [Theory]
    [InlineData("/vehiculos?estado=Vigente")]
    [InlineData("/vehiculos?accion=crear")]
    [InlineData("/vehiculos?VehiculoId=5f0c0e0a-0000-0000-0000-000000000001")]
    public async Task Con_cualquier_parametro_manda_la_url_y_no_se_restaura_ni_se_lee(string ruta)
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";

        var cut = Montar(ruta);
        await VencerElReboteAsync(cut);

        _aplicadas.Should().BeEmpty();
        _navegaciones.Should().Be(0);
        _mediador.Enviadas.Should().BeEmpty("con la URL mandando no hace falta ni leer lo recordado, y llegar no es cambiar la vista");
    }

    /// <summary>
    /// Una redirección de la página (un enlace antiguo con «?pestana=» que ella traduce a filtros) no es una acción del usuario:
    /// la página la anuncia con <see cref="ConexionVistaRecordada.AnunciarNavegacionDeLaPagina"/> ANTES de navegar y esa
    /// navegación no se escribe. Con el control sin anuncio, la misma navegación sí escribe. Que los avisos lleguen tarde (con
    /// circuito, de ida y vuelta) lo fija la página en <c>DocumentosGen2Tests.RedireccionDePestanas</c>.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Una_navegacion_de_la_pagina_anunciada_no_escribe_y_sin_anuncio_si(bool anuncia, int escrituras)
    {
        var cut = Montar("/vehiculos");

        await cut.InvokeAsync(() =>
        {
            if (anuncia)
                _conexion.AnunciarNavegacionDeLaPagina(Navegacion.Uri, "/vehiculos?estado=Vencido");
            Navegacion.NavigateTo("/vehiculos?estado=Vencido", replace: true);
        });
        await VencerElReboteAsync(cut);

        Escrituras.Should().HaveCount(escrituras);
    }

    [Fact]
    public async Task El_anuncio_cancela_lo_que_el_aviso_del_enlace_ya_hubiera_programado()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos");
        await VencerElReboteAsync(cut);
        _mediador.Enviadas.Clear();

        // El enlace llega antes que la página (su aviso programa olvidar lo recordado) y luego la página anuncia y traduce.
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?pestana=x"));
        await cut.InvokeAsync(() =>
        {
            _conexion.AnunciarNavegacionDeLaPagina(Navegacion.Uri, "/vehiculos?agrupar=cliente");
            Navegacion.NavigateTo("/vehiculos?agrupar=cliente", replace: true);
        });
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("ni el enlace ni su traducción son del usuario");
    }

    [Fact]
    public async Task Tras_una_navegacion_anunciada_de_la_pagina_el_siguiente_cambio_del_usuario_si_escribe()
    {
        var cut = Montar("/vehiculos");
        await cut.InvokeAsync(() =>
        {
            _conexion.AnunciarNavegacionDeLaPagina(Navegacion.Uri, "/vehiculos?estado=Vencido");
            Navegacion.NavigateTo("/vehiculos?estado=Vencido", replace: true);
        });
        await VencerElReboteAsync(cut);
        Escrituras.Should().BeEmpty("barrera: la navegación de la página no escribió");

        // Cualquier otro cambio de dirección deja caer la marca: si el usuario vuelve después a esa misma vista, escribe.
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?estado=Vigente"));
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?estado=Vencido"));
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeOfType<GuardarVistaRecordadaCommand>()
            .Which.ValoresJson.Should().Contain("Vencido");
    }

    [Fact]
    public async Task El_aviso_del_enlace_que_llega_despues_del_anuncio_tampoco_escribe()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos");
        await VencerElReboteAsync(cut);
        _mediador.Enviadas.Clear();

        // Con circuito la página puede ver el enlace (y anunciar) antes de que el aviso de ese enlace llegue a la pieza.
        await cut.InvokeAsync(() =>
        {
            _conexion.AnunciarNavegacionDeLaPagina("/vehiculos?pestana=x", "/vehiculos?agrupar=cliente");
            Navegacion.NavigateTo("/vehiculos?pestana=x");
        });
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?agrupar=cliente", replace: true));
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("el aviso tardío del enlace no olvida lo recordado ni deja caer la marca");
    }

    [Fact]
    public async Task Dos_navegaciones_anunciadas_al_mismo_destino_no_escriben()
    {
        var cut = Montar("/vehiculos");

        // La página traduce el enlace al cargar y otra vez en el siguiente OnParametersSet: los dos anuncios salen antes de que
        // vuelva el primer aviso, y luego llegan los dos avisos del mismo destino.
        var origen = Navegacion.Uri;
        await cut.InvokeAsync(() =>
        {
            _conexion.AnunciarNavegacionDeLaPagina(origen, "/vehiculos?estado=Vencido");
            _conexion.AnunciarNavegacionDeLaPagina(origen, "/vehiculos?estado=Vencido");
            Navegacion.NavigateTo("/vehiculos?estado=Vencido", replace: true);
            Navegacion.NavigateTo("/vehiculos?estado=Vencido", replace: true);
        });
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("el segundo aviso del mismo destino tampoco es del usuario");
    }

    [Fact]
    public async Task Una_navegacion_anunciada_cuyo_aviso_no_llega_caduca()
    {
        var cut = Montar("/vehiculos");
        await cut.InvokeAsync(() => _conexion.AnunciarNavegacionDeLaPagina(Navegacion.Uri, "/vehiculos?estado=Vencido"));

        _reloj.Avanzar(VistaRecordadaDeListado.CaducidadDeLaNavegacionDeLaPagina + TimeSpan.FromSeconds(1));
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?estado=Vencido"));
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle("pasada la caducidad, esa misma vista es un cambio del usuario");
    }

    [Theory]
    [InlineData("no es json")]
    [InlineData("[1,2]")]
    [InlineData("""{"intruso":"x"}""")]
    [InlineData("""{"estado":7}""")]
    [InlineData("""{"q":"12345678Z"}""")]
    public async Task Una_vista_recordada_ilegible_o_sin_nada_que_recordar_se_ignora(string recordada)
    {
        _mediador.Recordada = recordada;

        var cut = Montar("/vehiculos");
        await VencerElReboteAsync(cut);

        _aplicadas.Should().BeEmpty();
        _navegaciones.Should().Be(0);
        Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_leer_la_vista_recordada_falla_la_pagina_sigue_sin_ella()
    {
        var registro = _registroM9;
        _mediador.Lectura = () => throw new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba);

        var cut = Montar("/vehiculos");
        await VencerElReboteAsync(cut);

        _aplicadas.Should().BeEmpty();
        Toasts.Mensajes.Should().BeEmpty("que no se pueda recordar la vista no se le cuenta al usuario");
        registro.ComprobarDiagnostico(LogLevel.Warning, typeof(InvalidOperationException), "No se pudo leer la vista recordada de la pantalla Vehiculos", "Pantalla=Vehiculos");
    }

    [Fact]
    public async Task Si_el_usuario_cambia_la_vista_mientras_se_lee_lo_recordado_no_se_le_pisa()
    {
        var lectura = new TaskCompletionSource<string?>();
        _mediador.Lectura = () => lectura.Task;
        var cut = Montar("/vehiculos");

        Navegacion.NavigateTo("/vehiculos?q=grua");
        await cut.InvokeAsync(() => lectura.SetResult("""{"estado":"Vencido"}"""));

        _aplicadas.Should().BeEmpty("el usuario ya actuó");
        Consulta.Should().Be("?q=grua");
    }

    [Fact]
    public async Task Al_remontarse_la_pieza_en_la_misma_visita_no_vuelve_a_restaurar()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos", alAplicar: v => { _aplicadas.Add(v); return Task.CompletedTask; });
        _aplicadas.Should().ContainSingle();

        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        cut.Render(p => p.Add(l => l.PiezaMontada, true));

        _aplicadas.Should().ContainSingle("un «Quitar filtros» seguido de un remontaje no puede devolver lo recordado");
        _mediador.Enviadas.OfType<ObtenerVistaRecordadaQuery>().Should().ContainSingle();
    }

    // ------------------------------------------------------------ recordar

    [Fact]
    public async Task Una_rafaga_de_cambios_es_una_sola_escritura_tras_el_rebote_con_la_ultima_vista()
    {
        var cut = Montar("/vehiculos");

        Navegacion.NavigateTo("/vehiculos?estado=Vencido");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido&q=g");
        _reloj.Avanzar(VistaRecordadaDeListado.Rebote - TimeSpan.FromMilliseconds(1));
        Navegacion.NavigateTo("/vehiculos?estado=Vencido&q=grua&orden=matricula&accion=crear");
        _reloj.Avanzar(VistaRecordadaDeListado.Rebote - TimeSpan.FromMilliseconds(1));
        await cut.InvokeAsync(() => { });

        Escrituras.Should().BeEmpty("mientras siguen llegando cambios no se escribe");

        await VencerElReboteAsync(cut);

        var guardado = Escrituras.Should().ContainSingle("una escritura por ráfaga").Which.Should().BeOfType<GuardarVistaRecordadaCommand>().Subject;
        guardado.Pantalla.Should().Be("Vehiculos");
        guardado.ValoresJson.Should().Be("""{"estado":"Vencido","orden":"matricula"}""",
            "se guarda la lista blanca presente en la URL, en el orden de la lista y sin la búsqueda libre, y nada más");

        await VencerElReboteAsync(cut);
        Escrituras.Should().ContainSingle();
    }

    [Fact]
    public async Task Volver_a_la_vista_de_inicio_olvida_lo_recordado_en_vez_de_guardar_una_vista_vacia()
    {
        var cut = Montar("/vehiculos?estado=Vencido");

        Navegacion.NavigateTo("/vehiculos");
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new OlvidarVistaRecordadaCommand("Vehiculos"));
    }

    [Fact]
    public async Task Si_la_vista_no_cambia_no_se_escribe()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos");

        // Ida y vuelta dentro del rebote, y un parámetro que no es de vista.
        Navegacion.NavigateTo("/vehiculos?estado=Vigente");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido&accion=crear");
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty();
    }

    // ------------------------------------------------------------ restaurar no reduce lo recordado

    /// <summary>Como una página que no puede validar el estado recordado: lo deja fuera y aplica el resto.</summary>
    private Task AplicarSinElEstado(IReadOnlyDictionary<string, string?> vista)
    {
        _aplicadas.Add(vista);
        Navegacion.ActualizarFiltrosEnUrl(vista.ToDictionary(p => p.Key, p => p.Key == "estado" ? null : p.Value));
        return Task.CompletedTask;
    }

    /// <summary>
    /// La página descarta un valor recordado (ya no existe, o lo validó antes de tiempo, con su directorio sin
    /// cargar). La vista que queda es la línea base de la visita: escribirla sería perder ese valor para siempre.
    /// </summary>
    [Fact]
    public async Task Si_la_pagina_descarta_un_valor_recordado_la_vista_reducida_no_se_escribe()
    {
        _mediador.Recordada = """{"estado":"Vencido","orden":"matricula"}""";
        var cut = Montar("/vehiculos", alAplicar: AplicarSinElEstado);
        Consulta.Should().Be("?orden=matricula", "control: la página aplicó la vista sin el estado");

        await VencerElReboteAsync(cut);
        // Ni un parámetro que no es de vista, ni la búsqueda, convierten esa línea base en un cambio.
        Navegacion.NavigateTo("/vehiculos?orden=matricula&accion=crear");
        Navegacion.NavigateTo("/vehiculos?orden=matricula&q=grua");
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("restaurar nunca reduce lo recordado");
    }

    [Fact]
    public async Task Si_la_pagina_descarta_todo_lo_recordado_tampoco_se_olvida()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos", alAplicar: AplicarSinElEstado);
        Consulta.Should().BeEmpty("control: la página no aplicó nada");

        await VencerElReboteAsync(cut);
        Escrituras.Should().BeEmpty();

        // La página no navegó, así que el primer cambio de dirección es ya del usuario: se escribe.
        Navegacion.NavigateTo("/vehiculos?estado=Vigente");
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"estado":"Vigente"}"""));
    }

    /// <summary>Tras esa línea base, lo que el usuario cambie sí se escribe: es la vista que él dejó.</summary>
    [Theory]
    [InlineData("/vehiculos?orden=matricula&agrupar=no", """{"agrupar":"no","orden":"matricula"}""")]
    [InlineData("/vehiculos?orden=matricula-desc", """{"orden":"matricula-desc"}""")]
    [InlineData("/vehiculos?orden=matricula&estado=Vigente", """{"estado":"Vigente","orden":"matricula"}""")]
    public async Task Tras_una_restauracion_reducida_un_cambio_del_usuario_si_se_escribe(string ruta, string guardado)
    {
        _mediador.Recordada = """{"estado":"Vencido","orden":"matricula"}""";
        var cut = Montar("/vehiculos", alAplicar: AplicarSinElEstado);

        Navegacion.NavigateTo(ruta);
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", guardado));
    }

    /// <summary>Que el usuario quite después un filtro restaurado no es la página descartándolo: se escribe.</summary>
    [Fact]
    public async Task Tras_restaurar_entera_la_vista_quitar_un_filtro_si_se_escribe()
    {
        _mediador.Recordada = """{"estado":"Vencido","orden":"matricula"}""";
        var cut = Montar("/vehiculos");
        Consulta.Should().Be("?estado=Vencido&orden=matricula", "control: la vista se restauró entera");

        Navegacion.NavigateTo("/vehiculos?orden=matricula");
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"orden":"matricula"}"""));
    }

    // ------------------------------------------------------------ no restaura antes de que la página pueda validar

    [Fact]
    public async Task No_restaura_hasta_que_la_pagina_puede_validar_y_entonces_restaura_una_vez()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos", listo: false);
        cut.Render();

        _aplicadas.Should().BeEmpty("la página aún no puede validar lo recordado");
        _mediador.Enviadas.Should().BeEmpty("ni siquiera se lee");

        cut.Render(p => p.Add(l => l.Listo, true));

        _aplicadas.Should().ContainSingle();
        Consulta.Should().Be("?estado=Vencido");

        cut.Render();
        cut.Render(p => p.Add(l => l.Listo, false));
        cut.Render(p => p.Add(l => l.Listo, true));
        await VencerElReboteAsync(cut);

        _aplicadas.Should().ContainSingle("se restaura una vez por visita, no una por render");
        _mediador.Enviadas.OfType<ObtenerVistaRecordadaQuery>().Should().ContainSingle();
        Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_usuario_cambia_la_vista_antes_de_que_la_pagina_pueda_validar_no_se_le_pisa()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos", listo: false);

        // Filtra y lo quita antes de que la página esté lista: la URL vuelve a estar sin parámetros, pero ya actuó.
        Navegacion.NavigateTo("/vehiculos?estado=Vigente");
        Navegacion.NavigateTo("/vehiculos");
        cut.Render(p => p.Add(l => l.Listo, true));
        await cut.InvokeAsync(() => { });

        _aplicadas.Should().BeEmpty("el usuario ya actuó");
        Consulta.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_pieza_que_se_remonta_antes_de_que_la_pagina_pueda_validar_restaura_cuando_puede()
    {
        _mediador.Recordada = """{"estado":"Vencido"}""";
        var cut = Montar("/vehiculos", listo: false);

        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        cut.Render(p => p.Add(l => l.PiezaMontada, true));
        _aplicadas.Should().BeEmpty();

        cut.Render(p => p.Add(l => l.Listo, true));
        await cut.InvokeAsync(() => { });

        _aplicadas.Should().ContainSingle("no haber podido restaurar aún no cuenta como intento de la visita");
        Consulta.Should().Be("?estado=Vencido");
    }

    [Fact]
    public async Task Que_el_guardado_se_rechace_o_lance_no_llega_al_usuario()
    {
        var cut = Montar("/vehiculos");

        // Bajo una Sesión Privilegiada el comando de autoservicio se rechaza.
        _mediador.Escritura = () => Result.Fallo(Error.Crear("Autoservicio.SesionPrivilegiada", "No disponible en una Sesión Privilegiada."));
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");
        await VencerElReboteAsync(cut);

        _mediador.Escritura = () => throw new InvalidOperationException("sin base");
        // Tras un await, el despachador puede seguir cerrando el trabajo anterior: una navegación suelta se
        // encolaría y el reloj avanzaría antes de que existiera su temporizador (rojo intermitente bajo carga,
        // medido 2026-10-10). Dentro del despachador y esperada, el cambio de dirección ya ocurrió al seguir.
        await cut.InvokeAsync(() => Navegacion.NavigateTo("/vehiculos?estado=Vigente"));
        await VencerElReboteAsync(cut);

        Escrituras.Should().HaveCount(2, "se intentó las dos veces");
        Toasts.Mensajes.Should().BeEmpty("ni aviso ni excepción: recordar la vista es una comodidad");
    }

    // ------------------------------------------------------------ la búsqueda libre no se recuerda

    /// <summary>
    /// En el buscador se teclean nombres y DNI: recordarlo sin que nadie lo pida lo dejaría guardado, y en
    /// la auditoría de cada escritura. Teclear solo ahí no escribe nada, ni desde la vista de inicio ni
    /// sobre una vista recordada.
    /// </summary>
    [Theory]
    [InlineData(null, "/vehiculos")]
    [InlineData("""{"estado":"Vencido"}""", "/vehiculos?estado=Vencido")]
    public async Task Teclear_solo_en_el_buscador_no_escribe_nada(string? recordada, string rutaDePartida)
    {
        _mediador.Recordada = recordada;
        var cut = Montar("/vehiculos");
        new Uri(Navegacion.Uri).PathAndQuery.Should().Be(rutaDePartida, "control: la vista de partida");

        Navegacion.NavigateTo(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(Navegacion.Uri, "q", "1234"));
        Navegacion.NavigateTo(Navegacion.Uri.Replace("q=1234", "q=12345678Z"));
        Consulta.Should().Contain("q=12345678Z", "control: la búsqueda sí está en la URL");
        await VencerElReboteAsync(cut);
        Navegacion.NavigateTo(Navegacion.Uri.Replace("q=12345678Z", "q="));
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("la búsqueda libre no es parte de lo que se recuerda");
    }

    [Fact]
    public async Task Una_vista_con_filtro_y_busqueda_se_guarda_sin_la_busqueda()
    {
        var cut = Montar("/vehiculos");

        Navegacion.NavigateTo("/vehiculos?q=12345678Z&estado=Vencido");
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"estado":"Vencido"}"""));
    }

    [Fact]
    public async Task Al_salir_con_filtro_y_busqueda_pendientes_tampoco_se_escribe_la_busqueda()
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido&q=12345678Z");

        Navegacion.NavigateTo("/centros");
        await cut.InvokeAsync(() => { });

        Escrituras.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"estado":"Vencido"}"""));
    }

    /// <summary>Una fila escrita antes de esta regla puede traer la búsqueda: se restaura sin ella y no se reescribe por eso.</summary>
    [Fact]
    public async Task Una_vista_recordada_que_trae_busqueda_se_restaura_sin_ella()
    {
        _mediador.Recordada = """{"q":"12345678Z","estado":"Vencido"}""";

        var cut = Montar("/vehiculos");

        var vista = _aplicadas.Should().ContainSingle().Subject;
        vista["q"].Should().BeNull("la búsqueda recordada no llega a la página");
        vista["estado"].Should().Be("Vencido");
        Consulta.Should().Be("?estado=Vencido");

        await VencerElReboteAsync(cut);
        Escrituras.Should().BeEmpty("restaurar no es un cambio del usuario");
    }

    [Fact]
    public async Task Restablecer_vista_tambien_quita_una_busqueda_sola_de_la_url()
    {
        var cut = Montar("/vehiculos?q=grua");

        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());

        Consulta.Should().BeEmpty("la búsqueda es de la vista para «Restablecer vista»");
        _aplicadas.Should().ContainSingle().Which["q"].Should().BeNull();
        Restablecer(cut).Should().BeNull();
        Toasts.Mensajes.Should().ContainSingle();
    }

    /// <summary>
    /// La página no restableció (Proyectos pregunta antes) y el usuario sigue tecleando: que la vista
    /// recordable coincida con la de inicio no es que la URL ya la muestre.
    /// </summary>
    [Fact]
    public async Task Si_la_pagina_no_restablece_seguir_buscando_no_lo_da_por_restablecido()
    {
        var cut = Montar("/vehiculos?q=grua", alAplicar: _ => Task.CompletedTask);
        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());

        Navegacion.NavigateTo("/vehiculos?q=gruas");
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty();
        Toasts.Mensajes.Should().BeEmpty("la vista no se restableció");
        Restablecer(cut).Should().NotBeNull();
    }

    // ------------------------------------------------------------ al salir

    [Fact]
    public async Task Al_salir_a_otra_pantalla_lo_pendiente_se_escribe_en_el_acto()
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");

        Navegacion.NavigateTo("/centros?estado=Bloqueo");
        await cut.InvokeAsync(() => { });

        Escrituras.Should().ContainSingle("sin esperar al rebote").Which.Should()
            .BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"estado":"Vencido"}"""), "la vista es la de esta pantalla, no la de la siguiente");

        await VencerElReboteAsync(cut);
        Escrituras.Should().ContainSingle("el temporizador ya no escribe otra vez");
    }

    [Fact]
    public async Task Si_la_pieza_se_retira_sin_salir_de_la_pantalla_el_temporizador_no_escribe()
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");

        // Se cierra la pestaña o cae el circuito: la pieza se retira y nadie la vuelve a montar.
        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty("no queda ninguna tarea viva detrás de un componente retirado");
    }

    [Fact]
    public async Task Si_la_pieza_se_remonta_en_la_misma_visita_retoma_lo_pendiente()
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");

        // La rama que la contiene se repinta (una carga, un cambio de pestaña) y vuelve.
        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        cut.Render(p => p.Add(l => l.PiezaMontada, true));
        Escrituras.Should().BeEmpty("retomar no es escribir antes de tiempo");

        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", """{"estado":"Vencido"}"""));
    }

    /// <summary>
    /// Entre el retiro de una pieza y el montaje de la siguiente nadie escucha la dirección. Si la URL cambió
    /// en ese hueco, lo pendiente que se hereda ya es viejo: se escribe la vista que la URL muestra al montar.
    /// </summary>
    [Theory]
    [InlineData("/vehiculos?estado=Vigente&orden=matricula", """{"estado":"Vigente","orden":"matricula"}""")]
    [InlineData("/vehiculos?orden=matricula", """{"orden":"matricula"}""")]
    public async Task Si_la_url_cambio_mientras_la_pieza_estaba_retirada_se_escribe_la_vista_vigente_no_la_heredada(string rutaVigente, string guardado)
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");

        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        Navegacion.NavigateTo(rutaVigente);
        cut.Render(p => p.Add(l => l.PiezaMontada, true));
        Escrituras.Should().BeEmpty("retomar no es escribir antes de tiempo");

        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", guardado),
            "la vista del momento del retiro (estado=Vencido) ya no es la de la pantalla");
    }

    /// <summary>Sin nada pendiente al retirarse, remontar la pieza no escribe: llegar a una vista no es cambiarla.</summary>
    [Fact]
    public async Task Si_la_pieza_se_remonta_sin_nada_pendiente_no_escribe()
    {
        var cut = Montar("/vehiculos?estado=Vencido");

        cut.Render(p => p.Add(l => l.PiezaMontada, false));
        cut.Render(p => p.Add(l => l.PiezaMontada, true));
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty();
    }

    // ------------------------------------------------------------ «Restablecer vista»

    [Theory]
    [InlineData("/vehiculos", false)]
    [InlineData("/vehiculos?accion=crear", false)]
    [InlineData("/vehiculos?estado=Vencido", true)]
    [InlineData("/vehiculos?agrupar=no", true)]
    [InlineData("/vehiculos?orden=matricula", true)]
    [InlineData("/vehiculos?q=grua", true)]
    public void Restablecer_vista_solo_se_ofrece_cuando_la_vista_difiere_de_la_de_inicio(string ruta, bool seOfrece)
    {
        var cut = Montar(ruta);

        (Restablecer(cut) is not null).Should().Be(seOfrece);
    }

    [Fact]
    public async Task Restablecer_vista_aparece_y_desaparece_con_los_cambios_de_la_url()
    {
        var cut = Montar("/vehiculos");
        Restablecer(cut).Should().BeNull();

        Navegacion.NavigateTo("/vehiculos?orden=matricula");
        cut.WaitForAssertion(() => Restablecer(cut).Should().NotBeNull());
        Restablecer(cut)!.TextContent.Trim().Should().Be("Restablecer vista");

        Navegacion.NavigateTo("/vehiculos");
        cut.WaitForAssertion(() => Restablecer(cut).Should().BeNull());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Restablecer_vista_quita_todos_los_parametros_de_vista_en_una_navegacion_recarga_y_olvida()
    {
        var cut = Montar("/vehiculos?q=grua&estado=Vencido&agrupar=no&orden=matricula-desc&accion=crear");

        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());

        var vista = _aplicadas.Should().ContainSingle("la página aplica la vista de inicio: es su recarga").Subject;
        vista.Values.Should().OnlyContain(v => v == null, "también el orden y la agrupación, que «Quitar filtros» no quita");
        vista.Keys.Should().BeEquivalentTo(ListaBlanca);
        _navegaciones.Should().Be(1);
        Consulta.Should().Be("?accion=crear", "lo que no es de vista no se toca");
        Escrituras.Should().ContainSingle("sin esperar al rebote").Which.Should().BeEquivalentTo(new OlvidarVistaRecordadaCommand("Vehiculos"));
        Restablecer(cut).Should().BeNull();
        Toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Vista de fábrica restablecida.");

        await VencerElReboteAsync(cut);
        Escrituras.Should().ContainSingle("la navegación del restablecimiento no programa otra escritura");
    }

    [Fact]
    public async Task Restablecer_vista_con_un_cambio_pendiente_no_lo_escribe_despues()
    {
        var cut = Montar("/vehiculos");
        Navegacion.NavigateTo("/vehiculos?estado=Vencido");
        cut.WaitForAssertion(() => Restablecer(cut).Should().NotBeNull());

        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeOfType<OlvidarVistaRecordadaCommand>();
    }

    [Fact]
    public async Task Si_la_pagina_no_aplica_el_restablecimiento_lo_recordado_no_se_olvida()
    {
        // Proyectos pregunta antes si hay algo a medias; con «Seguir editando» la vista se queda como estaba.
        var cut = Montar("/vehiculos?estado=Vencido", alAplicar: _ => Task.CompletedTask);

        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());
        await VencerElReboteAsync(cut);

        Escrituras.Should().BeEmpty();
        Toasts.Mensajes.Should().BeEmpty();
        Restablecer(cut).Should().NotBeNull();
    }

    // ------------------------------------------------------------ parámetros de contexto (Proyectos)

    [Fact]
    public async Task Un_parametro_de_contexto_se_recuerda_y_se_restaura_pero_no_es_desviacion_ni_lo_quita_Restablecer()
    {
        const string cliente = "11111111-1111-1111-1111-111111111111";
        _mediador.Recordada = $$"""{"cliente":"{{cliente}}"}""";

        var cut = Montar("/proyectos", contexto: ["cliente"]);

        Consulta.Should().Be($"?cliente={cliente}", "el Cliente empresarial recordado se restaura");
        Restablecer(cut).Should().BeNull("con solo el Cliente empresarial la vista es la de inicio");

        Navegacion.NavigateTo($"/proyectos?cliente={cliente}&estado=Cerrado");
        cut.WaitForAssertion(() => Restablecer(cut).Should().NotBeNull());
        await Restablecer(cut)!.ClickAsync(new MouseEventArgs());

        Consulta.Should().Be($"?cliente={cliente}", "«Restablecer vista» no quita el Cliente empresarial");
        Escrituras.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new GuardarVistaRecordadaCommand("Vehiculos", $$"""{"cliente":"{{cliente}}"}"""), "y lo sigue recordando");
    }

    [Fact]
    public async Task Un_parametro_de_contexto_solo_tambien_se_recuerda()
    {
        var cut = Montar("/proyectos", contexto: ["cliente"]);

        Navegacion.NavigateTo("/proyectos?cliente=22222222-2222-2222-2222-222222222222");
        await VencerElReboteAsync(cut);

        Escrituras.Should().ContainSingle().Which.Should().BeOfType<GuardarVistaRecordadaCommand>();
    }
}
