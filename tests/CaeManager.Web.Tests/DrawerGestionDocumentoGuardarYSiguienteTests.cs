using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Forms;
using PdfSharp.Pdf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Fichas 360, Tanda 2: el formulario de documento abierto desde la lista de una ficha ofrece «Guardar y siguiente»
/// mientras la lista tenga más documentos con problema: guarda y carga el siguiente, en el orden de la lista, sin
/// cerrarse. En el último se comporta como «Guardar» y cierra.
/// </summary>
public class DrawerGestionDocumentoGuardarYSiguienteTests : BunitContext
{
    private sealed class MediatorFalso : IMediator
    {
        public Dictionary<Guid, DocumentoDetalleDto> Documentos { get; } = [];
        public List<object> Comandos { get; } = [];
        public HashSet<Guid> RenovacionesQueFallan { get; } = [];
        public bool RechazaLaValidacion { get; set; }
        public bool NoSabeSiRenovo { get; set; }
        public List<TrabajadorSelectorDto> Trabajadores { get; } = [];

        /// <summary>La petición que cumpla la condición no responde hasta que el test la suelta.</summary>
        public (Func<object, bool> Condicion, TaskCompletionSource Suelta)? Retencion { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is RenovarDocumentoCommand or CrearDocumentoCommand)
                Comandos.Add(request);
            if (Retencion is { } retencion && retencion.Condicion(request))
                await retencion.Suelta.Task;

            return (TResponse)(object?)(request switch
            {
                ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)Trabajadores,
                ObtenerTiposDocumentoQuery => (IReadOnlyList<TipoDocumentoListaDto>)[],
                ObtenerDocumentoPorIdQuery consulta => Documentos.GetValueOrDefault(consulta.Id),
                RenovarDocumentoCommand when NoSabeSiRenovo => throw new ConfirmacionDeComandoInciertaException(new TimeoutException("se perdió la respuesta")),
                RenovarDocumentoCommand renovar => RenovacionesQueFallan.Contains(renovar.Id)
                    ? RechazaLaValidacion
                        ? throw new FluentValidation.ValidationException([new("FechaEmision", "El documento no se pudo renovar.")])
                        : Result.Fallo<Guid>(Error.Crear("Documento.Prueba", "El documento no se pudo renovar."))
                    : Result.Exito(renovar.Id),
                ApuntarArchivoSubidoCommand => Result.Exito(),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            })!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class AlmacenDePruebas : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("documentos/nuevo.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Este test no abre nada.");

        public List<string> Borrados { get; } = [];

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Borrados.Add(identificador);
            return Task.CompletedTask;
        }
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Este test no convierte nada.");
    }

    private readonly MediatorFalso _mediador = new();
    private readonly AlmacenDePruebas _almacen = new();
    private int _guardados;
    private bool _laFichaFallaAlRecargar;
    private Task _recarga = Task.CompletedTask;

    public DrawerGestionDocumentoGuardarYSiguienteTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
        Services.AddSingleton<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>(new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));
    }

    private IRenderedComponent<DrawerGestionDocumento> Renderizar()
    {
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<IFileStorageService>(_ => _almacen);
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        return Render<DrawerGestionDocumento>(p => p.Add(d => d.OnGuardado, async () =>
        {
            _guardados++;
            if (_laFichaFallaAlRecargar) throw new InvalidOperationException("fallo transitorio al recargar la ficha");
            await _recarga;
        }));
    }

    private PasoSerieDocumento Documento(string propietario)
    {
        var id = Guid.NewGuid();
        _mediador.Documentos[id] = new DocumentoDetalleDto(
            Id: id,
            Ambito: AmbitoAplicacion.Trabajador,
            PropietarioNombre: propietario,
            TipoDocumentoNombre: "Reconocimiento médico",
            TipoDocumentoAplicaVencimientoAutomatico: false,
            FechaEmision: new DateOnly(2025, 1, 10),
            FechaVencimiento: new DateOnly(2026, 1, 10),
            EstadoVigencia: default,
            ArchivoUrl: "documentos/anterior.pdf",
            Comentarios: null,
            TipoDocumentoDescripcion: null,
            TipoDocumentoCriteriosValidacion: null,
            TipoDocumentoSeSolicitaA: null,
            TipoDocumentoObservaciones: null,
            Version: Guid.NewGuid(),
            TipoDocumentoPerfilDocumentoOficial: PerfilDocumentoOficial.Ninguno,
            EmpresaId: null);
        return PasoSerieDocumento.Renovar(id);
    }

    private static IReadOnlyList<string> BotonesDelPie(IRenderedComponent<DrawerGestionDocumento> cut) =>
        cut.FindAll(".drawer-pie button").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public async Task Corregir_sin_archivo_conserva_ambas_fechas_y_las_guarda_sin_reescribirlas()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de emisión").Instance.Valor
            .Should().Be("2025-01-10");
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento").Instance.Valor
            .Should().Be("2026-01-10");
        await PulsarAsync(cut, "Guardar");

        var comando = _mediador.Comandos.OfType<RenovarDocumentoCommand>().Should().ContainSingle().Subject;
        comando.FechaEmision.Should().Be(new DateOnly(2025, 1, 10));
        comando.FechaVencimientoManual.Should().Be(new DateOnly(2026, 1, 10));
        comando.ArchivoUrl.Should().Be("documentos/anterior.pdf");
        comando.VencimientoSinTocar.Should().BeTrue("nadie cambió el vencimiento que se enseñó");
    }

    [Fact]
    public async Task Abrir_otro_documento_mientras_recarga_la_ficha_termina_la_serie_y_lo_conserva()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Bea Soto")];
        var otro = Documento("Carla Gil");
        var recarga = new TaskCompletionSource();
        _recarga = recarga.Task;
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var guardado = PulsarAsync(cut, "Guardar y siguiente");
        cut.WaitForAssertion(() => _guardados.Should().Be(1));

        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync([otro], otro));
        recarga.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        cut.Markup.Should().Contain("Carla Gil").And.NotContain("Bea Soto");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty();
    }

    /// <summary>Retiene la consulta de un Documento hasta que el test la suelta.</summary>
    private TaskCompletionSource RetenerApertura(PasoSerieDocumento paso)
    {
        var suelta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is ObtenerDocumentoPorIdQuery consulta && consulta.Id == paso.DocumentoId, suelta);
        return suelta;
    }

    [Fact]
    public async Task Una_apertura_lenta_no_sustituye_a_la_que_se_pidio_despues()
    {
        var cut = Renderizar();
        var (lento, pedidoDespues) = (Documento("Ana Ruiz"), Documento("Bea Soto"));
        var suelta = RetenerApertura(lento);
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(lento.DocumentoId!.Value));
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(pedidoDespues.DocumentoId!.Value));

        suelta.SetResult();
        await apertura.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Bea Soto").And.NotContain("Ana Ruiz");
        await PulsarAsync(cut, "Guardar");
        Renovados.Should().Equal(pedidoDespues.DocumentoId!.Value);
    }

    [Fact]
    public async Task Un_alta_lenta_no_sustituye_al_documento_que_se_pidio_despues()
    {
        var cut = Renderizar();
        var pedidoDespues = Documento("Bea Soto");
        var suelta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is ObtenerTrabajadoresParaSelectorQuery, suelta);
        var alta = cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(pedidoDespues.DocumentoId!.Value));

        suelta.SetResult();
        await alta.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Bea Soto").And.Contain("Renovar documento").And.NotContain("Nuevo documento");
    }

    [Fact]
    public async Task Lo_que_se_sube_mientras_se_consulta_otro_documento_no_acaba_en_el()
    {
        var cut = Renderizar();
        var (primero, segundo) = (Documento("Ana Ruiz"), Documento("Bea Soto"));
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        var suelta = RetenerApertura(segundo);
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(segundo.DocumentoId!.Value));
        await Task.Run(() => cut.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(PdfDePrueba(), "de-ana.pdf", contentType: "application/pdf"))).WaitAsync(TimeSpan.FromSeconds(10));
        CampoPrivado(cut.Instance, "_archivoUrl").Should().Be("documentos/nuevo.pdf", "hasta que llega el otro, el formulario es el del primero");

        suelta.SetResult();
        await apertura.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Bea Soto").And.NotContain("de-ana.pdf");
        CampoPrivado(cut.Instance, "_archivoUrl").Should().Be("documentos/anterior.pdf");
        _almacen.Borrados.Should().Equal("documentos/nuevo.pdf");
    }

    [Fact]
    public async Task Cerrar_mientras_llega_el_siguiente_no_vuelve_a_abrir_el_formulario()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Bea Soto"), Documento("Carla Gil")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var suelta = RetenerApertura(serie[1]);
        var guardado = PulsarAsync(cut, "Guardar y siguiente");
        cut.WaitForAssertion(() => _guardados.Should().Be(1));
        // El kit solo deja cerrar durante un guardado cuando ya tarda: aquí se mide lo que pasa después.
        await cut.InvokeAsync(() => (Task)typeof(DrawerGestionDocumento)
            .GetMethod("CerrarDrawerAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [false])!);

        suelta.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        EstaAbierto(cut).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pedir_otro_documento_durante_un_guardado_termina_la_serie_y_no_pierde_el_error(bool falla)
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Bea Soto")];
        var otro = Documento("Carla Gil");
        if (falla) _mediador.RenovacionesQueFallan.Add(serie[0].DocumentoId!.Value);
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var respuesta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is RenovarDocumentoCommand, respuesta);
        var guardado = PulsarAsync(cut, "Guardar y siguiente");
        var suelta = RetenerApertura(otro);
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(otro.DocumentoId!.Value));

        respuesta.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        suelta.SetResult();
        await apertura.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Carla Gil").And.NotContain("Bea Soto");
        BotonesDelPie(cut).Should().NotContain("Guardar y siguiente");
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Equal(falla
            ? "El documento del formulario anterior no se guardó: El documento no se pudo renovar."
            : "Documento actualizado correctamente.");
    }

    [Theory]
    [InlineData("rechazo")]
    [InlineData("validación")]
    [InlineData("sin respuesta")]
    public async Task El_error_de_un_guardado_no_se_ensena_en_el_documento_que_llego_mientras_tanto(string error)
    {
        var cut = Renderizar();
        var (primero, segundo) = (Documento("Ana Ruiz"), Documento("Bea Soto"));
        _mediador.RenovacionesQueFallan.Add(primero.DocumentoId!.Value);
        _mediador.RechazaLaValidacion = error == "validación";
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        var llega = RetenerApertura(segundo);
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(segundo.DocumentoId!.Value));
        var respuesta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is RenovarDocumentoCommand, respuesta);
        var guardado = PulsarAsync(cut, "Guardar");

        llega.SetResult();
        await apertura.WaitAsync(TimeSpan.FromSeconds(10));
        if (error == "sin respuesta") respuesta.SetException(new TimeoutException("se perdió la respuesta"));
        else respuesta.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Bea Soto").And.NotContain("no se pudo renovar").And.NotContain("No sabemos si");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be(error == "sin respuesta"
            ? "Sobre el documento del formulario anterior: No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo."
            : "El documento del formulario anterior no se guardó: El documento no se pudo renovar.");
    }

    [Theory]
    [InlineData("consulta que falla")]
    [InlineData("no existe")]
    [InlineData("historial sin vigente al que saltar")]
    [InlineData("alta que falla")]
    public async Task Tras_pedir_un_documento_que_no_se_abre_el_error_del_guardado_se_ensena_en_su_formulario(string motivo)
    {
        var cut = Renderizar();
        var primero = Documento("Ana Ruiz");
        _mediador.RenovacionesQueFallan.Add(primero.DocumentoId!.Value);
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        var noDisponible = Guid.NewGuid();
        if (motivo.EndsWith("falla", StringComparison.Ordinal))
        {
            var fallo = new TaskCompletionSource();
            fallo.SetException(new TimeoutException("base caída"));
            _mediador.Retencion = (p => p is ObtenerDocumentoPorIdQuery or ObtenerTrabajadoresParaSelectorQuery, fallo);
            await cut.InvokeAsync(() => FluentActions.Awaiting(() => motivo.StartsWith("alta", StringComparison.Ordinal)
                ? cut.Instance.AbrirCrearAsync()
                : cut.Instance.AbrirEditarAsync(noDisponible)).Should().ThrowAsync<TimeoutException>());
            _mediador.Retencion = null;
        }
        else if (motivo.StartsWith("historial", StringComparison.Ordinal))
        {
            var sustituido = Documento("Bea Soto").DocumentoId!.Value;
            _mediador.Documentos[sustituido] = _mediador.Documentos[sustituido] with { SustitutoId = sustituido };
            await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(sustituido));
        }
        else
        {
            await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(noDisponible));
        }

        await PulsarAsync(cut, "Guardar");

        cut.Markup.Should().Contain("Ana Ruiz").And.Contain("El documento no se pudo renovar.");
        Services.GetRequiredService<ToastService>().Mensajes.Should().NotContain(m => m.Mensaje.Contains("formulario anterior"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_lo_que_se_pidio_durante_el_guardado_no_se_abre_el_error_queda_en_su_formulario(bool deValidacion)
    {
        var cut = Renderizar();
        var primero = Documento("Ana Ruiz");
        _mediador.RenovacionesQueFallan.Add(primero.DocumentoId!.Value);
        _mediador.RechazaLaValidacion = deValidacion;
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        var noDisponible = Guid.NewGuid();
        var suelta = RetenerApertura(PasoSerieDocumento.Renovar(noDisponible));
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(noDisponible));

        await PulsarAsync(cut, "Guardar");
        suelta.SetResult();
        await apertura.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.Markup.Should().Contain("Ana Ruiz").And.Contain("El documento no se pudo renovar.");
    }

    [Theory]
    [InlineData("durante la recarga")]
    [InlineData("durante una recarga que falla")]
    [InlineData("durante el paso")]
    public async Task Lo_ya_guardado_no_queda_en_pantalla_si_lo_que_se_pidio_en_medio_de_la_serie_no_se_abre(string cuando)
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Bea Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var recarga = new TaskCompletionSource();
        if (cuando != "durante el paso") _recarga = recarga.Task;
        var paso = RetenerApertura(serie[1]);
        var guardado = PulsarAsync(cut, "Guardar y siguiente");
        cut.WaitForAssertion(() => _guardados.Should().Be(1));

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(Guid.NewGuid()));
        if (cuando.EndsWith("falla", StringComparison.Ordinal)) recarga.SetException(new InvalidOperationException("fallo transitorio al recargar la ficha"));
        else recarga.SetResult();
        paso.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        EstaAbierto(cut).Should().BeFalse();
    }

    [Fact]
    public async Task El_boton_Guardar_responde_aunque_la_pantalla_siga_recargando_por_el_documento_anterior()
    {
        var cut = Renderizar();
        var (primero, segundo) = (Documento("Ana Ruiz"), Documento("Bea Soto"));
        var recarga = new TaskCompletionSource();
        _recarga = recarga.Task;
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        var guardado = PulsarAsync(cut, "Guardar");
        cut.WaitForAssertion(() => _guardados.Should().Be(1));

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(segundo.DocumentoId!.Value));
        var segundoGuardado = PulsarAsync(cut, "Guardar");

        Renovados.Should().Equal(primero.DocumentoId!.Value, segundo.DocumentoId!.Value);
        recarga.SetResult();
        await Task.WhenAll(guardado, segundoGuardado).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Un_fallo_al_recargar_no_cierra_el_documento_que_se_abrio_mientras_tanto()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Bea Soto")];
        var otro = Documento("Carla Gil");
        var recarga = new TaskCompletionSource();
        _recarga = recarga.Task;
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var guardado = PulsarAsync(cut, "Guardar y siguiente");
        cut.WaitForAssertion(() => _guardados.Should().Be(1));

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(otro.DocumentoId!.Value));
        recarga.SetException(new InvalidOperationException("fallo transitorio al recargar la ficha"));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        EstaAbierto(cut).Should().BeTrue();
        cut.Markup.Should().Contain("Carla Gil");
    }

    [Fact]
    public async Task La_pregunta_de_vigencia_de_un_documento_no_la_cierra_el_guardado_del_anterior()
    {
        var cut = Renderizar();
        var (primero, segundo) = (Documento("Ana Ruiz"), Documento("Bea Soto"));
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(primero.DocumentoId!.Value));
        await PedirVigenciaAnteriorAsync(cut);
        var respuesta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is RenovarDocumentoCommand, respuesta);
        var guardado = cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Continuar de todas formas").ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(segundo.DocumentoId!.Value));
        await PedirVigenciaAnteriorAsync(cut);
        respuesta.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.FindAll(".modal-pie button").Should().ContainSingle(b => b.TextContent.Trim() == "Continuar de todas formas");
        Renovados.Should().Equal(primero.DocumentoId!.Value);
    }

    private static async Task PedirVigenciaAnteriorAsync(IRenderedComponent<DrawerGestionDocumento> cut)
    {
        var emision = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de emisión");
        await cut.InvokeAsync(() => emision.Instance.ValorChanged.InvokeAsync("2024-01-10"));
        await PulsarAsync(cut, "Guardar");
        cut.FindAll(".modal-pie button").Should().ContainSingle(b => b.TextContent.Trim() == "Continuar de todas formas");
    }

    [Fact]
    public async Task Los_tipos_que_llegan_tarde_no_quitan_el_tipo_elegido_en_el_formulario_abierto_despues()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var suelta = new TaskCompletionSource();
        _mediador.Retencion = (p => p is ObtenerTiposDocumentoQuery { AmbitoAplicacion: AmbitoAplicacion.Trabajador }, suelta);
        var ambito = cut.FindComponents<CampoSelect>().First(c => c.Instance.Etiqueta == "¿A quién pertenece?");
        var cambio = cut.InvokeAsync(() => ambito.Instance.ValorChanged.InvokeAsync(nameof(AmbitoAplicacion.Trabajador)));
        _mediador.Retencion = null;

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        typeof(DrawerGestionDocumento).GetField("_tipoDocumentoId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(cut.Instance, "elegido");
        suelta.SetResult();
        await cambio.WaitAsync(TimeSpan.FromSeconds(10));

        CampoPrivado(cut.Instance, "_tipoDocumentoId").Should().Be("elegido");
    }

    private static byte[] PdfDePrueba()
    {
        using var documento = new PdfSharp.Pdf.PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    [Fact]
    public async Task Cambiar_el_vencimiento_o_no_caduca_al_corregir_es_una_decision()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await cut.InvokeAsync(() => CampoVencimiento(cut).ValorChanged.InvokeAsync(string.Empty));
        await cut.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        await PulsarAsync(cut, "Guardar");

        var comando = _mediador.Comandos.OfType<RenovarDocumentoCommand>().Should().ContainSingle().Subject;
        comando.NoCaduca.Should().BeTrue();
        comando.VencimientoSinTocar.Should().BeFalse();
    }

    private static CampoTexto CampoVencimiento(IRenderedComponent<DrawerGestionDocumento> cut) =>
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento").Instance;

    [Fact]
    public async Task Una_subida_rechazada_conserva_ambas_fechas_del_registro_actual()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "rechazado.pdf", contentType: "application/pdf"));

        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de emisión").Instance.Valor
            .Should().Be("2025-01-10");
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento").Instance.Valor
            .Should().Be("2026-01-10");
    }

    /// <summary>
    /// Hallazgo de pruebas del 21-10, al renovar: con la subida rechazada, Guardar renovaba el
    /// registro con el archivo anterior y decía «actualizado» junto al error de la subida.
    /// </summary>
    [Fact]
    public async Task Una_subida_rechazada_no_deja_renovar_hasta_adjuntar_otro_archivo()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "rechazado.pdf", contentType: "application/pdf"));
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        Renovados.Should().BeEmpty("el archivo elegido no se adjuntó");
        Services.GetRequiredService<ToastService>().Mensajes.Should().NotContain(t => t.Tono == TonoToast.Exito);
        cut.Markup.Should().Contain("No se ha guardado: el archivo que elegiste no se adjuntó.");

        // Reabrir para editar empieza sin el bloqueo: corregir el mismo registro vuelve a guardar.
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());
        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
    }

    /// <summary>Salida del bloqueo sin perder lo escrito: seguir con el archivo que el registro ya tenía.</summary>
    [Fact]
    public async Task Tras_una_subida_rechazada_se_puede_seguir_con_el_archivo_anterior()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "rechazado.pdf", contentType: "application/pdf"));
        await cut.Find(".boton-descartar-archivo-no-adjuntado").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        _mediador.Comandos.OfType<RenovarDocumentoCommand>().Should().ContainSingle()
            .Which.Id.Should().Be(serie[0].DocumentoId!.Value);
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
    }

    [Fact]
    public async Task Subir_archivo_nuevo_vacia_ambas_fechas_y_exige_una_emision_nueva()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(salida.ToArray(), "nuevo.pdf", contentType: "application/pdf"));

        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de emisión").Instance.Valor
            .Should().BeNullOrEmpty();
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento").Instance.Valor
            .Should().BeNullOrEmpty();
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());
        Renovados.Should().BeEmpty("el archivo nuevo necesita su fecha de emisión");
    }

    private static async Task PulsarAsync(IRenderedComponent<DrawerGestionDocumento> cut, string rotulo)
    {
        // Tras subir un archivo nuevo, el guardado requiere una nueva fecha de emisión.
        if (rotulo.StartsWith("Guardar", StringComparison.Ordinal)
            && cut.FindComponents<CampoTexto>().SingleOrDefault(c => c.Instance.Etiqueta == "Fecha de emisión") is { } emision
            && string.IsNullOrEmpty(emision.Instance.Valor))
            await EmisionDeRenovacion.EscribirAsync(cut);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == rotulo).ClickAsync(new MouseEventArgs());
    }

    private static string? CampoPrivado(DrawerGestionDocumento instancia, string nombre) =>
        typeof(DrawerGestionDocumento).GetField(nombre, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(instancia) as string;

    private static bool EstaAbierto(IRenderedComponent<DrawerGestionDocumento> cut) => cut.FindAll(".drawer-panel").Count > 0;

    private IEnumerable<Guid> Renovados => _mediador.Comandos.OfType<RenovarDocumentoCommand>().Select(c => c.Id);

    [Fact]
    public async Task Con_mas_documentos_con_problema_guarda_y_carga_el_siguiente_sin_cerrar()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto"), Documento("Carla Vega")];

        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        cut.Markup.Should().Contain("Ana Ruiz");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar", "Guardar y siguiente");
        cut.FindAll(".drawer-pie button.boton-primario, .drawer-pie button.btn-primario, .drawer-pie button[class*=primario]")
            .Select(b => b.TextContent.Trim()).Should().Equal(["Guardar y siguiente"], "el pie tiene un solo primario");

        await PulsarAsync(cut, "Guardar y siguiente");

        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
        _guardados.Should().Be(1, "la ficha recarga su lista tras cada guardado");
        EstaAbierto(cut).Should().BeTrue("«Guardar y siguiente» no cierra el formulario");
        cut.Markup.Should().Contain("Blas Soto").And.NotContain("Ana Ruiz");
    }

    [Fact]
    public async Task En_el_ultimo_se_comporta_como_guardar_y_cierra()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await PulsarAsync(cut, "Guardar y siguiente");

        BotonesDelPie(cut).Should().Equal(["Cancelar", "Guardar"], "en el último no queda siguiente que ofrecer");

        await PulsarAsync(cut, "Guardar");

        Renovados.Should().Equal(serie[0].DocumentoId!.Value, serie[1].DocumentoId!.Value);
        _guardados.Should().Be(2);
        EstaAbierto(cut).Should().BeFalse();
    }

    [Fact]
    public async Task Abierto_por_el_medio_sigue_por_los_de_detras_y_despues_por_los_de_delante()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto"), Documento("Carla Vega")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[1]));

        await PulsarAsync(cut, "Guardar y siguiente");
        cut.Markup.Should().Contain("Carla Vega");
        await PulsarAsync(cut, "Guardar y siguiente");
        cut.Markup.Should().Contain("Ana Ruiz", "los de delante también siguen con problema");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar");
        await PulsarAsync(cut, "Guardar");

        Renovados.Should().Equal(serie[1].DocumentoId!.Value, serie[2].DocumentoId!.Value, serie[0].DocumentoId!.Value);
        EstaAbierto(cut).Should().BeFalse();
    }

    [Fact]
    public async Task Una_fila_fuera_de_la_serie_abre_solo_ese_documento_sin_encadenar_el_resto()
    {
        var cut = Renderizar();
        var fuera = Documento("Dora Gil");
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, fuera));

        cut.Markup.Should().Contain("Dora Gil");
        BotonesDelPie(cut).Should().Equal(["Cancelar", "Guardar"], "fuera de la serie no hay «Guardar y siguiente»");

        await PulsarAsync(cut, "Guardar");

        Renovados.Should().Equal(fuera.DocumentoId!.Value);
        EstaAbierto(cut).Should().BeFalse("no se encadena el resto de la serie");
        cut.Markup.Should().NotContain("Ana Ruiz");
    }

    [Fact]
    public async Task Guardar_a_secas_con_siguiente_guarda_cierra_y_deja_la_serie()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        await PulsarAsync(cut, "Guardar");

        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
        _guardados.Should().Be(1);
        EstaAbierto(cut).Should().BeFalse();
    }

    [Fact]
    public async Task Abrir_de_uno_en_uno_no_ofrece_siguiente_ni_hereda_una_serie_anterior()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        BotonesDelPie(cut).Should().Contain("Guardar y siguiente");

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(serie[1].DocumentoId!.Value));

        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar");
        await PulsarAsync(cut, "Guardar");
        EstaAbierto(cut).Should().BeFalse();

        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());

        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar");
    }

    [Fact]
    public async Task Si_el_guardado_falla_no_avanza_y_la_serie_sigue_en_pie()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        _mediador.RenovacionesQueFallan.Add(serie[0].DocumentoId!.Value);
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        await PulsarAsync(cut, "Guardar y siguiente");

        cut.Markup.Should().Contain("Ana Ruiz").And.Contain("El documento no se pudo renovar.");
        cut.Markup.Should().NotContain("Blas Soto");
        _guardados.Should().Be(0);
        BotonesDelPie(cut).Should().Contain("Guardar y siguiente");
    }

    [Fact]
    public async Task Si_no_se_sabe_si_se_renovo_no_dice_que_fallo_cierra_y_recarga()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        _mediador.NoSabeSiRenovo = true;
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        await PulsarAsync(cut, "Guardar y siguiente");

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo.");
        cut.FindAll(".drawer-panel").Should().BeEmpty();
        _guardados.Should().Be(1, "la pantalla enseña lo que hay guardado");
    }

    [Fact]
    public async Task Un_siguiente_que_ya_no_existe_se_salta()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto"), Documento("Carla Vega")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        _mediador.Documentos.Remove(serie[1].DocumentoId!.Value);

        await PulsarAsync(cut, "Guardar y siguiente");

        cut.Markup.Should().Contain("Carla Vega");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar");
    }

    [Fact]
    public async Task Si_no_queda_ningun_siguiente_que_abrir_se_cierra()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        _mediador.Documentos.Remove(serie[1].DocumentoId!.Value);

        await PulsarAsync(cut, "Guardar y siguiente");

        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
        EstaAbierto(cut).Should().BeFalse();
    }

    [Fact]
    public async Task El_siguiente_puede_ser_un_documento_que_falta_con_su_trabajador_y_su_tipo_ya_elegidos()
    {
        var trabajador = new TrabajadorSelectorDto(Guid.NewGuid(), "Soto Gil, Blas", null, null);
        _mediador.Trabajadores.Add(trabajador);
        var cut = Renderizar();
        var tipoDocumentoId = Guid.NewGuid();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), PasoSerieDocumento.SubirDeTrabajador(trabajador.Id, tipoDocumentoId)];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        await PulsarAsync(cut, "Guardar y siguiente");

        EstaAbierto(cut).Should().BeTrue();
        cut.Find(".drawer-header").TextContent.Should().Contain("Nuevo documento");
        CampoPrivado(cut.Instance, "_trabajadorId").Should().Be(trabajador.Id.ToString());
        CampoPrivado(cut.Instance, "_tipoDocumentoId").Should().Be(tipoDocumentoId.ToString());
        BotonesDelPie(cut).Should().Equal("Cancelar", "Guardar");
    }

    /// <summary>
    /// Un Trabajador fuera del catálogo con alcance (la cartera del Gestor CAE) no se puede preseleccionar: su alta no
    /// se podría guardar y, puesta delante al avanzar, cortaría el resto de la serie.
    /// </summary>
    [Fact]
    public async Task Al_avanzar_se_salta_el_que_falta_de_un_trabajador_que_no_se_puede_preseleccionar()
    {
        var cut = Renderizar();
        var fueraDeAlcance = PasoSerieDocumento.SubirDeTrabajador(Guid.NewGuid(), Guid.NewGuid());
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), fueraDeAlcance, Documento("Carla Vega")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));

        await PulsarAsync(cut, "Guardar y siguiente");

        cut.Markup.Should().Contain("Carla Vega");
        cut.FindAll("[role=alert]").Should().BeEmpty("el aviso del paso saltado no se arrastra al siguiente");
    }

    [Fact]
    public async Task Pulsado_en_su_fila_el_que_no_se_puede_preseleccionar_se_abre_con_su_aviso()
    {
        var cut = Renderizar();
        var fueraDeAlcance = PasoSerieDocumento.SubirDeTrabajador(Guid.NewGuid(), Guid.NewGuid());
        PasoSerieDocumento[] serie = [fueraDeAlcance, Documento("Carla Vega")];

        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, fueraDeAlcance));

        EstaAbierto(cut).Should().BeTrue();
        cut.Find("[role=alert]").TextContent.Should().Contain("No encontramos este trabajador");
    }

    /// <summary>
    /// El documento ya se guardó: un fallo al recargar la ficha o al abrir el siguiente no se enseña como fallo del
    /// guardado ni deja a la vista el formulario del documento guardado, cuya versión quedó atrás.
    /// </summary>
    [Fact]
    public async Task Si_falla_el_paso_al_siguiente_se_cierra_sin_dar_el_guardado_por_fallido()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        _laFichaFallaAlRecargar = true;

        await PulsarAsync(cut, "Guardar y siguiente");

        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
        EstaAbierto(cut).Should().BeFalse();
        cut.Markup.Should().NotContain("No sabemos si el documento se guardó");
    }

    [Fact]
    public async Task La_pregunta_de_vigencia_anterior_no_pierde_el_siguiente()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        var emision = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de emisión");
        await cut.InvokeAsync(() => emision.Instance.ValorChanged.InvokeAsync("2024-01-10"));

        await PulsarAsync(cut, "Guardar y siguiente");

        Renovados.Should().BeEmpty("una fecha de emisión anterior a la registrada pregunta antes de guardar");
        var confirmar = cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Continuar de todas formas");
        await confirmar.ClickAsync(new MouseEventArgs());

        Renovados.Should().Equal(serie[0].DocumentoId!.Value);
        EstaAbierto(cut).Should().BeTrue();
        cut.Markup.Should().Contain("Blas Soto");
    }

    [Fact]
    public async Task Tras_cargar_el_siguiente_cerrar_solo_pregunta_si_se_ha_tocado_algo()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto"), Documento("Carla Vega")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Renovado en la mutua" });
        await PulsarAsync(cut, "Guardar y siguiente");

        cut.FindComponents<CampoTextarea>().Single().Instance.Valor.Should().BeEmpty("el siguiente no hereda lo escrito en el anterior");

        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "A medias" });
        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-contenido").Should().NotBeEmpty("lo escrito en el siguiente se perdería: se pregunta antes de descartar");
        EstaAbierto(cut).Should().BeTrue();
    }

    [Fact]
    public async Task Recien_cargado_el_siguiente_se_cierra_sin_preguntar()
    {
        var cut = Renderizar();
        PasoSerieDocumento[] serie = [Documento("Ana Ruiz"), Documento("Blas Soto")];
        await cut.InvokeAsync(() => cut.Instance.AbrirSerieAsync(serie, serie[0]));
        await PulsarAsync(cut, "Guardar y siguiente");

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-contenido").Should().BeEmpty();
        EstaAbierto(cut).Should().BeFalse();
    }
}
