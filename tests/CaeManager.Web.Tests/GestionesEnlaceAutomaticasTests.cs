using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Gestiones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Gestiones.Pages;
using CaeManager.Web.Services.Autorizacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Gestiones», en el menú, es la única entrada navegable a las Gestiones automáticas (lista por pasos): la
/// cabecera la enlaza, también cuando la lista de Gestiones está vacía.
/// </summary>
public class GestionesEnlaceAutomaticasTests : BunitContext
{
    public GestionesEnlaceAutomaticasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    public void La_cabecera_de_Gestiones_enlaza_las_Gestiones_automaticas(string rol)
    {
        this.ConRolDeEscritura(rol);
        Services.AddScoped<IMediator>(_ => new MediatorSinGestiones());
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();

        var cut = Render<Gestiones>();

        var enlace = cut.Find("header.cabecera-pagina [data-enlace-automaticas]");
        enlace.TagName.Should().Be("A");
        enlace.GetAttribute("href").Should().Be("gestiones/automaticas");
        enlace.TextContent.Trim().Should().Be("Ver Gestiones automáticas");
    }

    [Fact]
    public void Quien_abre_Gestiones_puede_abrir_el_destino_del_enlace()
    {
        static (string? Roles, bool Outbound) Puerta(Type pagina) =>
            (pagina.GetCustomAttribute<AuthorizeAttribute>()!.Roles,
             pagina.IsDefined(typeof(PaginaDeOutboundAttribute), inherit: false));

        Puerta(typeof(GestionesAutomaticas)).Should().Be(Puerta(typeof(Gestiones)));
    }

    private sealed class MediatorSinGestiones : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerGestionesQuery q => new ResultadoPaginado<GestionListaDto>([], 0, q.Pagina, q.TamanoPagina),
                ObtenerClientesAutorizadosQuery => (IReadOnlyList<ClienteAutorizadoDto>)[],
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            }));

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
