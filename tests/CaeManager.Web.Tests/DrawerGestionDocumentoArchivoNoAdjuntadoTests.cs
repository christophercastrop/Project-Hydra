using System.Globalization;
using System.Reflection;
using System.Text;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;
using CaeManager.Application.Trabajadores.Commands.AsignarAliasTrabajador;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Documentos.Recursos;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using CaeManager.Application.Documentos.Commands.DetectarCamposDocumento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Web.Features.Documentos.Recursos;
using Microsoft.Extensions.Localization;
using PdfSharp.Pdf;

namespace CaeManager.Web.Tests;

/// <summary>
/// Hallazgo de las pruebas de flujos del 21-10: el PDF elegido no se pudo procesar, salía
/// el toast de error y, al pulsar Guardar, también «Documento creado correctamente». El
/// Documento quedaba sin archivo y contaba como al día. Ahora un archivo que no llega a
/// adjuntarse bloquea el guardado hasta adjuntar otro: solo se ve el error.
/// </summary>
public class DrawerGestionDocumentoArchivoNoAdjuntadoTests : BunitContext
{
    private sealed class MediatorQueAnotaComandos : IMediator
    {
        public List<CrearDocumentoCommand> Creados { get; } = [];
        public List<byte[]> Detectados { get; } = [];
        public List<long> ReservadoAlDetectar { get; } = [];
        public Func<long> LeerReservado { get; set; } = () => 0;

        public List<TrabajadorSelectorDto> Trabajadores { get; } = [];

        /// <summary>Lo detectado en el archivo, o la respuesta al alias, no llegan hasta que el test los suelta.</summary>
        public TaskCompletionSource<DeteccionCamposDocumentoDto>? DeteccionPendiente { get; set; }
        public Error? FalloDeteccion { get; set; }
        public TaskCompletionSource<Result>? AliasPendiente { get; set; }

        public Exception? ExcepcionAlDetectar { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is DetectarCamposDocumentoCommand && ExcepcionAlDetectar is { } excepcion)
                throw excepcion;

            if (request is DetectarCamposDocumentoCommand retenida && DeteccionPendiente is { } deteccion)
            {
                AnotarDeteccion(retenida);
                return (TResponse)(object)Result.Exito(await deteccion.Task);
            }

            if (request is AsignarAliasTrabajadorCommand && AliasPendiente is { } alias)
                return (TResponse)(object)await alias.Task;

            object respuesta = request switch
            {
                ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)Trabajadores,
                ObtenerTiposDocumentoQuery => (IReadOnlyList<TipoDocumentoListaDto>)[],
                CrearDocumentoCommand crear => Anotar(crear),
                DetectarCamposDocumentoCommand detectar => AnotarDeteccion(detectar),
                // La detección automática de campos es de mejor esfuerzo: si falla, el drawer sigue.
                ApuntarArchivoSubidoCommand apuntar => Apuntar(apuntar.Clave),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            };
            return (TResponse)respuesta;
        }

        public List<string> Apuntados { get; } = [];

        public bool NoDejaApuntar { get; set; }

        private Result Apuntar(string clave)
        {
            if (NoDejaApuntar) return Result.Fallo(Error.Crear("ArchivoSubido.Prueba", "No se pudo apuntar."));
            Apuntados.Add(clave);
            return Result.Exito();
        }

        private Result<DeteccionCamposDocumentoDto> AnotarDeteccion(DetectarCamposDocumentoCommand consulta)
        {
            Detectados.Add(consulta.Contenido);
            ReservadoAlDetectar.Add(LeerReservado());
            return FalloDeteccion is { } fallo
                ? Result.Fallo<DeteccionCamposDocumentoDto>(fallo)
                : Result.Exito(new DeteccionCamposDocumentoDto(null, null, 0));
        }

        private Result<Guid> Anotar(CrearDocumentoCommand comando)
        {
            Creados.Add(comando);
            return Result.Exito(Guid.NewGuid());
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

    /// <summary>Devuelve las claves en orden; una clave null simula que el almacén falla.</summary>
    private sealed class AlmacenGuionizado : IFileStorageService
    {
        public Queue<string?> Respuestas { get; } = new();
        public List<string> Borrados { get; } = [];
        public Exception? FalloAlBorrar { get; set; }
        public byte[]? ContenidoGuardado { get; private set; }

        /// <summary>Lo que hace el almacén antes de cargar el contenido: el real reserva aquí su propia memoria.</summary>
        public Func<CancellationToken, Task>? AlGuardar { get; set; }

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (AlGuardar is { } alGuardar)
                await alGuardar(cancellationToken);
            using var copia = new MemoryStream();
            await contenido.CopyToAsync(copia, cancellationToken);
            ContenidoGuardado = copia.ToArray();
            return Respuestas.Dequeue() ?? throw new IOException("El almacén no responde.");
        }

        /// <summary>El borrado de esa clave, o la siguiente lectura, no terminan hasta que el test los suelta.</summary>
        public (string Clave, TaskCompletionSource Suelta)? BorradoRetenido { get; set; }
        public TaskCompletionSource? LecturaRetenida { get; set; }
        public int Lecturas { get; private set; }

        public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Lecturas++;
            var contenido = ContenidoGuardado ?? throw new FileNotFoundException();
            if (LecturaRetenida is { } retenida) await retenida.Task;
            return new MemoryStream(contenido);
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Borrados.Add(identificador);
            if (BorradoRetenido is { } retenido && retenido.Clave == identificador) return retenido.Suelta.Task;
            return FalloAlBorrar is { } fallo ? Task.FromException(fallo) : Task.CompletedTask;
        }
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Este test no convierte nada.");
    }

    private readonly MediatorQueAnotaComandos _mediator = new();
    private readonly AlmacenGuionizado _almacen = new();
    private readonly PresupuestoMemoriaDocumentos _presupuesto = new(
        Options.Create(new OpcionesPresupuestoMemoriaDocumentos { EsperaMaxima = TimeSpan.FromMilliseconds(20) }), TimeProvider.System);

    public DrawerGestionDocumentoArchivoNoAdjuntadoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
        Services.AddSingleton<IPresupuestoMemoriaDocumentos>(_presupuesto);
        _mediator.LeerReservado = () => _presupuesto.Reservado;
    }

    private async Task<IRenderedComponent<DrawerGestionDocumento>> AbrirAltaListaParaGuardarAsync()
    {
        Services.AddScoped<IMediator>(_ => _mediator);
        Services.AddScoped<ToastService>();
        Services.AddScoped<IFileStorageService>(_ => _almacen);
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        var cut = Render<DrawerGestionDocumento>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        // Trabajador y tipo elegidos: sin el bloqueo, Guardar llegaría al comando.
        await cut.InvokeAsync(() =>
        {
            Escribir(cut.Instance, "_trabajadorId", Guid.NewGuid().ToString());
            Escribir(cut.Instance, "_tipoDocumentoId", Guid.NewGuid().ToString());
        });
        cut.Render();
        return cut;
    }

    private static void Escribir(DrawerGestionDocumento instancia, string nombre, object valor)
    {
        var campo = typeof(DrawerGestionDocumento).GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic);
        campo.Should().NotBeNull($"el test necesita escribir {nombre} directamente");
        campo!.SetValue(instancia, valor);
    }

    private static byte[] CrearPdf()
    {
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    /// <summary>Empieza como un PDF (pasa la comprobación de firma) pero no tiene tabla xref: PdfSharp no lo abre.</summary>
    private static byte[] CrearPdfDanado() => Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nbasura sin xref\n");

    private static void Subir(IRenderedComponent<DrawerGestionDocumento> cut, byte[] contenido) =>
        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(contenido, "documento-identidad.pdf", contentType: "application/pdf"));

    private static Task PulsarGuardarAsync(IRenderedComponent<DrawerGestionDocumento> cut) =>
        cut.Find(".drawer-pie .boton-primario").ClickAsync(new MouseEventArgs());

    private IReadOnlyList<ToastMensaje> Toasts => Services.GetRequiredService<ToastService>().Mensajes;

    [Fact]
    public async Task Si_falla_el_borrado_de_una_subida_descartada_registra_la_huella_y_el_Tenant_propietario()
    {
        var tenantPropietarioId = Guid.NewGuid();
        var archivoUrl = $"{tenantPropietarioId:N}/ruta-privada.pdf";
        var registro = Services.CapturarRegistroM9<DrawerGestionDocumento>();
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue(archivoUrl);
        _almacen.FalloAlBorrar = new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba);
        Subir(cut, CrearPdf());
        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().ContainSingle());

        await cut.Find(".zona-soltar-archivo-quitar").ClickAsync(new MouseEventArgs());

        _almacen.Borrados.Should().Equal(archivoUrl);
        registro.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException),
            "Quedó un archivo huérfano en almacenamiento al descartar una subida.",
            $"TenantId={tenantPropietarioId}", "HuellaArchivo=b5371bc2f24c");
        registro.DebeEstarLimpioDeDatosPersonales(archivoUrl, "ruta-privada.pdf");
    }

    [Theory]
    [InlineData(LimitesLecturasIa.CodigoTenant, true)]
    [InlineData(LimitesLecturasIa.CodigoDocumento, true)]
    [InlineData("DocumentAIProvider.ErrorApi", false)]
    public async Task Agotadas_las_lecturas_se_dice_por_que_no_hay_sugerencia_y_el_archivo_queda_adjunto(string codigo, bool avisa)
    {
        _mediator.FalloDeteccion = Error.Crear(codigo, "Motivo de la lectura.");
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("archivo.pdf");

        Subir(cut, CrearPdf());

        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().ContainSingle());
        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        cut.WaitForAssertion(() => Toasts.Count(t => t.Tono == TonoToast.Advertencia && t.Mensaje == "Motivo de la lectura.").Should().Be(avisa ? 1 : 0));
    }

    [Fact]
    public async Task Un_PDF_al_que_le_faltan_paginas_no_se_adjunta_y_se_dice_que_hay_que_volver_a_exportarlo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();

        Subir(cut, HerramientasPdf.LecturaPdfEnProcesoAparteTests.ConTresPaginas("3 0 R 4 0 R"));

        _presupuesto.Reservado.Should().Be(0);
        cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty();
        Toasts.Should().ContainSingle(t => t.Tono == TonoToast.Error)
            .Which.Mensaje.Should().Contain("le faltan páginas").And.Contain("Vuelve a exportarlo");
    }

    [Fact]
    public async Task Reserva_liberada_si_falla_el_procesamiento()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        Subir(cut, CrearPdfDanado());
        _presupuesto.Reservado.Should().Be(0);
        Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == "No pudimos procesar el archivo. Intenta nuevamente.");
    }

    [Fact]
    public async Task Sin_hueco_muestra_el_mismo_error_y_no_adjunta()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        using var ocupado = await _presupuesto.ReservarAsync(_presupuesto.Maximo);
        Subir(cut, CrearPdf());
        var mensaje = Services.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>()["ErrorSinEspacio"].Value;
        cut.WaitForAssertion(() => Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == mensaje));
        _almacen.ContenidoGuardado.Should().BeNull("sin hueco no se llega a cargar ni a guardar nada");
        _mediator.Detectados.Should().BeEmpty();
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();
        _presupuesto.Reservado.Should().Be(_presupuesto.Maximo);
    }

    /// <summary>
    /// Varias páginas de un mismo documento: la lectura reserva cuatro veces la suma de
    /// lo declarado, ni un byte menos. Con exactamente ese hueco entra; con uno menos, no.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Con_varias_paginas_la_lectura_reserva_cuatro_veces_la_suma(long bytesDeMenos, bool entra)
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        var primera = CrearPdf();
        var segunda = CrearPdf();
        var necesario = 4L * (primera.Length + segunda.Length);
        using var ocupado = await _presupuesto.ReservarAsync(_presupuesto.Maximo - necesario + bytesDeMenos);
        var mensaje = Services.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>()["ErrorSinEspacio"].Value;

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(primera, "pagina-1.pdf", contentType: "application/pdf"),
            InputFileContent.CreateFromBinary(segunda, "pagina-2.pdf", contentType: "application/pdf"));

        if (entra)
        {
            cut.WaitForAssertion(() => _almacen.ContenidoGuardado.Should().NotBeNull());
            Toasts.Should().NotContain(t => t.Mensaje == mensaje);
        }
        else
        {
            cut.WaitForAssertion(() => Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == mensaje));
            _almacen.ContenidoGuardado.Should().BeNull();
        }
    }

    /// <summary>
    /// Revisión de Codex del 2026-11-01 (OWASP API4:2023, ASVS 4.0.3 V12.1.1 y V5.2.1): el tamaño comprimido de una imagen
    /// no acota lo que cuesta decodificarla. Un PNG de 2000 x 1500 px pesa unos pocos KB y decodificado cuesta
    /// 6 B por píxel (<see cref="DimensionesImagen.BytesPorPixelDecodificado"/>): la conversión reserva, además de
    /// cuatro veces lo declarado, ese coste. Con exactamente ese hueco entra; con un byte menos, no.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Una_imagen_muy_comprimida_reserva_ademas_el_coste_de_decodificarla(long bytesDeMenos, bool entra)
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        var png = DimensionesImagenTests.CrearPngUniforme(2000, 1500);
        var lectura = 4L * png.Length;
        var decodificacion = 2000L * 1500 * DimensionesImagen.BytesPorPixelDecodificado;
        decodificacion.Should().BeGreaterThan(100 * lectura, "control: la reserva por tamaño comprimido no se acerca al coste real");
        using var ocupado = await _presupuesto.ReservarAsync(_presupuesto.Maximo - (lectura + decodificacion) + bytesDeMenos);
        var mensaje = Services.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>()["ErrorSinEspacio"].Value;
        var subiendo = typeof(DrawerGestionDocumento).GetField("_subiendoArchivo", BindingFlags.Instance | BindingFlags.NonPublic)!;

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(png, "foto.png", contentType: "image/png"));

        if (entra)
            cut.WaitForAssertion(() => _almacen.ContenidoGuardado.Should().NotBeNull());
        else
            cut.WaitForAssertion(() => Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == mensaje));
        cut.WaitForAssertion(() => subiendo.GetValue(cut.Instance).Should().Be(false));

        if (entra)
            Toasts.Should().NotContain(t => t.Mensaje == mensaje);
        else
            _almacen.ContenidoGuardado.Should().BeNull("sin hueco para decodificar no se convierte ni se guarda nada");

        _presupuesto.Reservado.Should().Be(ocupado.Bytes, "ni la reserva de la lectura ni la de la decodificación se pierden");
    }

    [Fact]
    public async Task Lo_que_se_sube_queda_apuntado_y_si_no_se_puede_apuntar_no_se_adjunta()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("primera.pdf");
        Subir(cut, CrearPdf());
        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-fila-nombre").Should().ContainSingle());
        _mediator.Apuntados.Should().Equal("primera.pdf");

        _mediator.NoDejaApuntar = true;
        _almacen.Respuestas.Enqueue("segunda.pdf");
        Subir(cut, CrearPdf());

        cut.WaitForAssertion(() => cut.FindAll(".campo-mensaje-error").Should().ContainSingle()
            .Which.TextContent.Should().Be("Este archivo no se adjuntó. Elige otro o vuelve a intentarlo."));
        Toasts.Should().ContainSingle(t => t.Tono == TonoToast.Error).Which.Mensaje.Should().Be("No se pudo apuntar.");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_detectado_en_un_archivo_no_rellena_el_formulario_que_se_abrio_despues()
    {
        var trabajadorId = Guid.NewGuid();
        _mediator.Trabajadores.Add(new TrabajadorSelectorDto(trabajadorId, "Ana Ruiz", null, null));
        _mediator.DeteccionPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-primero");
        var subida = Task.Run(() => Subir(cut, CrearPdf()));
        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        _mediator.DeteccionPendiente.SetResult(new DeteccionCamposDocumentoDto(null, trabajadorId, 90, "Anita"));
        await subida.WaitAsync(TimeSpan.FromSeconds(10));

        Leer(cut, "_trabajadorId").Should().Be(string.Empty);
        Leer(cut, "_aliasSugerido").Should().BeNull();
        Toasts.Should().BeEmpty();
    }

    [Fact]
    public async Task Cerrar_mientras_se_borra_lo_subido_no_cierra_el_formulario_que_se_abrio_despues()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        var suelta = await SubirYRetenerSuBorradoAsync(cut, "blob-primero");
        var cierre = cut.InvokeAsync(() => Invocar(cut, "CerrarDrawerAsync", false));
        cut.WaitForAssertion(() => _almacen.Borrados.Should().Equal("blob-primero"));

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        suelta.SetResult();
        await cierre.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.FindAll(".drawer-panel").Should().NotBeEmpty();
    }

    [Fact]
    public async Task Sustituir_un_archivo_y_abrir_otro_formulario_no_guarda_el_segundo_archivo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        var suelta = await SubirYRetenerSuBorradoAsync(cut, "blob-primero");
        _almacen.Respuestas.Enqueue("blob-segundo");
        var subida = Task.Run(() => Subir(cut, CrearPdf()));
        cut.WaitForAssertion(() => _almacen.Borrados.Should().Equal("blob-primero"));

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        suelta.SetResult();
        await subida.WaitAsync(TimeSpan.FromSeconds(10));

        _almacen.Respuestas.Should().ContainSingle("no queda formulario para el que guardarlo");
    }

    [Fact]
    public async Task Abrir_otro_formulario_mientras_se_borra_lo_sustituido_por_la_union_no_lee_el_archivo_unido()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        var suelta = await SubirYRetenerSuBorradoAsync(cut, "blob-primero");
        var confirmacion = await ConfirmarUnionAsync(cut);

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        suelta.SetResult();
        await confirmacion.WaitAsync(TimeSpan.FromSeconds(10));

        _almacen.Lecturas.Should().Be(0);
    }

    [Fact]
    public async Task Abrir_otro_formulario_mientras_se_lee_la_union_no_detecta_ni_da_por_terminada_su_subida()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.LecturaRetenida = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmacion = await ConfirmarUnionAsync(cut);
        cut.WaitForAssertion(() => _almacen.Lecturas.Should().Be(1));

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardando = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _almacen.AlGuardar = _ => { guardando.SetResult(); return guardar.Task; };
        _almacen.Respuestas.Enqueue("blob-del-segundo");
        var subida = Task.Run(() => Subir(cut, CrearPdf()));
        await guardando.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _almacen.LecturaRetenida.SetResult();
        await confirmacion.WaitAsync(TimeSpan.FromSeconds(10));

        _mediator.Detectados.Should().BeEmpty();
        Leer(cut, "_subiendoArchivo").Should().Be(true, "la subida del formulario abierto sigue en curso");
        guardar.SetResult();
        await subida.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Se_puede_confirmar_una_union_aunque_la_del_formulario_anterior_siga_en_curso()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.LecturaRetenida = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var primera = await ConfirmarUnionAsync(cut, "blob-del-primero");
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());

        var segunda = await ConfirmarUnionAsync(cut, "blob-del-segundo");

        Leer(cut, "_archivoUrl").Should().Be("blob-del-segundo");
        _almacen.LecturaRetenida.SetResult();
        await Task.WhenAll(primera, segunda).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Seguir_sin_archivo_no_quita_el_que_se_subio_en_el_formulario_abierto_despues()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        var suelta = await SubirYRetenerSuBorradoAsync(cut, "blob-primero");
        var descarte = cut.InvokeAsync(() => Invocar(cut, "DescartarArchivoNoAdjuntadoAsync"));
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        _almacen.Respuestas.Enqueue("blob-segundo");
        await Task.Run(() => Subir(cut, CrearPdf())).WaitAsync(TimeSpan.FromSeconds(10));

        suelta.SetResult();
        await descarte.WaitAsync(TimeSpan.FromSeconds(10));

        Leer(cut, "_archivoUrl").Should().Be("blob-segundo");
        _almacen.Borrados.Should().Equal("blob-primero");
    }

    [Fact]
    public async Task La_respuesta_de_un_alias_no_quita_el_que_sugiere_el_formulario_abierto_despues()
    {
        var trabajadorId = Guid.NewGuid();
        _mediator.AliasPendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await AbrirAltaListaParaGuardarAsync();
        void Sugerir(string alias)
        {
            Escribir(cut.Instance, "_trabajadorId", trabajadorId.ToString());
            Escribir(cut.Instance, "_trabajadorIdParaAliasSugerido", trabajadorId);
            Escribir(cut.Instance, "_aliasSugerido", alias);
        }

        Sugerir("Anita");
        var aceptar = cut.InvokeAsync(() => Invocar(cut, "AceptarAliasSugeridoAsync"));
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        Leer(cut, "_asignandoAliasSugerido").Should().Be(false);
        Sugerir("Ani");
        _mediator.AliasPendiente.SetResult(Result.Exito());
        await aceptar.WaitAsync(TimeSpan.FromSeconds(10));

        Leer(cut, "_aliasSugerido").Should().Be("Ani");
    }

    /// <summary>Sube un archivo que queda adjunto y retiene su borrado hasta que se complete lo que devuelve.</summary>
    private async Task<TaskCompletionSource> SubirYRetenerSuBorradoAsync(IRenderedComponent<DrawerGestionDocumento> cut, string clave)
    {
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _almacen.BorradoRetenido = (clave, suelta);
        _almacen.Respuestas.Enqueue(clave);
        await Task.Run(() => Subir(cut, CrearPdf())).WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => Leer(cut, "_subiendoArchivo").Should().Be(false));
        Leer(cut, "_archivoUrl").Should().Be(clave);
        _mediator.Detectados.Clear();
        return suelta;
    }

    /// <summary>Elige dos archivos, uno firmado, y confirma que se unan. La confirmación queda en curso: es la tarea de dentro.</summary>
    private async Task<Task> ConfirmarUnionAsync(IRenderedComponent<DrawerGestionDocumento> cut, string clave = "blob-unido")
    {
        _almacen.Respuestas.Enqueue(clave);
        SubirVarios(cut, (Firmado(), "certificado.pdf"), (CrearPdf(), "anexo.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        var confirmacion = AvisoDeFirmas(cut).FindAll("button").Single(b => b.TextContent.Trim() == "Unir igualmente").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => { });
        confirmacion.IsCompleted.Should().BeFalse();
        return confirmacion;
    }

    private static object? Leer(IRenderedComponent<DrawerGestionDocumento> cut, string nombre) =>
        typeof(DrawerGestionDocumento).GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance);

    private static Task Invocar(IRenderedComponent<DrawerGestionDocumento> cut, string metodo, params object[] argumentos) =>
        (Task)typeof(DrawerGestionDocumento).GetMethod(metodo, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, argumentos)!;

    /// <summary>Sin hueco al guardar (el almacén no pudo reservar): mismo aviso, no queda adjunto y no retiene nada.</summary>
    [Fact]
    public async Task Sin_hueco_al_guardar_muestra_el_mismo_error_y_no_adjunta()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.AlGuardar = _ => throw new PresupuestoMemoriaAgotadoException();
        var mensaje = Services.GetRequiredService<IStringLocalizer<TextosSubidaMasiva>>()["ErrorSinEspacio"].Value;

        Subir(cut, CrearPdf());

        cut.WaitForAssertion(() => Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == mensaje));
        Toasts.Should().NotContain(t => t.Mensaje == "No pudimos procesar el archivo. Intenta nuevamente.");
        _presupuesto.Reservado.Should().Be(0);
        _mediator.Detectados.Should().BeEmpty();
        cut.WaitForAssertion(() => cut.FindAll(".campo-mensaje-error").Should().ContainSingle()
            .Which.TextContent.Should().Be("Este archivo no se adjuntó. Elige otro o vuelve a intentarlo."));
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();
    }

    /// <summary>
    /// Doble reserva: el almacenamiento real reserva su propia memoria al guardar
    /// (DiskFileStorageService.GuardarAsync). Si el formulario retuviera la suya —con
    /// varias páginas puede ocupar casi todo el presupuesto—, el guardado esperaría a la
    /// reserva de su mismo formulario hasta rechazarse aunque no hubiera ninguna otra
    /// subida. El caso extremo: el guardado pide el presupuesto entero.
    /// </summary>
    [Fact]
    public async Task El_guardado_no_espera_a_la_reserva_del_propio_formulario()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        long? reservadoAlGuardar = null;
        _almacen.AlGuardar = async token =>
        {
            reservadoAlGuardar = _presupuesto.Reservado;
            using var propia = await _presupuesto.ReservarAsync(_presupuesto.Maximo, token);
        };

        Subir(cut, CrearPdf());

        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        reservadoAlGuardar.Should().Be(0, "la reserva de la lectura se devuelve antes de guardar");
        Toasts.Should().NotContain(t => t.Tono == TonoToast.Error);
        _presupuesto.Reservado.Should().Be(0);
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-bueno");
    }

    private static void SubirVarios(IRenderedComponent<DrawerGestionDocumento> cut, params (byte[] Contenido, string Nombre)[] archivos) =>
        cut.FindComponent<InputFile>().UploadFiles([.. archivos.Select(archivo =>
            InputFileContent.CreateFromBinary(archivo.Contenido, archivo.Nombre, contentType: "application/pdf"))]);

    private static IRenderedComponent<DialogoConfirmacion> AvisoDeFirmas(IRenderedComponent<DrawerGestionDocumento> cut) =>
        cut.FindComponents<DialogoConfirmacion>().Single(dialogo => dialogo.Instance.TextoBotonConfirmar is "Unir igualmente" or "Adjuntar igualmente");

    private static byte[] Firmado() => HerramientasPdf.UnionSobrePdfRealTests.ConCampoDeFirma(CrearPdf());

    [Fact]
    public async Task Al_unir_un_PDF_con_firma_digital_se_avisa_y_no_queda_adjunto_hasta_confirmarlo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-unido");

        SubirVarios(cut, (Firmado(), "certificado.pdf"), (CrearPdf(), "anexo.pdf"));

        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        AvisoDeFirmas(cut).Instance.Mensaje.Should().Contain("«certificado.pdf»").And.NotContain("anexo.pdf");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty("el archivo no ha fallado: falta que la persona decida");
        _mediator.Detectados.Should().BeEmpty();
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();

        await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.OnConfirmar.InvokeAsync());

        AvisoDeFirmas(cut).Instance.Visible.Should().BeFalse();
        _almacen.Borrados.Should().BeEmpty();
        _mediator.Detectados.Should().ContainSingle().Which.Should().Equal(_almacen.ContenidoGuardado!);
        _presupuesto.Reservado.Should().Be(0);
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-unido");
    }

    [Fact]
    public async Task Si_no_se_confirma_la_union_se_borra_el_PDF_unido_y_no_se_guarda_sin_archivo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-unido");
        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (Firmado(), "certificado.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());

        await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.VisibleChanged.InvokeAsync(false));

        AvisoDeFirmas(cut).Instance.Visible.Should().BeFalse();
        _almacen.Borrados.Should().Equal("blob-unido");
        _mediator.Detectados.Should().BeEmpty();
        cut.FindAll(".campo-mensaje-error").Should().ContainSingle();
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelar_la_union_conserva_el_archivo_que_ya_estaba_adjunto()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-anterior");
        _almacen.Respuestas.Enqueue("blob-unido");
        SubirVarios(cut, (CrearPdf(), "anterior.pdf"));
        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (Firmado(), "certificado.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty("falta decidir la unión");

        await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.VisibleChanged.InvokeAsync(false));

        _almacen.Borrados.Should().Equal("blob-unido");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
        cut.Markup.Should().Contain("anterior.pdf").And.NotContain("certificado.pdf");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-anterior");
    }

    [Fact]
    public async Task Cancelar_la_union_al_renovar_conserva_el_archivo_del_documento()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        await cut.InvokeAsync(() =>
        {
            Escribir(cut.Instance, "_archivoUrl", "blob-del-documento");
            Escribir(cut.Instance, "_archivoUrlDelDocumento", "blob-del-documento");
        });
        _almacen.Respuestas.Enqueue("blob-unido");
        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (Firmado(), "certificado.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());

        await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.VisibleChanged.InvokeAsync(false));

        _almacen.Borrados.Should().Equal("blob-unido");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
        NombresEnLaZona(cut).Should().Equal("Archivo actual del documento");
    }

    [Fact]
    public async Task Confirmar_la_union_sustituye_y_borra_el_archivo_que_ya_estaba_adjunto()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-anterior");
        _almacen.Respuestas.Enqueue("blob-unido");
        SubirVarios(cut, (CrearPdf(), "anterior.pdf"));
        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (Firmado(), "certificado.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        _almacen.Borrados.Should().BeEmpty();

        await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.OnConfirmar.InvokeAsync());

        _almacen.Borrados.Should().Equal("blob-anterior");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-unido");
    }

    [Fact]
    public async Task Reabrir_el_formulario_con_la_union_sin_confirmar_borra_los_dos_archivos()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-anterior");
        _almacen.Respuestas.Enqueue("blob-unido");
        SubirVarios(cut, (CrearPdf(), "anterior.pdf"));
        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (Firmado(), "certificado.pdf"));
        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());

        _almacen.Borrados.Should().BeEquivalentTo("blob-anterior", "blob-unido");
        AvisoDeFirmas(cut).Instance.Visible.Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "«uno.pdf» lleva firma electrónica.", "Llevan firma electrónica: «uno.pdf», «dos.pdf».", "Cancelar")]
    [InlineData("ca-ES", "«uno.pdf» porta signatura electrònica.", "Porten signatura electrònica: «uno.pdf», «dos.pdf».", "Cancel·la")]
    public void El_aviso_concuerda_con_el_numero_de_archivos_en_los_dos_idiomas(string cultura, string uno, string varios, string cancelar)
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            string[] nombres = ["uno.pdf", "dos.pdf"];
            TextosUnionArchivosSubidos.AvisoDeFirmas(nombres, [FirmaEnArchivoSubido.ConFirma, FirmaEnArchivoSubido.SinFirma])
                .Should().StartWith(uno);
            TextosUnionArchivosSubidos.AvisoDeFirmas(nombres, [FirmaEnArchivoSubido.ConFirma, FirmaEnArchivoSubido.ConFirma])
                .Should().StartWith(varios);
            TextosUnionArchivosSubidos.Texto("Cancelar").Should().Be(cancelar);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Si_no_se_puede_saber_si_un_archivo_lleva_firma_tambien_se_avisa()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-unido");

        SubirVarios(cut, (CrearPdf(), "anexo.pdf"), (HerramientasPdf.UnionSobrePdfRealTests.PdfConFirmaIndeterminada(), "raro.pdf"));

        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        AvisoDeFirmas(cut).Instance.Mensaje.Should().StartWith("No hemos podido comprobar").And.Contain("«raro.pdf»");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Sin_union_o_sin_firmas_no_se_pregunta_nada(int cantidad, bool firmado)
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");

        var original = firmado ? HerramientasPdf.PdfFirmadoDePrueba.Crear() : CrearPdf();
        SubirVarios(cut, [.. Enumerable.Range(1, cantidad).Select(n => (original, $"archivo-{n}.pdf"))]);

        cut.WaitForAssertion(() => _mediator.Detectados.Should().ContainSingle());
        AvisoDeFirmas(cut).Instance.Visible.Should().BeFalse();
        if (firmado)
            _almacen.ContenidoGuardado.Should().Equal(original, "un único PDF con una firma comprobada se guarda como llegó");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-bueno");
    }

    [Theory]
    [InlineData(true, "«uno.pdf» lleva firma electrónica, pero el PDF que se guarda no la conserva")]
    [InlineData(false, "No hemos podido comprobar si «uno.pdf» lleva firma electrónica. Si la lleva, el PDF que se guarda no la conserva.")]
    public async Task Un_unico_PDF_cuya_firma_no_se_conserva_se_adjunta_solo_tras_confirmar_el_aviso(bool firmado, string mensaje)
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-reescrito");
        var original = firmado ? Firmado() : HerramientasPdf.UnionSobrePdfRealTests.PdfConFirmaIndeterminada();

        SubirVarios(cut, (original, "uno.pdf"));

        cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
        var aviso = AvisoDeFirmas(cut).Instance;
        aviso.Titulo.Should().Be("Firma electrónica del archivo");
        aviso.TextoBotonConfirmar.Should().Be("Adjuntar igualmente");
        aviso.Mensaje.Should().StartWith(mensaje);
        _almacen.ContenidoGuardado.Should().NotEqual(original);
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();

        await cut.InvokeAsync(() => aviso.OnConfirmar.InvokeAsync());
        await PulsarGuardarAsync(cut);

        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-reescrito");
    }

    /// <summary>La detección IA es de mejor esfuerzo: sin hueco para ella, el archivo ya guardado sigue adjunto.</summary>
    /// <summary>La detección es de mejor esfuerzo, pero su proceso puede seguir con el PDF: lo reservado para ella no se devuelve aún.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_consta_que_terminara_la_deteccion_lo_reservado_se_devuelve_solo_cuando_consta(bool trasUnir)
    {
        var terminacion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediator.ExcepcionAlDetectar = new CaeManager.Application.HerramientasPdf.EntradaPdfRetenidaException(terminacion.Task);
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");

        if (trasUnir)
        {
            SubirVarios(cut, (Firmado(), "certificado.pdf"), (CrearPdf(), "anexo.pdf"));
            cut.WaitForAssertion(() => AvisoDeFirmas(cut).Instance.Visible.Should().BeTrue());
            await cut.InvokeAsync(() => AvisoDeFirmas(cut).Instance.OnConfirmar.InvokeAsync());
        }
        else
            Subir(cut, CrearPdf());

        cut.WaitForAssertion(() => Leer(cut, "_subiendoArchivo").Should().Be(false));
        Leer(cut, "_archivoUrl").Should().Be("blob-bueno");
        _presupuesto.Reservado.Should().BePositive();

        terminacion.SetResult(true);
        SpinWait.SpinUntil(() => _presupuesto.Reservado == 0, TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_hueco_para_la_deteccion_el_archivo_queda_adjunto_sin_detectar()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        ReservaMemoriaDocumentos? ocupado = null;
        // Otra subida ocupa el presupuesto justo cuando este formulario termina de guardar.
        _almacen.AlGuardar = async token => ocupado = await _presupuesto.ReservarAsync(_presupuesto.Maximo, token);

        try
        {
            Subir(cut, CrearPdf());

            var subiendo = typeof(DrawerGestionDocumento).GetField("_subiendoArchivo", BindingFlags.Instance | BindingFlags.NonPublic)!;
            // La otra reserva se toma al guardar; después, el formulario termina sin detectar.
            cut.WaitForAssertion(() =>
            {
                ocupado.Should().NotBeNull();
                subiendo.GetValue(cut.Instance).Should().Be(false);
            });
            _mediator.Detectados.Should().BeEmpty();
            Toasts.Should().NotContain(t => t.Tono == TonoToast.Error);
            _presupuesto.Reservado.Should().Be(_presupuesto.Maximo, "solo queda la reserva de la otra subida");
            cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
            await PulsarGuardarAsync(cut);
            _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-bueno");
        }
        finally
        {
            ocupado?.Dispose();
        }
    }

    [Fact]
    public async Task Un_pdf_que_no_se_puede_procesar_bloquea_guardar_y_no_dice_creado()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();

        Subir(cut, CrearPdfDanado());

        cut.FindAll(".campo-mensaje-error").Should().ContainSingle()
            .Which.TextContent.Should().Be("Este archivo no se adjuntó. Elige otro o vuelve a intentarlo.");
        cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty("un archivo que no se adjuntó no se enseña como adjunto");

        await PulsarGuardarAsync(cut);

        _mediator.Creados.Should().BeEmpty("sin el archivo que el Gestor CAE cree haber subido no se crea el Documento");
        Toasts.Should().NotContain(t => t.Tono == TonoToast.Exito, "la pantalla no puede decir a la vez error y éxito");
        Toasts.Should().Contain(t => t.Tono == TonoToast.Error && t.Mensaje == "No pudimos procesar el archivo. Intenta nuevamente.");
        cut.Markup.Should().Contain("No se ha guardado: el archivo que elegiste no se adjuntó. Vuelve a adjuntarlo antes de guardar.");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario sigue abierto para adjuntar otro archivo");
    }

    [Fact]
    public async Task Si_falla_el_almacen_tampoco_se_guarda()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue(null);

        Subir(cut, CrearPdf());
        await PulsarGuardarAsync(cut);

        _mediator.Creados.Should().BeEmpty();
        Toasts.Should().NotContain(t => t.Tono == TonoToast.Exito);
    }

    /// <summary>
    /// Elegir otro archivo descarta el anterior antes de guardar el nuevo; si el nuevo falla,
    /// el formulario no puede seguir apuntando a la clave ya borrada.
    /// </summary>
    [Fact]
    public async Task Un_segundo_archivo_que_falla_no_deja_el_formulario_apuntando_al_primero_ya_borrado()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-primero");
        _almacen.Respuestas.Enqueue(null);

        Subir(cut, CrearPdf());
        Subir(cut, CrearPdf());

        _almacen.Borrados.Should().Equal("blob-primero");
        typeof(DrawerGestionDocumento).GetField("_archivoUrl", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cut.Instance).Should().BeNull("la clave del primero ya no existe en el almacén");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().BeEmpty();
    }

    [Fact]
    public async Task Adjuntar_otro_archivo_que_si_entra_desbloquea_el_guardado()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");

        Subir(cut, CrearPdfDanado());
        await PulsarGuardarAsync(cut);
        cut.Markup.Should().Contain("No se ha guardado:");

        Subir(cut, CrearPdf());

        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
        _mediator.Detectados.Should().ContainSingle().Which.Should().Equal(_almacen.ContenidoGuardado!);
        _mediator.ReservadoAlDetectar.Should().ContainSingle()
            .Which.Should().Be((long)_almacen.ContenidoGuardado!.Length * 4, "la detección IA reserva el PDF y lo que deriva de él");
        _presupuesto.Reservado.Should().Be(0);
        cut.Markup.Should().NotContain("No se ha guardado:", "con el archivo ya adjunto el aviso del bloqueo deja de aplicar");
        await PulsarGuardarAsync(cut);

        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().Be("blob-bueno");
        Toasts.Should().Contain(t => t.Tono == TonoToast.Exito && t.Mensaje == "Documento creado correctamente.");
    }

    [Fact]
    public async Task Reabrir_el_formulario_empieza_sin_el_bloqueo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        Subir(cut, CrearPdfDanado());

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());

        cut.FindAll(".campo-mensaje-error").Should().BeEmpty("cada apertura empieza sin archivo elegido");
    }

    /// <summary>
    /// Salida explícita del bloqueo: seguir sin archivo es una decisión visible, no el guardado
    /// silencioso de antes. Un archivo anterior que sí subió, y que ya no se va a adoptar, se borra.
    /// </summary>
    [Fact]
    public async Task Seguir_sin_archivo_tras_un_rechazo_descarta_lo_subido_y_guarda_sin_archivo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-anterior");

        Subir(cut, CrearPdf());
        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "notas.txt", contentType: "text/plain"));
        await cut.Find(".boton-descartar-archivo-no-adjuntado").ClickAsync(new MouseEventArgs());

        _almacen.Borrados.Should().Equal("blob-anterior");
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty();
        await PulsarGuardarAsync(cut);

        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().BeNull();
    }

    // ---- Zona de subida: el estado con archivo (Chris, 11-11: «tras adjuntar, la zona seguía vacía») ----

    private static string[] NombresEnLaZona(IRenderedComponent<DrawerGestionDocumento> cut) =>
        cut.FindAll(".zona-soltar-archivo-fila-nombre").Select(n => n.TextContent).ToArray();

    [Fact]
    public async Task Sin_archivo_la_zona_esta_vacia_y_sin_botones_de_quitar_ni_cambiar()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();

        cut.Markup.Should().Contain("Suelta tu archivo aquí");
        cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty();
        cut.FindAll(".zona-soltar-archivo-quitar").Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_adjuntar_un_pdf_la_zona_cambia_de_estado_con_nombre_tipo_y_tamano()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        var pdf = CrearPdf();

        Subir(cut, pdf);

        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().ContainSingle());
        cut.FindAll(".zona-soltar-archivo-titulo").Should().BeEmpty("la zona ya no está vacía");
        cut.Markup.Should().NotContain("busca archivos");
        NombresEnLaZona(cut).Should().Equal("documento-identidad.pdf");
        cut.Find(".zona-soltar-archivo-fila-meta").TextContent.Should().StartWith("PDF · ");
        cut.Find(".zona-soltar-archivo-estado").TextContent.Should().Contain("Archivo adjuntado");
        cut.FindAll(".zona-soltar-archivo-aviso").Should().BeEmpty("con un solo archivo no hay nada que combinar");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain(["Cambiar", "Quitar"]);
    }

    [Fact]
    public async Task Con_varios_archivos_ensena_la_lista_y_avisa_de_que_se_combinan_en_un_pdf()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(CrearPdf(), "pagina-1.pdf", contentType: "application/pdf"),
            InputFileContent.CreateFromBinary(CrearPdf(), "pagina-2.pdf", contentType: "application/pdf"));

        cut.WaitForAssertion(() => NombresEnLaZona(cut).Should().Equal("pagina-1.pdf", "pagina-2.pdf"));
        cut.Find(".zona-soltar-archivo-estado").TextContent.Should().Contain("2 archivos adjuntados");
        cut.Find(".zona-soltar-archivo-aviso").TextContent.Should().Be("Estos 2 archivos se han combinado en un solo PDF.");
    }

    [Fact]
    public async Task Quitar_devuelve_la_zona_al_estado_vacio_borra_lo_subido_y_guarda_sin_archivo()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        Subir(cut, CrearPdf());
        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().ContainSingle());

        await cut.Find(".zona-soltar-archivo-quitar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty();
        cut.Markup.Should().Contain("Suelta tu archivo aquí");
        _almacen.Borrados.Should().Equal("blob-bueno");
        cut.Find(".zona-soltar-archivo-anuncio").TextContent.Trim().Should().Be("Archivo quitado.");
        await PulsarGuardarAsync(cut);
        _mediator.Creados.Should().ContainSingle().Which.ArchivoUrl.Should().BeNull();
    }

    [Fact]
    public async Task Un_archivo_que_no_se_adjunta_deja_la_zona_vacia_con_su_error_y_no_la_da_por_adjuntada()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "notas.txt", contentType: "text/plain"));

        cut.WaitForAssertion(() => cut.FindAll(".campo-mensaje-error").Should().ContainSingle());
        cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty("lo elegido no está adjunto");
        cut.Markup.Should().Contain("Suelta tu archivo aquí");
    }

    [Fact]
    public async Task Una_subida_que_falla_tras_otra_buena_no_deja_ensenada_la_primera()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        _almacen.Respuestas.Enqueue("blob-bueno");
        Subir(cut, CrearPdf());
        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().ContainSingle());

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "notas.txt", contentType: "text/plain"));

        cut.WaitForAssertion(() => cut.FindAll(".zona-soltar-archivo-con-archivo").Should().BeEmpty());
    }

    [Fact]
    public async Task El_archivo_que_el_documento_ya_tenia_se_ensena_como_actual_y_no_se_puede_quitar()
    {
        var cut = await AbrirAltaListaParaGuardarAsync();
        await cut.InvokeAsync(() =>
        {
            Escribir(cut.Instance, "_archivoUrl", "blob-del-documento");
            Escribir(cut.Instance, "_archivoUrlDelDocumento", "blob-del-documento");
        });
        cut.Render();

        NombresEnLaZona(cut).Should().Equal("Archivo actual del documento");
        cut.FindAll(".zona-soltar-archivo-quitar").Should().BeEmpty("quitarlo sería borrar el archivo vivo del Documento");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Cambiar");
    }
}
