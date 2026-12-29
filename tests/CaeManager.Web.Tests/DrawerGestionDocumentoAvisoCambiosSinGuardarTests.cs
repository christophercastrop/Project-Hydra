using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;

namespace CaeManager.Web.Tests;

/// <summary>
/// P1-E2: <see cref="DrawerGestionDocumento"/> vive dentro de otras pantallas (Documentos,
/// Trabajador 360, los acordeones de Centro y Subcontrata…). Salir de cualquiera de ellas con
/// el formulario a medias pregunta antes; confirmar la salida borra además el archivo ya
/// subido que ningún comando adoptó, igual que cerrar el drawer.
/// </summary>
public class DrawerGestionDocumentoAvisoCambiosSinGuardarTests : BunitContext
{
    private sealed class MediatorFalso(TaskCompletionSource<Result<Guid>> creacion) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is CrearDocumentoCommand ? (Task<TResponse>)(object)creacion.Task : Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)[],
                ObtenerTiposDocumentoQuery => (IReadOnlyList<TipoDocumentoListaDto>)[],
                ApuntarArchivoSubidoCommand => Result.Exito(),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            }));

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

    private sealed class AlmacenQueAnotaBorrados : IFileStorageService
    {
        public List<string> Borrados { get; } = [];

        /// <summary>El almacenamiento no responde hasta que el test lo suelta: así se puede cerrar el formulario a mitad de la subida.</summary>
        public TaskCompletionSource<string> GuardadoPendiente { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Se completa cuando el manejador de la subida ya ha llegado al almacén: el test espera a esto y no a un render.</summary>
        public TaskCompletionSource GuardadoIniciado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            GuardadoIniciado.TrySetResult();
            return GuardadoPendiente.Task;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Este test no abre nada.");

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

    private readonly AlmacenQueAnotaBorrados _almacen = new();

    /// <summary>Veces que la pantalla que aloja el formulario recarga tras un guardado.</summary>
    private int _recargas;

    /// <summary>El alta del Documento no responde hasta que el test la suelta.</summary>
    private readonly TaskCompletionSource<Result<Guid>> _creacion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DrawerGestionDocumentoAvisoCambiosSinGuardarTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
        Services.AddSingleton<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>(new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));
    }

    private IRenderedComponent<DrawerGestionDocumento> Renderizar()
    {
        Services.AddScoped<IMediator>(_ => new MediatorFalso(_creacion));
        Services.AddScoped<ToastService>();
        Services.AddScoped<IFileStorageService>(_ => _almacen);
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        return Render<DrawerGestionDocumento>(p => p.Add(d => d.OnGuardado, () => { _recargas++; }));
    }

    /// <summary>
    /// Simula el resultado de la subida (el archivo ya está en el almacén y en el formulario,
    /// sin adoptar): subir de verdad exige un InputFile y el conversor, que no son lo que se mide.
    /// </summary>
    private static void SimularArchivoSubidoSinAdoptar(DrawerGestionDocumento instancia, string identificador)
    {
        foreach (var nombre in new[] { "_archivoUrl", "_archivoUrlSubidoSinAdoptar" })
        {
            var campo = typeof(DrawerGestionDocumento).GetField(nombre, BindingFlags.Instance | BindingFlags.NonPublic);
            campo.Should().NotBeNull($"el test necesita escribir {nombre} directamente");
            campo!.SetValue(instancia, identificador);
        }
    }

    [Fact]
    public async Task Salir_con_comentarios_escritos_pregunta_y_deja_seguir_editando()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var origen = navegacion.Uri;
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Firmado por el jefe de obra" });

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));

        navegacion.Uri.Should().Be(origen, "con el formulario a medias la navegación se detiene");
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Seguir editando").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-contenido").Should().BeEmpty();
        cut.FindComponents<CampoTextarea>().Should().Contain(c => c.Instance.Valor == "Firmado por el jefe de obra");
    }

    [Fact]
    public async Task Salir_y_descartar_borra_el_archivo_subido_que_nadie_adopto()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.InvokeAsync(() => SimularArchivoSubidoSinAdoptar(cut.Instance, "blob-sin-adoptar"));
        // La subida real termina en un render; escribir los campos por reflexión, no.
        cut.Render();

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));
        _almacen.Borrados.Should().BeEmpty("preguntar no descarta nada todavía");
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Salir y descartar").ClickAsync(new MouseEventArgs());

        navegacion.Uri.Should().EndWith("/trabajadores");
        _almacen.Borrados.Should().Equal("blob-sin-adoptar");
        cut.FindAll(".drawer-panel").Should().BeEmpty(
            "si la navegación no desmonta la página que lo aloja, el drawer no puede quedar abierto apuntando al archivo borrado");
    }

    /// <summary>
    /// Revisión Codex: con un guardado en curso el comando puede estar adoptando el archivo;
    /// confirmar la salida en ese momento no lo borra (lo contrario dejaría un Documento
    /// apuntando a un archivo que ya no existe).
    /// </summary>
    [Fact]
    public async Task Salir_y_descartar_con_un_guardado_en_curso_no_borra_el_archivo()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await EmpezarGuardadoConArchivoAsync(cut);
        cut.Render();

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Salir y descartar").ClickAsync(new MouseEventArgs());

        navegacion.Uri.Should().EndWith("/trabajadores");
        _almacen.Borrados.Should().BeEmpty("el comando en curso puede estar adoptando ese archivo");
    }

    [Fact]
    public async Task Abrir_sin_tocar_nada_y_salir_no_pregunta()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearParaFaltanteAsync(Guid.NewGuid(), Guid.NewGuid()));

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));

        navegacion.Uri.Should().EndWith("/trabajadores", "lo preseleccionado por la pantalla que abre no es un cambio de quien mira");
        cut.FindAll(".modal-contenido").Should().BeEmpty();
    }

    /// <summary>D-05: «Cancelar» cierra como la X.</summary>
    [Fact]
    public async Task Cancelar_con_comentarios_escritos_pregunta_y_sin_tocar_cierra()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".drawer-pie", ".drawer-panel");

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Firmado por el jefe de obra" });
        await cut.PulsarCancelarDelPieAsync(".drawer-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync(".drawer-panel");
    }

    /// <summary>P1-E2b: cerrar el drawer con la X con comentarios escritos pregunta «¿Descartar cambios?».</summary>
    [Fact]
    public async Task Cerrar_con_la_X_con_comentarios_escritos_pregunta()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Firmado por el jefe de obra" });

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".drawer-panel").Should().NotBeEmpty("con comentarios escritos la X pregunta antes de cerrar");
        cut.FindAll("h2").Should().Contain(h => h.TextContent.Trim() == "¿Descartar cambios?");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.FindAll(".drawer-panel").Should().BeEmpty();
    }

    private static byte[] CrearPdf()
    {
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    /// <summary>
    /// Revisión Codex (ronda 2): mientras el archivo se lee, convierte y almacena,
    /// _archivoUrl aún no ha cambiado; la subida en curso cuenta por sí misma como cambio.
    /// Y si se confirma la salida en ese momento, el archivo que el almacén devuelva después
    /// ya no lo va a adoptar nadie: se borra en cuanto llega.
    /// </summary>
    [Fact]
    public async Task Salir_durante_una_subida_pregunta_y_el_archivo_que_llega_tarde_se_borra()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var entrada = cut.FindComponent<InputFile>();
        // UploadFiles espera a que termine el manejador, y el manejador espera al almacén que
        // este test retiene: se lanza aparte para poder actuar a mitad de la subida.
        var subida = Task.Run(() => entrada.UploadFiles(InputFileContent.CreateFromBinary(CrearPdf(), "prl.pdf", contentType: "application/pdf")));
        // Primero se espera a la señal del almacén, no a un render: el manejador tarda lo que
        // tarde el hilo del test bajo carga, y un tope de render no mide eso. Si la subida
        // termina sin llegar al almacén, se propaga su fallo en vez de esperar a ciegas.
        var iniciado = _almacen.GuardadoIniciado.Task;
        if (await Task.WhenAny(iniciado, subida).WaitAsync(TimeSpan.FromSeconds(10)) == subida)
            await subida;
        iniciado.IsCompleted.Should().BeTrue("la subida debe llegar al almacén");

        // Con la señal ya dada, lo que falta es el render que refleja _subiendoArchivo. El tope
        // explícito es de estas esperas y no de la suite: 10 s es el mismo margen que la espera
        // de la subida más abajo, y solo se agota si el estado no llega nunca.
        var espera = TimeSpan.FromSeconds(10);
        cut.WaitForAssertion(() => cut.FindComponent<ZonaSoltarArchivo>().Instance.Cargando.Should().BeTrue("la subida tiene que estar en curso para que esto mida algo"), espera);

        // Con el kit, el primario deshabilitado dice por qué (D-02, D-06): antes era un botón mudo.
        cut.WaitForAssertion(() =>
        {
            var guardar = cut.Find(".drawer-pie .boton-primario");
            guardar.HasAttribute("disabled").Should().BeTrue("no se guarda con el archivo todavía en vuelo");
            guardar.GetAttribute("title").Should().Be("Espera a que termine la subida del archivo.");
        }, espera);

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));

        cut.FindAll(".modal-contenido").Should().ContainSingle("con una subida en curso salir se detiene y pregunta");
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Salir y descartar").ClickAsync(new MouseEventArgs());
        navegacion.Uri.Should().EndWith("/trabajadores");

        _almacen.GuardadoPendiente.SetResult("blob-tardio");
        await subida.WaitAsync(TimeSpan.FromSeconds(10));

        // El manejador espera al borrado antes de volver, así que aquí ya debería estar hecho; se
        // conserva la espera para no depender de ese orden si el manejador cambia.
        cut.WaitForAssertion(() => _almacen.Borrados.Should().Equal(["blob-tardio"],
            "el formulario ya se cerró: nadie va a adoptar el archivo que el almacén devolvió después"), espera);
    }

    [Fact]
    public async Task Un_archivo_que_llega_tras_cerrar_y_volver_a_abrir_no_se_adjunta_al_documento_siguiente()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var entrada = cut.FindComponent<InputFile>();
        var subida = Task.Run(() => entrada.UploadFiles(InputFileContent.CreateFromBinary(CrearPdf(), "del-primero.pdf", contentType: "application/pdf")));
        await Task.WhenAny(_almacen.GuardadoIniciado.Task, subida).WaitAsync(TimeSpan.FromSeconds(10));
        _almacen.GuardadoIniciado.Task.IsCompleted.Should().BeTrue("la subida debe llegar al almacén");
        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        cut.FindComponent<ZonaSoltarArchivo>().Instance.Cargando.Should().BeFalse("la subida en curso es del formulario anterior");
        _almacen.GuardadoPendiente.SetResult("blob-del-primero");
        await subida.WaitAsync(TimeSpan.FromSeconds(10));

        cut.WaitForAssertion(() => _almacen.Borrados.Should().Equal("blob-del-primero"), TimeSpan.FromSeconds(10));
        cut.Markup.Should().NotContain("del-primero.pdf");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty();
    }

    [Fact]
    public async Task Una_subida_que_falla_tras_abrir_otro_formulario_no_avisa_en_el()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var entrada = cut.FindComponent<InputFile>();
        var subida = Task.Run(() => entrada.UploadFiles(InputFileContent.CreateFromBinary(CrearPdf(), "del-primero.pdf", contentType: "application/pdf")));
        await _almacen.GuardadoIniciado.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        _almacen.GuardadoPendiente.SetException(new IOException("El almacén no responde."));
        await subida.WaitAsync(TimeSpan.FromSeconds(10));

        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_que_se_termina_de_leer_con_otro_formulario_abierto_no_se_guarda()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var presupuesto = Services.GetRequiredService<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>();
        presupuesto.TryReservar(presupuesto.Maximo, out var ocupado).Should().BeTrue();
        var entrada = cut.FindComponent<InputFile>();
        var subida = Task.Run(() => entrada.UploadFiles(InputFileContent.CreateFromBinary(CrearPdf(), "del-primero.pdf", contentType: "application/pdf")));
        cut.WaitForAssertion(() => cut.FindComponent<ZonaSoltarArchivo>().Instance.Cargando.Should().BeTrue(), TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        ocupado!.Dispose();
        await Task.WhenAny(subida, _almacen.GuardadoIniciado.Task).WaitAsync(TimeSpan.FromSeconds(10));

        _almacen.GuardadoIniciado.Task.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abrir_otro_formulario_durante_un_guardado_no_toca_su_archivo_ni_bloquea_el_nuevo(bool confirma)
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        _almacen.Borrados.Should().BeEmpty("el alta puede estar adoptando ese archivo");
        cut.FindComponent<DrawerFormulario>().Instance.Guardando.Should().BeFalse("lo que se guarda es el formulario anterior");

        _creacion.SetResult(confirma ? Result.Exito(Guid.NewGuid()) : Result.Fallo<Guid>(Error.Crear("Documento.Prueba", "No se pudo crear.")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        _almacen.Borrados.Should().BeEmpty("lo que ya se envió no lo borra el formulario, tampoco si se rechaza");
        if (!confirma)
            Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
                .Which.Mensaje.Should().Be("El documento del formulario anterior no se guardó: No se pudo crear.");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario abierto es de otro Documento");
        cut.Markup.Should().NotContain("No se pudo crear.", "el error no es de este formulario");
        _recargas.Should().Be(0, "recargar la pantalla se llevaría el formulario abierto");
        await cut.InvokeAsync(() => CerrarAsync(cut));
        _recargas.Should().Be(confirma ? 1 : 0);
    }

    /// <summary>Si el alta falla sin decir si llegó a guardar, el Documento puede existir ya: su archivo no se borra.</summary>
    [Fact]
    public async Task Un_guardado_sin_respuesta_clara_no_borra_el_archivo_al_cerrar()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);
        _creacion.SetException(new TimeoutException("se perdió la respuesta"));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();
        cut.Markup.Should().Contain("No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo.");

        await cut.InvokeAsync(() => Invocar(cut, "EliminarHuerfanoAsync", "blob-en-guardado"));
        await cut.InvokeAsync(() => CerrarAsync(cut));

        _almacen.Borrados.Should().BeEmpty("ninguna ruta borra un archivo que el Documento puede tener ya");
    }

    [Fact]
    public async Task Tras_cerrar_un_guardado_sin_respuesta_clara_no_se_da_por_fallido()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);
        await cut.InvokeAsync(() => CerrarAsync(cut));

        _creacion.SetException(new TimeoutException("se perdió la respuesta"));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be(
            "Sobre el documento del formulario anterior: No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo.");
        _almacen.Borrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_alta_que_no_se_sabe_si_se_guardo_cierra_recarga_y_no_borra_el_archivo()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);

        _creacion.SetException(new ConfirmacionDeComandoInciertaException(new TimeoutException("se perdió la respuesta")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Be("No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo.");
        aviso.Tono.Should().Be(TonoToast.Error, "se dice igual que cualquier otro guardado sin respuesta");
        cut.FindAll(".drawer-panel").Should().BeEmpty("repetirlo desde aquí podría crear otro Documento con el mismo archivo");
        _recargas.Should().Be(1);
        await cut.InvokeAsync(() => CerrarAsync(cut));
        _almacen.Borrados.Should().BeEmpty("el Documento puede tener ya ese archivo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_alta_sin_confirmar_con_su_formulario_cerrado_no_dice_que_no_se_guardo(bool otroAbierto)
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);
        await cut.InvokeAsync(() => otroAbierto ? cut.Instance.AbrirCrearAsync() : CerrarAsync(cut));

        _creacion.SetException(new ConfirmacionDeComandoInciertaException(new TimeoutException("se perdió la respuesta")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be(
                "Sobre el documento del formulario anterior: No sabemos si el documento se guardó. Compruébalo antes de volver a intentarlo.");
        cut.FindAll(".drawer-panel").Should().HaveCount(otroAbierto ? 1 : 0, "el formulario abierto es de otro Documento");
        _recargas.Should().Be(otroAbierto ? 0 : 1, "recargar la pantalla se llevaría el formulario abierto");
        await cut.InvokeAsync(() => CerrarAsync(cut));
        _recargas.Should().Be(1);
        _almacen.Borrados.Should().BeEmpty("el Documento puede tener ya ese archivo");
    }

    [Fact]
    public async Task Un_guardado_rechazado_no_borra_el_archivo_al_cerrar()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        var guardado = await EmpezarGuardadoConArchivoAsync(cut);
        _creacion.SetResult(Result.Fallo<Guid>(Error.Crear("Documento.Prueba", "No se pudo crear.")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();
        cut.Markup.Should().Contain("No se pudo crear.");

        await cut.InvokeAsync(() => CerrarAsync(cut));

        _almacen.Borrados.Should().BeEmpty("un reintento de la base puede rechazar después de haber confirmado");
    }

    [Fact]
    public async Task Elegir_un_archivo_mientras_se_guarda_avisa_de_que_no_se_adjunta()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await EmpezarGuardadoConArchivoAsync(cut);

        await Task.Run(() => cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(CrearPdf(), "segundo.pdf", contentType: "application/pdf"))).WaitAsync(TimeSpan.FromSeconds(10));

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("Se está guardando el documento. El archivo que acabas de elegir no se ha adjuntado.");
        cut.Find(".zona-soltar-archivo-fila-nombre").TextContent.Should().Be("primero.pdf");
    }

    [Fact]
    public async Task Un_guardado_que_no_llega_a_enviarse_deja_borrar_el_archivo_al_cerrar()
    {
        var cut = Renderizar();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await SubirAsync(cut);
        await cut.InvokeAsync(() => GuardarAsync(cut));

        await cut.InvokeAsync(() => CerrarAsync(cut));

        _almacen.Borrados.Should().Equal("blob-en-guardado");
    }

    private async Task SubirAsync(IRenderedComponent<DrawerGestionDocumento> cut)
    {
        _almacen.GuardadoPendiente.SetResult("blob-en-guardado");
        await Task.Run(() => cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(CrearPdf(), "primero.pdf", contentType: "application/pdf"))).WaitAsync(TimeSpan.FromSeconds(10));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("primero.pdf"), TimeSpan.FromSeconds(10));
    }

    private async Task<Task> EmpezarGuardadoConArchivoAsync(IRenderedComponent<DrawerGestionDocumento> cut)
    {
        await SubirAsync(cut);
        Fijar(cut, "_trabajadorId", Guid.NewGuid().ToString());
        Fijar(cut, "_tipoDocumentoId", Guid.NewGuid().ToString());
        var guardado = cut.InvokeAsync(() => GuardarAsync(cut));
        guardado.IsCompleted.Should().BeFalse("el alta sigue en curso");
        return guardado;
    }

    private static Task GuardarAsync(IRenderedComponent<DrawerGestionDocumento> cut) => Invocar(cut, "GuardarInternoAsync");

    private static Task CerrarAsync(IRenderedComponent<DrawerGestionDocumento> cut) => Invocar(cut, "CerrarDrawerAsync", false);

    private static Task Invocar(IRenderedComponent<DrawerGestionDocumento> cut, string metodo, params object[] argumentos) =>
        (Task)typeof(DrawerGestionDocumento).GetMethod(metodo, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, argumentos)!;

    private static void Fijar(IRenderedComponent<DrawerGestionDocumento> cut, string campo, string valor) =>
        typeof(DrawerGestionDocumento).GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cut.Instance, valor);

    /// <summary>
    /// Revisión Codex (ronda 2): el aviso se pinta después de los demás diálogos del drawer.
    /// Con el mismo z-index, el último del DOM queda encima; si el aviso fuera antes, la
    /// pregunta quedaría detrás del diálogo de vigencia anterior y la salida se bloquearía
    /// sin ofrecer sus botones.
    /// </summary>
    [Fact]
    public async Task El_aviso_queda_encima_de_otro_dialogo_abierto()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        await cut.Find(".drawer-panel textarea").InputAsync(new ChangeEventArgs { Value = "Pendiente de sello" });
        await cut.InvokeAsync(() =>
        {
            var dialogo = typeof(DrawerGestionDocumento).GetField("_confirmarVigenciaAnteriorVisible", BindingFlags.Instance | BindingFlags.NonPublic);
            dialogo.Should().NotBeNull("el test necesita abrir el diálogo de vigencia anterior");
            dialogo!.SetValue(cut.Instance, true);
        });
        cut.Render();

        await cut.InvokeAsync(() => navegacion.NavigateTo("/trabajadores"));

        var dialogos = cut.FindAll(".modal-contenido");
        dialogos.Should().HaveCount(2, "el diálogo de vigencia y el aviso de salida conviven");
        dialogos.Last().TextContent.Should().Contain("¿Salir sin guardar?", "el aviso tiene que ser el último del DOM para quedar encima");
    }
}
