using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Common;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.HerramientasPdf.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

public sealed class LecturaHerramientasPdfTests : BunitContext
{
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(15);
    private readonly Mediador _mediador = new();
    private readonly PresupuestoMemoriaDocumentos _presupuesto = new(
        Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    public LecturaHerramientasPdfTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        AddAuthorization().SetAuthorized("prueba").SetRoles("GestorCae");
        var usuario = new UsuarioDePrueba();
        Services.AddScoped<ICurrentUserService>(_ => usuario);
        Services.AddScoped<ITenantActual>(_ => usuario);
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<IDisponibilidadHerramientasPdf>(new Disponible());
        Services.AddSingleton<IRasterizadorPaginasPdfService>(new SinVistaPrevia());
        Services.AddSingleton<IAlertaOperativa, AlertaOperativaInerte>();
        Services.AddLogging();
        Services.AddLocalization();
        Services.TryAddSingleton(TimeProvider.System);
        Services.AddSingleton(_ => new CuotaSubidaMasiva(Options.Create(new OpcionesSubidaMasiva
        {
            DirectorioTemporal = Path.Combine(Path.GetTempPath(), "talveg-lectura-pdf-tests")
        })));
        Services.AddSingleton<IPresupuestoMemoriaDocumentos>(_presupuesto);
    }

    [Fact]
    public async Task Dividir_avisa_si_se_interrumpe_la_lectura_y_permite_volver_a_subir_el_pdf()
    {
        var cut = Render<DividirPdf>();

        await SubirAsync(cut, new Archivo("original.pdf", interrumpir: true));

        cut.Find(".aviso-error[role=alert]").TextContent.Should().Contain("No hemos podido leer este PDF");
        cut.Find("input[type=file]").HasAttribute("disabled").Should().BeFalse();
        await SubirAsync(cut, new Archivo("original.pdf"));

        cut.FindAll(".aviso-error").Should().BeEmpty();
        cut.FindAll(".detectado li").Should().ContainSingle();
    }

    [Fact]
    public async Task Unir_conserva_los_pdf_anteriores_continua_el_lote_y_admite_reintentar_solo_el_fallido()
    {
        var cut = Render<UnirPdf>();
        string[] Nombres() => cut.FindAll("ol.lista-unir li .nombre-unir strong")
            .Select(e => e.TextContent.Trim()).ToArray();

        await SubirAsync(cut, new Archivo("primero.pdf"), new Archivo("segundo.pdf", interrumpir: true),
            new Archivo("tercero.pdf"));

        cut.Find(".aviso-error[role=alert]").TextContent.Should().Contain("No hemos podido leer segundo.pdf");
        Nombres().Should().Equal("primero.pdf", "tercero.pdf");
        cut.Find("input[type=file]").HasAttribute("disabled").Should().BeFalse();
        await SubirAsync(cut, new Archivo("segundo.pdf"));

        cut.FindAll(".aviso-error").Should().BeEmpty();
        Nombres().Should().Equal("primero.pdf", "tercero.pdf", "segundo.pdf");
    }

    [Fact]
    public async Task Unir_no_continua_el_lote_si_la_lectura_falla_despues_de_cerrar_la_pantalla()
    {
        var cut = Render<UnirPdf>();
        var lectura = new Pausa();
        var segundo = new Archivo("segundo.pdf");
        var carga = SubirAsync(cut, new Archivo("primero.pdf", interrumpir: true, pausa: lectura), segundo);
        await lectura.Iniciada.Task.WaitAsync(Plazo);

        await CierreDePagina.CerrarPaginaAsync(cut, this);
        lectura.Soltar.SetResult();

        await carga.WaitAsync(Plazo);
        segundo.TamanoConsultado.Should().BeFalse();
        segundo.Abierto.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dividir_descarta_la_preparacion_si_ya_se_eligio_otra_Empresa(bool falloDeLectura)
    {
        var consulta = _mediador.ConsultaRetenida = new Pausa();
        var cut = Render<DividirPdf>();
        cut.Find("select").Change(_mediador.EmpresaA.ToString());
        var carga = SubirAsync(cut, new Archivo("original.pdf"));
        await consulta.Iniciada.Task.WaitAsync(Plazo);

        cut.Find("select").Change(_mediador.EmpresaB.ToString());
        if (falloDeLectura)
            consulta.Soltar.SetException(new IOException("Lectura interrumpida tras guardar el temporal."));
        else
            consulta.Soltar.SetResult();
        await carga.WaitAsync(Plazo);

        cut.Find(".cabecera-dividir strong").TextContent.Should().Be("Empresa B");
        cut.FindAll(".detectado li").Should().BeEmpty();
        cut.FindAll(".aviso-error[role=alert]").Should().BeEmpty();
        Services.GetRequiredService<CuotaSubidaMasiva>().ReservadoGlobal.Should().Be(0);
        _presupuesto.Reservado.Should().Be(0);
        cut.Find("input[type=file]").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unir_libera_la_subida_si_un_Documento_ocupa_la_plaza_20_durante_la_inspeccion(bool falloDeLectura)
    {
        var cut = Render<UnirPdf>();
        await SubirAsync(cut, Enumerable.Range(1, 19).Select(i => new Archivo($"{i}.pdf")).ToArray());
        await cut.Find(".acciones-origen button").ClickAsync(new MouseEventArgs());
        var cuota = Services.GetRequiredService<CuotaSubidaMasiva>();
        var reservado = cuota.ReservadoGlobal;
        var inspeccion = _mediador.ConsultaRetenida = new Pausa();
        var carga = SubirAsync(cut, new Archivo("ultimo.pdf"), new Archivo("siguiente.pdf"));
        await inspeccion.Iniciada.Task.WaitAsync(Plazo);

        cuota.ReservadoGlobal.Should().BeGreaterThan(reservado);
        await cut.Find(".documentos-unir li button").ClickAsync(new MouseEventArgs());
        if (falloDeLectura)
            inspeccion.Soltar.SetException(new IOException("Lectura interrumpida."));
        else
            inspeccion.Soltar.SetResult();
        await carga.WaitAsync(Plazo);

        cut.FindAll("ol.lista-unir li .nombre-unir strong").Select(e => e.TextContent.Trim())
            .Should().Equal(Enumerable.Range(1, 19).Select(i => $"{i}.pdf").Append("Seguro"));
        const string maximo = "Se pueden unir como máximo 20 PDF a la vez.";
        var aviso = cut.Find(".aviso-error[role=alert]").TextContent.Trim();
        if (falloDeLectura)
            aviso.Should().Contain("ultimo.pdf").And.EndWith(maximo, "el rechazo de un archivo no calla que los siguientes no caben");
        else
            aviso.Should().Be(maximo);
        cuota.ReservadoGlobal.Should().Be(reservado);
        _presupuesto.Reservado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unir_ignora_los_Documentos_y_errores_si_se_retiro_la_Empresa(bool fallo)
    {
        var consulta = _mediador.ConsultaRetenida = new Pausa();
        _mediador.FalloDocumentos = fallo;
        var cut = Render<UnirPdf>();
        cut.Find("select").Change(_mediador.EmpresaA.ToString());
        var carga = cut.Find(".acciones-origen button").ClickAsync(new MouseEventArgs());
        await consulta.Iniciada.Task.WaitAsync(Plazo);

        cut.Find("select").Change(string.Empty);
        var seguiaCargando = cut.FindAll(".documentos-unir [role=status]").Any();
        consulta.Soltar.SetResult();
        await carga.WaitAsync(Plazo);

        seguiaCargando.Should().BeFalse();
        cut.FindAll(".documentos-unir li, .documentos-unir button, .aviso-error").Should().BeEmpty();
    }

    [Fact]
    public async Task Dividir_no_sobrescribe_la_vista_grande_con_la_del_PDF_anterior()
    {
        var vistas = new VistaGrandeRetenida();
        Services.AddSingleton<IRasterizadorPaginasPdfService>(vistas);
        var cut = Render<DividirPdf>();
        const string segunda = "data:image/png;base64,Ag==";
        try
        {
            await SubirAsync(cut, new Archivo("primero.pdf"));
            cut.Find(".hoja-pdf").Click();
            await vistas.Primera.Iniciada.Task.WaitAsync(Plazo);
            cut.Find(".modal-cerrar").Click();
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cambiar el PDF").Click();
            await SubirAsync(cut, new Archivo("segundo.pdf"));
            cut.Find(".hoja-pdf").Click();
            cut.WaitForAssertion(() => cut.Find(".pagina-ampliada").GetAttribute("src").Should().Be(segunda), Plazo);
        }
        finally
        {
            vistas.Primera.Soltar.SetResult();
        }

        // La reserva se devuelve después de decidir si se publica la imagen, incluso sin repintado.
        using var limite = new CancellationTokenSource(Plazo);
        while (_presupuesto.Reservado > 0)
            await Task.Delay(20, limite.Token);
        cut.Render();
        cut.Find(".pagina-ampliada").GetAttribute("src").Should().Be(segunda);
    }

    private static Task SubirAsync<T>(IRenderedComponent<T> cut, params IBrowserFile[] archivos) where T : class, IComponent =>
        cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs(archivos)));

    private sealed class Pausa
    {
        public TaskCompletionSource Iniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EsperarAsync()
        {
            Iniciada.SetResult();
            return Soltar.Task.WaitAsync(Plazo);
        }
    }

    private sealed class Archivo(string nombre, bool interrumpir = false, Pausa? pausa = null) : IBrowserFile
    {
        private static readonly byte[] Contenido = "%PDF-1.4 x"u8.ToArray();
        public string Name => nombre;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public bool TamanoConsultado { get; private set; }
        public long Size
        {
            get
            {
                TamanoConsultado = true;
                return Contenido.Length;
            }
        }
        public string ContentType => "application/pdf";
        public bool Abierto { get; private set; }
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            Abierto = true;
            return interrumpir ? new LecturaInterrumpida(Contenido, pausa) : new MemoryStream(Contenido);
        }
    }

    private sealed class LecturaInterrumpida(byte[] contenido, Pausa? pausa) : MemoryStream(contenido)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return await base.ReadAsync(buffer[..5], cancellationToken);
            if (pausa is not null)
                await pausa.EsperarAsync();
            throw new IOException("Lectura interrumpida en la prueba.");
        }
    }

    private sealed class UsuarioDePrueba : ICurrentUserService, ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(TenantId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class Disponible : IDisponibilidadHerramientasPdf
    {
        public ValueTask<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class SinVistaPrevia : IRasterizadorPaginasPdfService
    {
        public Result<byte[]> RasterizarPagina(byte[] contenidoPdf, int indicePagina, CancellationToken cancellationToken = default) =>
            Result.Fallo<byte[]>(Error.Crear("Prueba.SinVista", "Sin vista previa en esta prueba."));
    }

    private sealed class VistaGrandeRetenida : IRasterizadorPaginasPdfService
    {
        public Pausa Primera { get; } = new();
        private int _numero;

        public Result<byte[]> RasterizarPagina(byte[] contenidoPdf, int indicePagina, CancellationToken cancellationToken = default) =>
            Result.Fallo<byte[]>(Error.Crear("Prueba.SinVista", "Sin miniatura en esta prueba."));

        public Result<byte[]> RasterizarMiniatura(byte[] contenidoPdf, int indicePagina, int anchoPixeles, CancellationToken cancellationToken = default)
        {
            if (anchoPixeles <= 400)
                return RasterizarPagina(contenidoPdf, indicePagina, cancellationToken);
            var numero = Interlocked.Increment(ref _numero);
            // Una rasterización en curso puede terminar aunque se haya cancelado su token.
            if (numero == 1)
                Primera.EsperarAsync().GetAwaiter().GetResult();
            return Result.Exito(new byte[] { (byte)numero });
        }
    }

    private sealed class Mediador : IMediator
    {
        public Guid EmpresaA { get; } = Guid.NewGuid();
        public Guid EmpresaB { get; } = Guid.NewGuid();
        public Pausa? ConsultaRetenida { get; set; }
        public bool FalloDocumentos { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (ConsultaRetenida is { } pausa && request is PrepararDivisionPdfQuery or ListarDocumentosParaUnirQuery or PrepararUnionPdfQuery)
                await pausa.EsperarAsync();

            object respuesta = request switch
            {
                ObtenerClientesAutorizadosQuery => Array.Empty<ClienteAutorizadoDto>(),
                ObtenerEmpresasParaSelectorQuery when ConsultaRetenida is not null =>
                    new[] { new EmpresaSelectorDto(EmpresaA, "Empresa A"), new EmpresaSelectorDto(EmpresaB, "Empresa B") },
                ObtenerEmpresasParaSelectorQuery => new[] { new EmpresaSelectorDto(EmpresaA, "Empresa A") },
                ListarDocumentosParaUnirQuery when FalloDocumentos =>
                    Result.Fallo<DocumentosParaUnirDto>(Error.Crear("Prueba.Lista", "No se pudo consultar la lista.")),
                ListarDocumentosParaUnirQuery => Result.Exito(new DocumentosParaUnirDto(
                    [new DocumentoParaUnirDto(Guid.NewGuid(), "Seguro", null, new DateOnly(2026, 1, 15), null)], false)),
                PrepararUnionPdfQuery => Result.Exito(new InfoPdfParaUnir(1, false)),
                PrepararDivisionPdfQuery => Result.Exito(new PreparacionDivisionPdf(1, false, false,
                    [new TramoDetectado(1, 1, null, null, null, null, null, MotivoDeteccion.SinTexto, null)],
                    new CatalogoDivisionPdf(new EmpresaDivisionPdf(EmpresaA, "Empresa A", null), [], [], [], []))),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return (TResponse)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
