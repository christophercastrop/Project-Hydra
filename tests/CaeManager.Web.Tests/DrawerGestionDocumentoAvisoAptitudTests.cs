using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// El cajón de alta y renovación de un Documento muestra el aviso del certificado de aptitud cuando el tipo lo es, antes del
/// campo del archivo, y con ningún otro tipo.
/// </summary>
public class DrawerGestionDocumentoAvisoAptitudTests : BunitContext
{
    private const string Aviso = ".aviso-certificado-aptitud";
    private static readonly Guid TipoAptitud = Guid.NewGuid();
    private static readonly Guid TipoOtro = Guid.NewGuid();

    private readonly MediatorDeLectura _mediator = new();

    public DrawerGestionDocumentoAvisoAptitudTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediator);
        Services.AddScoped<ToastService>();
        Services.AddScoped<IFileStorageService, AlmacenQueNadieDebeTocar>();
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
    }

    private static TipoDocumentoListaDto Tipo(Guid id, string nombre, bool aptitud) =>
        new(id, nombre, 12, true, 1, AmbitoAplicacion.Trabajador, default, default,
            null, null, null, null, false, false, false, default, [], SoloConclusionAptitud: aptitud);

    [Fact]
    public async Task En_el_alta_el_aviso_sigue_al_tipo_elegido()
    {
        var cut = Render<DrawerGestionDocumento>();
        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());
        cut.FindAll(Aviso).Should().BeEmpty("todavía no hay tipo elegido");

        await ElegirTipoAsync(cut, TipoOtro);
        cut.FindAll(Aviso).Should().BeEmpty();

        await ElegirTipoAsync(cut, TipoAptitud);
        cut.Find(Aviso).TextContent.Trim().Should().Be(
            "Sube solo el certificado de aptitud, nunca el informe médico ni los resultados de las pruebas. Son datos de salud y el sistema " +
            "no comprueba si el archivo los contiene: se guarda todo lo que subas, y las empresas autorizadas podrán consultarlo, " +
            "descargarlo y quedarse una copia al validarlo.");
        cut.Markup.IndexOf("aviso-certificado-aptitud", StringComparison.Ordinal).Should()
            .BeLessThan(cut.Markup.IndexOf("gestion-documento-archivo", StringComparison.Ordinal), "se lee antes de elegir el archivo");

        await ElegirTipoAsync(cut, TipoOtro);
        cut.FindAll(Aviso).Should().BeEmpty("al cambiar de tipo deja de aplicarse");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Al_renovar_el_aviso_depende_del_tipo_del_documento(bool aptitud, int avisos)
    {
        var id = Guid.NewGuid();
        _mediator.Detalle = Detalle(id, aptitud);
        var cut = Render<DrawerGestionDocumento>();

        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(id));

        cut.FindAll("#gestion-documento-tipo").Should().ContainSingle("el formulario de renovación está abierto");
        cut.FindAll(Aviso).Should().HaveCount(avisos);
    }

    [Fact]
    public async Task Un_alta_abierta_despues_de_renovar_un_certificado_no_hereda_el_aviso()
    {
        var id = Guid.NewGuid();
        _mediator.Detalle = Detalle(id, aptitud: true);
        var cut = Render<DrawerGestionDocumento>();
        await cut.InvokeAsync(() => cut.Instance.AbrirEditarAsync(id));
        cut.FindAll(Aviso).Should().ContainSingle();

        await cut.InvokeAsync(() => cut.Instance.AbrirCrearAsync());

        cut.FindAll(Aviso).Should().BeEmpty();
    }

    [Fact]
    public void El_aviso_en_catalan_dice_lo_mismo()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            Render<AvisoCertificadoAptitud>().Find(Aviso).TextContent.Trim().Should().Be(
                "Puja només el certificat d'aptitud, mai l'informe mèdic ni els resultats de les proves. Són dades de salut i el sistema " +
                "no comprova si el fitxer en conté: es desa tot el que pugis, i les empreses autoritzades podran consultar-ho, " +
                "descarregar-ho i quedar-se'n una còpia en validar-ho.");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private static Task ElegirTipoAsync(IRenderedComponent<DrawerGestionDocumento> cut, Guid tipo) =>
        cut.InvokeAsync(() => cut.FindComponent<SelectorTipoDocumento>().Instance.ValorChanged.InvokeAsync(tipo.ToString()));

    private static DocumentoDetalleDto Detalle(Guid id, bool aptitud) =>
        new(id, AmbitoAplicacion.Trabajador, "Ana Prueba", aptitud ? "Certificado de aptitud médica" : "Formación en prevención",
            true, new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1), EstadoVigenciaDocumento.VenceEnFecha, "archivo", null,
            null, null, null, null, Guid.NewGuid(), default, null, TipoDocumentoSoloConclusionAptitud: aptitud);

    private sealed class MediatorDeLectura : IMediator
    {
        public DocumentoDetalleDto? Detalle { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta = request switch
            {
                ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)[],
                ObtenerTiposDocumentoQuery => (IReadOnlyList<TipoDocumentoListaDto>)
                [
                    Tipo(TipoAptitud, "Certificado de aptitud médica", aptitud: true),
                    Tipo(TipoOtro, "Formación en prevención", aptitud: false),
                ],
                ObtenerDocumentoPorIdQuery => Detalle,
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            };
            return Task.FromResult((TResponse)respuesta!);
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

    private sealed class AlmacenQueNadieDebeTocar : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
