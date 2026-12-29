using Bunit;
using CaeManager.Application.Alertas;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerDocumentosFaltantesParaAsignacion;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El preflight del drawer N×M es una lectura aparte (<c>ObtenerDocumentosFaltantesParaAsignacionQuery</c>),
/// hecha al marcar trabajadores o centros — <c>CrearAsignacionesCommand</c> ni
/// la repite ni se detiene por documentos (no recalcula, no bloquea). El aviso
/// tiene que hablar de lo que faltaba al comprobarlo, no prometer qué
/// «quedará» tras guardar, y de configuración («se pide»), no de una
/// obligación legal.
/// </summary>
public class DrawerAsignacionMasivaFaltantesTests : BunitContext
{
    public DrawerAsignacionMasivaFaltantesTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private static readonly Guid TrabajadorId = Guid.NewGuid();
    private static readonly Guid CentroId = Guid.NewGuid();

    private sealed class MediatorFalso : IMediator
    {
        public IReadOnlyList<DocumentoFaltanteDto> Faltantes { get; set; } = [];
        public List<AlcanceSelectorTrabajadores> AlcancesPedidos { get; } = [];

        private object Registrar(ObtenerTrabajadoresParaSelectorQuery consulta)
        {
            AlcancesPedidos.Add(consulta.Alcance);
            return new[] { TrabajadorSelectorFalso.Crear(TrabajadorId, "Bea Alonso Ruiz", empleador: "Montajes Ebro S.L.") };
        }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerTrabajadoresParaSelectorQuery consulta => Registrar(consulta),
                ObtenerCentrosParaSelectorQuery => new[] { new CentroSelectorDto(CentroId, "Planta Zaragoza", "Refrielectric S.A.", "Montajes Ebro S.L.") },
                ObtenerDocumentosFaltantesParaAsignacionQuery => Faltantes,
                CrearAsignacionesCommand => Result.Exito(new ResultadoAsignacionLoteDto(0, 0, 0, [])),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            }));

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private (IRenderedComponent<DrawerAsignacionMasiva> Cut, DrawerAsignacionMasiva Componente) Renderizar(MediatorFalso mediador)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddLocalization();

        DrawerAsignacionMasiva? componente = null;
        var cut = Render<DrawerAsignacionMasiva>(p => p.Add(d => d.OnGuardado, () => Task.CompletedTask));
        componente = cut.Instance;
        return (cut, componente);
    }

    [Fact]
    public async Task La_lista_y_la_matriz_identifican_al_Trabajador_por_su_Empresa_sin_DNI()
    {
        var (cut, componente) = Renderizar(new MediatorFalso());

        await cut.InvokeAsync(() => componente.AbrirAsync());

        var lista = cut.FindComponents<SelectorMultiple>().Single(c => c.Instance.Etiqueta == "Trabajadores").Instance.Elementos;
        lista.Should().ContainSingle().Which.Nombre.Should().Be("Bea Alonso Ruiz (Montajes Ebro S.L.)");

        await MarcarTrabajadorYCentroAsync(cut);
        await cut.InvokeAsync(() => cut.FindComponent<Pestanas>().Instance.PestanaActivaChanged.InvokeAsync("Matriz"));
        cut.Find(".matriz-asignaciones th[scope=row]").TextContent.Should().Be("Bea Alonso Ruiz (Montajes Ebro S.L.)");
        cut.Find(".matriz-asignaciones input").GetAttribute("aria-label").Should().Contain("Montajes Ebro S.L.");
        cut.Markup.Should().NotContain(TrabajadorSelectorFalso.DniSembrado);
    }

    [Fact]
    public async Task El_recuento_de_lo_que_falta_queda_fuera_del_desplazamiento_y_sin_faltantes_no_hay_aviso()
    {
        var mediador = new MediatorFalso
        {
            Faltantes = [new DocumentoFaltanteDto(TrabajadorId, "Bea Alonso Ruiz", CentroId, "Planta Zaragoza", Guid.NewGuid(), "Entrega de EPI")]
        };
        var (cut, componente) = Renderizar(mediador);
        await cut.InvokeAsync(() => componente.AbrirAsync());
        cut.FindAll(".drawer-aviso").Should().BeEmpty();

        await MarcarTrabajadorYCentroAsync(cut);

        cut.Find(".drawer-aviso .resumen-preflight-asignacion[role=status]").TextContent.Should().Contain("Al comprobarlo faltaba 1 documento.");
        cut.FindAll(".drawer-cuerpo .resumen-preflight-asignacion").Should().BeEmpty();
        cut.Find(".drawer-cuerpo .alerta-preflight-asignacion").TextContent.Should().Contain("Entrega de EPI");

        var selector = cut.FindComponents<SelectorMultiple>().Single(c => c.Instance.Etiqueta == "Centros");
        await cut.InvokeAsync(() => selector.Instance.OnAlternar.InvokeAsync((CentroId, false)));
        cut.FindAll(".drawer-aviso").Should().BeEmpty();
    }

    private static async Task MarcarTrabajadorYCentroAsync(IRenderedComponent<DrawerAsignacionMasiva> cut)
    {
        var selectorTrabajadores = cut.FindComponents<SelectorMultiple>().Single(c => c.Instance.Etiqueta == "Trabajadores");
        var selectorCentros = cut.FindComponents<SelectorMultiple>().Single(c => c.Instance.Etiqueta == "Centros");

        await cut.InvokeAsync(() => selectorTrabajadores.Instance.OnAlternar.InvokeAsync((TrabajadorId, true)));
        await cut.InvokeAsync(() => selectorCentros.Instance.OnAlternar.InvokeAsync((CentroId, true)));
    }

    [Fact]
    public async Task El_aviso_de_faltantes_dice_lo_que_faltaba_al_comprobarlo_sin_hablar_de_obligacion_ni_de_lo_que_quedara()
    {
        var mediador = new MediatorFalso
        {
            Faltantes = [new DocumentoFaltanteDto(TrabajadorId, "Bea Alonso Ruiz", CentroId, "Planta Zaragoza", Guid.NewGuid(), "Formación PRL específica")]
        };
        var (cut, componente) = Renderizar(mediador);
        await cut.InvokeAsync(() => componente.AbrirAsync());

        await MarcarTrabajadorYCentroAsync(cut);

        var aviso = string.Join(' ', cut.Find(".alerta-preflight-asignacion").TextContent
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        aviso.Should().Contain("Al comprobarlo faltaban 1 documento(s) que se piden")
            .And.Contain("Bea Alonso Ruiz — Formación PRL específica (Planta Zaragoza)")
            .And.Contain("Guardar no crea esos documentos, y que falten no impide el alta.")
            .And.NotContain("quedarán sin", "la lectura previa no sabe qué quedará al confirmar")
            .And.NotContainEquivalentOf("obligatori", "es configuración (se pide), no una obligación legal");
        cut.Find(".drawer-pie button:last-child").TextContent.Trim().Should().Be("Asignar igualmente");
    }

    /// <summary>
    /// La Asignación masiva es el flujo de "elige de la base general": tiene que poder ofrecer un
    /// Trabajador que todavía no está en la cartera para crear su primera Asignación. Si alguien lo
    /// acotara a la cartera, dejaría de poder incorporar Trabajadores nuevos.
    /// </summary>
    [Fact]
    public async Task Pide_el_selector_de_Trabajadores_de_la_base_general_del_Tenant()
    {
        var mediador = new MediatorFalso();
        var (cut, componente) = Renderizar(mediador);

        await cut.InvokeAsync(() => componente.AbrirAsync());

        mediador.AlcancesPedidos.Should().Equal(AlcanceSelectorTrabajadores.BaseGeneralDelTenant);
    }

    /// <summary>
    /// P4 (2026-09-23): la base general del Tenant se ofrece sin DNI. El fake siembra un DNI conocido
    /// en el origen (<see cref="TrabajadorSelectorFalso"/>), así que volver a pintarlo da rojo aquí.
    /// </summary>
    [Fact]
    public async Task El_selector_de_Trabajadores_de_la_base_general_no_muestra_el_DNI()
    {
        var (cut, componente) = Renderizar(new MediatorFalso());
        await cut.InvokeAsync(() => componente.AbrirAsync());

        var selector = cut.FindComponents<SelectorMultiple>().Single(c => c.Instance.Etiqueta == "Trabajadores");
        selector.Instance.Elementos.Select(e => e.Nombre).Should().Equal("Bea Alonso Ruiz (Montajes Ebro S.L.)");
        cut.Markup.Should().Contain("Bea Alonso Ruiz").And.NotContain(TrabajadorSelectorFalso.DniSembrado);
    }

    [Fact]
    public async Task Sin_faltantes_no_pinta_ningun_aviso()
    {
        var mediador = new MediatorFalso { Faltantes = [] };
        var (cut, componente) = Renderizar(mediador);
        await cut.InvokeAsync(() => componente.AbrirAsync());

        await MarcarTrabajadorYCentroAsync(cut);

        cut.FindAll(".alerta-preflight-asignacion").Should().BeEmpty();
        cut.Find(".drawer-pie button:last-child").TextContent.Trim().Should().Be("Guardar");
    }
}
