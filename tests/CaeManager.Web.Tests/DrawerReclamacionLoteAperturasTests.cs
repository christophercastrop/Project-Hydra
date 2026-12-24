using Bunit;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Bandeja.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

/// <summary>
/// Cada apertura de «Reclamar en lote» es independiente: lo que llega tarde de una apertura anterior (una carga, un fallo o un
/// envío) no cambia lo que el cajón enseña ahora, y una carga que falla se dice y se puede repetir. Las consultas y los envíos
/// quedan retenidos hasta que la prueba los suelta, así que el orden de llegada lo decide ella.
/// </summary>
public class DrawerReclamacionLoteAperturasTests : BunitContext
{
    private const string SecretoDeLaExcepcion = "detalle-interno-de-la-consulta";

    private static readonly Guid TrabajadorA = Guid.NewGuid();
    private static readonly Guid TrabajadorB = Guid.NewGuid();
    private static readonly Guid DocumentoA = Guid.NewGuid();
    private static readonly Guid DocumentoB = Guid.NewGuid();
    private static readonly LoteReclamacionAgrupadoDto LoteA = Lote("Titular Alfa S.A.", DocumentoA);
    private static readonly LoteReclamacionAgrupadoDto LoteB = Lote("Titular Beta S.L.", DocumentoB);

    private readonly MediadorRetenido _mediador = new();
    private readonly RegistroFalso _registro = new();
    private readonly List<bool> _cambiosDeVisible = [];
    private int _reclamacionesEnviadas;

    public DrawerReclamacionLoteAperturasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton<ILogger<DrawerReclamacionLote>>(_registro);
    }

    // ---------------------------------------------------------------- Carga por filtro

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_carga_de_una_apertura_cerrada_no_entra_en_la_siguiente(bool cierraElUsuario)
    {
        var cut = AbrirConSelector(TrabajadorA);
        var pulsacion = await ContinuarAsync(cut);

        await CerrarAsync(cut, cierraElUsuario);
        Reabrir(cut, TrabajadorB);
        await SoltarAsync(cut, () => _mediador.Cargas[0].SetResult([LoteA]), pulsacion);

        cut.FindAll(".selector-lote-documental").Should().ContainSingle("el cajón sigue eligiendo qué reclamar para el segundo titular");
        cut.Markup.Should().NotContain(LoteA.TitularNombre);

        // Y lo que se resuelve a continuación es la selección con la que se ha abierto ahora.
        var segunda = await ContinuarAsync(cut);
        _mediador.Filtros.Should().HaveCount(2);
        _mediador.Filtros[1].EntidadId.Should().Be(TrabajadorB);
        await SoltarAsync(cut, () => _mediador.Cargas[1].SetResult([LoteB]), segunda);
        TitularesEnRevision(cut).Should().Equal(LoteB.TitularNombre);
    }

    [Fact]
    public async Task La_carga_que_llega_con_el_cajon_cerrado_no_se_ve_al_volver_a_abrirlo()
    {
        var cut = AbrirConSelector(TrabajadorA);
        var pulsacion = await ContinuarAsync(cut);
        await CerrarAsync(cut, cierraElUsuario: true);

        await SoltarAsync(cut, () => _mediador.Cargas[0].SetResult([LoteA]), pulsacion);
        Reabrir(cut, TrabajadorB);

        cut.FindAll(".selector-lote-documental").Should().ContainSingle();
        cut.Markup.Should().NotContain(LoteA.TitularNombre);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_cargas_en_curso_solo_vale_la_de_la_apertura_actual(bool llegaAntesLaAnterior)
    {
        var cut = AbrirConSelector(TrabajadorA);
        var primera = await ContinuarAsync(cut);
        await CerrarAsync(cut, cierraElUsuario: true);
        Reabrir(cut, TrabajadorB);
        var segunda = await ContinuarAsync(cut);

        if (llegaAntesLaAnterior)
        {
            await SoltarAsync(cut, () => _mediador.Cargas[0].SetResult([LoteA]), primera);
            TitularesEnRevision(cut).Should().BeEmpty("la carga del segundo titular sigue en curso");
            await SoltarAsync(cut, () => _mediador.Cargas[1].SetResult([LoteB]), segunda);
        }
        else
        {
            await SoltarAsync(cut, () => _mediador.Cargas[1].SetResult([LoteB]), segunda);
            await SoltarAsync(cut, () => _mediador.Cargas[0].SetResult([LoteA]), primera);
        }

        TitularesEnRevision(cut).Should().Equal(LoteB.TitularNombre);
    }

    [Fact]
    public async Task Si_la_carga_del_filtro_falla_se_dice_y_Reintentar_repite_el_mismo_filtro()
    {
        var cut = AbrirConSelector(TrabajadorA);
        var pulsacion = await ContinuarAsync(cut);

        await SoltarAsync(cut, () => _mediador.Cargas[0].SetException(new InvalidOperationException(SecretoDeLaExcepcion)), pulsacion);

        cut.Markup.Should().Contain("No pudimos preparar la reclamación").And.NotContain(SecretoDeLaExcepcion);
        _registro.Mensajes.Should().ContainSingle().Which.Should()
            .Contain(nameof(InvalidOperationException)).And.NotContain(SecretoDeLaExcepcion);

        var reintento = Boton(cut, "Reintentar").ClickAsync(new MouseEventArgs());
        _mediador.Filtros.Should().HaveCount(2);
        _mediador.Filtros[1].Should().Be(_mediador.Filtros[0], "se repite lo que se eligió, no una carga sin filtro");
        await SoltarAsync(cut, () => _mediador.Cargas[1].SetResult([LoteA]), reintento);
        TitularesEnRevision(cut).Should().Equal(LoteA.TitularNombre);
    }

    [Fact]
    public async Task El_fallo_de_una_apertura_cerrada_no_toca_la_siguiente()
    {
        var cut = AbrirConSelector(TrabajadorA);
        var pulsacion = await ContinuarAsync(cut);
        await CerrarAsync(cut, cierraElUsuario: true);
        Reabrir(cut, TrabajadorB);

        await SoltarAsync(cut, () => _mediador.Cargas[0].SetException(new InvalidOperationException(SecretoDeLaExcepcion)), pulsacion);

        cut.FindAll(".selector-lote-documental").Should().ContainSingle();
        cut.Markup.Should().NotContain("No pudimos preparar la reclamación");
    }

    // ------------------------------------------------- Carga de documentos concretos

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abierto_con_documentos_lo_que_llega_de_la_apertura_anterior_no_cuenta(bool laAnteriorFalla)
    {
        var cut = Render<DrawerReclamacionLote>(p => ConDocumentos(p, LoteA.TitularId, DocumentoA));
        await CerrarAsync(cut, cierraElUsuario: false);
        cut.Render(p => ConDocumentos(p, LoteB.TitularId, DocumentoB));
        _mediador.Cargas.Should().HaveCount(2, "cada apertura pide lo suyo");

        await cut.InvokeAsync(() =>
        {
            if (laAnteriorFalla) _mediador.Cargas[0].SetException(new InvalidOperationException(SecretoDeLaExcepcion));
            else _mediador.Cargas[0].SetResult([LoteA]);
        });

        TitularesEnRevision(cut).Should().BeEmpty("la carga de la apertura actual sigue en curso");
        cut.Markup.Should().NotContain("No pudimos preparar la reclamación");

        await cut.InvokeAsync(() => _mediador.Cargas[1].SetResult([LoteB]));
        cut.WaitForAssertion(() => TitularesEnRevision(cut).Should().Equal(LoteB.TitularNombre));
    }

    // --------------------------------------------------------------------------- Envío

    [Fact]
    public async Task Un_envio_que_termina_con_otra_apertura_se_avisa_pero_no_la_cierra()
    {
        var (cut, envio) = await EnviarYReabrirParaOtroAsync();

        await SoltarAsync(cut, () => _mediador.Envio.SetResult(
            Result.Exito(new EnvioReclamacionResultado([], ["marta@example.invalid"], 0))), envio);

        Avisos.Should().ContainSingle(m => m.Tono == TonoToast.Exito).Which.Mensaje.Should().Contain(LoteA.TitularNombre);
        _reclamacionesEnviadas.Should().Be(1, "la cola se refresca igual: el correo ha salido");
        _cambiosDeVisible.Should().BeEmpty("el cajón abierto ahora no es el de ese envío");
        cut.FindAll(".selector-lote-documental").Should().ContainSingle();
        Boton(cut, "Continuar").HasAttribute("disabled").Should().BeFalse("terminado el envío anterior, se puede seguir");
    }

    [Fact]
    public async Task Un_envio_que_se_rompe_con_otra_apertura_dice_que_no_consta_y_no_la_toca()
    {
        var (cut, envio) = await EnviarYReabrirParaOtroAsync();

        await SoltarAsync(cut, () => _mediador.Envio.SetException(new InvalidOperationException(SecretoDeLaExcepcion)), envio);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m =>
            m.Tono == TonoToast.Error && m.Mensaje.Contains("No sabemos si la reclamación a " + LoteA.TitularNombre));
        _registro.Mensajes.Should().ContainSingle().Which.Should().NotContain(SecretoDeLaExcepcion);
        _reclamacionesEnviadas.Should().Be(0);
        _cambiosDeVisible.Should().BeEmpty();
        cut.FindAll(".selector-lote-documental").Should().ContainSingle();
    }

    [Fact]
    public async Task Con_un_envio_en_curso_la_confirmacion_no_pasa_a_la_siguiente_apertura()
    {
        var (cut, envio) = await EnviarYReabrirParaOtroAsync();

        cut.FindAll(".modal-pie button").Should().BeEmpty("la confirmación era del otro titular");
        Boton(cut, "Guardando…", "Continuar").HasAttribute("disabled").Should().BeTrue("no puede salir otro envío a la vez");

        await SoltarAsync(cut, () => _mediador.Envio.SetResult(
            Result.Exito(new EnvioReclamacionResultado([], ["marta@example.invalid"], 0))), envio);
    }

    // -------------------------------------------------------------------------- Ayudas

    private static LoteReclamacionAgrupadoDto Lote(string titular, Guid documentoId) => new(
        Guid.NewGuid(), titular, AmbitoAplicacion.Trabajador, null,
        [new(documentoId, Guid.NewGuid(), "Ana Ruiz", Guid.NewGuid(), "Curso de altura", new DateOnly(2026, 11, 2), EstadoDocumento.Urgente)],
        null,
        [new DestinatarioAgendaDto(Guid.NewGuid(), "Marta Gil", "marta@example.invalid", ["Formación PRL"])],
        []);

    private IReadOnlyList<ToastMensaje> Avisos => [.. Services.GetRequiredService<ToastService>().Mensajes];

    private void Comunes(ComponentParameterCollectionBuilder<DrawerReclamacionLote> p) => p
        .Add(x => x.Visible, true)
        .Add(x => x.VisibleChanged, EventCallback.Factory.Create<bool>(this, _cambiosDeVisible.Add))
        .Add(x => x.AmbitosDisponibles, [AmbitoAplicacion.Trabajador])
        .Add(x => x.OnReclamacionEnviada, EventCallback.Factory.Create(this, () => _reclamacionesEnviadas++));

    private void ConDocumentos(ComponentParameterCollectionBuilder<DrawerReclamacionLote> p, Guid titularId, Guid documentoId)
    {
        Comunes(p);
        p.Add(x => x.TitularIdInicial, titularId).Add(x => x.DocumentoIdsIniciales, [documentoId]);
    }

    private IRenderedComponent<DrawerReclamacionLote> AbrirConSelector(Guid trabajadorId)
    {
        var cut = Render<DrawerReclamacionLote>(p =>
        {
            Comunes(p);
            p.Add(x => x.AmbitoInicial, AmbitoAplicacion.Trabajador).Add(x => x.EntidadIdInicial, trabajadorId);
        });
        EsperarSelector(cut);
        return cut;
    }

    private static void Reabrir(IRenderedComponent<DrawerReclamacionLote> cut, Guid trabajadorId)
    {
        cut.Render(p => p.Add(x => x.Visible, true).Add(x => x.LotesIniciales, null)
            .Add(x => x.AmbitoInicial, AmbitoAplicacion.Trabajador).Add(x => x.EntidadIdInicial, trabajadorId));
        cut.Find("[role=dialog]");
    }

    private static void EsperarSelector(IRenderedComponent<DrawerReclamacionLote> cut) =>
        cut.WaitForAssertion(() => cut.FindAll(".selector-lote-documental input[type=checkbox]").Should().NotBeEmpty());

    /// <summary>Pulsa «Continuar» y vuelve con la carga retenida. La tarea es la pulsación, que acaba al soltarla.</summary>
    private async Task<Task> ContinuarAsync(IRenderedComponent<DrawerReclamacionLote> cut)
    {
        var antes = _mediador.Cargas.Count;
        EsperarSelector(cut);
        var pulsacion = Boton(cut, "Continuar").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _mediador.Cargas.Should().HaveCount(antes + 1));
        return pulsacion;
    }

    private async Task CerrarAsync(IRenderedComponent<DrawerReclamacionLote> cut, bool cierraElUsuario)
    {
        if (cierraElUsuario)
        {
            await Boton(cut, "Cancelar").ClickAsync(new MouseEventArgs());
            _cambiosDeVisible.Should().Equal([false], "el cajón pide cerrarse");
            _cambiosDeVisible.Clear();
        }

        cut.Render(p => p.Add(x => x.Visible, false));
    }

    private static async Task SoltarAsync(IRenderedComponent<DrawerReclamacionLote> cut, Action soltar, Task pulsacion)
    {
        await cut.InvokeAsync(soltar);
        await pulsacion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Envía el lote del primer titular, cierra con el envío en curso y abre el cajón para otro, eligiendo.</summary>
    private async Task<(IRenderedComponent<DrawerReclamacionLote> Cut, Task Envio)> EnviarYReabrirParaOtroAsync()
    {
        var cut = Render<DrawerReclamacionLote>(p => { Comunes(p); p.Add(x => x.LotesIniciales, [LoteA]); });
        await cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Enviar (")).ClickAsync(new MouseEventArgs());
        var envio = cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Enviar reclamación").ClickAsync(new MouseEventArgs());
        _mediador.EnviosRecibidos.Should().Be(1);

        await CerrarAsync(cut, cierraElUsuario: false);
        Reabrir(cut, TrabajadorB);
        EsperarSelector(cut);
        return (cut, envio);
    }

    private static AngleSharp.Dom.IElement Boton(IRenderedComponent<DrawerReclamacionLote> cut, params string[] textos) =>
        cut.FindAll("button").Single(b => textos.Contains(b.TextContent.Trim()));

    private static IEnumerable<string> TitularesEnRevision(IRenderedComponent<DrawerReclamacionLote> cut) =>
        new[] { LoteA.TitularNombre, LoteB.TitularNombre }
            .Where(titular => cut.FindAll(".tarjeta-reclamacion").Any(t => t.TextContent.Contains(titular)));

    private sealed class RegistroFalso : ILogger<DrawerReclamacionLote>
    {
        public List<string> Mensajes { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Mensajes.Add(formatter(state, exception) + exception);
    }

    private sealed class MediadorRetenido : IMediator
    {
        public List<TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>> Cargas { get; } = [];
        public List<FiltroLoteDocumental> Filtros { get; } = [];
        public TaskCompletionSource<Result<EnvioReclamacionResultado>> Envio { get; } = new();
        public int EnviosRecibidos { get; private set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerTiposDocumentoQuery:
                    return (TResponse)(object)Array.Empty<TipoDocumentoListaDto>();
                case ObtenerTrabajadoresParaSelectorQuery:
                    return (TResponse)(object)new TrabajadorSelectorDto[] { new(TrabajadorA, "Ana Ruiz", null, null), new(TrabajadorB, "Luis Mora", null, null) };
                case ObtenerLoteReclamacionPorFiltroQuery consulta:
                    var carga = new TaskCompletionSource<IReadOnlyList<LoteReclamacionAgrupadoDto>>();
                    Filtros.Add(consulta.Filtro);
                    Cargas.Add(carga);
                    return (TResponse)await carga.Task;
                case EnviarReclamacionCommand:
                    EnviosRecibidos++;
                    return (TResponse)(object)await Envio.Task;
                default:
                    throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.");
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
