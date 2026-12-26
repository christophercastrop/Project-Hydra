using Bunit;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Clientes.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Paso 1 del asistente de alta guiada (Empresa → Cliente → Centro →
/// Trabajadores desde la corrección del orden, ver AltaGuiada.razor.cs):
/// "usar una empresa que ya existe" tiene que distinguir <b>catálogo
/// vacío</b> de <b>catálogo con datos</b>.
///
/// <para>
/// Hasta 2026-09-07 no lo distinguía: con cero empresas se dibujaba el mismo
/// <c>&lt;select&gt;</c>, cuya única opción era "Selecciona una empresa…" —
/// invitando a elegir algo que no existe, y respondiendo "Selecciona una
/// empresa." al pulsar Vincular, que es verdad con catálogo lleno y mentira
/// aquí. El propio mockup lo marcaba como el único hueco de la pantalla.
/// </para>
///
/// <para>
/// El E2E <c>AltaGuiadaTests</c> no puede cubrirlo: recorre el camino feliz
/// sobre un entorno sembrado, donde el catálogo nunca está vacío. Esta es la
/// capa que sí observa la propiedad.
/// </para>
/// </summary>
public class AltaGuiadaCatalogoEmpresasVacioTests : BunitContext
{
    /// <summary>
    /// La página lanza varias consultas distintas por el mismo IMediator,
    /// así que responde por tipo: el catálogo de cada paso de vinculación.
    /// </summary>
    private sealed class MediatorPorTipo : IMediator
    {
        public int Escrituras { get; private set; }

        public required IReadOnlyList<EmpresaSelectorDto> Catalogo { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Registrar(request, (TResponse)(object)(request switch
            {
                ObtenerEmpresasParaSelectorQuery => Catalogo,
                ObtenerClientesParaSelectorQuery => (object)(IReadOnlyList<ClienteSelectorDto>)[],
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            }));

        private Task<T> Registrar<T>(object request, T respuesta)
        {
            if (request.GetType().Name.EndsWith("Command", StringComparison.Ordinal)) Escrituras++;
            return Task.FromResult(respuesta);
        }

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

    /// <summary>
    /// Renderiza la página en el paso 1 (Empresa) con la casilla "usar una
    /// empresa que ya existe" marcada.
    /// </summary>
    private async Task<IRenderedComponent<AltaGuiada>> RenderizarEnPaso1ConCatalogoAsync(params EmpresaSelectorDto[] catalogo)
    {
        JSInterop.Mode = JSRuntimeMode.Loose; // la página monta TituloDePaginaSinPrerender, que importa un módulo JS
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediatorPorTipo { Catalogo = catalogo });
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<IValidator<CrearClienteCommand>>(_ => new InlineValidator<CrearClienteCommand>());
        Services.AddScoped<IValidator<CrearEmpresaCommand>>(_ => new InlineValidator<CrearEmpresaCommand>());
        Services.AddScoped<IValidator<CrearCentroCommand>>(_ => new InlineValidator<CrearCentroCommand>());
        Services.AddScoped<IValidator<CrearTrabajadorCommand>>(_ => new InlineValidator<CrearTrabajadorCommand>());

        var cut = Render<AltaGuiada>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("1. Empresa"));
        await cut.Find("input[type=checkbox]").ChangeAsync(true);
        return cut;
    }

    [Fact]
    public async Task Sin_identificacion_fiscal_muestra_error_y_no_envia()
    {
        var cut = await RenderizarEnPaso1ConCatalogoAsync();
        await cut.Find("input[type=checkbox]").ChangeAsync(false);
        await cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().First().Instance.ValorChanged.InvokeAsync("Empresa de prueba"));
        var fiscal = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Placeholder == "CIF, DNI o NIE");
        await cut.InvokeAsync(() => fiscal.Instance.ValorChanged.InvokeAsync(""));
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Guardar y continuar")).ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.Find("input[aria-required='true']").Should().NotBeNull();
        cut.FindAll(".campo-mensaje-error").Should().Contain(e => e.TextContent == "La identificación fiscal es obligatoria.");
        ((MediatorPorTipo)Services.GetRequiredService<IMediator>()).Escrituras.Should().Be(0);
    }

    [Fact]
    public async Task Sin_ninguna_empresa_dada_de_alta_el_paso_1_no_ofrece_un_desplegable_vacio()
    {
        var cut = await RenderizarEnPaso1ConCatalogoAsync();

        cut.Markup.Should().Contain("Todavía no hay ninguna empresa dada de alta",
            "con cero empresas hay que decir que el catálogo entero está vacío, no ofrecer un select donde elegir");
        cut.FindAll("select").Should().BeEmpty(
            "un desplegable cuya única opción es «Selecciona una empresa…» invita a elegir algo que no existe");
    }

    [Fact]
    public async Task Sin_ninguna_empresa_el_boton_de_vincular_queda_desactivado()
    {
        var cut = await RenderizarEnPaso1ConCatalogoAsync();

        var vincular = cut.FindAll("button").First(b => b.TextContent.Contains("Vincular y continuar"));
        vincular.HasAttribute("disabled").Should().BeTrue(
            "activo llevaría a «Selecciona una empresa.», que es verdad con catálogo lleno y mentira sin ninguna empresa");
    }

    [Fact]
    public async Task Con_empresas_en_el_catalogo_el_paso_1_sigue_ofreciendo_el_desplegable()
    {
        var cut = await RenderizarEnPaso1ConCatalogoAsync(new EmpresaSelectorDto(Guid.NewGuid(), "Montajes Ebro S.L."));

        cut.FindAll("select").Should().NotBeEmpty("con catálogo lleno el desplegable es lo correcto");
        cut.Markup.Should().Contain("Montajes Ebro S.L.");
        cut.Markup.Should().NotContain("Todavía no hay ninguna empresa dada de alta");

        var vincular = cut.FindAll("button").First(b => b.TextContent.Contains("Vincular y continuar"));
        vincular.HasAttribute("disabled").Should().BeFalse();
    }
}
