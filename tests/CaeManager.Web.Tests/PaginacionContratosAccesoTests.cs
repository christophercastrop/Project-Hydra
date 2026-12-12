using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class PaginacionContratosAccesoTests : BunitContext
{
    [Fact]
    public async Task Ordena_y_cuenta_todo_pero_solo_pide_las_participaciones_y_la_actividad_de_la_pagina()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var hoy = DiaDeNegocio.Hoy();
        var centro = Guid.NewGuid();
        var contratos = Enumerable.Range(1, 2000).Select(i => new ContratoAccesoDto(
            Guid.NewGuid(), Guid.NewGuid(), centro, Guid.NewGuid(), hoy, hoy.AddDays(10), null, true, true,
            null, Guid.NewGuid(), i % 2 == 0 ? EstadoContratoAcceso.Activo : EstadoContratoAcceso.Suspendido,
            null, null, null, null, null, null, [])).ToList();
        var nombres = contratos.Select((c, i) => new DatosFilaContratoAccesoDto(
            c.Id, $"Montajes {2000 - i:D4}", null, "Planta norte", null)).ToList();
        var actividad = new ActividadObservada();
        var mediador = new MediadorPorFuncion(peticion => peticion switch
        {
            ObtenerContratosAccesoQuery { SoloIndice: true } =>
                contratos.Select(c => c with { ParticipacionesCargadas = false }).ToList(),
            ObtenerContratosAccesoQuery { IdsPagina: { } ids } => contratos.Where(c => ids.Contains(c.Id)).ToList(),
            ObtenerDatosDeFilasContratoAccesoQuery => nombres,
            _ => throw new NotSupportedException(peticion.GetType().Name),
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso>(_ => actividad);

        var pantalla = Render<ContratosAccesoLista>();
        var ordenados = contratos.AsEnumerable().Reverse().ToList();
        ComprobarPagina(ordenados.Take(20));
        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Should().NotContain(q => q.SoloProximosAVencer);
        var paginador = pantalla.FindComponent<PaginadorSimple>().Instance;
        paginador.TotalElementos.Should().Be(2000);
        // Una recarga del índice que llega a mitad del cambio de página debe esperar al mismo contexto.
        var pausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actividad.Pausa = pausa.Task;
        var cambio = pantalla.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));
        pantalla.WaitForState(() => actividad.Paginas.Count == 2);
        var dialogo = pantalla.FindComponent<DialogoRenovarContrato>().Instance;
        var recarga = pantalla.InvokeAsync(() => dialogo.OnFallo.InvokeAsync());
        var lecturasDuranteLaPausa = await pantalla.InvokeAsync(() =>
            mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.SoloIndice));
        pausa.SetResult();
        await Task.WhenAll(cambio, recarga);
        lecturasDuranteLaPausa.Should().Be(1);
        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.SoloIndice).Should().Be(2);
        ComprobarPagina(ordenados.Skip(20).Take(20));

        var franja = pantalla.FindComponent<FranjaEstado>().Instance;
        await pantalla.InvokeAsync(() => franja.ValorChanged.InvokeAsync(nameof(EstadoContratoAcceso.Activo)));
        ComprobarPagina(ordenados.Where(c => c.Estado == EstadoContratoAcceso.Activo).Take(20));
        pantalla.FindComponent<PaginadorSimple>().Instance.TotalElementos.Should().Be(1000);
        pantalla.FindComponent<CabeceraListado>().Instance.Contador.Should().Be(2000);
        pantalla.FindComponent<FranjaEstado>().Instance.Recuentos![nameof(EstadoContratoAcceso.Suspendido)].Should().Be(1000);

        void ComprobarPagina(IEnumerable<ContratoAccesoDto> esperados)
        {
            var ids = esperados.Select(c => c.Id).ToList();
            pantalla.FindAll("tbody tr").Select(f => f.GetAttribute("data-contrato")).Should().Equal(ids.Select(id => id.ToString()));
            // Mutaciones: recuperar todos los contratos completos o calcular la actividad antes de paginar.
            var lecturas = mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().ToList();
            lecturas.Where(q => q.IdsPagina is null).Should().OnlyContain(q => q.SoloIndice);
            lecturas.Last().SoloIndice.Should().BeFalse();
            lecturas.Last().IdsPagina.Should().Equal(ids);
            actividad.Paginas.Last().Should().Equal(ids);
            actividad.Paginas.Should().OnlyContain(p => p.Count == 20);
        }
    }

    private sealed class ActividadObservada : IActividadDeContratoAcceso
    {
        public List<IReadOnlyCollection<Guid>> Paginas { get; } = [];
        public Task Pausa { get; set; } = Task.CompletedTask;

        public async Task<IReadOnlyDictionary<Guid, ActividadDeContrato>> ObtenerAsync(
            IReadOnlyCollection<Guid> contratoIds, CancellationToken cancellationToken = default)
        {
            Paginas.Add(contratoIds);
            await Pausa;
            return new Dictionary<Guid, ActividadDeContrato>();
        }
    }
}
