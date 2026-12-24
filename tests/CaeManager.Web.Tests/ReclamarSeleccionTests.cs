using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionDeSeleccion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Seleccion;
using CaeManager.Web.Features.Bandeja.Components;
using CaeManager.Web.Features.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Inbound;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Reclamar documentación» de las filas marcadas de un listado (<see cref="ReclamarSeleccion"/>): cuándo se abre el cajón, qué se
/// avisa y cuándo se suelta la selección. La consulta de lotes es un doble; qué trae cada selección se prueba en Application y en
/// integración, y que cada página lo conecte, en <c>*ListaGen2Tests.ReclamarSeleccion.cs</c>.
/// </summary>
public class ReclamarSeleccionTests : BunitContext
{
    private readonly Mediador _mediador = new();
    private readonly HashSet<Guid> _seleccionados = [];
    private int _enviados;

    public ReclamarSeleccionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
    }

    private sealed class Mediador : IMediator
    {
        public List<ObtenerLoteReclamacionDeSeleccionQuery> Consultas { get; } = [];
        public CancellationToken Token { get; private set; }
        public Func<Task<IReadOnlyList<LoteReclamacionAgrupadoDto>>> Lotes { get; set; } = () => Task.FromResult<IReadOnlyList<LoteReclamacionAgrupadoDto>>([]);

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Consultas.Add((ObtenerLoteReclamacionDeSeleccionQuery)(object)request);
            Token = cancellationToken;
            return (TResponse)await Lotes();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    /// <summary>Un lote con un Documento de <paramref name="conDocumento"/> y, si se pide, un pendiente sin fecha de otro Trabajador.</summary>
    internal static LoteReclamacionAgrupadoDto Lote(Guid titularId, Guid? conDocumento, Guid? conPendiente = null) => new(
        titularId, "Obras Beta S.L.", AmbitoAplicacion.Trabajador, null,
        [new DocumentoReclamableDto(Guid.NewGuid(), conDocumento, "Ana Ruiz", Guid.NewGuid(), "Aptitud médica", new DateOnly(2026, 11, 9), EstadoDocumento.Vencido)],
        null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Marta Gil", "marta@ejemplo.invalid", ["Contacto predeterminado"])],
        conPendiente is null ? null
            : [new DocumentoPendienteDto(null, conPendiente, "Luis Gil", Guid.NewGuid(), "Formación", default)]);

    private void Devuelve(params LoteReclamacionAgrupadoDto[] lotes) =>
        _mediador.Lotes = () => Task.FromResult<IReadOnlyList<LoteReclamacionAgrupadoDto>>(lotes);

    private IRenderedComponent<ReclamarSeleccion> Montar(ListadoConSeleccion listado, params Guid[] marcados)
    {
        _seleccionados.UnionWith(marcados);
        return Render<ReclamarSeleccion>(p => p.Add(x => x.Listado, listado)
            .Add(x => x.OnTerminada, EventCallback.Factory.Create<IReadOnlyCollection<Guid>>(this, ids =>
            {
                _enviados++;
                _seleccionados.ExceptWith(ids);
            })));
    }

    private Task AbrirAsync(IRenderedComponent<ReclamarSeleccion> cut, Func<bool>? sigueVigente = null) =>
        cut.InvokeAsync(() => cut.Instance.AbrirAsync(_seleccionados, sigueVigente ?? (() => true)));

    private IEnumerable<string> Avisos() => Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje);

    [Fact]
    public async Task Abre_el_cajon_con_los_lotes_de_lo_marcado_y_sin_aviso_si_todo_tiene_algo()
    {
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid();
        var lote = Lote(Guid.NewGuid(), ana, conPendiente: luis);
        Devuelve(lote);
        var cut = Montar(ListadoConSeleccion.Trabajadores, ana, luis);

        await AbrirAsync(cut);

        var consulta = _mediador.Consultas.Should().ContainSingle().Subject;
        consulta.Origen.Should().Be(OrigenSeleccionReclamacion.Trabajadores);
        consulta.Ids.Should().BeEquivalentTo([ana, luis]);
        cut.FindComponent<DrawerReclamacionLote>().Instance.LotesIniciales.Should().Equal(lote);
        Avisos().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ListadoConSeleccion.Trabajadores)]
    [InlineData(ListadoConSeleccion.Empresas)]
    public async Task Dice_cuantas_filas_marcadas_no_tienen_nada_que_reclamar(ListadoConSeleccion listado)
    {
        var conAlgo = Guid.NewGuid();
        Devuelve(listado == ListadoConSeleccion.Empresas ? Lote(conAlgo, Guid.NewGuid()) : Lote(Guid.NewGuid(), conAlgo));
        var cut = Montar(listado, conAlgo, Guid.NewGuid(), Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal("Filas marcadas sin nada que reclamar: 2 de 3.");
        cut.FindComponents<DrawerReclamacionLote>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(ListadoConSeleccion.Centros)]
    [InlineData(ListadoConSeleccion.ClientesEmpresariales)]
    public async Task En_Centros_y_Clientes_empresariales_no_avisa_si_sale_algun_lote(ListadoConSeleccion listado)
    {
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(listado, Guid.NewGuid(), Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().BeEmpty();
        cut.FindComponents<DrawerReclamacionLote>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(ListadoConSeleccion.Trabajadores, "Filas marcadas sin nada que reclamar: 1 de 1.")]
    [InlineData(ListadoConSeleccion.Empresas, "Filas marcadas sin nada que reclamar: 1 de 1.")]
    [InlineData(ListadoConSeleccion.Centros, "No hay nada que reclamar en las filas marcadas.")]
    [InlineData(ListadoConSeleccion.ClientesEmpresariales, "No hay nada que reclamar en las filas marcadas.")]
    public async Task Sin_ningun_lote_solo_avisa_y_el_cajon_no_se_abre(ListadoConSeleccion listado, string aviso)
    {
        var cut = Montar(listado, Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal(aviso);
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        _enviados.Should().Be(0, "la selección se conserva");
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_seleccion_o_con_mas_filas_del_tope_no_consulta_nada()
    {
        var cut = Montar(ListadoConSeleccion.Trabajadores);
        await AbrirAsync(cut);
        Avisos().Should().BeEmpty();

        _seleccionados.UnionWith(Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()));
        await AbrirAsync(cut);

        _mediador.Consultas.Should().BeEmpty();
        Avisos().Should().Equal("Puedes reclamar hasta 100 filas a la vez. Desmarca algunas e inténtalo de nuevo.");

        _seleccionados.Remove(_seleccionados.First());
        await AbrirAsync(cut);
        _mediador.Consultas.Should().ContainSingle().Which.Ids.Should().HaveCount(100);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_pagina_se_retira_con_la_consulta_en_vuelo_la_cancela_y_no_dice_nada(bool falla)
    {
        var retenida = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
        _mediador.Lotes = () => retenida.Task;
        var pendiente = AbrirAsync(Montar(ListadoConSeleccion.Trabajadores, Guid.NewGuid()));
        _mediador.Token.IsCancellationRequested.Should().BeFalse();

        await DisposeComponentsAsync();
        _mediador.Token.IsCancellationRequested.Should().BeTrue();
        if (falla) retenida.SetException(new InvalidOperationException("sin base de datos"));
        else retenida.SetResult([]);
        await pendiente;

        Avisos().Should().BeEmpty();
        _enviados.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_lista_se_recarga_o_se_desmarca_una_fila_mientras_se_prepara_el_cajon_no_se_abre_y_lo_dice(bool recarga)
    {
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid();
        var retenida = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
        _mediador.Lotes = () => retenida.Task;
        var cut = Montar(ListadoConSeleccion.Trabajadores, ana, luis);
        var vigente = true;

        var pendiente = AbrirAsync(cut, () => vigente);
        cut.Instance.Preparando.Should().BeTrue();
        await AbrirAsync(cut);
        _mediador.Consultas.Should().ContainSingle("con una en vuelo no se lanza otra");

        if (recarga) vigente = false;
        else _seleccionados.Remove(luis);
        await cut.InvokeAsync(() => retenida.SetResult([Lote(Guid.NewGuid(), ana)]));
        await pendiente;

        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        Avisos().Should().Equal("La lista o la selección han cambiado mientras se preparaba la reclamación. Vuelve a intentarlo.");
        _enviados.Should().Be(0, "la selección se conserva");
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_consulta_falla_avisa_y_deja_reintentar()
    {
        _mediador.Lotes = () => throw new InvalidOperationException("sin base de datos");
        var cut = Montar(ListadoConSeleccion.Centros, Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal("No pudimos preparar la reclamación. Inténtalo de nuevo.");
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task En_catalan_el_rotulo_y_los_avisos_salen_en_catalan()
    {
        var (cultura, culturaUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
        try
        {
            var accion = (AccionDeSeleccion)ComunicacionesServicios.Registrar(new ServiceCollection())
                .Single(d => d.ServiceType == typeof(AccionDeSeleccion)).ImplementationInstance!;
            accion.Componente.Should().Be<ReclamarSeleccion>();
            accion.Rotulo().Should().Be("Reclamar documentació");

            await AbrirAsync(Montar(ListadoConSeleccion.Trabajadores, Guid.NewGuid()));
            await AbrirAsync(Montar(ListadoConSeleccion.Centros));
            await AbrirAsync(Montar(ListadoConSeleccion.Centros), () => false);
            _mediador.Lotes = () => throw new InvalidOperationException("sin base de datos");
            await AbrirAsync(Montar(ListadoConSeleccion.Centros));
            _seleccionados.UnionWith(Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()));
            await AbrirAsync(Montar(ListadoConSeleccion.Centros));

            Avisos().Should().Equal(
                "Files marcades sense res a reclamar: 1 de 1.",
                "No hi ha res a reclamar a les files marcades.",
                "La llista o la selecció han canviat mentre es preparava la reclamació. Torna-ho a provar.",
                "No hem pogut preparar la reclamació. Torna-ho a provar.",
                "Pots reclamar fins a 100 files alhora. Desmarca’n algunes i torna-ho a provar.");
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (cultura, culturaUi);
        }
    }

    [Fact]
    public async Task La_seleccion_se_suelta_al_cerrar_el_cajon_y_solo_si_se_envio_algo()
    {
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(ListadoConSeleccion.Centros, Guid.NewGuid());

        await AbrirAsync(cut);
        await cut.InvokeAsync(() => cut.FindComponent<DrawerReclamacionLote>().Instance.VisibleChanged.InvokeAsync(false));
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        _enviados.Should().Be(0, "cerrar sin enviar conserva la selección");

        await AbrirAsync(cut);
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        _enviados.Should().Be(0, "puede quedar otro lote por revisar");
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));
        _enviados.Should().Be(1);
        _seleccionados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_fila_que_se_marca_mientras_se_prepara_no_impide_abrir_y_sigue_marcada_tras_el_envio()
    {
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid();
        var retenida = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
        _mediador.Lotes = () => retenida.Task;
        var cut = Montar(ListadoConSeleccion.Trabajadores, ana);

        var pendiente = AbrirAsync(cut);
        _seleccionados.Add(luis);
        await cut.InvokeAsync(() => retenida.SetResult([Lote(Guid.NewGuid(), ana)]));
        await pendiente;
        Avisos().Should().BeEmpty();
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));

        _mediador.Consultas.Should().ContainSingle().Which.Ids.Should().Equal(ana);
        _seleccionados.Should().Equal(luis);
    }

    [Fact]
    public async Task Con_el_cajon_abierto_no_se_abre_otro_ni_se_repite_la_consulta()
    {
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(ListadoConSeleccion.Centros, Guid.NewGuid());
        await AbrirAsync(cut);
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;

        await AbrirAsync(cut);

        _mediador.Consultas.Should().ContainSingle();
        cut.FindComponent<DrawerReclamacionLote>().Instance.Should().BeSameAs(cajon);
    }

    [Fact]
    public async Task Al_enviar_un_lote_de_varios_y_cerrar_se_sueltan_todas_las_filas_pedidas()
    {
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid(), sinNada = Guid.NewGuid();
        Devuelve(Lote(Guid.NewGuid(), ana), Lote(Guid.NewGuid(), luis));
        var cut = Montar(ListadoConSeleccion.Trabajadores, ana, luis, sinNada);

        await AbrirAsync(cut);
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        _seleccionados.Should().HaveCount(3, "queda otro lote por revisar");
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));

        _enviados.Should().Be(1);
        _seleccionados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_envio_que_termina_con_su_cajon_ya_cerrado_suelta_sus_filas_una_sola_vez_y_conserva_las_demas()
    {
        Guid norte = Guid.NewGuid(), sur = Guid.NewGuid();
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(ListadoConSeleccion.Centros, norte);
        await AbrirAsync(cut);
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        _seleccionados.Add(sur);
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));
        _enviados.Should().Be(0, "aún no consta nada enviado");

        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());

        _enviados.Should().Be(1);
        _seleccionados.Should().Equal(sur);
    }

    [Fact]
    public async Task El_envio_que_termina_con_su_cajon_ya_cerrado_no_toca_el_que_se_abrio_despues()
    {
        Guid norte = Guid.NewGuid(), sur = Guid.NewGuid();
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(ListadoConSeleccion.Centros, norte);
        await AbrirAsync(cut);
        var primero = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => primero.VisibleChanged.InvokeAsync(false));
        _seleccionados.Add(sur);
        await AbrirAsync(cut);
        var segundo = cut.FindComponent<DrawerReclamacionLote>().Instance;
        segundo.Should().NotBeSameAs(primero);

        await cut.InvokeAsync(() => primero.OnReclamacionEnviada.InvokeAsync());
        await cut.InvokeAsync(() => primero.VisibleChanged.InvokeAsync(false));
        cut.FindComponent<DrawerReclamacionLote>().Instance.Should().BeSameAs(segundo);
        _enviados.Should().Be(1);
        _seleccionados.Should().Equal(sur);

        await cut.InvokeAsync(() => segundo.VisibleChanged.InvokeAsync(false));
        _enviados.Should().Be(1, "en el segundo no se envió nada");
        _seleccionados.Should().Equal(sur);
    }

    /// <summary>bUnit no calcula estilos: se mira la hoja. Sin <c>disabled</c>, el aspecto de botón ocupado lo pone la barra.</summary>
    [Fact]
    public void El_boton_ocupado_de_la_barra_se_ve_como_deshabilitado()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        var css = File.ReadAllText(Path.Combine(dir!, "src", "CaeManager.Web", "Components", "DesignSystem", "BarraAccionesLote.razor.css"));

        css.Should().MatchRegex(@"\.boton\[aria-disabled=""true""\],[^{}]*:hover,[^{}]*:active\s*\{[^}]*opacity:\s*0\.55;[^}]*cursor:\s*not-allowed;[^}]*transform:\s*none;");
        css.Should().NotMatchRegex(@"\{[^}]*pointer-events:", "el segundo clic de un doble clic caería en la barra y se llevaría el foco");
    }

    /// <summary>Los listados pintan una sola acción: si otro módulo registra la suya, hay que decidir antes cómo conviven.</summary>
    [Fact]
    public void Entre_todos_los_modulos_de_la_aplicacion_hay_una_sola_accion_de_seleccion()
    {
        var modulos = typeof(ComunicacionesServicios).Assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Servicios", StringComparison.Ordinal))
            .Select(t => t.GetMethod("Registrar", BindingFlags.Public | BindingFlags.Static))
            .OfType<MethodInfo>()
            .Where(m => m.GetParameters() is [var primero, ..] && primero.ParameterType == typeof(IServiceCollection))
            .ToList();
        modulos.Select(m => m.DeclaringType).Should().Contain([typeof(ComunicacionesServicios), typeof(InboundServicios)]);

        var servicios = new ServiceCollection();
        foreach (var modulo in modulos)
            modulo.Invoke(null, [servicios, .. modulo.GetParameters().Skip(1).Select(p => p.DefaultValue)]);

        servicios.Where(d => d.ServiceType == typeof(AccionDeSeleccion)).Should().ContainSingle();
    }
}

/// <summary>El recorrido que comparten los cuatro listados, contra la página real: botón, consulta con su origen y suerte de la selección.</summary>
internal static class RecorridoReclamarSeleccion
{
    /// <param name="consultaDeLista">La consulta con la que la página carga la lista.</param>
    /// <param name="otroNombre">Otra fila de la lista, que se marca con los lotes en vuelo.</param>
    /// <param name="seleccionSinEscritura">Si la página ofrece «Selección múltiple» a quien no puede escribir (Trabajadores no).</param>
    public static async Task ComprobarAsync<TPagina>(
        IRenderedComponent<TPagina> cut, NavigationManager navegacion, Action<Func<object, Task<object>?>> retener, IEnumerable<object> enviadas,
        OrigenSeleccionReclamacion origen, Type consultaDeLista, Guid id, string nombre, string otroNombre, bool conEscritura, bool conAccion, bool seleccionSinEscritura = true) where TPagina : IComponent
    {
        var respuesta = Task.FromResult<object>((IReadOnlyList<LoteReclamacionAgrupadoDto>)[ReclamarSeleccionTests.Lote(id, id)]);
        retener(p => p is ObtenerLoteReclamacionDeSeleccionQuery ? respuesta : null);

        var seleccion = cut.FindAll("header.cabecera-pagina button[aria-label='Selección múltiple']");
        seleccion.Should().HaveCount(conEscritura || seleccionSinEscritura ? 1 : 0);
        if (seleccion.Count == 0)
        {
            cut.FindAll("input[type=checkbox][aria-label^='Seleccionar']").Should().BeEmpty("sin escritura no se puede marcar ninguna fila");
            cut.Markup.Should().NotContain("Reclamar documentación");
            return;
        }
        await seleccion[0].ClickAsync(new MouseEventArgs());
        await Casilla(cut, nombre).ChangeAsync(new ChangeEventArgs { Value = true });
        if (!conEscritura)
        {
            cut.FindAll(".barra-acciones-lote").Should().BeEmpty("sin escritura no hay barra de lote");
            cut.Markup.Should().NotContain("Reclamar documentación");
            return;
        }
        if (!conAccion)
        {
            cut.FindAll(".barra-acciones-lote").Should().ContainSingle();
            cut.Markup.Should().NotContain("Reclamar documentación", "sin un módulo que registre la acción no hay botón");
            return;
        }

        // Cerrar sin enviar conserva la selección.
        await Boton(cut).ClickAsync(new MouseEventArgs());
        var consulta = enviadas.OfType<ObtenerLoteReclamacionDeSeleccionQuery>().Should().ContainSingle().Subject;
        consulta.Origen.Should().Be(origen);
        consulta.Ids.Should().Equal(id);
        await cut.InvokeAsync(() => cut.FindComponent<DrawerReclamacionLote>().Instance.VisibleChanged.InvokeAsync(false));
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        cut.FindAll(".barra-acciones-lote").Should().ContainSingle();

        // Con los lotes en vuelo el botón se ve cargando y no repite la consulta, pero no se deshabilita: perdería el foco. La fila que
        // se marca entretanto no va en lo reclamado y sigue marcada cuando lo enviado se suelta.
        var lotes = new TaskCompletionSource<object>();
        retener(p => p is ObtenerLoteReclamacionDeSeleccionQuery ? lotes.Task : null);
        var apertura = Boton(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Boton(cut).GetAttribute("aria-busy").Should().Be("true"));
        Boton(cut).QuerySelectorAll(".boton-spinner").Should().ContainSingle();
        Boton(cut).GetAttribute("aria-disabled").Should().Be("true");
        Boton(cut).HasAttribute("disabled").Should().BeFalse();
        await Boton(cut).ClickAsync(new MouseEventArgs());
        await Casilla(cut, otroNombre).ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.InvokeAsync(() => lotes.SetResult(respuesta.Result));
        await apertura;
        enviadas.OfType<ObtenerLoteReclamacionDeSeleccionQuery>().Should().HaveCount(2).And.OnlyContain(c => c.Ids.Single() == id);
        Boton(cut).HasAttribute("aria-busy").Should().BeFalse();
        Boton(cut).HasAttribute("aria-disabled").Should().BeFalse();
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));
        Casilla(cut, nombre).HasAttribute("checked").Should().BeFalse("lo enviado se suelta");
        Casilla(cut, otroNombre).HasAttribute("checked").Should().BeTrue("se marcó después");

        // Los lotes vuelven con la recarga de la lista aún en vuelo, cuando la selección todavía es la misma: el cajón no se abre.
        var retenida = new TaskCompletionSource<object>();
        var recarga = new TaskCompletionSource<object>();
        retener(p => p is ObtenerLoteReclamacionDeSeleccionQuery ? retenida.Task : p.GetType() == consultaDeLista ? recarga.Task : null);
        await Casilla(cut, nombre).ChangeAsync(new ChangeEventArgs { Value = true });
        var cargas = enviadas.Count(p => p.GetType() == consultaDeLista);
        var pendiente = Boton(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => enviadas.OfType<ObtenerLoteReclamacionDeSeleccionQuery>().Should().HaveCount(3));
        await cut.InvokeAsync(() => navegacion.NavigateTo(navegacion.GetUriWithQueryParameter("q", nombre)));
        cut.WaitForAssertion(() => enviadas.Count(p => p.GetType() == consultaDeLista).Should().BeGreaterThan(cargas));
        await cut.InvokeAsync(() => retenida.SetResult(respuesta.Result));
        await pendiente;
        recarga.Task.IsCompleted.Should().BeFalse();
        cut.Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(m => m.Mensaje.StartsWith("La lista o la selección han cambiado", StringComparison.Ordinal));
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
    }

    private static AngleSharp.Dom.IElement Casilla<TPagina>(IRenderedComponent<TPagina> cut, string nombre) where TPagina : IComponent =>
        cut.Find($"input[type=checkbox][aria-label^='Seleccionar'][aria-label$='{nombre}']");

    private static AngleSharp.Dom.IElement Boton<TPagina>(IRenderedComponent<TPagina> cut) where TPagina : IComponent =>
        cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Reclamar documentación");
}