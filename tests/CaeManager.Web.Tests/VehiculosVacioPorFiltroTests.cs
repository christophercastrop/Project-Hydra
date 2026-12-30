using Microsoft.AspNetCore.Components.Web;
using CaeManager.Domain.Common;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratasParaSelector;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Vehiculos.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El mismo defecto que <see cref="TrabajadoresVacioPorFiltroTests"/> cierra
/// para Trabajadores, y con la misma construcción: rejilla, cuatro filtros
/// —búsqueda, documentación, empresa y subcontrata— y filtrado de servidor.
/// Ofrecer «crea el primero» a quien acaba de filtrar lo manda a dar de alta un
/// vehículo que probablemente ya existe, con la matrícula duplicada que eso
/// arrastra.
/// </summary>
public partial class VehiculosVacioPorFiltroTests : BunitContext
{
    /// <summary>La página importa ./js/atajos-lista.js; ese módulo queda fuera de lo que se observa aquí.</summary>
    public VehiculosVacioPorFiltroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Vehículos salen de IStringLocalizer<TextosVehiculos>.
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static readonly Guid EmpresaId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid SubcontrataId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private sealed class MediatorPorTipo : IMediator
    {
        public bool AlcanceCero { get; init; }

        public required IReadOnlyList<VehiculoListaDto> Vehiculos { get; init; }

        public ListaSegura<object> Enviadas { get; } = [];

        public Task<object>? ListaRetenida { get; init; }
        public Task<object>? EmpresasPendientes { get; set; }
        public bool SinEmpresas { get; set; }
        public bool SinSubcontratas { get; set; }
        public PerfilVocabularioTenant Perfil { get; set; } = PerfilVocabularioTenant.Consultora;

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerEmpresasParaSelectorQuery && EmpresasPendientes is not null)
                return (TResponse)await EmpresasPendientes;
            if (request is ObtenerVehiculosQuery && ListaRetenida is not null)
                return (TResponse)await ListaRetenida;
            return (TResponse)(object)(request switch
            {
                ObtenerClientesAutorizadosQuery => (object)(IReadOnlyList<ClienteAutorizadoDto>)[],
                ObtenerPerfilVocabularioActualQuery => Perfil,
                ObtenerEmpresasParaSelectorQuery when SinEmpresas => Array.Empty<EmpresaSelectorDto>(),
                ObtenerSubcontratasParaSelectorQuery when SinSubcontratas => Array.Empty<SubcontrataSelectorDto>(),
                ObtenerEmpresasParaSelectorQuery => (object)new[] { new EmpresaSelectorDto(EmpresaId, "Montajes Ebro S.L.") },
                ObtenerSubcontratasParaSelectorQuery => new[] { new SubcontrataSelectorDto(SubcontrataId, "Aislamientos Nervión S.L.") },
                ObtenerVehiculosQuery q => new ResultadoPaginado<VehiculoListaDto>(
                    Vehiculos, Vehiculos.Count, q.Pagina, q.TamanoPagina),
                ObtenerAlcanceCeroQuery => (object)AlcanceCero,
                ObtenerCandidatosIncorporacionCarteraQuery => Result.Exito<IReadOnlyList<CandidatoIncorporacionCarteraDto>>([]),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            });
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

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private IRenderedComponent<Vehiculos> Renderizar(string? busqueda = null, string? estado = null,
        params VehiculoListaDto[] vehiculos) =>
        RenderizarConMediador(busqueda, estado, vehiculos).Cut;

    /// <summary>Parámetros de consulta adicionales (<c>empresa=…</c>), ya codificados. Se fija antes de renderizar.</summary>
    private string? _consultaExtra;
    private Task<object>? _listaRetenida;
    private Task<object>? _empresasIniciales;

    // ------------------------------------- El empleador viaja en la URL (T20)

    [Fact]
    public void Un_enlace_con_la_Empresa_la_lleva_a_la_consulta()
    {
        _consultaExtra = $"empresa={EmpresaId}";

        var (_, mediador) = RenderizarConMediador();

        var consulta = mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Last();
        consulta.EmpresaId.Should().Be(EmpresaId);
        consulta.SubcontrataId.Should().BeNull();
    }

    [Fact]
    public void Con_Empresa_y_subcontrata_en_la_url_gana_la_subcontrata_y_un_valor_que_no_es_Id_no_filtra()
    {
        _consultaExtra = $"empresa=no-es-un-id&subcontrata={SubcontrataId}";

        var (_, mediador) = RenderizarConMediador();

        var consulta = mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Last();
        consulta.SubcontrataId.Should().Be(SubcontrataId);
        consulta.EmpresaId.Should().BeNull();
    }

    [Fact]
    public void Quitar_los_filtros_borra_tambien_el_empleador_de_la_url()
    {
        _consultaExtra = $"empresa={EmpresaId}";
        var (cut, mediador) = RenderizarConMediador();
        cut.Markup.Should().Contain("Quitar los filtros", "con la Empresa en la URL el vacío es «con estos filtros»");

        cut.Find(".estado-vacio button").Click();

        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("empresa=",
            "OnParametersSet la repondría desde la URL en la siguiente pasada de parámetros");
        mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Last().EmpresaId.Should().BeNull();
    }

    private (IRenderedComponent<Vehiculos> Cut, MediatorPorTipo Mediador) RenderizarConMediador(
        string? busqueda = null, string? estado = null, params VehiculoListaDto[] vehiculos)
    {
        var mediador = new MediatorPorTipo
        {
            Vehiculos = vehiculos,
            AlcanceCero = _alcanceCero,
            ListaRetenida = _listaRetenida,
            EmpresasPendientes = _empresasIniciales
        };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IValidator<CrearVehiculoCommand>>(_ => new InlineValidator<CrearVehiculoCommand>());

        // Los filtros de URL son [SupplyParameterFromQuery]: se llega a ellos
        // navegando, no pasándolos como parámetros de componente.
        var partes = new List<string>();
        if (!string.IsNullOrWhiteSpace(busqueda)) partes.Add("q=" + Uri.EscapeDataString(busqueda));
        if (!string.IsNullOrWhiteSpace(estado)) partes.Add("estado=" + Uri.EscapeDataString(estado));
        if (_consultaExtra is not null) partes.Add(_consultaExtra);
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo(partes.Count == 0 ? "vehiculos" : "vehiculos?" + string.Join('&', partes));

        return (Render<Vehiculos>(), mediador);
    }

    [Fact]
    public void Sin_resultados_y_con_busqueda_no_invita_a_crear_el_primero()
    {
        var cut = Renderizar(busqueda: "1234-ABC");

        cut.Markup.Should().Contain("Ningún vehículo con estos filtros");
        cut.Markup.Should().Contain("Quitar los filtros");
        cut.Markup.Should().NotContain("Todavía no hay vehículos",
            "mandar a crear a quien acaba de buscar una matrícula termina en un vehículo duplicado");
    }

    [Fact]
    public void Sin_resultados_y_con_filtro_documental_tambien_lo_distingue()
    {
        var cut = Renderizar(estado: nameof(CaeManager.Domain.Documentos.EstadoDocumento.Vencido));

        cut.Markup.Should().Contain("Ningún vehículo con estos filtros");
        cut.Markup.Should().NotContain("Todavía no hay vehículos");
    }

    [Fact]
    public void Sin_filtros_y_sin_registros_sigue_invitando_a_crear_el_primero()
    {
        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay vehículos");
        cut.Markup.Should().Contain("Crea el primero para empezar a gestionar su documentación.");
        cut.Markup.Should().NotContain("Ningún vehículo con estos filtros");
    }

    /// <summary>D-30: un solo botón primario por vista; el del estado vacío no compite con el de la cabecera.</summary>
    [Fact]
    public void El_estado_vacio_no_trae_un_segundo_boton_primario()
    {
        var cut = Renderizar();

        var botones = cut.FindAll("button").Where(b => b.TextContent.Contains("Nuevo vehículo")).ToList();
        botones.Should().HaveCount(2, "control positivo: cabecera y estado vacío");
        botones.Count(b => b.ClassList.Contains("boton-primario")).Should().Be(1);
        cut.Find(".estado-vacio button").ClassList.Should().Contain("boton-secundario");
    }

    /// <summary>
    /// El filtrado es de servidor: la consulta devuelve el total YA filtrado,
    /// así que la pantalla no sabe cuántos vehículos hay sin filtro. La barrera
    /// va delante — una aserción de ausencia sola sería verde vacío.
    /// </summary>
    [Fact]
    public void La_copia_no_afirma_que_existan_vehiculos_dados_de_alta()
    {
        var cut = Renderizar(busqueda: "1234-ABC");

        cut.Markup.Should().Contain("Ningún vehículo con estos filtros");
        cut.Markup.Should().NotContain("Hay vehículos dados de alta");
    }

    [Fact]
    public void Quitar_los_filtros_devuelve_la_lista_completa()
    {
        var cut = Renderizar(busqueda: "1234-ABC");
        cut.Markup.Should().Contain("Ningún vehículo con estos filtros", "es el punto de partida de este caso");

        cut.Find(".estado-vacio button").Click();

        cut.Markup.Should().NotContain("Ningún vehículo con estos filtros");
        cut.Markup.Should().Contain("Todavía no hay vehículos",
            "sin filtros y sin registros, el estado correcto vuelve a ser el de la lista vacía de verdad");
    }

    [Fact]
    public void Con_resultados_no_se_pinta_ningun_estado_vacio()
    {
        var cut = Renderizar(busqueda: "Furgoneta", vehiculos: new VehiculoListaDto(
            Guid.NewGuid(), "Furgoneta de obra", "Transit", "1234-ABC", "Montajes Ebro S.L."));

        cut.Markup.Should().NotContain("Ningún vehículo con estos filtros");
        cut.Markup.Should().NotContain("Todavía no hay vehículos");
        cut.Markup.Should().Contain("1234-ABC");
    }

    // --- Recuento de consultas ----------------------------------------------------------------

    private static int ConsultasDeLista(MediatorPorTipo mediador) =>
        mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Count();

    private static IRenderedComponent<CampoTexto> CajaDeBusqueda(IRenderedComponent<Vehiculos> cut) =>
        cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder?.StartsWith("Filtrar esta pantalla") == true);

    [Fact]
    public void Sin_vehiculos_el_vacio_va_antes_que_la_tarjeta_vacia_con_su_pie_y_no_hay_expandir_todo()
    {
        var (cut, _) = RenderizarConMediador();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".estado-vacio").Should().ContainSingle();
            cut.Find(".estado-vacio").Closest(".tarjeta-listado").Should().BeNull("el estado vacío no vive dentro de la tarjeta");
            var orden = cut.Markup.IndexOf("estado-vacio", StringComparison.Ordinal) < cut.Markup.IndexOf("tarjeta-listado-pie-separado", StringComparison.Ordinal);
            orden.Should().BeTrue("el mensaje va primero, como en Subcontratas");
            cut.FindAll(".barra-herramientas-lista button[data-keytip='E']").Should().BeEmpty();
        });
    }

    [Fact]
    public void Es_el_listado_nuevo_con_chips_de_estado_y_pie_en_la_tarjeta()
    {
        var (cut, _) = RenderizarConMediador(vehiculos: [new VehiculoListaDto(Guid.NewGuid(), "Furgoneta 1", "Transit", "1234-ABC", "Montajes Ebro S.L.")]);

        cut.FindAll(".contenedor-pagina.lista-design").Should().ContainSingle();
        cut.FindAll(".franja-campo-desplegable").Should().BeEmpty("el estado va en chips, no en un desplegable");
        cut.FindAll(".barra-filtros-pastillas .franja-estado button[data-estado]").Should().NotBeEmpty();
        cut.Find(".cabecera-pagina button[aria-label='Selección múltiple']").GetAttribute("aria-pressed").Should().Be("false");
        cut.FindAll(".barra-herramientas-lista button[aria-label='Selección múltiple']").Should().BeEmpty("el conmutador vive en la cabecera");
        cut.FindAll(".barra-herramientas-lista button[data-keytip='E']").Should().ContainSingle();
        cut.FindAll(".tarjeta-listado .tarjeta-listado-pie .paginador-pie-listado").Should().ContainSingle();
    }

    /// <summary>
    /// Cambiar el tamaño de página pide la página 1 del tamaño nuevo UNA vez.
    /// <c>SetCurrentPageIndexAsync</c> ya avisa a QuickGrid aunque la página no
    /// cambie, así que refrescar además la rejilla pedía lo mismo dos veces
    /// (ver <c>RecargarAsync</c> en <c>Vehiculos.razor.cs</c>). Los veintiún
    /// vehículos antes y después mantienen el total quieto, así que lo que se
    /// cuenta es lo que pide la página y no una repetición de QuickGrid.
    /// </summary>
    [Fact]
    public void Cambiar_el_tamano_de_pagina_hace_una_sola_consulta()
    {
        var (cut, mediador) = RenderizarConMediador(vehiculos: Enumerable.Range(1, 21)
            .Select(i => new VehiculoListaDto(Guid.NewGuid(), "Vehículo " + i, "Transit", "Placa " + i, "Montajes Ebro S.L.")).ToArray());
        var consultasAntes = ConsultasDeLista(mediador);
        cut.FindAll(".paginador-opciones-tamano button").Single(b => b.TextContent.Trim() == "50").Click();
        mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Last().TamanoPagina.Should().Be(50);
        (ConsultasDeLista(mediador) - consultasAntes).Should().Be(1,
            "avisar a la paginación y refrescar la rejilla son dos formas de pedir lo mismo");
    }

    /// <summary>
    /// Buscar recarga la lista UNA vez, por el mismo motivo. El doble del
    /// mediador no filtra de verdad, así que el total se queda quieto y no
    /// puede colarse una repetición de QuickGrid en el recuento.
    /// </summary>
    [Fact]
    public async Task Buscar_sin_cambiar_el_total_hace_una_sola_consulta()
    {
        var (cut, mediador) = RenderizarConMediador(vehiculos:
        [
            new VehiculoListaDto(Guid.NewGuid(), "Furgoneta de obra", "Transit", "1234-ABC", "Montajes Ebro S.L."),
            new VehiculoListaDto(Guid.NewGuid(), "Camión grúa", "Actros", "5678-DEF", "Montajes Ebro S.L.")
        ]);
        var consultasAntes = ConsultasDeLista(mediador);

        await cut.InvokeAsync(() => CajaDeBusqueda(cut).Instance.ValorChanged.InvokeAsync("1234-ABC"));

        mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Last().Busqueda.Should().Be("1234-ABC");
        (ConsultasDeLista(mediador) - consultasAntes).Should().Be(1,
            "avisar a la paginación y refrescar la rejilla son dos formas de pedir lo mismo");
    }

    // P0-9a (FS-03 a FS-06): con alcance cero —sin ninguna Asignación de Cartera
    // vigente en este Tenant— el vacío no es «Todavía no hay vehículos»: la pantalla dice que
    // falta la Asignación de Cartera y a quién pedirla.
    private bool _alcanceCero;

    [Fact]
    public void Con_alcance_cero_y_sin_registros_dice_que_falta_la_Asignacion_de_Cartera()
    {
        _alcanceCero = true;

        var cut = Renderizar();

        cut.Find("[data-estado=sin-asignacion-cartera]").TextContent
            .Should().Contain("No tienes empresas asignadas").And.Contain("Coordinador CAE");
        cut.Markup.Should().NotContain("Todavía no hay vehículos");
        cut.Markup.Should().NotContain("+ Nuevo vehículo", "invitar a crear con alcance cero termina en un duplicado");
    }

    [Fact]
    public void Con_alcance_y_sin_registros_el_vacio_no_cambia()
    {
        _alcanceCero = false;

        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay vehículos");
        cut.Markup.Should().Contain("+ Nuevo vehículo");
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().BeEmpty();
    }

    /// <summary>D-05: «Cancelar» del alta de Vehículo cierra como la X.</summary>
    [Fact]
    public async Task Cancelar_el_alta_a_medias_pregunta_y_sin_tocar_cierra()
    {
        var cut = Renderizar();
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await cut.ComprobarQueCancelarSinCambiosCierraAsync(".drawer-pie", ".drawer-panel");

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());
        await cut.FindComponents<CampoTexto>().Last().Find("input").InputAsync(new ChangeEventArgs { Value = "1234 ABC" });
        await cut.PulsarCancelarDelPieAsync(".drawer-pie");

        await cut.ComprobarQuePreguntaYDescartarAsync(".drawer-panel");
    }

    /// <summary>P1-E2b: salir con el alta de Vehículo a medias pregunta y «Salir y descartar» llega al destino.</summary>
    [Fact]
    public async Task Salir_con_el_alta_a_medias_pregunta_y_descartar_llega_al_destino()
    {
        var cut = Renderizar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().NotBeEmpty());
        await cut.SalirYComprobarQueNoPreguntaAsync(navegacion, "abrir el alta sin tocar nada no deja nada que perder");

        navegacion.NavigateTo("vehiculos");
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());
        await cut.FindComponents<CampoTexto>().Last().Find("input").InputAsync(new ChangeEventArgs { Value = "1234 ABC" });
        await cut.SalirYComprobarQuePreguntaAsync(navegacion);
        await cut.PulsarEnElAvisoAsync("Salir y descartar");

        navegacion.Uri.Should().EndWith(AvisoCambiosSinGuardarPrueba.DestinoFuera);
    }

    // ---- Icono de exportación de la vista filtrada; la cabecera no lleva menú ----

    [Fact]
    public void El_icono_de_cabecera_exporta_la_vista_con_sus_criterios_sin_Mas_acciones()
    {
        var cut = Renderizar(busqueda: "Transit", estado: null,
            new VehiculoListaDto(Guid.NewGuid(), "Furgón Uno", "Transit", "1111AAA", "Montajes Ebro S.L."));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("1111AAA"));

        cut.FindAll("header.cabecera-pagina .menu-acciones").Should().ContainSingle();
        cut.Find("header.cabecera-pagina a[data-keytip=X]").GetAttribute("href")
            .Should().StartWith("/vehiculos/exportar.xlsx?q=Transit");
    }
    [Fact]
    public void El_pie_del_listado_vacio_sigue_dentro_de_la_tarjeta() =>
        ComprobacionPieListado.Vacio(Renderizar());
}
