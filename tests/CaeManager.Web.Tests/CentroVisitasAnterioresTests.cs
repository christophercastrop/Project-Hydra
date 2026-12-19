using Bunit;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class CentroVisitasAnterioresTests : BunitContext
{
    public CentroVisitasAnterioresTests()
    {
        Services.AddLocalization();
        Services.Configure<ComunicacionesOptions>(o => o.Activo = true);
    }

    [Fact]
    public void Muestra_fechas_como_texto_nombres_y_enlace_a_visita_360()
    {
        var visita = Guid.NewGuid();
        Services.AddSingleton<IMediator>(new MediadorFalso([
            new(visita, new(2026, 10, 1), new(2026, 10, 2), false, true, ["Ana Pérez"])]));

        var componente = Render<CentroVisitasAnteriores>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        componente.Markup.Should().Contain("01/10/2026").And.Contain("02/10/2026").And.Contain("Ana Pérez");
        componente.Find($"a[href='/visitas/{visita}']").Should().NotBeNull();
        componente.Markup.Should().NotContain("Gestionada por").And.NotContain("fueron");
    }

    [Fact]
    public void Enlaza_la_conversacion_de_origen_solo_en_la_visita_que_la_trae()
    {
        var conversacion = Guid.NewGuid();
        Services.AddSingleton<IMediator>(new MediadorFalso([
            new(Guid.NewGuid(), new(2026, 10, 1), new(2026, 10, 2), false, true, [], conversacion),
            new(Guid.NewGuid(), new(2026, 9, 1), new(2026, 9, 2), false, true, [])]));

        var componente = Render<CentroVisitasAnteriores>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        var enlace = componente.FindAll("a[href^='/comunicaciones']").Should().ContainSingle().Subject;
        enlace.GetAttribute("href").Should().Be($"/comunicaciones?conversacion={conversacion}");
        enlace.TextContent.Should().Be("Abrir conversación");
        enlace.GetAttribute("aria-label").Should().Be("Abrir conversación de la visita 01/10/2026 – 02/10/2026");
    }

    [Fact]
    public void Con_Comunicaciones_apagado_no_ofrece_un_enlace_que_acaba_en_no_encontrado()
    {
        Services.Configure<ComunicacionesOptions>(o => o.Activo = false);
        Services.AddSingleton<IMediator>(new MediadorFalso([
            new(Guid.NewGuid(), new(2026, 10, 1), new(2026, 10, 2), false, true, [], Guid.NewGuid())]));

        var componente = Render<CentroVisitasAnteriores>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        componente.Markup.Should().Contain("01/10/2026");
        componente.FindAll("a[href^='/comunicaciones']").Should().BeEmpty();
    }

    [Fact]
    public void Sin_datos_muestra_vacio()
    {
        Services.AddSingleton<IMediator>(new MediadorFalso([]));
        var componente = Render<CentroVisitasAnteriores>(p => p.Add(x => x.CentroId, Guid.NewGuid()));
        componente.Markup.Should().Contain("Sin visitas anteriores");
    }

    private sealed class MediadorFalso(IReadOnlyList<VisitaAnteriorDeCentroDto> visitas) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)visitas);
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
