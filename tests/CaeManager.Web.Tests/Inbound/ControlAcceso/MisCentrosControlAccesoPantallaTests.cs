using Bunit;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Web.Features.Inbound.ControlAcceso.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Mis Centros» de quien opera la portería: lista con la fila pulsable, y cada Centro lleva a su portería.</summary>
public class MisCentrosControlAccesoPantallaTests : BunitContext
{
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    [Fact]
    public async Task La_fila_y_el_nombre_llevan_a_la_porteria_del_Centro()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator, MediadorDeCentros>();

        var cut = Render<MisCentrosControlAcceso>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));

        cut.Find("[data-pieza=mis-centros] tbody tr a").GetAttribute("href").Should().Be($"/inbound/porteria/{CentroId}");
        var abrir = cut.Find(".mis-centros-accion a");
        abrir.GetAttribute("href").Should().Be($"/inbound/porteria/{CentroId}");
        abrir.TextContent.Trim().Should().Be("Abrir portería");
        abrir.GetAttribute("aria-label").Should().Be("Abrir portería de Planta Zaragoza Norte");
        cut.Find("table.tabla-apilada-movil").GetAttribute("data-pieza").Should().Be("mis-centros");
        await cut.Find($"tr[data-centro='{CentroId}']").ClickAsync(new());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/porteria/{CentroId}");
    }

    private sealed class MediadorDeCentros : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return request is ObtenerMisCentrosDeControlAccesoQuery
                ? (TResponse)(object)(IReadOnlyList<CentroDeControlAccesoDto>)[new(CentroId, "Planta Zaragoza Norte")]
                : throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
