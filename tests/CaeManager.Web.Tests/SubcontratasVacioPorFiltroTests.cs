using Microsoft.AspNetCore.Components.Web;
using CaeManager.Domain.Common;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratas;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Subcontratas.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Cierra el <b>hueco declarado</b> que dejó el trinquete
/// <c>ListasDistinguenVacioPorFiltroTests</c>: Clientes, Centros, Subcontratas
/// y Documentos se corrigieron a la vez que Empresas y Trabajadores, pero solo
/// tenían verificación <b>estructural</b> — que el fuente declarara
/// <c>HayFiltrosActivos</c> y lo usara en una guarda. Eso no comprueba que el
/// estado se pinte, ni que su texto sea cierto, ni que el botón funcione.
/// Un trinquete de texto da la alarma, no la garantía.
///
/// <para>
/// Subcontratas tiene dos filtros: el buscador y, desde el rediseño de listados
/// (fase 1), la pastilla «Nivel de servicio». Por eso su copia dice «con estos
/// filtros» y el botón «Quitar los filtros», que limpia los dos a la vez.
/// </para>
/// </summary>
public class SubcontratasVacioPorFiltroTests : BunitContext
{
    /// <summary>La página monta AtajosListaTeclado, que importa ./js/atajos-lista.js.</summary>
    public SubcontratasVacioPorFiltroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Subcontratas salen de IStringLocalizer<TextosSubcontratas>.
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private sealed class MediatorPorTipo : IMediator
    {
        public bool AlcanceCero { get; init; }

        public required IReadOnlyList<SubcontrataListaDto> Subcontratas { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
                ObtenerClientesAutorizadosQuery => (object)(IReadOnlyList<ClienteAutorizadoDto>)[new(Guid.NewGuid(), "Propia", EsOrigen: true)],
                ObtenerClientesParaSelectorQuery => Array.Empty<ClienteSelectorDto>(),
                ObtenerEmpresasParaSelectorQuery => Array.Empty<EmpresaSelectorDto>(),
                ObtenerSubcontratasQuery q => new ResultadoPaginado<SubcontrataListaDto>(
                    Subcontratas, Subcontratas.Count, q.Pagina, q.TamanoPagina),
                ObtenerAlcanceCeroQuery => (object)AlcanceCero,
                ObtenerCandidatosIncorporacionCarteraQuery => Result.Exito<IReadOnlyList<CandidatoIncorporacionCarteraDto>>([]),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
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

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private static SubcontrataListaDto Subcontrata(string razonSocial) => new(
        Guid.NewGuid(), razonSocial, "B-48.220.917", DateTime.UtcNow,
        NivelServicioSubcontrata.Gestionada, CumplimientoPorcentaje: 100, RecuentosSubcontrataDto.Vacio);

    /// <param name="busqueda">Valor del filtro de texto que llega por la URL (?q=).</param>
    private IRenderedComponent<Subcontratas> Renderizar(string? busqueda = null,
        params SubcontrataListaDto[] subcontratas)
    {
        Services.AddScoped<IMediator>(_ => new MediatorPorTipo { Subcontratas = subcontratas, AlcanceCero = _alcanceCero });
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearSubcontrataCommand>>(_ => new InlineValidator<CrearSubcontrataCommand>());

        // El filtro es [SupplyParameterFromQuery]: se llega a él navegando, no
        // pasándolo como parámetro de componente.
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo(busqueda is null ? "subcontratas" : "subcontratas?q=" + Uri.EscapeDataString(busqueda));

        return Render<Subcontratas>();
    }

    [Fact]
    public void Sin_resultados_y_con_busqueda_no_invita_a_crear_la_primera()
    {
        var cut = Renderizar(busqueda: "Aislamientos Nervión");

        cut.Markup.Should().Contain("Ninguna subcontrata con estos filtros");
        cut.Find(".estado-vacio button").TextContent.Trim().Should().Be("Quitar los filtros");
        cut.Markup.Should().NotContain("Todavía no hay subcontratas",
            "mandar a crear a quien acaba de buscar termina en una subcontrata duplicada");
    }

    /// <summary>
    /// Dos filtros (buscador y nivel de servicio), así que la copia habla en plural
    /// y nombra los dos: decir «búsqueda» a quien filtró por nivel le manda a
    /// buscar un texto que no escribió.
    /// </summary>
    [Fact]
    public void La_copia_habla_de_filtros_porque_hay_buscador_y_nivel_de_servicio()
    {
        var cut = Renderizar(busqueda: "Aislamientos Nervión");

        cut.Markup.Should().Contain("Ninguna subcontrata con estos filtros", "es la barrera de este caso");
        cut.Find(".estado-vacio").TextContent.Should().Contain("nivel de servicio");
        cut.Markup.Should().NotContain("con esta búsqueda");
    }

    [Fact]
    public void Sin_filtros_y_sin_registros_sigue_invitando_a_crear_la_primera()
    {
        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay subcontratas");
        cut.Markup.Should().Contain("Crea la primera para poder dar de alta a sus trabajadores.");
        cut.Markup.Should().NotContain("Ninguna subcontrata con estos filtros");
    }

    /// <summary>
    /// El filtrado es de servidor: la consulta devuelve el total YA filtrado,
    /// así que la pantalla no sabe cuántas hay sin filtro. La barrera va
    /// delante — una aserción de ausencia sola sería verde vacío.
    /// </summary>
    [Fact]
    public void La_copia_no_afirma_que_existan_subcontratas_dadas_de_alta()
    {
        var cut = Renderizar(busqueda: "Aislamientos Nervión");

        cut.Markup.Should().Contain("Ninguna subcontrata con estos filtros");
        cut.Markup.Should().NotContain("Hay subcontratas dadas de alta");
    }

    [Fact]
    public async Task Quitar_la_busqueda_devuelve_al_estado_sin_filtrar()
    {
        var cut = Renderizar(busqueda: "Aislamientos Nervión");
        cut.Markup.Should().Contain("Ninguna subcontrata con estos filtros", "es el punto de partida de este caso");

        await cut.Find(".estado-vacio button").ClickAsync();

        cut.Markup.Should().NotContain("Ninguna subcontrata con estos filtros");
        cut.Markup.Should().Contain("Todavía no hay subcontratas");
    }

    [Fact]
    public void Con_resultados_no_se_pinta_ningun_estado_vacio()
    {
        var cut = Renderizar(busqueda: "Nervión", Subcontrata("Aislamientos Nervión S.L."));

        cut.Markup.Should().NotContain("Ninguna subcontrata con estos filtros");
        cut.Markup.Should().NotContain("Todavía no hay subcontratas");
        cut.Markup.Should().Contain("Aislamientos Nervión S.L.");
    }

    // P0-9a (FS-03 a FS-06): con alcance cero —sin ninguna Asignación de Cartera
    // vigente en este Tenant— el vacío no es «Todavía no hay subcontratas»: la pantalla dice que
    // falta la Asignación de Cartera y a quién pedirla.
    private bool _alcanceCero;

    [Fact]
    public void Con_alcance_cero_y_sin_registros_dice_que_falta_la_Asignacion_de_Cartera()
    {
        _alcanceCero = true;

        var cut = Renderizar();

        cut.Find("[data-estado=sin-asignacion-cartera]").TextContent
            .Should().Contain("No tienes empresas asignadas").And.Contain("Coordinador CAE");
        cut.Markup.Should().NotContain("Todavía no hay subcontratas");
        cut.Markup.Should().NotContain("+ Nueva subcontrata", "invitar a crear con alcance cero termina en un duplicado");
    }

    [Fact]
    public void Con_alcance_y_sin_registros_el_vacio_no_cambia()
    {
        _alcanceCero = false;

        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay subcontratas");
        cut.Markup.Should().Contain("+ Nueva subcontrata");
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().BeEmpty();
    }

    /// <summary>D-05: «Cancelar» del alta de Subcontrata cierra como la X.</summary>
    [Fact]
    public async Task Cancelar_el_alta_a_medias_pregunta_y_sin_tocar_cierra()
    {
        var cut = Renderizar();
        await cut.FindAll("button").First(b => b.TextContent.Contains("Nueva subcontrata")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".drawer-pie", ".drawer-panel");

        await cut.FindAll("button").First(b => b.TextContent.Contains("Nueva subcontrata")).ClickAsync(new MouseEventArgs());
        await cut.FindComponents<CampoTexto>().Last().Find("input").InputAsync(new ChangeEventArgs { Value = "B12345678" });
        await cut.PulsarCancelarDelPieAsync(".drawer-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync(".drawer-panel");
    }

    /// <summary>P1-E2b: salir con el alta de Subcontrata a medias pregunta; abrirla y salir sin tocar nada, no.</summary>
    [Fact]
    public async Task Salir_con_el_alta_a_medias_pregunta_y_sin_tocar_nada_no()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.FindAll("button").First(b => b.TextContent.Contains("Nueva subcontrata")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());

        await cut.FindComponents<CampoTexto>().Last().Find("input").InputAsync(new ChangeEventArgs { Value = "B12345678" });
        await cut.SalirYComprobarQuePreguntaAsync(navegacion);
        await cut.PulsarEnElAvisoAsync("Seguir editando");
        cut.FindComponents<CampoTexto>().Should().Contain(c => c.Instance.Valor == "B12345678");

        await cut.FindComponents<CampoTexto>().Last().Find("input").InputAsync(new ChangeEventArgs { Value = "" });
        await cut.SalirYComprobarQueNoPreguntaAsync(navegacion, "volver al valor con el que se abrió no deja nada que perder");
    }
}
