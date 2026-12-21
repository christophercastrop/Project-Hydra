using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>«Documentos por validar»: la lectura con IA en la fila, la fila pulsable y la Vista rápida del documento.</summary>
public class DocumentosPorValidarVistaRapidaTests : BunitContext
{
    private static readonly Guid IdA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid IdB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly ServicioDeCola _servicio = new();
    private readonly SeleccionRetirable _seleccion = new();

    public DocumentosPorValidarVistaRapidaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IServicioValidacionInbound>(_ => _servicio);
        Services.AddScoped<ColaEnCursoValidacion>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddSingleton<ITenantActual>(_seleccion);
        // Solo lo usa PanelNoEncontrado para nombrar la empresa activa en su toast, y admite que falle.
        Services.AddSingleton<IMediator, MediadorSinRespuesta>();
        Services.AddSingleton<TimeProvider>(new RelojConPlazos());
    }

    private ContextWorkspaceService Workspace => Services.GetRequiredService<ContextWorkspaceService>();

    private static DocumentoPorValidar Fila(Guid id, string titular = "Ana Pérez", ResultadoLectura lectura = ResultadoLectura.Correcto, int afectados = 0,
        bool nuevaVersion = false, bool propio = false) =>
        new(id, "Aptitud médica", EntidadValidable.Trabajador, titular, "12345678Z", "Montajes Ebro", "Contratista", ["Planta Norte", "Planta Sur"],
            new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 1, 10), new DateOnly(2027, 2, 11), lectura, afectados, Propio: propio)
        {
            EsNuevaVersion = nuevaVersion
        };

    private void ConCola(params DocumentoPorValidar[] documentos) =>
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(new(documentos, HechosHoy: 0, TopeLote: 25, MuestraUnoDeCada: 5));

    private IRenderedComponent<DocumentoPorValidarWorkspacePanel> Panel(Guid id) =>
        Render<DocumentoPorValidarWorkspacePanel>(p => p.Add(c => c.EntidadId, id).Add(c => c.PestanaActiva, "informacion"));

    // ---------------------------------------------------------------- La fila

    [Theory]
    [InlineData(ResultadoLectura.Correcto, 0, TonoBadge.Exito, "Todo correcto")]
    [InlineData(ResultadoLectura.ConError, 1, TonoBadge.Peligro, "1 dato con error")]
    [InlineData(ResultadoLectura.ConError, 3, TonoBadge.Peligro, "3 datos con error")]
    [InlineData(ResultadoLectura.SinDetectar, 1, TonoBadge.Advertencia, "1 sin detectar")]
    [InlineData(ResultadoLectura.SinDetectar, 2, TonoBadge.Advertencia, "2 sin detectar")]
    [InlineData(ResultadoLectura.SinDetectar, 0, TonoBadge.Neutro, "Sin lectura con IA")]
    public void La_lectura_se_pinta_como_estado_de_fila_en_la_cola_y_en_la_vista_rapida(ResultadoLectura lectura, int afectados, TonoBadge tono, string texto)
    {
        ConCola(Fila(IdA, lectura: lectura, afectados: afectados));

        var lista = Render<DocumentosPorValidar>();
        var panel = Panel(IdA);

        foreach (var estado in new[] { lista.FindComponent<EstadoFila>().Instance, panel.FindComponent<EstadoFila>().Instance })
        {
            estado.Tono.Should().Be(tono);
            estado.Correcto.Should().Be(lectura == ResultadoLectura.Correcto);
            estado.Texto.Should().Be(texto, "la pastilla ya dice el tono: el texto no repite un signo");
            estado.Motivo.Should().BeNull("sin dato que el rótulo no diga, no hay motivo");
        }

        lista.Find("tr[data-documento] td.col-estado .estado-fila").TextContent.Trim().Should().Be(texto);
        lista.Find("th.col-estado").TextContent.Trim().Should().Be("Lectura con IA");
    }

    [Fact]
    public void La_nueva_version_es_el_motivo_del_estado_y_no_se_repite_en_la_fila()
    {
        ConCola(Fila(IdA, nuevaVersion: true));

        var fila = Render<DocumentosPorValidar>().Find("tr[data-documento]");

        fila.QuerySelector("td.col-estado .estado-fila-motivo")!.TextContent.Trim().Should().Be("Nueva versión");
        fila.TextContent.Split("Nueva versión").Should().HaveCount(2, "se dice una sola vez");
    }

    [Fact]
    public void Lo_que_subio_quien_mira_se_dice_una_vez_en_la_fila_y_en_la_vista_rapida()
    {
        ConCola(Fila(IdA, propio: true));

        var fila = Render<DocumentosPorValidar>().Find("tr[data-documento]");
        var panel = Panel(IdA);

        fila.TextContent.Split("Lo subiste tú: lo valida otra persona.").Should().HaveCount(2);
        panel.Markup.Split("Lo subiste tú: lo valida otra persona.").Should().HaveCount(2);
    }

    [Fact]
    public async Task Pulsar_la_fila_abre_la_vista_rapida_con_rotulo_generico_y_fija_la_cola_en_curso()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));
        var cut = Render<DocumentosPorValidar>();

        await cut.Find($"tr[data-documento='{IdB}']").ClickAsync(new MouseEventArgs());

        Workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.DocumentoPorValidar, IdB, "Documento por validar", "informacion"));
        cut.Find($"tr[data-documento='{IdB}']").ClassList.Should().Contain(["fila-pulsable", "fila-enfocada", "dpv-fila"]);
        cut.Find($"tr[data-documento='{IdA}']").ClassList.Should().Contain("fila-pulsable").And.NotContain("fila-enfocada");
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should()
            .BeEquivalentTo([IdA, IdB], "la cola en curso es la que se estaba viendo: conserva Anterior y Siguiente");
    }

    [Fact]
    public async Task El_boton_Vista_rapida_tiene_nombre_accesible_y_abre_el_mismo_panel()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();
        var boton = cut.Find("button[aria-label='Vista rápida: Aptitud médica, Ana Pérez']");

        boton.TextContent.Trim().Should().Be("Vista rápida");
        await boton.ClickAsync(new MouseEventArgs());

        Workspace.FrameActual!.EntidadId.Should().Be(IdA);
        cut.Find("tr[data-documento]").ClassList.Should().Contain("fila-enfocada");
    }

    [Fact]
    public async Task La_casilla_no_abre_la_vista_rapida()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();
        var casilla = cut.Find("tr[data-documento] input[type=checkbox]");

        // Su celda corta la propagación y la casilla no tiene clic propio: el clic no llega a la fila.
        await FluentActions.Awaiting(() => casilla.ClickAsync(new MouseEventArgs())).Should().ThrowAsync<MissingEventHandlerException>();
        await cut.Find("tr[data-documento] input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });

        Workspace.EstaAbierto.Should().BeFalse();
        cut.Find("tr[data-documento]").ClassList.Should().Contain("dpv-fila-marcada");
    }

    [Fact]
    public async Task El_enlace_del_titular_va_a_la_pantalla_de_validacion_sin_abrir_la_vista_rapida()
    {
        ConCola(Fila(IdA));
        var cut = Render<DocumentosPorValidar>();

        await cut.Find("a.dpv-titular").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdA}");
        Workspace.EstaAbierto.Should().BeFalse();
    }

    [Fact]
    public void La_fila_de_grupo_ocupa_todas_las_columnas()
    {
        ConCola(Fila(IdA));

        var cut = Render<DocumentosPorValidar>();

        cut.Find(".dpv-grupo td").GetAttribute("colspan").Should().Be(cut.FindAll(".dpv-tabla thead th").Count.ToString(CultureInfo.InvariantCulture));
    }

    // ---------------------------------------------------------------- La Vista rápida

    [Fact]
    public void La_vista_rapida_ensena_lo_de_la_fila_con_todos_los_Centros_y_un_solo_boton()
    {
        ConCola(Fila(IdA, nuevaVersion: true));

        var panel = Panel(IdA);

        panel.Find("h2.workspace-titulo-entidad").TextContent.Trim().Should().Be("Aptitud médica");
        var campos = panel.FindAll(".campo-info").ToDictionary(
            c => c.QuerySelector(".campo-info-etiqueta")!.TextContent.Trim(),
            c => string.Join(" ", c.QuerySelector(".campo-info-valor")!.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        campos.Keys.Should().Equal("Titular", "Entidad", "Empresa contratista", "Centro", "Emisión", "Vencimiento", "Subido", "Lectura con IA");
        campos["Titular"].Should().Be("Ana Pérez 12345678Z");
        campos["Entidad"].Should().Be("Trabajador");
        campos["Empresa contratista"].Should().Be("Montajes Ebro Contratista");
        campos["Centro"].Should().Be("Planta Norte, Planta Sur", "los Centros van por su nombre, no contados");
        campos["Emisión"].Should().Be(LogicaValidacionInbound.TextoFecha(new DateOnly(2026, 1, 10)));
        campos["Vencimiento"].Should().Be(LogicaValidacionInbound.TextoFecha(new DateOnly(2027, 2, 11)));
        campos["Subido"].Should().Be(LogicaValidacionInbound.TextoSubido(new DateTime(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc)));
        campos["Lectura con IA"].Should().Contain("Todo correcto").And.Contain("Nueva versión");

        var enlace = panel.Find("a.boton-primario");
        enlace.GetAttribute("href").Should().Be($"/inbound/validacion/{IdA}");
        enlace.TextContent.Trim().Should().Be("Revisar documento");
        panel.FindAll("button").Should().BeEmpty("la Vista rápida solo consulta");
    }

    [Fact]
    public void La_vista_rapida_lee_la_cola_una_vez_por_documento_y_no_pide_el_documento()
    {
        ConCola(Fila(IdA), Fila(IdB, "Luis Gil"));

        var panel = Panel(IdA);
        panel.Render(p => p.Add(c => c.EntidadId, IdA));
        panel.Render(p => p.Add(c => c.PestanaActiva, "otra"));

        _servicio.Consultas.Should().ContainSingle().Which.Localizar.Should().Be(IdA);

        panel.Render(p => p.Add(c => c.EntidadId, IdB));

        _servicio.Consultas.Select(c => c.Localizar).Should().Equal(IdA, IdB);
        panel.Markup.Should().Contain("Luis Gil").And.NotContain("Ana Pérez");
        _servicio.OtrasLlamadas.Should().BeEmpty("abrir el original deja traza y anota la descarga que exige el veredicto");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_validacion_disponible_o_fuera_de_la_cola_la_vista_rapida_no_encuentra_el_documento(bool noDisponible)
    {
        if (!noDisponible) ConCola(Fila(IdB, "Luis Gil"));

        var panel = Panel(IdA);

        panel.FindAll("[data-panel-no-encontrado]").Should().ContainSingle();
        panel.Markup.Should().NotContain("Luis Gil");
        panel.FindAll("a").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_fallo_o_un_rechazo_de_la_lectura_se_puede_reintentar(bool lanza)
    {
        ConCola(Fila(IdA));
        var cola = _servicio.Cola;
        _servicio.Lanza = lanza;
        if (!lanza) _servicio.Cola = RespuestaValidacion<ColaValidacion>.Rechazada("No");

        var panel = Panel(IdA);

        panel.Markup.Should().Contain("No se pudo cargar el documento");
        panel.FindAll("[data-pieza=vista-datos]").Should().BeEmpty();

        _servicio.Lanza = false;
        _servicio.Cola = cola;
        await panel.Find("button").ClickAsync(new MouseEventArgs());

        panel.Markup.Should().Contain("Ana Pérez").And.NotContain("No se pudo cargar el documento");
    }

    [Fact]
    public void Al_retirarse_la_seleccion_de_Tenant_la_vista_rapida_suelta_lo_leido()
    {
        ConCola(Fila(IdA));
        var panel = Panel(IdA);

        _seleccion.Retirar();

        panel.WaitForAssertion(() => panel.Markup.Should().NotContain("Ana Pérez"));
    }

    [Fact]
    public void La_Vista_rapida_se_registra_para_el_Context_Workspace_con_un_rotulo_sin_datos()
    {
        var servicios = new ServiceCollection();
        servicios.AddLocalization();
        servicios.AddLogging();
        servicios.AddValidacionInbound(new ConfigurationBuilder().Build());

        using var proveedor = servicios.BuildServiceProvider();
        var panel = proveedor.GetServices<PanelDeWorkspace>().Should().ContainSingle().Subject;

        panel.Tipo.Should().Be(EntidadWorkspace.DocumentoPorValidar);
        panel.Componente.Should().Be(typeof(DocumentoPorValidarWorkspacePanel));
        panel.Rotulo().Should().Be("Documento por validar");
    }

    [Fact]
    public async Task En_catalan_la_fila_y_la_vista_rapida_salen_en_catalan()
    {
        using var _ = new CulturaTemporal("ca-ES");
        ConCola(Fila(IdA, lectura: ResultadoLectura.SinDetectar, nuevaVersion: true));

        var lista = Render<DocumentosPorValidar>();
        await lista.Find("tr[data-documento]").ClickAsync(new MouseEventArgs());
        var panel = Panel(IdA);

        Workspace.FrameActual!.TituloVisible.Should().Be("Document per validar");
        lista.Markup.Should().Contain("Vista ràpida").And.Contain("Sense lectura amb IA").And.Contain("Nova versió");
        panel.Markup.Should().Contain("Sense lectura amb IA").And.Contain("Nova versió").And.Contain("Revisar document");
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void Los_textos_nuevos_existen_en_el_recurso_propio_de_cada_idioma(string cultura)
    {
        // Sin recurso de reserva: una clave que falte en catalán no se da por buena con el texto castellano.
        var propios = new System.Resources.ResourceManager(typeof(TextosValidacionInbound)).GetResourceSet(
            cultura == "es-ES" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(cultura), createIfNotExists: true, tryParents: false)!;

        foreach (var clave in (string[])["VistaRapida", "VistaRapidaAria", "VistaRapidaDocumento", "VistaRapidaRevisar"])
            propios.GetString(clave).Should().NotBeNullOrWhiteSpace($"falta {clave} en {cultura}");
    }

    private sealed class ServicioDeCola : IServicioValidacionInbound
    {
        public RespuestaValidacion<ColaValidacion> Cola { get; set; } = RespuestaValidacion<ColaValidacion>.NoDisponible;
        public bool Lanza { get; set; }
        public List<ConsultaCola> Consultas { get; } = [];
        public List<string> OtrasLlamadas { get; } = [];

        public Task<RespuestaValidacion<ColaValidacion>> ObtenerColaAsync(ConsultaCola? consulta = null, CancellationToken cancellationToken = default)
        {
            // Solo cuentan las lecturas de la Vista rápida, que localizan un documento; la lista no localiza ninguno.
            if (consulta?.Localizar is not null) Consultas.Add(consulta);
            if (Lanza) throw new InvalidOperationException();
            return Task.FromResult(Cola.Valor is { } cola
                ? RespuestaValidacion<ColaValidacion>.Correcta(LogicaValidacionInbound.Paginar(cola, consulta ?? new(), DateTimeOffset.UtcNow))
                : Cola);
        }

        private T Ajena<T>(string nombre, T respuesta)
        {
            OtrasLlamadas.Add(nombre);
            return respuesta;
        }

        public Task<RespuestaValidacion<DocumentoAValidar>> ObtenerDocumentoAsync(Guid id, CancellationToken cancellationToken = default) =>
            Ajena("documento", Task.FromResult(RespuestaValidacion<DocumentoAValidar>.NoDisponible));
        public Task<string?> ObtenerHuellaDescargadaAsync(Guid id) => Ajena("huella", Task.FromResult<string?>(null));
        public IDisposable AlCambiarDescarga(Action aviso) => new CancellationTokenSource();
        public Task<RespuestaValidacion<VeredictoRegistrado>> ValidarAsync(SolicitudValidar solicitud, CancellationToken cancellationToken = default) =>
            Ajena("validar", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> RechazarAsync(SolicitudRechazar solicitud, CancellationToken cancellationToken = default) =>
            Ajena("rechazar", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> MarcarIncompletoAsync(SolicitudMarcarIncompleto solicitud, CancellationToken cancellationToken = default) =>
            Ajena("incompleto", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<VeredictoRegistrado>> DeshacerAsync(Guid veredictoId, CancellationToken cancellationToken = default) =>
            Ajena("deshacer", Task.FromResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible));
        public Task<AplicacionVeredicto> AplicarVencidoAsync(Guid veredictoId) => Ajena("aplicar", Task.FromResult(AplicacionVeredicto.Aplicado));
        public Task<RespuestaValidacion<LoteRegistrado>> ValidarLoteAsync(IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken = default) =>
            Ajena("lote", Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible));
        public Task<RespuestaValidacion<LoteRegistrado>> DeshacerLoteAsync(Guid loteId, CancellationToken cancellationToken = default) =>
            Ajena("deshacer lote", Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible));
    }

    private sealed class SeleccionRetirable : ITenantActual, IAvisoSeleccionRetirada
    {
        private static readonly Guid Seleccionado = Guid.NewGuid();

        public Guid? TenantId { get; private set; } = Seleccionado;
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(Seleccionado);
        }
    }

    private sealed class MediadorSinRespuesta : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
