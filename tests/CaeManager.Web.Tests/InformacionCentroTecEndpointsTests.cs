using System.Text;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Web.Features.Inbound.TenantTec;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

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

    /// <summary>
    /// Sin <c>WebApplicationFactory</c> ni <c>TestHost</c> en el repositorio, la propiedad se fija en la característica que el
    /// middleware de páginas de estado de <c>Program.cs</c> consulta: con el rechazo desactivada, ese middleware no escribe el HTML
    /// de la aplicación sobre el 404 del visor. Límite: no se ejecuta el middleware, solo se comprueba que el endpoint lo apaga.
    /// </summary>
    [Fact]
    public async Task El_rechazo_apaga_las_paginas_de_estado_y_sigue_siendo_incrustable()
    {
        var paginas = new PaginasDeEstadoFalsas { Enabled = true };

        var contexto = await ServirAsync(new SenderFalso(() => null), paginas);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        paginas.Enabled.Should().BeFalse("el visor queda en blanco, sin la página de error de la aplicación");
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN");
        ((MemoryStream)contexto.Response.Body).Length.Should().Be(0);
    }

    [Fact]
    public Task Sin_privilegio_de_lectura_responde_403_sin_exponer_el_archivo() =>
        ComprobarErrorDelVisorAsync(new PostgresException("sin privilegio", "ERROR", "ERROR", "42501"),
            StatusCodes.Status403Forbidden);

    [Fact]
    public Task Al_agotarse_el_tiempo_de_lectura_responde_503_sin_exponer_el_archivo() =>
        ComprobarErrorDelVisorAsync(new TimeoutException(), StatusCodes.Status503ServiceUnavailable);

    private static async Task ComprobarErrorDelVisorAsync(Exception error, int estadoEsperado)
    {
        var sender = new SenderFalso(() => throw error);
        var paginas = new PaginasDeEstadoFalsas { Enabled = true };

        var contexto = await ServirAsync(sender, paginas);

        sender.Pedidas.Should().Equal(VersionId);
        contexto.Response.StatusCode.Should().Be(estadoEsperado);
        ((MemoryStream)contexto.Response.Body).Length.Should().Be(0);
        contexto.Response.Headers.ContainsKey("Content-Disposition").Should().BeFalse();
        paginas.Enabled.Should().BeFalse();
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN");
    }

    [Fact]
    public void La_ruta_lleva_el_VersionId_en_el_unico_literal_de_la_plantilla()
    {
        InformacionCentroTecEndpoints.Ruta(VersionId).Should()
            .Be("/inbound/informacion-centro-tec/versiones/0199c0de-0000-7000-8000-000000000042/archivo");
    }

    private static async Task<DefaultHttpContext> ServirAsync(SenderFalso sender, PaginasDeEstadoFalsas? paginas = null)
    {
        // Los ejecutores de los resultados piden un ILogger al contenedor de la petición.
        var contexto = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        contexto.Response.Body = new MemoryStream();
        if (paginas is not null)
            contexto.Features.Set<IStatusCodePagesFeature>(paginas);
        var resultado = await InformacionCentroTecEndpoints.ServirAsync(
            VersionId, contexto, sender, NullLoggerFactory.Instance, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);
        return contexto;
    }

    private sealed class PaginasDeEstadoFalsas : IStatusCodePagesFeature
    {
        public bool Enabled { get; set; }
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
