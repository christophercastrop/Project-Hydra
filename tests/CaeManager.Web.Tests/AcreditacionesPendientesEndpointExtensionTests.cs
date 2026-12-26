using System.Text.Json;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Extension;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El endpoint de la extensión es el único consumidor que pide la lista sin rechazos vigentes: si dejara de
/// pasar <c>SoloSubiblesExtension</c>, la extensión volvería a ofrecer una acreditación Rechazada que el
/// servidor después se niega a marcar como subida. La política de autorización se sustituye por una que
/// siempre pasa: aquí solo se comprueba qué consulta se envía, no quién puede pedirla.
/// </summary>
public class AcreditacionesPendientesEndpointExtensionTests
{
    [Fact]
    public async Task El_endpoint_de_la_extension_pide_la_lista_sin_rechazos_vigentes()
    {
        var mediador = new MediadorQueRegistra();
        await PedirListaAsync(mediador);

        mediador.Consulta.Should().NotBeNull();
        mediador.Consulta!.SoloSubiblesExtension.Should().BeTrue();
        // Sin los dominios (y los Proveedores que los comparten) la extensión no puede filtrar por
        // Plataforma CAE ni preguntar en un empate: no es un detalle opcional de la respuesta.
        mediador.Consulta!.IncluirDominios.Should().BeTrue();
    }

    [Fact]
    public async Task Cada_fila_dice_su_Centro_y_el_canal_solo_si_el_Centro_repite_documento()
    {
        Guid documento = Guid.NewGuid(), norte = Guid.NewGuid(), sur = Guid.NewGuid();
        AcreditacionDrillDownDto Fila(Guid centro, string nombre, string canal) => new(
            Guid.NewGuid(), documento, "Trabajador inventado", "Certificado", EstadoAcreditacion.PendienteDeSubir, null,
            CentroId: centro, CentroNombre: nombre, CanalNombre: canal);
        var mediador = new MediadorQueRegistra
        {
            Respuesta =
            [
                new(Guid.NewGuid(), "Plataforma CAE", "plataforma", [new(Guid.NewGuid(), "Cliente empresarial inventado",
                    [Fila(norte, "Planta Norte", "General"), Fila(sur, "Planta Sur", "General"), Fila(sur, "Planta Sur", "Obras")])]),
            ],
        };

        using var json = JsonDocument.Parse(await PedirListaAsync(mediador));

        json.RootElement[0].GetProperty("clientes")[0].GetProperty("documentos").EnumerateArray()
            .Select(d => (d.GetProperty("centroNombre").GetString(), d.GetProperty("canalNombre").GetString()))
            .Should().Equal(("Planta Norte", null), ("Planta Sur", "General"), ("Planta Sur", "Obras"));
    }

    private static async Task<string> PedirListaAsync(MediadorQueRegistra mediador)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IMediator>(mediador);
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(o => o.AddPolicy(Policies.SesionOExtension, p => p.RequireAssertion(_ => true)));
        await using var app = builder.Build();
        app.UseAuthorization();
        app.MapAcreditacionesPendientesEndpoints();
        await app.StartAsync();
        try
        {
            var direccion = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var cliente = new HttpClient { BaseAddress = new Uri(direccion) };
            var respuesta = await cliente.GetAsync("/extension/acreditaciones-pendientes");

            ((int)respuesta.StatusCode).Should().Be(200);
            return await respuesta.Content.ReadAsStringAsync();
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class MediadorQueRegistra : IMediator
    {
        public ObtenerAcreditacionesPorProveedorQuery? Consulta { get; private set; }
        public IReadOnlyList<ProveedorAcreditacionesDto> Respuesta { get; init; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Consulta = request as ObtenerAcreditacionesPorProveedorQuery;
            return Task.FromResult((TResponse)(object)Respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
