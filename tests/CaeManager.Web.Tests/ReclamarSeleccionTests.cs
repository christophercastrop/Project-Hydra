using Bunit;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionDeSeleccion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Bandeja.Components;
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
        public Func<Task<IReadOnlyList<LoteReclamacionAgrupadoDto>>> Lotes { get; set; } = () => Task.FromResult<IReadOnlyList<LoteReclamacionAgrupadoDto>>([]);

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Consultas.Add((ObtenerLoteReclamacionDeSeleccionQuery)(object)request);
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

    private IRenderedComponent<ReclamarSeleccion> Montar(OrigenSeleccionReclamacion origen, params Guid[] marcados)
    {
        _seleccionados.UnionWith(marcados);
        return Render<ReclamarSeleccion>(p => p.Add(x => x.Origen, origen)
            .Add(x => x.OnEnviado, EventCallback.Factory.Create(this, () => _enviados++)));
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
        var cut = Montar(OrigenSeleccionReclamacion.Trabajadores, ana, luis);

        await AbrirAsync(cut);

        var consulta = _mediador.Consultas.Should().ContainSingle().Subject;
        consulta.Origen.Should().Be(OrigenSeleccionReclamacion.Trabajadores);
        consulta.Ids.Should().BeEquivalentTo([ana, luis]);
        cut.FindComponent<DrawerReclamacionLote>().Instance.LotesIniciales.Should().Equal(lote);
        Avisos().Should().BeEmpty();
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores)]
    [InlineData(OrigenSeleccionReclamacion.Empresas)]
    public async Task Dice_cuantas_filas_marcadas_no_tienen_nada_que_reclamar(OrigenSeleccionReclamacion origen)
    {
        var conAlgo = Guid.NewGuid();
        Devuelve(origen == OrigenSeleccionReclamacion.Empresas ? Lote(conAlgo, Guid.NewGuid()) : Lote(Guid.NewGuid(), conAlgo));
        var cut = Montar(origen, conAlgo, Guid.NewGuid(), Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal("Filas marcadas sin nada que reclamar: 2 de 3.");
        cut.FindComponents<DrawerReclamacionLote>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Centros)]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales)]
    public async Task En_Centros_y_Clientes_empresariales_no_avisa_si_sale_algun_lote(OrigenSeleccionReclamacion origen)
    {
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(origen, Guid.NewGuid(), Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().BeEmpty();
        cut.FindComponents<DrawerReclamacionLote>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(OrigenSeleccionReclamacion.Trabajadores, "Filas marcadas sin nada que reclamar: 1 de 1.")]
    [InlineData(OrigenSeleccionReclamacion.Empresas, "Filas marcadas sin nada que reclamar: 1 de 1.")]
    [InlineData(OrigenSeleccionReclamacion.Centros, "No hay nada que reclamar en las filas marcadas.")]
    [InlineData(OrigenSeleccionReclamacion.ClientesEmpresariales, "No hay nada que reclamar en las filas marcadas.")]
    public async Task Sin_ningun_lote_solo_avisa_y_el_cajon_no_se_abre(OrigenSeleccionReclamacion origen, string aviso)
    {
        var cut = Montar(origen, Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal(aviso);
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        _enviados.Should().Be(0, "la selección se conserva");
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_seleccion_o_con_mas_filas_del_tope_no_consulta_nada()
    {
        var cut = Montar(OrigenSeleccionReclamacion.Trabajadores);
        await AbrirAsync(cut);
        Avisos().Should().BeEmpty();

        _seleccionados.UnionWith(Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()));
        await AbrirAsync(cut);

        _mediador.Consultas.Should().BeEmpty();
        Avisos().Should().Equal("Puedes reclamar hasta 100 filas a la vez. Desmarca algunas e inténtalo de nuevo.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_lista_se_recarga_o_se_desmarca_una_fila_mientras_se_prepara_el_cajon_no_se_abre(bool recarga)
    {
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid();
        var retenida = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
        _mediador.Lotes = () => retenida.Task;
        var cut = Montar(OrigenSeleccionReclamacion.Trabajadores, ana, luis);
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
        Avisos().Should().BeEmpty();
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_consulta_falla_avisa_y_deja_reintentar()
    {
        _mediador.Lotes = () => throw new InvalidOperationException("sin base de datos");
        var cut = Montar(OrigenSeleccionReclamacion.Centros, Guid.NewGuid());

        await AbrirAsync(cut);

        Avisos().Should().Equal("No pudimos preparar la reclamación. Inténtalo de nuevo.");
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        cut.Instance.Preparando.Should().BeFalse();
    }

    [Fact]
    public async Task La_seleccion_se_suelta_al_cerrar_el_cajon_y_solo_si_se_envio_algo()
    {
        Devuelve(Lote(Guid.NewGuid(), Guid.NewGuid()));
        var cut = Montar(OrigenSeleccionReclamacion.Centros, Guid.NewGuid());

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
    }
}

/// <summary>El recorrido que comparten los cuatro listados, contra la página real: botón, consulta con su origen y suerte de la selección.</summary>
internal static class RecorridoReclamarSeleccion
{
    public static async Task ComprobarAsync<TPagina>(
        IRenderedComponent<TPagina> cut, NavigationManager navegacion, Action<Func<object, Task<object>?>> retener, IEnumerable<object> enviadas,
        OrigenSeleccionReclamacion origen, Guid id, string nombre, bool conEscritura) where TPagina : IComponent
    {
        var respuesta = Task.FromResult<object>((IReadOnlyList<LoteReclamacionAgrupadoDto>)[ReclamarSeleccionTests.Lote(id, id)]);
        retener(p => p is ObtenerLoteReclamacionDeSeleccionQuery ? respuesta : null);

        await cut.Find("header.cabecera-pagina button[aria-label='Selección múltiple']").ClickAsync(new MouseEventArgs());
        await Casilla(cut, nombre).ChangeAsync(new ChangeEventArgs { Value = true });
        if (!conEscritura)
        {
            cut.FindAll(".barra-acciones-lote").Should().BeEmpty("sin escritura no hay barra de lote");
            cut.Markup.Should().NotContain("Reclamar documentación");
            return;
        }

        // Cerrar sin enviar conserva la selección; cerrar tras un envío la suelta.
        await Boton(cut).ClickAsync(new MouseEventArgs());
        var consulta = enviadas.OfType<ObtenerLoteReclamacionDeSeleccionQuery>().Should().ContainSingle().Subject;
        consulta.Origen.Should().Be(origen);
        consulta.Ids.Should().Equal(id);
        await cut.InvokeAsync(() => cut.FindComponent<DrawerReclamacionLote>().Instance.VisibleChanged.InvokeAsync(false));
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
        cut.FindAll(".barra-acciones-lote").Should().ContainSingle();

        await Boton(cut).ClickAsync(new MouseEventArgs());
        var cajon = cut.FindComponent<DrawerReclamacionLote>().Instance;
        await cut.InvokeAsync(() => cajon.OnReclamacionEnviada.InvokeAsync());
        await cut.InvokeAsync(() => cajon.VisibleChanged.InvokeAsync(false));
        cut.FindAll(".barra-acciones-lote").Should().BeEmpty("lo enviado suelta la selección");

        // La lista se recarga con los lotes en vuelo: el cajón no se abre.
        var retenida = new TaskCompletionSource<object>();
        retener(p => p is ObtenerLoteReclamacionDeSeleccionQuery ? retenida.Task : null);
        await Casilla(cut, nombre).ChangeAsync(new ChangeEventArgs { Value = true });
        var boton = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Reclamar documentación", StringComparison.Ordinal));
        var pendiente = cut.InvokeAsync(() => boton.Instance.OnClick.InvokeAsync());
        await cut.InvokeAsync(() => navegacion.NavigateTo(navegacion.GetUriWithQueryParameter("q", nombre)));
        cut.WaitForAssertion(() => cut.Markup.Should().NotContain("aria-busy=\"true\""));
        await cut.InvokeAsync(() => retenida.SetResult(respuesta.Result));
        await pendiente;
        enviadas.OfType<ObtenerLoteReclamacionDeSeleccionQuery>().Should().HaveCount(3);
        cut.FindComponents<DrawerReclamacionLote>().Should().BeEmpty();
    }

    private static AngleSharp.Dom.IElement Casilla<TPagina>(IRenderedComponent<TPagina> cut, string nombre) where TPagina : IComponent =>
        cut.Find($"input[type=checkbox][aria-label^='Seleccionar'][aria-label$='{nombre}']");

    private static AngleSharp.Dom.IElement Boton<TPagina>(IRenderedComponent<TPagina> cut) where TPagina : IComponent =>
        cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Reclamar documentación");
}