using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class PaginacionContratosAccesoTests : BunitContext
{
    private static List<ContratoAccesoDto> CrearContratos(int cantidad)
    {
        var hoy = DiaDeNegocio.Hoy();
        var centro = Guid.NewGuid();
        return Enumerable.Range(1, cantidad).Select(i => new ContratoAccesoDto(
            Guid.NewGuid(), Guid.NewGuid(), centro, Guid.NewGuid(), hoy, hoy.AddDays(10), null, true, true,
            null, Guid.NewGuid(), i % 2 == 0 ? EstadoContratoAcceso.Activo : EstadoContratoAcceso.Suspendido,
            null, null, null, null, null, null, [])).ToList();
    }

    private (IRenderedComponent<ContratosAccesoLista> Pantalla, MediadorPorFuncion Mediador, ActividadObservada Actividad)
        Abrir(List<ContratoAccesoDto> contratos, Action? antesDeLeerPagina = null, EmpresaParaBusquedaDto? segundaDelPrimero = null)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var nombres = contratos.Select((c, i) =>
        {
            var inicial = new EmpresaParaBusquedaDto($"Montajes {contratos.Count - i:D4}", i == 0 ? "B10380194" : null);
            return new DatosFilaContratoAccesoDto(c.Id, inicial.RazonSocial, inicial.Cif, "Planta norte", null)
            {
                EmpresasParaBusqueda = i == 0 && segundaDelPrimero is not null ? [inicial, segundaDelPrimero] : [inicial]
            };
        }).ToList();
        var actividad = new ActividadObservada();
        var mediador = new MediadorPorFuncion(peticion => peticion switch
        {
            ObtenerContratosAccesoQuery { SoloIndice: true } =>
                contratos.Select(c => c with { ParticipacionesCargadas = false }).ToList(),
            ObtenerContratosAccesoQuery { IdsPagina: { } ids } => LeerPagina(ids),
            ObtenerDatosDeFilasContratoAccesoQuery { IncluirEmpresasParaBusqueda: true } => nombres,
            _ => throw new NotSupportedException(peticion.GetType().Name),
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso>(_ => actividad);

        return (Render<ContratosAccesoLista>(), mediador, actividad);

        List<ContratoAccesoDto> LeerPagina(IReadOnlyList<Guid> ids)
        {
            antesDeLeerPagina?.Invoke();
            return contratos.Where(c => ids.Contains(c.Id)).ToList();
        }
    }

    [Theory]
    [InlineData(" b10380194 ")]
    [InlineData("servicios del EBRO")]
    public async Task El_CIF_principal_o_la_segunda_razon_social_encuentran_el_contrato_fuera_de_pagina(string texto)
    {
        var contratos = CrearContratos(21);
        var segunda = new EmpresaParaBusquedaDto("Servicios del Ebro S.L.", null);
        var (pantalla, mediador, _) = Abrir(contratos, segundaDelPrimero: segunda);
        pantalla.FindAll("tbody tr").Should().NotContain(f => f.GetAttribute("data-contrato") == contratos[0].Id.ToString());

        var buscador = pantalla.FindComponent<CampoTexto>().Instance;
        await pantalla.InvokeAsync(() => buscador.ValorChanged.InvokeAsync(texto));

        var fila = pantalla.FindAll("tbody tr").Should().ContainSingle().Which;
        fila.GetAttribute("data-contrato").Should().Be(contratos[0].Id.ToString());
        fila.TextContent.Should().Contain("Montajes 0021").And.Contain("B10380194").And.NotContain(segunda.RazonSocial);
        mediador.Enviadas.OfType<ObtenerDatosDeFilasContratoAccesoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Ordena_y_cuenta_todo_pero_solo_pide_las_participaciones_y_la_actividad_de_la_pagina()
    {
        var contratos = CrearContratos(2000);
        var (pantalla, mediador, actividad) = Abrir(contratos);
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
        var recarga = pantalla.InvokeAsync(() => Services.GetRequiredService<CaeManager.Web.Components.Workspace.ContextWorkspaceService>()
            .NotificarEntidadGuardada(CaeManager.Web.Components.Workspace.EntidadWorkspace.ContratoAcceso, contratos[0].Id));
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

    [Fact]
    public async Task Un_cambio_de_version_recalcula_el_filtro_antes_de_pedir_la_actividad()
    {
        var contratos = CrearContratos(4);
        var (pantalla, mediador, actividad) = Abrir(contratos);
        contratos[1] = contratos[1] with { Estado = EstadoContratoAcceso.Finalizado, Version = Guid.NewGuid() };

        var franja = pantalla.FindComponent<FranjaEstado>().Instance;
        await pantalla.InvokeAsync(() => franja.ValorChanged.InvokeAsync(nameof(EstadoContratoAcceso.Activo)));

        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.SoloIndice).Should().Be(2);
        pantalla.FindAll("tbody tr").Should().ContainSingle().Which.GetAttribute("data-contrato").Should().Be(contratos[3].Id.ToString());
        franja.Recuentos![nameof(EstadoContratoAcceso.Finalizado)].Should().Be(1);
        actividad.Paginas.Should().HaveCount(2);
        actividad.Paginas.Last().Should().Equal(contratos[3].Id);
    }

    [Fact]
    public async Task Si_desaparece_la_unica_fila_de_la_ultima_pagina_se_vuelve_a_la_anterior()
    {
        var contratos = CrearContratos(21);
        var (pantalla, mediador, _) = Abrir(contratos);
        contratos.RemoveAt(0); // Montajes 0021 es la última fila en el orden de la pantalla.

        var paginador = pantalla.FindComponent<PaginadorSimple>().Instance;
        await pantalla.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));

        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.SoloIndice).Should().Be(2);
        pantalla.FindComponent<PaginadorSimple>().Instance.PaginaActual.Should().Be(1);
        pantalla.FindComponent<PaginadorSimple>().Instance.TotalElementos.Should().Be(20);
        pantalla.FindAll("tbody tr").Should().HaveCount(20);
    }

    [Fact]
    public void Si_la_version_cambia_dos_veces_solo_recarga_el_indice_una_vez_y_ofrece_reintentar()
    {
        var contratos = CrearContratos(1);
        var lecturas = 0;
        var (pantalla, mediador, actividad) = Abrir(contratos, () =>
        {
            if (++lecturas <= 2)
                contratos[0] = contratos[0] with { Version = Guid.NewGuid() };
        });

        lecturas.Should().Be(2);
        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.SoloIndice).Should().Be(2);
        actividad.Paginas.Should().BeEmpty();
        pantalla.Markup.Should().Contain("Reintentar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_buscar_o_paginar_se_conservan_los_controles_y_se_marca_la_tabla_ocupada(bool buscar)
    {
        var (pantalla, _, actividad) = Abrir(CrearContratos(21));
        var buscador = pantalla.FindComponent<CampoTexto>().Instance;
        var paginador = pantalla.FindComponent<PaginadorSimple>().Instance;
        var pausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actividad.Pausa = pausa.Task;
        var cambio = buscar
            ? pantalla.Find("input[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "Montajes" })
            : pantalla.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));
        try
        {
            pantalla.WaitForAssertion(() => pantalla.Find("table").GetAttribute("aria-busy").Should().Be("true"),
                TimeSpan.FromSeconds(5));
            actividad.Paginas.Should().HaveCount(2);
            pantalla.FindAll("tbody tr").Should().HaveCount(20);
            pantalla.FindComponent<PaginadorSimple>().Instance.Should().BeSameAs(paginador);
            pantalla.FindComponent<CampoTexto>().Instance.Should().BeSameAs(buscador);
            pantalla.Markup.Should().NotContain("esqueleto-lista");
        }
        finally
        {
            pausa.SetResult();
            await cambio;
        }
        pantalla.Find("table").GetAttribute("aria-busy").Should().Be("false");
        pantalla.FindAll("tbody tr").Should().HaveCount(buscar ? 20 : 1);
    }

    [Fact]
    public async Task Un_fallo_de_pagina_conserva_la_busqueda_y_permite_reintentar_con_ella()
    {
        var fallar = false;
        var (pantalla, _, _) = Abrir(CrearContratos(2), () =>
        {
            if (fallar)
                throw new InvalidOperationException();
        });
        var buscador = pantalla.FindComponent<CampoTexto>().Instance;
        fallar = true;

        await pantalla.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("0001"));

        pantalla.FindComponent<CampoTexto>().Instance.Should().BeSameAs(buscador);
        buscador.Valor.Should().Be("0001");
        pantalla.Markup.Should().Contain("No se pudieron cargar los contratos de acceso");
        fallar = false;
        await pantalla.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());
        pantalla.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Montajes 0001");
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
