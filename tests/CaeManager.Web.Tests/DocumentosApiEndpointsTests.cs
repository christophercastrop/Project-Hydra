using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Web.Api.V1;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// <c>GET /api/v1/documentos</c> y su detalle, ejecutados: con cualquier clave piden solo los Documentos generales, porque la respuesta no
/// dice para quién se hizo uno específico. Lo que devuelve esa petición lo fija <c>DocumentosEspecificosTests</c>.
/// </summary>
public class DocumentosApiEndpointsTests
{
    [Theory]
    [InlineData(ApiKeyAuthenticationSchemeOptions.NombreEsquema)]
    [InlineData(ClaveIntegracionAuthenticationSchemeOptions.NombreEsquema)]
    public async Task El_listado_y_el_detalle_piden_solo_los_generales_con_cualquier_clave(string esquema)
    {
        var mediador = new MediadorQueAnota();
        var id = Guid.NewGuid();

        (await LlamarAsync(mediador, "/documentos", esquema)).Should().Be(StatusCodes.Status200OK);
        (await LlamarAsync(mediador, "/documentos/{id:guid}", esquema, id)).Should().Be(StatusCodes.Status404NotFound);

        mediador.Recibidas.Should().HaveCount(2);
        mediador.Recibidas[0].Should().BeOfType<ObtenerDocumentosQuery>().Which.SoloGenerales.Should().BeTrue();
        var detalle = mediador.Recibidas[1].Should().BeOfType<ObtenerDocumentoPorIdQuery>().Subject;
        detalle.Id.Should().Be(id);
        detalle.SoloGenerales.Should().BeTrue();
    }

    private static async Task<int> LlamarAsync(IMediator mediador, string ruta, string esquema, Guid? id = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(mediador);
        await using var app = builder.Build();
        app.MapDocumentosApiEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == ruta);

        using var ambito = app.Services.CreateScope();
        var contexto = new DefaultHttpContext
        {
            RequestServices = ambito.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "clave")], esquema)),
        };
        if (id is not null)
            contexto.Request.RouteValues["id"] = id.ToString();
        contexto.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(contexto);
        return contexto.Response.StatusCode;
    }

    private sealed class MediadorQueAnota : IMediator
    {
        public List<object> Recibidas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidas.Add(request);
            object? respuesta = request is ObtenerDocumentosQuery ? new ResultadoPaginado<DocumentoListaDto>([], 0, 1, 20) : null;
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
