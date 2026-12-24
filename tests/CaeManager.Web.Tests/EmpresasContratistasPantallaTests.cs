using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ListadoEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.EmpresaContratista.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Listado de Empresas contratistas del Cliente empresarial: estado documental, filtros y estados vacíos.</summary>
public class EmpresasContratistasPantallaTests : BunitContext
{
    private static readonly Guid ConContrato = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid SinContrato = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    private sealed class Mediador(IReadOnlyList<EmpresaContratistaListadoDto> empresas) : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return (TResponse)(request switch
            {
                ObtenerListadoEmpresasContratistasQuery => (object)empresas,
                ObtenerContratosAccesoQuery => (IReadOnlyList<ContratoAccesoDto>)
                [
                    new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConContrato, new DateOnly(2020, 1, 1), new DateOnly(2099, 12, 31),
                        null, true, true, null, Guid.NewGuid(), EstadoContratoAcceso.Activo, TipoContratoAcceso.Recurrente,
                        PropiaActividadContrato.Si, 1, 10, null, null,
                        [new ParticipacionContratoAccesoDto(Guid.NewGuid(), ConContrato, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)]),
                ],
                ObtenerDatosDeFilasContratoAccesoQuery q => q.ContratoIds.Select(id => new DatosFilaContratoAccesoDto(
                    id, "Montajes Moncayo S.L.", "B12345674", "Planta Zaragoza Norte", "Logística Delta Sur S.A.")).ToList(),
                ObtenerActividadContratosAccesoQuery => new Dictionary<Guid, int>(),
                // Quien no valida no recibe informe: la fila no puede presumir ningún estado.
                ObtenerInformeCumplimientoInboundQuery => null!,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<EmpresasContratistas> Pintar(params EmpresaContratistaListadoDto[] empresas)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<IMediator>(_ => new Mediador(empresas));
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        var cut = Render<EmpresasContratistas>();
        cut.WaitForState(() => !cut.Markup.Contains("aria-busy=\"true\""), TimeSpan.FromSeconds(5));
        return cut;
    }

    private static EmpresaContratistaListadoDto Empresa(Guid id, string nombre) => new(id, nombre, "B12345674", "43.21", "No tiene SPA");

    [Fact]
    public void Sin_informe_la_Empresa_con_contrato_no_se_da_por_al_dia()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."), Empresa(SinContrato, "Pinturas Ebro S.L."));

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(2));
        var conContrato = cut.Find($"tr[data-empresa='{ConContrato}']");
        conContrato.TextContent.Should().Contain("Planta Zaragoza Norte").And.Contain("—");
        conContrato.QuerySelector(".col-estado")!.TextContent.Trim().Should().Be("—");
        cut.Find($"tr[data-empresa='{SinContrato}']").QuerySelector(".col-estado")!.TextContent.Should().Contain("Sin contratos en vigor");
    }

    [Fact]
    public void Sin_Empresas_no_ofrece_filtros()
    {
        var cut = Pintar();

        cut.WaitForAssertion(() => cut.FindAll(".barra-filtros-pastillas").Should().BeEmpty());
        cut.FindAll("tr[data-empresa]").Should().BeEmpty();
    }

    [Fact]
    public void Una_busqueda_sin_coincidencias_ofrece_quitar_los_filtros()
    {
        var cut = Pintar(Empresa(ConContrato, "Montajes Moncayo S.L."));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));

        cut.Find("[data-filtro-pantalla]").Input("zzz");

        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().BeEmpty());
        cut.Find(".limpiar-filtros-barra").Click();
        cut.WaitForAssertion(() => cut.FindAll("tr[data-empresa]").Should().HaveCount(1));
    }
}
