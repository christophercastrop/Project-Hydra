using System.Text;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Web.Features.Inbound.TenantTec;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// El PDF de la Información del Centro para el visor del Tenant TEC (B-29 PR 4): sirve la versión exacta de la ruta por la
/// consulta ya autorizada, en línea, con <c>nosniff</c> y solo incrustable en el mismo origen. La autorización la deciden la
/// consulta y la base (<c>InformacionCentroBajoRuntimeTests</c>); aquí, la forma de la respuesta.
/// </summary>
public class InformacionCentroTecEndpointsTests
{
    private static readonly Guid VersionId = Guid.Parse("0199c0de-0000-7000-8000-000000000042");
    private const string Contenido = "%PDF-1.4 visor";

    [Fact]
    public async Task Sirve_el_PDF_de_la_version_pedida_en_linea_sin_sniffing_y_solo_en_el_mismo_origen()
    {
        var sender = new SenderFalso(() => new ArchivoInformacionCentroDescargado(
            new MemoryStream(Encoding.UTF8.GetBytes(Contenido)), "Normas de seguridad.pdf", "application/pdf"));

        var contexto = await ServirAsync(sender);

        sender.Pedidas.Should().Equal(VersionId);
        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        contexto.Response.ContentType.Should().Be("application/pdf");
        Encoding.UTF8.GetString(((MemoryStream)contexto.Response.Body).ToArray()).Should().Be(Contenido);
        var disposicion = contexto.Response.Headers.ContentDisposition.ToString();
        disposicion.Should().StartWith("inline").And.Contain("Normas de seguridad.pdf").And.NotContainEquivalentOf("attachment");
        contexto.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        contexto.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN");
        contexto.Response.Headers.ContentSecurityPolicy.ToString().Should().EndWith("; frame-ancestors 'self'");
    }

    [Fact]
    public async Task Sin_archivo_responde_404_sin_cuerpo_ni_cabecera_de_descarga()
    {
        var sender = new SenderFalso(() => null);

        var contexto = await ServirAsync(sender);

        // El control: la consulta sí se hizo con la versión de la ruta.
        sender.Pedidas.Should().Equal(VersionId);
        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ((MemoryStream)contexto.Response.Body).Length.Should().Be(0);
        contexto.Response.Headers.ContentDisposition.ToString().Should().BeEmpty();
    }

    [Fact]
    public void La_ruta_lleva_el_VersionId_en_el_unico_literal_de_la_plantilla()
    {
        InformacionCentroTecEndpoints.Ruta(VersionId).Should()
            .Be("/inbound/informacion-centro-tec/versiones/0199c0de-0000-7000-8000-000000000042/archivo");
    }

    private static async Task<DefaultHttpContext> ServirAsync(SenderFalso sender)
    {
        // Los ejecutores de los resultados piden un ILogger al contenedor de la petición.
        var contexto = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        contexto.Response.Body = new MemoryStream();
        var resultado = await InformacionCentroTecEndpoints.ServirAsync(
            VersionId, contexto, sender, NullLoggerFactory.Instance, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);
        return contexto;
    }

    private sealed class SenderFalso(Func<ArchivoInformacionCentroDescargado?> respuesta) : ISender
    {
        public List<Guid> Pedidas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not DescargarInformacionCentroTecQuery consulta)
                throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}.");
            Pedidas.Add(consulta.VersionId);
            return Task.FromResult((TResponse)(object)respuesta()!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
