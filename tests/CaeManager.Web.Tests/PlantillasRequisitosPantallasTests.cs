using System.Security.Claims;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Plantillas;
using CaeManager.Web.Features.Inbound.Plantillas.Pages;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantallas de plantillas de requisitos de Inbound (listado, Editar requisito y Campos del formulario): rótulos, acciones, estados
/// y estado vacío, y lo que queda como «—» o «Próximamente» sin backend. Los datos son de prueba: en runtime la pantalla solo
/// enseña lo que devuelven las Queries.
/// </summary>
public class PlantillasRequisitosPantallasTests : BunitContext
{
    [Fact]
    public void El_selector_no_ofrece_la_capa_individual_por_puesto() =>
        PlantillaRequisitosUi.Niveles.Should().NotContain(TipoPlantillaRequisitos.PorPuesto);

    private static readonly Guid PlantillaId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid ActividadId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid TipoLegalId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid TipoPropioId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid TipoLibreId = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid TipoArchivadoId = Guid.Parse("cccccccc-0000-0000-0000-000000000004");
    private static readonly Guid TipoClienteId = Guid.Parse("cccccccc-0000-0000-0000-000000000005");
    private static readonly Guid TipoVehiculoId = Guid.Parse("cccccccc-0000-0000-0000-000000000006");
    private static readonly Guid ReqLegalId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid ReqPropioId = Guid.Parse("dddddddd-0000-0000-0000-000000000002");
    private static readonly Guid VersionPlantilla = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    public PlantillasRequisitosPantallasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static TipoDocumentoListaDto Tipo(Guid id, string nombre, AmbitoAplicacion ambito) =>
        new(id, nombre, null, false, 0, ambito, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente, null, null, null, null,
            false, false, false, default, []);

    private static RequisitoPlantillaDto Requisito(Guid id, Guid tipoId, OrigenRequisito origen, EntidadRequisito entidad,
        ModoVigenciaRequisito modo = ModoVigenciaRequisito.Fija, int? meses = 60) =>
        new(id, tipoId, null, entidad, origen, modo, meses, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec, true);

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<PlantillaRequisitosResumenDto> Plantillas { get; set; } = [];
        public AltasPlantillasRequisitos? Altas { get; set; } = new(true, null, null);
        public IReadOnlyList<CentroSelectorDto> Centros { get; set; } = [];

        public PlantillaRequisitosDto? Detalle { get; set; }
        public EquivalenciasDocumentalesDto? Documentales { get; set; } = new([], true, true);

        public bool FallaLaLista { get; init; }
        public TaskCompletionSource? CargaDetalle { get; set; }
        public Task LecturaEquivalencias { get; set; } = Task.CompletedTask;
        public Task EscrituraEquivalencia { get; set; } = Task.CompletedTask;

        /// <summary>Lo que devuelve cualquier Command de escritura (por defecto, éxito).</summary>
        public Result Escritura { get; set; } = Result.Exito();

        /// <summary>Id que devuelve el alta de una plantilla.</summary>
        public Guid Creada { get; set; }

        public IReadOnlyList<TipoDocumentoListaDto> Tipos { get; set; } =
        [
            Tipo(TipoLegalId, "Aptitud médica", AmbitoAplicacion.Trabajador),
            Tipo(TipoPropioId, "Registro de entrega de EPI", AmbitoAplicacion.Trabajador),
            Tipo(TipoLibreId, "Formación en altura", AmbitoAplicacion.Trabajador),
            Tipo(TipoArchivadoId, "Tipo archivado", AmbitoAplicacion.Trabajador),
            Tipo(TipoClienteId, "Tipo de Cliente", AmbitoAplicacion.Cliente),
            Tipo(TipoVehiculoId, "Revisión de la grúa", AmbitoAplicacion.Vehiculo),
        ];

        public IReadOnlyList<RequisitoParecidoDto> Parecidos { get; set; } = [];

        /// <summary>Los tipos que no salen con <c>ParaAltaNueva</c>, como los archivados en el catálogo real.</summary>
        public HashSet<Guid> Archivados { get; } = [TipoArchivadoId];

        public ListaSegura<object> Enviadas { get; } = [];

        /// <summary>Si se fija, sustituye la lectura del detalle (para retener una lectura y soltarla después).</summary>
        public Func<ObtenerPlantillaRequisitosPorIdQuery, Task<PlantillaRequisitosDto?>>? LecturaDetalle { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            await Task.Yield();
            if (request is ObtenerPlantillaRequisitosPorIdQuery porId && LecturaDetalle is { } lectura)
                return (TResponse)(object?)(await lectura(porId))!;
            if (request is ObtenerPlantillaRequisitosPorIdQuery && CargaDetalle is { } carga)
                await carga.Task;
            if (request is ObtenerEquivalenciasDocumentalesQuery)
                await LecturaEquivalencias;
            if (request is CrearEquivalenciaDocumentalCommand or RetirarEquivalenciaDocumentalCommand)
                await EscrituraEquivalencia;
            return (TResponse)(request switch
            {
                ObtenerImpactoRequisitoInboundQuery { AltaEspecifica: not null } => new ImpactoRequisitoInboundDto(DateTime.UtcNow, 0, 0) { PerdidasDeAcceso = 3, SelloDelImpacto = "previa" },
                ObtenerPlantillasRequisitosQuery when FallaLaLista => throw new InvalidOperationException("sin lista"),
                ObtenerPlantillasRequisitosQuery => new PaginaPlantillasRequisitos(Plantillas, Plantillas.Count, 1, 100, Altas),
                ObtenerPlantillaRequisitosPorIdQuery => (object?)Detalle!,
                ObtenerEquivalenciasDocumentalesQuery => (object?)Documentales!,
                ObtenerCatalogoBaseQuery => new CatalogoBaseDto([new ActividadCatalogoDto(ActividadId, "A-1", "Mantenimiento industrial", [])], []),
                ObtenerCentrosParaGestionInboundQuery => Centros,
                ObtenerTiposDocumentoQuery { ParaAltaNueva: true } => Tipos.Where(t => !Archivados.Contains(t.Id)).ToList() as IReadOnlyList<TipoDocumentoListaDto>,
                ObtenerTiposDocumentoQuery => Tipos,
                CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos.CrearPlantillaRequisitosCommand => (object)Result.Exito(Creada),
                CrearEquivalenciaDocumentalCommand
                    or CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand
                    or CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand =>
                    (object)(Escritura.EsExitoso ? Result.Exito(Guid.NewGuid()) : Result.Fallo<Guid>(Escritura.Error)),
                RetirarEquivalenciaDocumentalCommand
                    or CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand
                    or CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla.RetirarRequisitoPlantillaCommand
                    or CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos.RetirarPlantillaRequisitosCommand => Escritura,
                BuscarRequisitosParecidosQuery => Parecidos,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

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

    private MediadorDePrueba Preparar(bool conDatos = true, bool falla = false)
    {
        var detalle = new PlantillaRequisitosDto(
            PlantillaId, TipoPlantillaRequisitos.PorActividad, ActividadId, true, VersionPlantilla,
            [
                Requisito(ReqLegalId, TipoLegalId, OrigenRequisito.LegalN1, EntidadRequisito.Trabajador, ModoVigenciaRequisito.Fija, 12),
                Requisito(ReqPropioId, TipoPropioId, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador),
            ], PuedeEditar: true);
        var mediador = new MediadorDePrueba
        {
            Plantillas = conDatos
                ? [new PlantillaRequisitosResumenDto(PlantillaId, TipoPlantillaRequisitos.PorActividad, ActividadId, true, 2, VersionPlantilla)]
                : [],
            Detalle = detalle,
            FallaLaLista = falla,
        };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ResolutorPlantillasRequisitos>();
        // La implementación vacía que se registra en Program: sin backend de resolución por capas, la pantalla enseña «—».
        Services.AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitosNoDisponible>();
        return mediador;
    }

    private static IRenderedComponent<T> Cargada<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    // El buscador no devuelve al árbol lo que se teclea (CampoTexto lo deja en el DOM para no pisar pulsaciones), así que su atributo
    // value no dice si ya ha filtrado: se espera el efecto del filtro en la pantalla.
    private static void FiltrarSinCoincidencias(IRenderedComponent<PlantillasRequisitos> cut, string texto)
    {
        cut.Find("input[data-filtro-pantalla]").Input(texto);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ninguna plantilla coincide con el filtro."));
    }

    private static IRenderedComponent<PlantillasRequisitos> ConVistaAbierta(IRenderedComponent<PlantillasRequisitos> cut)
    {
        cut.WaitForElement("tr[data-plantilla].fila-pulsable .nombre-abre-vista-rapida").Click();
        return cut;
    }

    // ------------------------------------------------------------ Listado (tarjeta 17)

    [Fact]
    public async Task La_fila_abre_la_vista_rapida_con_la_ficha_completa_y_cerrarla_la_quita()
    {
        var mediador = Preparar();

        var cut = Cargada(Render<PlantillasRequisitos>());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerPlantillaRequisitosPorIdQuery>().Should().BeEmpty("sin abrir ninguna no se leen requisitos");

        ConVistaAbierta(cut);
        cut.WaitForAssertion(() => cut.Find("[role=dialog] h2").TextContent.Should().Contain("Mantenimiento industrial"));
        cut.Find("[role=dialog] a.drawer-lectura-abrir").GetAttribute("href").Should().Be($"/inbound/plantillas/{PlantillaId}/requisitos");

        await cut.Find("[role=dialog] button[aria-label='Cerrar']").ClickAsync();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Al_elegir_otra_plantilla_antes_de_que_llegue_la_primera_la_segunda_sigue_cargando_sin_dar_error()
    {
        var mediador = Preparar();
        var otra = Guid.NewGuid();
        var primera = new TaskCompletionSource<PlantillaRequisitosDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var segunda = new TaskCompletionSource<PlantillaRequisitosDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Plantillas = [mediador.Plantillas.Single(), mediador.Plantillas.Single() with { Id = otra, RequisitosActivos = 0 }];
        mediador.LecturaDetalle = q => q.Id == PlantillaId ? primera.Task : segunda.Task;
        var cut = Cargada(Render<PlantillasRequisitos>());
        // En el despachador: buscar y pulsar sin que se repinte en medio.
        Task Abrir(Guid id) => cut.InvokeAsync(() => cut.Find($"tr[data-plantilla='{id}'] .nombre-abre-vista-rapida").ClickAsync());
        var abrirPrimera = Abrir(PlantillaId);
        var abrirSegunda = Abrir(otra);
        // Los dos clics tienen que estar atendidos antes de que llegue la primera respuesta: con carga, podía adelantarse.
        await cut.InvokeAsync(() => { });

        primera.SetResult(mediador.Detalle);
        await abrirPrimera;

        cut.Find("[role=dialog]").TextContent.Should().NotContain("Reintentar", "la lectura de la segunda sigue en curso");
        cut.FindAll("[role=dialog] .esqueleto-lista").Should().NotBeEmpty();

        segunda.SetResult(mediador.Detalle! with { Id = otra, Requisitos = [] });
        await abrirSegunda;

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .esqueleto-lista").Should().BeEmpty());
        cut.Find("[role=dialog]").TextContent.Should().NotContain("Reintentar");
    }

    [Fact]
    public void Una_plantilla_sin_requisitos_lo_dice_en_la_fila_y_la_busqueda_sin_resultados_ofrece_quitar_filtros()
    {
        var mediador = Preparar();
        mediador.Plantillas = [mediador.Plantillas.Single() with { RequisitosActivos = 0 }];

        var cut = Cargada(Render<PlantillasRequisitos>());
        cut.Find("tr[data-plantilla] td.col-estado").TextContent.Should().Contain("Sin requisitos").And.Contain("No pide ningún documento");

        FiltrarSinCoincidencias(cut, "nada que coincida");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Quitar filtros").Click();
        cut.WaitForAssertion(() => cut.FindAll("tr[data-plantilla]").Should().ContainSingle());
    }

    [Fact]
    public async Task Crear_con_un_filtro_que_la_oculta_quita_el_filtro_y_abre_la_recien_creada()
    {
        var mediador = Preparar();
        var centro = Guid.NewGuid();
        mediador.Centros = [new(centro, "Planta Norte", "Delta", "Delta")];
        mediador.Altas = new(true, null, null);
        var cut = Cargada(Render<PlantillasRequisitos>());
        FiltrarSinCoincidencias(cut, "nada que coincida");

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Añadir").ClickAsync(new());
        await cut.FindAll("input[name=alta-nivel]").Single(r => r.ParentElement!.TextContent.Trim() == "Centro")
            .ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("[role=dialog] select").ChangeAsync(new ChangeEventArgs { Value = centro.ToString() });
        var nueva = new PlantillaRequisitosResumenDto(Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, centro, true, 0, VersionPlantilla);
        mediador.Plantillas = [.. mediador.Plantillas, nueva];
        mediador.Escritura = Result.Exito();
        mediador.Creada = nueva.Id;
        mediador.Detalle = new(nueva.Id, TipoPlantillaRequisitos.DeCentro, centro, true, VersionPlantilla, [], PuedeEditar: true);
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Añadir").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[role=dialog] h2").TextContent.Should().Contain("Planta Norte"));
        cut.Find("tr.pl-seleccionada").TextContent.Should().Contain("Planta Norte");
        cut.FindAll("tr[data-plantilla]").Should().HaveCount(2, "el filtro que ocultaba la nueva se ha quitado");
    }

    [Fact]
    public void El_listado_enseña_la_plantilla_su_nivel_los_requisitos_y_sin_dato_de_contratos()
    {
        Preparar();

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.Markup.Should().Contain("Plantillas de requisitos");
        cut.Markup.Should().Contain("Mantenimiento industrial");
        cut.Markup.Should().Contain("Actividad");
        // Requisito legal: lo pone TALVEG, sin Editar; el propio sí se edita. Contratos: sin dato hasta B-15.
        var filaLegal = cut.Find($"tr[data-requisito='{ReqLegalId}']");
        filaLegal.TextContent.Should().Contain("Lo pone TALVEG").And.Contain("No admite No aplica");
        filaLegal.QuerySelectorAll("a[href*='?editar=']").Should().BeEmpty();
        cut.Markup.Should().Contain("5 años");
        cut.Markup.Should().Contain("Aptitud médica");
        cut.Markup.Should().Contain("1 año");
        cut.FindAll("a[href*='?editar=']").Should().ContainSingle()
            .Which.GetAttribute("href").Should().EndWith($"?editar={ReqPropioId}");
        cut.Markup.Should().Contain($"/inbound/plantillas/{PlantillaId}/requisitos?anadir=true");
        cut.Markup.Should().Contain("Contratos de acceso que la usan: sin dato");
        cut.Markup.Should().NotContain("Usada en 0");
    }

    [Fact]
    public void La_vista_rapida_muestra_la_descripcion_el_criterio_del_requisito_y_la_obligacion_solo_para_lectura()
    {
        var mediador = Preparar();
        mediador.Tipos = mediador.Tipos.Select(t => t.Id == TipoPropioId
            ? t with { Descripcion = "Justificante de la entrega", CriteriosValidacion = "Texto del catálogo" } : t).ToList();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId
                ? r with { Criterio = "Comprobar la firma", BloqueaAcceso = false } : r).ToList()
        };

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));
        var propia = cut.WaitForElement($"tr[data-requisito='{ReqPropioId}']");
        propia.TextContent.Should().Contain("Justificante de la entrega").And.Contain("Se comprueba: Comprobar la firma")
            .And.NotContain("Texto del catálogo");
        var casilla = propia.QuerySelector("input[type=checkbox]")!;
        casilla.HasAttribute("disabled").Should().BeTrue();
        casilla.HasAttribute("checked").Should().BeFalse();
        var legal = cut.Find($"tr[data-requisito='{ReqLegalId}']");
        legal.QuerySelector("input[disabled][checked]").Should().NotBeNull();
        legal.QuerySelector("[data-pieza=descripcion], [data-pieza=criterio]").Should().BeNull();
    }

    [Fact]
    public void Sin_plantillas_enseña_el_estado_vacio_con_su_accion()
    {
        Preparar(conDatos: false);

        var cut = Cargada(Render<PlantillasRequisitos>());

        cut.Markup.Should().Contain("Todavía no hay plantillas de requisitos");
        cut.Markup.Should().Contain("Añadir");
    }

    [Fact]
    public void Si_la_lectura_falla_dice_que_no_se_pudo_cargar_y_ofrece_reintentar()
    {
        Preparar(falla: true);

        var cut = Cargada(Render<PlantillasRequisitos>());

        cut.Markup.Should().Contain("No se han podido cargar las plantillas");
        cut.Markup.Should().Contain("Reintentar");
    }

    [Fact]
    public void El_listado_usa_la_cabecera_sin_antetitulo()
    {
        Preparar();

        var cut = Cargada(Render<PlantillasRequisitos>());

        cut.Find("h1").TextContent.Should().Contain("Plantillas de requisitos");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
    }

    [Fact]
    public void Los_requisitos_de_la_plantilla_pasan_su_contexto_de_la_cabecera_a_una_linea_secundaria()
    {
        Preparar();

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty();
        cut.Find("[data-pieza=contexto-plantilla]").TextContent.Should().Contain("Plantilla «Mantenimiento industrial»");
    }

    // ------------------------------------------------------------ Editar requisito (tarjeta 9)

    [Fact]
    public void Editar_requisito_lista_los_requisitos_y_el_panel_dice_lo_que_no_se_puede_elegir()
    {
        Preparar();

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.Markup.Should().Contain("Plantilla «Mantenimiento industrial»");
        cut.Markup.Should().Contain("Lo pone TALVEG");
        cut.Markup.Should().NotContain("Datos que lee la IA");

        cut.Find("button[aria-label='Editar requisito Registro de entrega de EPI']").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tolerancia tras el vencimiento"));
        cut.Markup.Should().Contain("Criterio de aceptación");
        cut.Markup.Should().NotContain("Formulario del Centro", "esa página no hace nada hoy y no se enlaza");
        cut.Find("[data-pieza=alcance-cambio]").TextContent.Should().Be("No se puede elegir a qué contratos de acceso se aplica este cambio.");
        cut.FindAll("tr[data-requisito].fila-pulsable .nombre-abre-vista-rapida").Should().NotBeEmpty("la fila entera abre la edición");
        cut.Find($"tr[data-requisito='{ReqLegalId}']").ClassList.Should().NotContain("fila-pulsable", "lo pone TALVEG: no se edita");
        cut.FindAll("[data-pieza='insignia-proximamente']").Should().BeEmpty("no se anuncia nada que no funcione");
        cut.FindAll("a[href$='/formulario']").Should().BeEmpty();
    }

    [Theory]
    [InlineData("CURSO PRACTICO")]
    [InlineData("andamios")]
    public void El_catalogo_busca_por_alias_y_descripcion_solo_entre_los_tipos_admitidos(string consulta)
    {
        var mediador = Preparar();
        mediador.Tipos = mediador.Tipos.Select(t => t.Id == TipoLibreId || t.Id == TipoArchivadoId || t.Id == TipoClienteId
            ? t with { Descripcion = "Curso práctico de trabajo en altura", Aliases = ["Andamios"] } : t).ToList();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForElement("button[aria-label='Añadir requisito']").Click();
        cut.WaitForElement("#cfg-elegir[aria-expanded=false]").Click();
        cut.Find("#cfg-opciones:not([hidden]) input[type=search]").Input(consulta);

        cut.WaitForAssertion(() => cut.FindAll("#cfg-opciones button[role=option]").Should().ContainSingle());
        var opcion = cut.Find("#cfg-opciones button[role=option]");
        opcion.TextContent.Should().Contain("Formación en altura").And.Contain("Curso práctico de trabajo en altura");
        opcion.Click();
        cut.Find("#cfg-elegir[aria-expanded=false]").TextContent.Should().Contain("Formación en altura");
        cut.Find("#cfg-opciones").HasAttribute("hidden").Should().BeTrue();
        cut.Find("[data-pieza=catalogo-requisitos] [data-pieza=descripcion]").TextContent.Should().Contain("Curso práctico de trabajo en altura");
        cut.FindAll("[data-pieza=descripcion-propia]").Should().BeEmpty();
    }

    [Fact]
    public void Anadir_un_requisito_del_catalogo_envia_origen_PropioTenant_y_la_Version_leida()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        // Los tipos que ya están en la plantilla salen deshabilitados; «Formación en altura» es libre.
        cut.Find("input[type='search']").Input("altura");
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().ContainSingle());
        cut.Find("button[role='option']").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Se añadirá"));
        cut.WaitForAssertion(() => cut.FindAll("button").Where(b => b.TextContent.Trim() == "Guardar").Should().NotBeEmpty());
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>()
            .Should().ContainSingle());
        var enviado = mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Single();
        enviado.Atributos.Origen.Should().Be(OrigenRequisito.PropioTenant);
        enviado.Version.Should().Be(VersionPlantilla);
        enviado.TipoDocumentoId.Should().Be(TipoLibreId);
    }

    [Fact]
    public void Editar_requisito_sin_requisitos_enseña_el_estado_vacio()
    {
        var mediador = Preparar();
        mediador.Detalle = new PlantillaRequisitosDto(PlantillaId, TipoPlantillaRequisitos.PorActividad, ActividadId, true, VersionPlantilla, [], PuedeEditar: true);

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Esta plantilla todavía no tiene requisitos."));
    }

    // ------------------------------------------------------------ Estado de los botones elegidos (aria con valor «true»/«false»)

    // Un bool a secas se pinta como el atributo sin valor (o no se pinta), y ni el CSS ni el lector de pantalla distinguen lo elegido.
    private static string?[] Estados(IRenderedComponent<RequisitosPlantilla> cut, string grupo, string atributo = "aria-pressed") =>
        cut.FindAll($"[aria-labelledby='{grupo}'] button").Select(b => b.GetAttribute(atributo)).ToArray();

    [Fact]
    public void En_un_requisito_del_Trabajador_contratacion_vigencia_y_tolerancia_dicen_true_o_false()
    {
        Preparar();
        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);

        Estados(cut, "e-con").Should().NotBeEmpty().And.OnlyContain(v => v == "true");
        Estados(cut, "e-vig").Should().OnlyContain(v => v == "true" || v == "false").And.ContainSingle(v => v == "true");
        Estados(cut, "e-tol").Should().OnlyContain(v => v == "true" || v == "false").And.ContainSingle(v => v == "true");

        cut.FindAll("[aria-labelledby='e-con'] button")[0].Click();
        cut.WaitForAssertion(() => Estados(cut, "e-con")[0].Should().Be("false"));
    }

    [Fact]
    public void En_un_requisito_de_la_Empresa_contratista_Se_pide_a_dice_true_o_false()
    {
        var mediador = Preparar();
        ConRequisitoDeEmpresa(mediador, DestinatarioRequisito.Extranjeros);
        var cut = AbrirEdicion(NombreTipoEmpresa);

        foreach (var atributo in new[] { "aria-checked", "aria-pressed" })
            Estados(cut, "e-ori", atributo).Should().HaveCount(3)
                .And.OnlyContain(v => v == "true" || v == "false").And.ContainSingle(v => v == "true");
    }

    [Fact]
    public void Al_anadir_un_requisito_el_catalogo_y_la_entidad_del_propio_dicen_true_o_false()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").Should().OnlyContain(b => b.GetAttribute("aria-selected") == "false");

        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option'][aria-selected='true']").Should().ContainSingle());

        cut.Find("#cfg-elegir").Click();
        cut.Find("input[type='search']").Input("Carné de carretillero");
        cut.WaitForElement(".cfg-nuevo-fila button").Click();
        cut.WaitForAssertion(() => Estados(cut, "e-ent").Should().Equal("true", "false", "false"));
    }

    [Fact]
    public void La_fila_de_la_plantilla_abierta_dice_aria_selected_true_y_antes_false()
    {
        Preparar();
        var cut = Cargada(Render<PlantillasRequisitos>());
        cut.Find("tr[data-plantilla]").GetAttribute("aria-selected").Should().Be("false");

        ConVistaAbierta(cut);

        cut.WaitForAssertion(() => cut.Find("tr[data-plantilla]").GetAttribute("aria-selected").Should().Be("true"));
    }

    // ------------------------------------------------------------ Añadir plantilla sin nada que elegir

    [Fact]
    public async Task Anadir_plantilla_distingue_un_nivel_sin_opciones_de_uno_en_el_que_todas_tienen_plantilla()
    {
        Preparar();
        var cut = Cargada(Render<PlantillasRequisitos>());
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Añadir").ClickAsync(new());

        // Actividad: la única del catálogo ya tiene su plantilla.
        cut.Find("[role=dialog]").TextContent.Should().Contain("Todas las opciones de este nivel ya tienen plantilla.")
            .And.NotContain("Todavía no hay ninguna opción");

        // Riesgo: el catálogo no trae ninguno.
        await cut.FindAll("input[name=alta-nivel]").Single(r => r.ParentElement!.TextContent.Trim() == "Riesgo")
            .ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Find("[role=dialog]").TextContent.Should().Contain("Todavía no hay ninguna opción para elegir en este nivel.")
            .And.NotContain("ya tienen plantilla");
    }

    // ------------------------------------------------------------ Contratos de acceso que usan la plantilla

    private sealed class UsoFijo(int contratos) : IUsoDePlantillasRequisitos
    {
        public Task<IReadOnlyDictionary<Guid, int>> ContratosPorPlantillaAsync(
            IReadOnlyCollection<PlantillaRequisitosResumenDto> plantillas, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, int>>(plantillas.ToDictionary(p => p.Id, _ => contratos));
    }

    [Theory]
    [InlineData(1, "Usada en 1 contrato de acceso")]
    [InlineData(2, "Usada en 2 contratos de acceso")]
    public void La_vista_rapida_concuerda_el_numero_de_contratos_de_acceso(int contratos, string texto)
    {
        Preparar();
        Services.AddScoped<IUsoDePlantillasRequisitos>(_ => new UsoFijo(contratos));

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain(texto));
        if (contratos == 1)
            cut.Find("[role=dialog]").TextContent.Should().NotContain("1 contratos");
    }

    // ------------------------------------------------------------ «Obligatorio», buscador y descripción por documento

    private static string Casilla(string nombre) => $"input[type=checkbox][aria-label='Obligatorio: {nombre}']";

    [Fact]
    public async Task Desmarcar_Obligatorio_envia_solo_ese_cambio_con_la_Version_leida()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        var leido = mediador.Detalle!.Requisitos.Single(r => r.Id == ReqPropioId);

        await cut.Find(Casilla("Registro de entrega de EPI")).ChangeAsync(new ChangeEventArgs { Value = false });

        var enviado = mediador.Enviadas.OfType<EditarRequisitoPlantillaCommand>().Should().ContainSingle().Which;
        enviado.RequisitoId.Should().Be(ReqPropioId);
        enviado.Version.Should().Be(VersionPlantilla);
        enviado.Atributos.Should().BeEquivalentTo(new AtributosRequisito(leido.Origen, leido.ModoVigencia, leido.VigenciaMeses,
            leido.ToleranciaDias, false, leido.Criterio, leido.SePideA, leido.TiposContratacion, leido.Equivalencias, leido.AmbitoDocumento));
    }

    [Fact]
    public void Lo_que_pone_TALVEG_sale_marcado_y_fijo()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        var legal = cut.Find($"tr[data-requisito='{ReqLegalId}'] input[type=checkbox]");

        legal.HasAttribute("checked").Should().BeTrue();
        legal.HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void El_alta_obligatoria_avisa_de_que_se_exige_al_guardar_y_sin_marcarla_no()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=se-exige-al-guardar]").TextContent.Should().Contain("Se exige en cuanto lo guardes"));
        cut.Find("input[aria-describedby='e-obligatorio']").Change(false);

        cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().BeEmpty();
    }

    [Fact]
    public void Editar_para_hacerlo_obligatorio_no_promete_que_se_exija_al_guardar()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId ? r with { BloqueaAcceso = false } : r).ToList()
        };
        var cut = AbrirEdicion("Registro de entrega de EPI");

        cut.Find("input[aria-describedby='e-obligatorio']").Change(true);

        cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().BeEmpty("la edición solo vale para las altas posteriores");
    }

    [Fact]
    public void El_alta_de_un_requisito_de_vehiculo_no_promete_que_impida_la_entrada()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.Find("input[type='search']").Input("Permiso de la grúa torre");
        cut.WaitForAssertion(() => cut.FindAll("button[aria-label^='Crear']").Should().ContainSingle());
        cut.Find("button[aria-label^='Crear']").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().ContainSingle());

        cut.Find("#e-obligatorio").TextContent.Should().Contain("sin el documento no se puede entrar", "control positivo: es de un Trabajador");

        cut.FindAll("[aria-labelledby='e-ent'] button").Last().Click();

        cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().BeEmpty();
        cut.Find("#e-obligatorio").TextContent.Should().Contain("no impiden la entrada").And.NotContain("no se puede entrar");
    }

    [Theory]
    [InlineData("es-ES", "Editar requisito", "no impiden la entrada", "a partir de ahora")]
    [InlineData("ca-ES", "Edita el requisit", "no impedeixen l'entrada", "a partir d'ara")]
    public void Al_editar_un_requisito_de_vehiculo_la_ayuda_dice_que_no_impide_la_entrada_y_desde_cuando_vale(
        string cultura, string boton, string ayuda, string desde)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId ? r with { Entidad = EntidadRequisito.VehiculoOMaquina } : r).ToList()
        };
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
            cut.WaitForElement($"button[aria-label='{boton} Registro de entrega de EPI']").Click();

            cut.WaitForElement("#e-obligatorio").TextContent.Should().Contain(ayuda).And.Contain(desde);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", true, "Los documentos de un vehículo o máquina no impiden la entrada")]
    [InlineData("ca-ES", true, "Els documents d'un vehicle o una màquina no impedeixen l'entrada")]
    [InlineData("es-ES", false, null)]
    public void El_listado_aclara_que_lo_de_un_vehiculo_no_impide_la_entrada_solo_si_hay_alguno(string cultura, bool conVehiculo, string? texto)
    {
        var mediador = Preparar();
        if (conVehiculo)
            mediador.Detalle = mediador.Detalle! with
            {
                Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId ? r with { Entidad = EntidadRequisito.VehiculoOMaquina } : r).ToList()
            };
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
            cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

            if (texto is null) cut.FindAll("[data-pieza=ayuda-vehiculo]").Should().BeEmpty();
            else cut.Find("[data-pieza=ayuda-vehiculo]").TextContent.Should().Contain(texto);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Cambiar_Obligatorio_envia_el_valor_de_la_casilla_y_no_el_contrario_de_lo_leido()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        var leido = mediador.Detalle!.Requisitos.Single(r => r.Id == ReqPropioId).BloqueaAcceso;

        // La casilla llega con el valor ya guardado (por ejemplo, tras un intento fallido): no hay nada que cambiar.
        await cut.Find(Casilla("Registro de entrega de EPI")).ChangeAsync(new ChangeEventArgs { Value = leido });

        mediador.Enviadas.OfType<EditarRequisitoPlantillaCommand>().Should().BeEmpty();
    }

    [Fact]
    public void Un_requisito_de_nivel_legal_no_se_puede_desmarcar_aunque_su_origen_sea_otro()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos
                .Select(r => r.Id == ReqPropioId ? r with { NivelOrigen = NivelExigencia.N1, BloqueaAcceso = true } : r).ToList()
        };

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.Find(Casilla("Registro de entrega de EPI")).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void El_buscador_deja_solo_los_documentos_que_casan_y_dice_cuando_no_hay_ninguno()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.FindAll("tr[data-requisito]").Should().HaveCount(2));

        cut.Find("input[aria-label='Filtrar por documento']").Input("epi");
        cut.WaitForAssertion(() => cut.FindAll("tr[data-requisito]").Should().ContainSingle()
            .Which.GetAttribute("data-requisito").Should().Be(ReqPropioId.ToString()));

        cut.Find("input[aria-label='Filtrar por documento']").Input("zzz");
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=sin-coincidencias]").Should().ContainSingle());
    }

    // ------------------------------------------------------------ Escritura: errores, versión y opciones que admite el dominio

    private IRenderedComponent<RequisitosPlantilla> AbrirEdicion(string nombre)
    {
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(nombre));
        cut.Find($"button[aria-label='Editar requisito {nombre}']").Click();
        // Los campos ya se ven durante la lectura de equivalencias. Esperamos al repintado antes de interactuar con ellos.
        cut.WaitForAssertion(() => cut.Find(Documentales).QuerySelector("[aria-busy='true']").Should().BeNull());
        return cut;
    }

    private IRenderedComponent<RequisitosPlantilla> AbrirEdicionDeEpi(bool cambiarTolerancia = true)
    {
        var cut = AbrirEdicion("Registro de entrega de EPI");
        if (cambiarTolerancia)
        {
            cut.FindAll("button").First(b => b.TextContent.Trim() == "7 días").Click();
            cut.WaitForAssertion(() => cut.FindAll("button[aria-pressed='true']").Should().Contain(b => b.TextContent.Trim() == "7 días"));
        }
        return cut;
    }

    // El campo se localiza por su etiqueta asociada (<label for>): si dejara de estarlo, la prueba falla aquí.
    private static Task EscribirEquivalenciasAsync(IRenderedComponent<RequisitosPlantilla> cut, string texto)
    {
        var etiqueta = cut.FindAll("label").Single(l => l.TextContent.Trim() == "Equivalencias para extranjeros");
        return cut.Find($"textarea#{etiqueta.GetAttribute("for")}").InputAsync(new ChangeEventArgs { Value = texto });
    }

    private static void Guardar(IRenderedComponent<RequisitosPlantilla> cut) =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();

    private const string Documentales = "[data-pieza='equivalencias-documentales']";
    private const string AvisoPanel = ".drawer-aviso .alerta-formulario-panel[role='alert']";
    private const string RetirarEquivalencia = "button[aria-label='Retirar equivalencia de Formación en altura']";

    [Fact]
    public async Task El_tipo_propio_archivado_impide_anadir_equivalencias_pero_permite_retirarlas()
    {
        var mediador = Preparar();
        ConEpi(mediador, DestinatarioRequisito.Todos, TiposContratacion.Todos, []);
        mediador.Archivados.Add(TipoPropioId);
        var fila = new EquivalenciaDocumentalDto(Guid.NewGuid(), TipoLibreId, Guid.NewGuid());
        mediador.Documentales = new([fila], true, true);

        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        cut.FindAll($"{Documentales} select").Should().BeEmpty();
        cut.FindAll($"{Documentales} button").Should().NotContain(b => b.TextContent.Trim() == "Añadir equivalencia");
        cut.Find(Documentales).TextContent.Should().Contain("El tipo de documento del requisito está archivado").And.NotContain("N1");

        await cut.Find(RetirarEquivalencia).ClickAsync(new());
        mediador.Enviadas.OfType<RetirarEquivalenciaDocumentalCommand>().Should()
            .Equal(new RetirarEquivalenciaDocumentalCommand(fila.Id, fila.Version));
    }

    [Fact]
    public async Task Si_se_archiva_el_tipo_con_el_panel_abierto_la_relectura_bloquea_el_alta_incluso_al_retirar_la_ultima_equivalencia()
    {
        var mediador = Preparar();
        var primera = new EquivalenciaDocumentalDto(Guid.NewGuid(), TipoLegalId, Guid.NewGuid());
        var segunda = new EquivalenciaDocumentalDto(Guid.NewGuid(), TipoLibreId, Guid.NewGuid());
        mediador.Documentales = new([primera, segunda], true, true);
        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);
        cut.FindAll($"{Documentales} select").Should().ContainSingle();

        // Las referencias de la pantalla siguen incluyendo el tipo propio.
        mediador.Documentales = new([segunda with { TipoRequisitoArchivado = true }], true, false, TipoRequisitoArchivado: true);
        await cut.Find("button[aria-label='Retirar equivalencia de Aptitud médica']").ClickAsync(new());
        ComprobarAltaBloqueada();

        mediador.Documentales = new([], true, false, TipoRequisitoArchivado: true);
        await cut.Find(RetirarEquivalencia).ClickAsync(new());
        cut.FindAll($"{Documentales} .cfg-nuevo-fila").Should().BeEmpty();
        ComprobarAltaBloqueada();
        mediador.Enviadas.OfType<RetirarEquivalenciaDocumentalCommand>().Should().Equal(
            new RetirarEquivalenciaDocumentalCommand(primera.Id, primera.Version),
            new RetirarEquivalenciaDocumentalCommand(segunda.Id, segunda.Version));

        void ComprobarAltaBloqueada()
        {
            cut.FindAll($"{Documentales} select").Should().BeEmpty();
            cut.FindAll($"{Documentales} button").Should().NotContain(b => b.TextContent.Trim() == "Añadir equivalencia");
            cut.Find(Documentales).TextContent.Should().Contain("El tipo de documento del requisito está archivado").And.NotContain("N1");
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task La_fila_avisa_solo_si_la_consulta_indica_que_ya_no_acredita_y_permite_retirarla(
        bool propioArchivado, bool equivalenteArchivado, bool referenciasActualizadas)
    {
        var mediador = Preparar();
        if (referenciasActualizadas && propioArchivado) mediador.Archivados.Add(TipoPropioId);
        if (referenciasActualizadas && equivalenteArchivado) mediador.Archivados.Add(TipoLibreId);
        var fila = new EquivalenciaDocumentalDto(Guid.NewGuid(), TipoLibreId, Guid.NewGuid(), propioArchivado, equivalenteArchivado);
        mediador.Documentales = new([fila, new(Guid.NewGuid(), TipoLegalId, Guid.NewGuid(), propioArchivado)], true, !propioArchivado, propioArchivado);

        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        var filas = cut.FindAll($"{Documentales} .cfg-nuevo-fila");
        filas.Should().HaveCount(2);
        filas[0].TextContent.Should().Contain("Formación en altura");
        if (propioArchivado || equivalenteArchivado)
        {
            var marcas = filas[0].QuerySelectorAll(".badge-neutro").Select(m => m.TextContent.Trim()).ToArray();
            marcas.Contains("Se archivó el tipo del requisito").Should().Be(propioArchivado);
            marcas.Contains("Se archivó el tipo equivalente").Should().Be(equivalenteArchivado);
            filas[0].TextContent.Should().Contain("no acredita el requisito")
                .And.Contain("bloqueo por un «No apto» vigente del tipo equivalente").And.Contain("hay que retirar la equivalencia");
        }
        else
        {
            filas[0].QuerySelector(".badge").Should().BeNull();
            filas[0].TextContent.Should().NotContain("no acredita");
        }
        filas[1].QuerySelectorAll(".badge-neutro").Length.Should().Be(propioArchivado ? 1 : 0);
        if (propioArchivado)
            filas[1].QuerySelector(".badge-neutro")!.TextContent.Trim().Should().Be("Se archivó el tipo del requisito");

        await cut.WaitForElement(RetirarEquivalencia).ClickAsync(new());
        mediador.Enviadas.OfType<RetirarEquivalenciaDocumentalCommand>().Should()
            .Equal(new RetirarEquivalenciaDocumentalCommand(fila.Id, fila.Version));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void En_catalan_se_identifican_ambos_tipos_archivados_y_solo_se_indica_la_retirada_si_se_puede_editar(bool puedeEditar)
    {
        var mediador = Preparar();
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid(), true, true)], puedeEditar, false, TipoRequisitoArchivado: true);
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
            cut.WaitForElement("button[aria-label='Edita el requisit Registro de entrega de EPI']").Click();
            var fila = cut.WaitForElement($"{Documentales} .cfg-nuevo-fila");
            fila.TextContent.Should().Contain("S’ha arxivat el tipus del requisit").And.Contain("S’ha arxivat el tipus equivalent")
                .And.Contain("no acredita el requisit").And.Contain("bloqueig per un «No apte»");
            fila.TextContent.Contains("cal retirar l’equivalència").Should().Be(puedeEditar);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_envia_los_identificadores_y_relee_tambien_si_ya_existe(bool duplicada)
    {
        var mediador = Preparar();
        ConEpi(mediador, DestinatarioRequisito.Todos, TiposContratacion.Todos, ["Texto previo"]);
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.FindAll($"{Documentales} select").Should().ContainSingle());
        cut.FindAll($"{Documentales} option").Select(o => o.GetAttribute("value")).Should()
            .BeEquivalentTo(new[] { "", TipoLegalId.ToString(), TipoLibreId.ToString() },
                "se excluyen el tipo propio, los archivados y los de otro sujeto");
        await cut.Find($"{Documentales} select").ChangeAsync(new ChangeEventArgs { Value = TipoLibreId.ToString() });
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        if (duplicada) mediador.Escritura = Result.Fallo(EquivalenciaDocumentalErrores.YaExiste);
        await cut.FindAll($"{Documentales} button").Single(b => b.TextContent.Trim() == "Añadir equivalencia").ClickAsync(new());

        cut.FindAll(".boton-espera-check").Should().BeEmpty();
        cut.FindAll(RetirarEquivalencia).Should().ContainSingle();
        mediador.Enviadas.OfType<CrearEquivalenciaDocumentalCommand>().Should()
            .Equal(new CrearEquivalenciaDocumentalCommand(TipoLibreId, ReqPropioId));
        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.RequisitoId == ReqPropioId);
        cut.FindAll($"{Documentales} option[value='{TipoLibreId}']").Should().BeEmpty();
        if (duplicada)
            cut.Find(AvisoPanel).TextContent.Should().Be("Este tipo de documento ya cubre el requisito.");
        else
            cut.FindAll(AvisoPanel).Should().BeEmpty();
        cut.Find(Documentales).TextContent.Should().NotContain("ya cubre el requisito");
        mediador.Escritura = Result.Exito();
        Guardar(cut);
        EdicionEnviada(cut, mediador).Atributos.Equivalencias.Should().Equal("Texto previo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_retirada_usa_la_version_leida_y_el_conflicto_actualiza_la_fila_sin_perder_el_borrador(bool conflicto)
    {
        var mediador = Preparar();
        var fila = new EquivalenciaDocumentalDto(Guid.NewGuid(), TipoLibreId, Guid.NewGuid());
        mediador.Documentales = new([fila], true, true);
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        await EscribirEquivalenciasAsync(cut, "Texto en edición");
        var actualizada = fila with { Version = Guid.NewGuid() };
        if (conflicto)
        {
            mediador.Escritura = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto"));
            mediador.Documentales = new([actualizada], true, true);
            await cut.Find(RetirarEquivalencia).ClickAsync(new());
            cut.FindAll(".boton-espera-check").Should().BeEmpty();
            cut.Find(AvisoPanel).TextContent.Should().Contain("La equivalencia ha cambiado");
            mediador.Escritura = Result.Exito();
        }
        mediador.Documentales = new([], true, true);
        await cut.Find(RetirarEquivalencia).ClickAsync(new());

        cut.FindAll(".boton-espera-check").Should().BeEmpty();
        cut.FindAll($"{Documentales} option[value='{TipoLibreId}']").Should().ContainSingle();
        cut.FindAll(AvisoPanel).Should().BeEmpty();
        cut.FindAll(RetirarEquivalencia).Should().BeEmpty();
        var retiradas = mediador.Enviadas.OfType<RetirarEquivalenciaDocumentalCommand>().ToArray();
        retiradas.Should().HaveCount(conflicto ? 2 : 1);
        retiradas.First().Should().Be(new RetirarEquivalenciaDocumentalCommand(fila.Id, fila.Version));
        if (conflicto) retiradas.Last().Version.Should().Be(actualizada.Version);
        Guardar(cut);
        var edicion = EdicionEnviada(cut, mediador);
        edicion.Version.Should().Be(VersionPlantilla);
        edicion.Atributos.Equivalencias.Should().Equal("Texto en edición");
        edicion.Atributos.ToleranciaDias.Should().Be(7);
    }

    [Fact]
    public async Task El_fallo_de_lectura_no_es_una_lista_vacia_y_recargar_muestra_la_carga_hasta_recuperar_las_filas()
    {
        var mediador = Preparar();
        mediador.LecturaEquivalencias = Task.FromException(new InvalidOperationException());
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.Find(AvisoPanel).TextContent.Should().Contain("No se han podido consultar las equivalencias"));
        cut.Find(Documentales).TextContent.Should().NotContain("No hay equivalencias");
        var recargar = cut.Find($"{Documentales} button");
        recargar.TextContent.Trim().Should().Be("Recargar equivalencias");

        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.LecturaEquivalencias = lectura.Task;
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        var recarga = recargar.ClickAsync(new());
        try
        {
            cut.WaitForAssertion(() => cut.FindAll($"{Documentales} [aria-busy='true']").Should().ContainSingle());
            cut.FindAll(AvisoPanel).Should().BeEmpty();
            cut.Find(Documentales).TextContent.Should().NotContain("No hay equivalencias");
        }
        finally
        {
            lectura.SetResult();
        }
        await recarga;
        cut.FindAll($"{Documentales} [aria-busy='true'], {Documentales} [role='alert']").Should().BeEmpty();
        cut.FindAll(AvisoPanel).Should().BeEmpty();
        cut.FindAll(RetirarEquivalencia).Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Los_dos_errores_comparten_el_aviso_fijo_recargar_solo_limpia_el_documental_y_reabrir_limpia_ambos()
    {
        var mediador = Preparar();
        mediador.LecturaEquivalencias = Task.FromException(new InvalidOperationException());
        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);
        cut.WaitForAssertion(() => cut.Find(AvisoPanel).TextContent.Should().Contain("No se han podido consultar"));

        const string error = "No se puede guardar este requisito.";
        mediador.Escritura = Result.Fallo(Error.Crear("Requisito.Otro", error));
        Guardar(cut);
        cut.WaitForAssertion(() => cut.Find(AvisoPanel).TextContent.Should().Contain(error).And.Contain("No se han podido consultar"));
        cut.FindAll(AvisoPanel).Should().ContainSingle();

        mediador.LecturaEquivalencias = Task.CompletedTask;
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        await cut.Find($"{Documentales} button").ClickAsync(new());
        cut.Find(AvisoPanel).TextContent.Should().Be(error);
        await cut.Find(RetirarEquivalencia).ClickAsync(new());
        cut.Find(AvisoPanel).TextContent.Should().Contain(error).And.Contain("No se ha podido guardar el cambio de equivalencia");
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();

        await cut.Find(".drawer-cerrar").ClickAsync(new());
        cut.FindAll(Documentales).Should().BeEmpty();
        cut.Find("button[aria-label='Editar requisito Registro de entrega de EPI']").Click();
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        cut.FindAll(AvisoPanel).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "fallo")]
    [InlineData(false, "fallo")]
    [InlineData(false, "excepción")]
    [InlineData(false, "relectura")]
    [InlineData(true, "éxito")]
    public async Task Al_cerrar_durante_el_cambio_solo_el_fallo_o_la_incertidumbre_generan_un_toast(bool alta, string caso)
    {
        var mediador = Preparar();
        if (!alta)
            mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);
        cut.WaitForAssertion(() => cut.FindAll($"{Documentales} select").Should().ContainSingle());
        if (alta)
            await cut.Find($"{Documentales} select").ChangeAsync(new ChangeEventArgs { Value = TipoLibreId.ToString() });

        var pausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (caso == "relectura") mediador.LecturaEquivalencias = pausa.Task;
        else mediador.EscrituraEquivalencia = pausa.Task;
        if (caso != "éxito")
            mediador.Escritura = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto en el registro de EPI"));
        // El clic debe seguir pendiente al cerrar el panel. Lo esperamos después de liberar la pausa.
        var cambio = alta
            ? cut.FindAll($"{Documentales} button").Single(b => b.TextContent.Trim() == "Añadir equivalencia").ClickAsync(new())
            : cut.Find(RetirarEquivalencia).ClickAsync(new());
        try
        {
            cut.WaitForAssertion(() => mediador.Enviadas.Count(c => c is CrearEquivalenciaDocumentalCommand or RetirarEquivalenciaDocumentalCommand).Should().Be(1));
            if (caso == "relectura")
                cut.WaitForAssertion(() => cut.FindAll($"{Documentales} [aria-busy='true']").Should().ContainSingle());
            await cut.Find(".drawer-cerrar").ClickAsync(new());
            cut.FindAll(Documentales).Should().BeEmpty();
            if (caso == "relectura")
                await cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").ClickAsync(new());
            Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
        }
        finally
        {
            if (caso == "excepción") pausa.SetException(new InvalidOperationException());
            else pausa.SetResult();
        }
        await cambio;

        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().HaveCount(caso == "relectura" ? 2 : 1);
        if (caso == "relectura") cut.FindAll("[data-pieza='catalogo-requisitos']").Should().ContainSingle();
        cut.FindAll(AvisoPanel).Should().BeEmpty();
        var mensajes = Services.GetRequiredService<ToastService>().Mensajes;
        if (caso == "éxito")
        {
            mensajes.Should().BeEmpty();
            return;
        }
        var toast = mensajes.Should().ContainSingle().Which;
        toast.Tono.Should().Be(TonoToast.Error);
        toast.Mensaje.Should().Be(caso == "excepción"
            ? "No se ha podido confirmar el cambio de equivalencia. Vuelve a abrir el panel para comprobarlo."
            : "No se ha guardado el cambio de equivalencia. Vuelve a abrir el panel para intentarlo de nuevo.");
    }

    [Fact]
    public async Task Una_doble_pulsacion_retira_una_sola_vez_y_bloquea_Guardar_sin_marcar_el_requisito_como_guardado()
    {
        var mediador = Preparar();
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        var escritura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.EscrituraEquivalencia = escritura.Task;
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        // Dos eventos ya enviados por el navegador antes de que reciba el botón deshabilitado.
        var retirar = cut.FindComponents<Boton>().Single(b => b.FindAll(RetirarEquivalencia).Count == 1).Instance.OnClick;
        var pulsaciones = cut.InvokeAsync(() => Task.WhenAll(retirar.InvokeAsync(), retirar.InvokeAsync()));
        try
        {
            cut.WaitForAssertion(() => cut.Find(RetirarEquivalencia).HasAttribute("disabled").Should().BeTrue());
            var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
            guardar.HasAttribute("disabled").Should().BeTrue();
            guardar.GetAttribute("title").Should().Be("Espera a que termine el cambio de equivalencia.");
        }
        finally
        {
            escritura.SetResult();
        }
        await pulsaciones;
        mediador.Enviadas.OfType<RetirarEquivalenciaDocumentalCommand>().Should().ContainSingle();
        cut.FindAll(".boton-espera-check").Should().BeEmpty();
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_escritura_lanza_una_excepcion_se_relee_el_resultado_sin_dar_el_cambio_por_fallido()
    {
        var mediador = Preparar();
        mediador.Documentales = new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid())], true, true);
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.FindAll(RetirarEquivalencia).Should().ContainSingle());
        mediador.EscrituraEquivalencia = Task.FromException(new InvalidOperationException());
        mediador.Documentales = new([], true, true);
        await cut.Find(RetirarEquivalencia).ClickAsync(new());

        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().HaveCount(2);
        cut.FindAll(RetirarEquivalencia).Should().BeEmpty();
        cut.Find(AvisoPanel).TextContent.Should().Contain("No se ha podido confirmar el cambio")
            .And.NotContain("No se ha podido guardar");
        cut.Find(Documentales).TextContent.Should().NotContain("No se ha podido guardar");
        cut.FindAll(".boton-espera-check").Should().BeEmpty();
    }

    [Theory]
    [InlineData("N1", "Un requisito legal (N1)")]
    [InlineData("invisible", "Requisito no disponible")]
    [InlineData("lectura", "Solo puedes consultar")]
    public void El_panel_respeta_la_lectura_actual_aunque_la_plantilla_se_abriese_para_editar(string caso, string aviso)
    {
        var mediador = Preparar();
        mediador.Documentales = caso switch
        {
            "N1" => new([], true, false),
            "lectura" => new([new(Guid.NewGuid(), TipoLibreId, Guid.NewGuid(), TipoEquivalenteArchivado: true)], false, false),
            _ => null,
        };
        var cut = AbrirEdicionDeEpi();
        cut.WaitForAssertion(() => cut.Find(caso == "invisible" ? AvisoPanel : Documentales).TextContent.Should().Contain(aviso));
        cut.FindAll($"{Documentales} select").Should().BeEmpty();
        cut.FindAll(RetirarEquivalencia).Should().BeEmpty();
        cut.Find(Documentales).TextContent.Contains("Formación en altura").Should().Be(caso == "lectura");
        if (caso == "lectura")
            cut.Find(Documentales).TextContent.Should().Contain("Se archivó el tipo equivalente")
                .And.Contain("no acredita el requisito").And.Contain("bloqueo por un «No apto»")
                .And.NotContain("hay que retirar");
    }

    [Fact]
    public void Editar_envia_la_Version_leida_y_un_error_distinto_del_conflicto_deja_el_panel_con_el_mensaje()
    {
        var mediador = Preparar();
        mediador.Escritura = Result.Fallo(Error.Crear("Requisito.Otro", "No se puede guardar este requisito."));
        var cut = AbrirEdicionDeEpi();

        Guardar(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se puede guardar este requisito."));
        var comando = mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand>().Single();
        comando.Version.Should().Be(VersionPlantilla).And.NotBe(Guid.Empty);
        comando.Atributos.ToleranciaDias.Should().Be(7);
        // El panel sigue abierto con lo escrito y la plantilla no se relee.
        cut.Markup.Should().Contain("Criterio de aceptación");
        mediador.Enviadas.OfType<ObtenerPlantillaRequisitosPorIdQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Un_conflicto_relee_la_plantilla_y_solo_conserva_el_borrador_si_el_requisito_sigue_igual(bool cambioElRequisito)
    {
        var mediador = Preparar();
        mediador.Escritura = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "La plantilla cambió mientras la editabas."));
        ConEpi(mediador, DestinatarioRequisito.Todos, TiposContratacion.Todos, ["Original"]);
        var cut = AbrirEdicionDeEpi();
        var version = Guid.NewGuid();
        ConEpi(mediador, DestinatarioRequisito.Todos, TiposContratacion.Todos, [cambioElRequisito ? "Otro texto" : "Original"]);
        mediador.Detalle = mediador.Detalle! with { Version = version };

        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerPlantillaRequisitosPorIdQuery>().Should().HaveCount(2));
        if (cambioElRequisito)
        {
            cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
            return;
        }
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Hemos conservado tus cambios"));
        cut.WaitForAssertion(() => cut.FindAll($"{Documentales} select").Should().ContainSingle());
        mediador.Escritura = Result.Exito();
        Guardar(cut);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarRequisitoPlantillaCommand>().Should().HaveCount(2));
        var reintento = mediador.Enviadas.OfType<EditarRequisitoPlantillaCommand>().Last();
        reintento.Version.Should().Be(version);
        reintento.Atributos.ToleranciaDias.Should().Be(7);
    }

    [Fact]
    public void Retirar_un_requisito_envia_la_Version_y_un_error_ajeno_al_conflicto_se_queda_en_el_dialogo()
    {
        var mediador = Preparar();
        mediador.Escritura = Result.Fallo(Error.Crear("Requisito.Otro", "No se puede retirar este requisito."));
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.Find("button[aria-label='Retirar requisito Registro de entrega de EPI']").Click();
        cut.WaitForAssertion(() => cut.FindAll("button").Count(b => b.TextContent.Trim() == "Retirar").Should().BeGreaterThan(1));
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Retirar").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se puede retirar este requisito."));
        var comando = mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla.RetirarRequisitoPlantillaCommand>().Single();
        comando.Version.Should().Be(VersionPlantilla).And.NotBe(Guid.Empty);
        mediador.Enviadas.OfType<ObtenerPlantillaRequisitosPorIdQuery>().Should().ContainSingle();
    }

    [Fact]
    public void El_panel_no_ofrece_tipos_archivados_ni_de_ambito_Cliente_o_Proyecto()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));

        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();

        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        var opciones = string.Join("|", cut.FindAll("button[role='option']").Select(b => b.TextContent));
        opciones.Should().Contain("Formación en altura").And.Contain("Revisión de la grúa");
        opciones.Should().NotContain("Tipo archivado").And.NotContain("Tipo de Cliente");
    }

    [Fact]
    public void El_formulario_ya_no_ofrece_a_quien_se_pide_y_un_requisito_nuevo_lo_envia_en_Todos()
    {
        // Desde el 2026-11-17 al extranjero se le pide con la contratación Extranjero: «Se pide a» ni se enseña ni decide.
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("grúa")).Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Se añadirá"));
        cut.FindAll("button[role='radio']").Should().BeEmpty();
        cut.Markup.Should().NotContain("A quién se pide").And.NotContain("Nacionales");
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>()
            .Single().Atributos.SePideA.Should().Be(DestinatarioRequisito.Todos);
    }

    [Fact]
    public async Task Consultar_el_catalogo_sin_elegir_otra_opcion_conserva_el_requisito_propio()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForElement("button[aria-label='Añadir requisito']").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        await cut.Find("#cfg-busca").InputAsync("Permiso del Centro");
        cut.WaitForElement("button[aria-label='Crear el requisito propio Permiso del Centro']").Click();
        await cut.WaitForElement("[data-pieza=descripcion-propia] textarea").InputAsync("Permiso de acceso firmado");
        BotonAmbito(cut, "General").Click();

        cut.Find("#cfg-elegir").Click();
        await cut.Find("#cfg-busca").InputAsync("altura");
        cut.Find("#cfg-opciones button[role=option]").TextContent.Should().Contain("Formación en altura");
        cut.Find("#cfg-elegir").Click();

        cut.Find("#cfg-elegir[aria-expanded=false]").TextContent.Should().Contain("Permiso del Centro");
        Guardar(cut);
        cut.WaitForAssertion(() =>
        {
            var alta = mediador.Enviadas.OfType<CrearRequisitoPropioCommand>().Should().ContainSingle().Which;
            alta.Nombre.Should().Be("Permiso del Centro");
            alta.Descripcion.Should().Be("Permiso de acceso firmado");
            alta.Atributos.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.GeneralTec);
        });
    }

    [Fact]
    public async Task Un_requisito_propio_no_ofrece_tolerancia_y_no_la_envia()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("input[type='search']").Should().NotBeEmpty());
        // Una tolerancia elegida antes de pasar a «propio» no se arrastra al comando.
        cut.WaitForAssertion(() => cut.FindAll("button").Where(b => b.TextContent.Trim() == "7 días").Should().NotBeEmpty());
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "7 días").ClickAsync();
        await cut.Find("input[type='search']").InputAsync("Documento nuevo del Centro");
        cut.WaitForAssertion(() => cut.FindAll("button[aria-label='Crear el requisito propio Documento nuevo del Centro']").Should().NotBeEmpty());
        cut.Find("button[aria-label='Crear el requisito propio Documento nuevo del Centro']").Click();
        BotonAmbito(cut, "General").Click();
        cut.WaitForElement("[data-pieza=descripcion-propia] textarea").Input("  ");
        Guardar(cut);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=descripcion-propia] [role=alert]").TextContent.Should().Contain("Describe qué documento se pide"));
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>()
            .Should().BeEmpty();
        cut.WaitForElement("[data-pieza=descripcion-propia] textarea").Input("  Permiso para trabajar en este Centro  ");

        cut.WaitForAssertion(() => cut.FindAll("button").First(b => b.TextContent.Trim() == "7 días").HasAttribute("disabled").Should().BeTrue());
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>()
            .Single().Atributos.ToleranciaDias.Should().BeNull();
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>()
            .Single().Descripcion.Should().Be("Permiso para trabajar en este Centro");
    }

    /// <summary>
    /// Las reglas de aviso solo cuentan los requisitos de la Empresa contratista, y de esos dejan fuera los protegidos como dato de
    /// salud: la plantilla lo dice en la lista y al editarlo. De los demás no se dice nada.
    /// </summary>
    [Theory]
    [InlineData(EntidadRequisito.Empresa, true, true)]
    [InlineData(EntidadRequisito.Empresa, false, false)]
    [InlineData(EntidadRequisito.Trabajador, true, false)]
    public void La_plantilla_dice_que_requisitos_no_incluyen_las_reglas_de_aviso(EntidadRequisito entidad, bool salud, bool avisa)
    {
        var mediador = Preparar();
        mediador.Tipos = mediador.Tipos.Select(t => t.Id == TipoPropioId ? t with { RevelaSalud = salud } : t).ToList();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId ? r with { Entidad = entidad } : r).ToList()
        };

        var cut = AbrirEdicion("Registro de entrega de EPI");

        const string texto = "Las reglas de aviso no incluyen este requisito: su documento está protegido como dato de salud.";
        string[] esperado = avisa ? [texto] : [];
        cut.FindAll($"tr[data-requisito='{ReqPropioId}'] [data-pieza='sin-avisos-salud']").Select(e => e.TextContent).Should().Equal(esperado);
        cut.FindAll("[role=dialog] [data-pieza='sin-avisos-salud']").Select(e => e.TextContent).Should().Equal(esperado);
    }

    /// <summary>El tipo de un requisito escrito a mano nace protegido: se dice antes de guardarlo si es de la Empresa contratista.</summary>
    [Fact]
    public void Al_escribir_a_mano_un_requisito_de_Empresa_se_dice_que_no_tendra_avisos()
    {
        Preparar();
        var cut = AbrirAlta();
        cut.Find("input[type='search']").Input("Documento nuevo del Centro");
        cut.FindAll("[role=dialog] [data-pieza='sin-avisos-salud']").Should().BeEmpty();
        cut.WaitForElement("button[aria-label='Crear el requisito propio Documento nuevo del Centro']").Click();

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] [data-pieza='sin-avisos-salud']").Should().ContainSingle());
        cut.FindAll("[role=dialog] [aria-labelledby='e-ent'] button").Single(b => b.TextContent == "Trabajador").Click();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] [data-pieza='sin-avisos-salud']").Should().BeEmpty());
    }

    /// <summary>
    /// Quien escribe un requisito a mano dice para quién vale su documento: no se elige por él, y con uno específico se le avisa de
    /// que la Empresa contratista no lo puede subir y de que, si es obligatorio, impide la entrada.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("e-ori")]
    [InlineData("e-con")]
    public void El_especifico_que_bloquea_avisa_antes_de_guardar_y_envia_el_recuento_confirmado(string? grupoModificado)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Tipo = TipoPlantillaRequisitos.DeCentro };
        var cut = AbrirAlta();
        cut.Find("#cfg-elegir").Click();
        cut.Find("input[type='search']").Input("Permiso local");
        cut.WaitForElement("button[aria-label='Crear el requisito propio Permiso local']").Click();
        cut.WaitForElement("[data-pieza=descripcion-propia] textarea").Input("Permiso para trabajar en este Centro");
        if (grupoModificado == "e-con")
            cut.FindAll("[role=dialog] [aria-labelledby='e-ent'] button").Single(b => b.TextContent == "Trabajador").Click();
        BotonAmbito(cut, "Solo para este Centro").Click();
        cut.FindAll("[data-pieza=declaracion-ordinaria]").Should().BeEmpty();

        Guardar(cut);
        cut.WaitForAssertion(() => cut.Find(AvisoPanel).TextContent.Should().Contain("visibles: 3").And.Contain("Vuelve a guardar para confirmar"));
        mediador.Enviadas.OfType<CrearRequisitoPropioCommand>().Should().BeEmpty();
        if (grupoModificado is not null)
        {
            var opcion = grupoModificado == "e-con" ? "[aria-pressed='true']" : "[aria-checked='false']";
            cut.Find($"[aria-labelledby='{grupoModificado}'] button{opcion}").Click();
            cut.FindAll(AvisoPanel).Should().BeEmpty();
            Guardar(cut);
            cut.WaitForAssertion(() => cut.Find(AvisoPanel).TextContent.Should().Contain("visibles: 3").And.Contain("Vuelve a guardar para confirmar"));
            mediador.Enviadas.OfType<ObtenerImpactoRequisitoInboundQuery>().Where(q => q.AltaEspecifica is not null).Should().HaveCount(2);
            mediador.Enviadas.OfType<CrearRequisitoPropioCommand>().Should().BeEmpty();
        }
        Guardar(cut);
        cut.WaitForAssertion(() =>
        {
            var alta = mediador.Enviadas.OfType<CrearRequisitoPropioCommand>().Should().ContainSingle().Which;
            alta.PerdidasConfirmadas.Should().Be(3);
            alta.SelloConfirmado.Should().Be("previa");
        });
    }

    [Theory]
    [InlineData("General", AmbitoDocumentoRequisito.GeneralTec)]
    [InlineData("Solo para tu organización", AmbitoDocumentoRequisito.EspecificoTce)]
    [InlineData("Solo para este Centro", AmbitoDocumentoRequisito.EspecificoCentro)]
    public void Un_requisito_propio_no_se_guarda_sin_decir_para_quien_vale_su_documento(string opcion, AmbitoDocumentoRequisito ambito)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Tipo = TipoPlantillaRequisitos.DeCentro };
        var cut = AbrirAlta();
        cut.Find("#cfg-elegir").Click();
        cut.Find("input[type='search']").Input("Documento nuevo del Centro");
        cut.WaitForElement("button[aria-label='Crear el requisito propio Documento nuevo del Centro']").Click();
        cut.WaitForElement("[data-pieza=descripcion-propia] textarea").Input("Permiso para trabajar en este Centro");

        cut.WaitForAssertion(() => Estados(cut, "e-amb").Should().Equal("false", "false", "false"));
        cut.Markup.Should().Contain("Elige para quién vale el documento.");
        Guardar(cut);
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>().Should().BeEmpty();

        BotonAmbito(cut, opcion).Click();
        cut.WaitForAssertion(() => BotonAmbito(cut, opcion).GetAttribute("aria-pressed").Should().Be("true"));
        cut.Markup.Should().NotContain("Elige para quién vale el documento.");
        var general = ambito == AmbitoDocumentoRequisito.GeneralTec;
        var (pieza, aviso) = general ? ("ambito-falta-tipo", "Si no lo tiene, no podrá subirlo") : ("ambito-especifico", "debe aportar un documento específico");
        cut.FindAll("[data-pieza='ambito-especifico']").Should().HaveCount(general ? 0 : 1);
        if (general)
            cut.Find("[data-pieza='ambito-documento']").TextContent.Should().Contain("Sirve también para sus otros Clientes").And.NotContain("leer");
        cut.Find($"[data-pieza='{pieza}']").TextContent.Should().Contain(aviso).And.Contain("no se podrá entrar");
        cut.FindAll("input[aria-describedby='e-obligatorio']").Should().ContainSingle().Which.Change(false);
        cut.WaitForAssertion(() => cut.Find($"[data-pieza='{pieza}']").TextContent.Should().Contain(aviso).And.NotContain("no se podrá entrar"));
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommand>()
            .Should().ContainSingle().Which.Atributos.AmbitoDocumento.Should().Be(ambito));
    }

    [Fact]
    public void Solo_una_plantilla_de_Centro_ofrece_el_documento_del_Centro()
    {
        Preparar();
        var cut = AbrirAlta();
        cut.Find("input[type='search']").Input("Documento nuevo");
        cut.WaitForElement("button[aria-label='Crear el requisito propio Documento nuevo']").Click();

        cut.WaitForAssertion(() => BotonesAmbito(cut).Should().Equal("General", "Solo para tu organización"));
    }

    /// <summary>
    /// Un tipo del catálogo se pide siempre general, también si antes se había marcado otra cosa en uno escrito a mano. Y al revés:
    /// volver al escrito a mano obliga a elegir de nuevo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Un_requisito_del_catalogo_se_pide_general_y_no_hereda_lo_marcado_en_uno_escrito_a_mano(bool eligiendoSinBuscar)
    {
        var mediador = Preparar();
        var cut = AbrirAlta();
        cut.Find("input[type='search']").Input(eligiendoSinBuscar ? "altura" : "Documento nuevo");
        cut.WaitForElement("button[aria-label^='Crear el requisito propio']").Click();
        cut.WaitForAssertion(() => BotonAmbito(cut, "Solo para tu organización").Should().NotBeNull());
        BotonAmbito(cut, "Solo para tu organización").Click();
        if (!eligiendoSinBuscar)
            cut.Find("input[type='search']").Input(string.Empty);
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().Contain(b => b.TextContent.Contains("Formación en altura")));
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();

        cut.WaitForAssertion(() => BotonesAmbito(cut).Should().BeEmpty());
        cut.Find("[data-pieza='ambito-documento']").TextContent.Should().Contain("General");
        cut.FindAll("[data-pieza='ambito-especifico']").Should().BeEmpty();
        if (eligiendoSinBuscar)
        {
            cut.Find("button[aria-label^='Crear el requisito propio']").Click();
            cut.WaitForAssertion(() => Estados(cut, "e-amb").Should().Equal("false", "false"));
            cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        }
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>()
            .Should().ContainSingle().Which.Atributos.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.GeneralTec));
    }

    /// <summary>Lo ya guardado se ve, se devuelve tal cual si no se toca y solo cambia si alguien lo elige.</summary>
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, false)]
    public void Al_editar_se_ve_para_quien_vale_el_documento_y_solo_cambia_si_se_elige(AmbitoDocumentoRequisito guardado, bool cambiar)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos.Select(r => r.Id == ReqPropioId ? r with { AmbitoDocumento = guardado } : r).ToList()
        };
        var cut = AbrirEdicionDeEpi();
        var opcion = guardado == AmbitoDocumentoRequisito.EspecificoTce ? "Solo para tu organización" : "Solo para este Centro";

        cut.Find($"tr[data-requisito='{ReqPropioId}']").TextContent.Should().Contain($"Documento: {opcion}");
        cut.Find($"tr[data-requisito='{ReqLegalId}']").TextContent.Should().NotContain("Documento:");
        BotonAmbito(cut, opcion).GetAttribute("aria-pressed").Should().Be("true");
        BotonesAmbito(cut).Should().Equal("General", opcion);
        cut.FindAll("[data-pieza='ambito-especifico']").Should().ContainSingle();
        cut.FindAll("[data-pieza='ambito-sin-vuelta']").Should().BeEmpty();
        if (cambiar)
        {
            BotonAmbito(cut, "General").Click();
            cut.WaitForAssertion(() => cut.FindAll("[data-pieza='ambito-sin-vuelta']").Should().ContainSingle());
        }
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand>()
            .Should().ContainSingle().Which.Atributos.AmbitoDocumento.Should().Be(cambiar ? AmbitoDocumentoRequisito.GeneralTec : guardado));
    }

    [Fact]
    public void Al_editar_uno_general_no_se_ofrece_otra_cosa()
    {
        var mediador = Preparar();
        var cut = AbrirEdicionDeEpi();

        BotonesAmbito(cut).Should().BeEmpty();
        cut.Find("[data-pieza='ambito-documento']").TextContent.Should().Contain("General");
        cut.FindAll("[data-pieza='ambito-sin-vuelta']").Should().BeEmpty();
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand>()
            .Should().ContainSingle().Which.Atributos.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.GeneralTec));
    }

    [Fact]
    public void Cambiar_solo_para_quien_vale_el_documento_cuenta_como_cambio_sin_guardar()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle.Requisitos
                .Select(r => r.Id == ReqPropioId ? r with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoTce } : r).ToList()
        };
        var cut = AbrirEdicionDeEpi();

        BotonAmbito(cut, "General").Click();
        cut.Find("[data-pieza='ambito-sin-vuelta']").TextContent.Should().Contain("los que ya están en curso lo siguen pidiendo hecho solo para ti");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Cancelar").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Descartar cambios"));
        cut.Find("[data-pieza='ambito-documento']").Should().NotBeNull();
    }

    /// <summary>La Empresa contratista no sube desde sus requerimientos lo de un vehículo o máquina: sin avisos de subida ni de entrada.</summary>
    [Theory]
    [InlineData("General")]
    [InlineData("Solo para tu organización")]
    public void En_un_vehiculo_o_maquina_no_se_avisa_de_la_subida(string opcion)
    {
        Preparar();
        var cut = AbrirAlta();
        cut.Find("input[type='search']").Input("Documento nuevo");
        cut.WaitForElement("button[aria-label='Crear el requisito propio Documento nuevo']").Click();
        cut.WaitForAssertion(() => Estados(cut, "e-ent").Should().HaveCount(3));
        BotonAmbito(cut, opcion).Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza='ambito-especifico'], [data-pieza='ambito-falta-tipo']").Should().ContainSingle());

        cut.FindAll("[aria-labelledby='e-ent'] button")[2].Click();

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza='ambito-especifico'], [data-pieza='ambito-falta-tipo']").Should().BeEmpty());
        BotonAmbito(cut, opcion).GetAttribute("aria-pressed").Should().Be("true");
        cut.Find("[data-pieza='ambito-documento']").TextContent.Should().NotContain("subir").And.NotContain("entrar");
    }

    private static IEnumerable<string> BotonesAmbito(IRenderedComponent<RequisitosPlantilla> cut) =>
        cut.FindAll("[data-pieza='ambito-documento'] button").Select(b => b.TextContent.Trim());

    private IRenderedComponent<RequisitosPlantilla> AbrirAlta()
    {
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        return cut;
    }

    private static AngleSharp.Dom.IElement BotonAmbito(IRenderedComponent<RequisitosPlantilla> cut, string texto) =>
        cut.FindAll("[data-pieza='ambito-documento'] button").Single(b => b.TextContent.Trim() == texto);

    [Fact]
    public async Task Sin_ningun_tipo_de_contratacion_marcado_no_se_puede_guardar_y_dice_por_que()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contratación"));

        foreach (var nombre in new[] { "Cuenta ajena", "Autónomo", "Voluntario", "Extranjero" })
            await cut.FindAll("button").First(b => b.TextContent.Trim() == nombre).ClickAsync();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Marca al menos un tipo de contratación."));
    }

    [Fact]
    public void En_una_plantilla_de_exigencias_del_Cliente_el_requisito_nuevo_es_una_exigencia_N3()
    {
        var mediador = Preparar();
        mediador.Detalle = new PlantillaRequisitosDto(
            PlantillaId, TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, Guid.NewGuid(), true, VersionPlantilla, [], PuedeEditar: true);
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Esta plantilla todavía no tiene requisitos."));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Se añadirá"));
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>()
            .Single().Atributos.Origen.Should().Be(OrigenRequisito.ExigenciaN3);
    }

    [Fact]
    public void Una_plantilla_retirada_no_ofrece_Anadir_Editar_ni_Retirar()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Activa = false };

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").Where(b => b.TextContent.Contains("Añadir") || b.TextContent.Trim() is "Editar" or "Retirar").Should().BeEmpty();
    }

    [Fact]
    public async Task Al_pasar_de_Trabajador_a_Vehiculo_las_equivalencias_escritas_se_envian()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contratación"));
        await cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("grúa")).ClickAsync();
        cut.WaitForAssertion(() => cut.FindAll("textarea").Should().NotBeEmpty());
        await cut.Find("textarea").InputAsync("Certificado equivalente");
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Should().ContainSingle());
        var atributos = mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Single().Atributos;
        atributos.Equivalencias.Should().Equal("Certificado equivalente");
    }

    [Fact]
    public void Un_requisito_de_Trabajador_solo_ofrece_equivalencias_si_se_pide_al_Extranjero()
    {
        var mediador = Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains("Formación en altura")).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contratación"));

        cut.Markup.Should().Contain("Equivalencias para extranjeros", "la serie por defecto incluye al Extranjero");

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Extranjero").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().NotContain("Equivalencias para extranjeros"));
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Should().ContainSingle());
        var atributos = mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Single().Atributos;
        atributos.TiposContratacion.Should().Be(TiposContratacion.CuentaAjena | TiposContratacion.Autonomo | TiposContratacion.Voluntario);
        atributos.Equivalencias.Should().BeEmpty();
        atributos.SePideA.Should().Be(DestinatarioRequisito.Todos);
    }

    /// <summary>Sustituye el requisito propio (Registro de entrega de EPI) por uno con el SePideA y la máscara dados.</summary>
    private static void ConEpi(MediadorDePrueba mediador, DestinatarioRequisito sePideA, TiposContratacion mascara, IReadOnlyList<string> equivalencias) =>
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos =
            [
                mediador.Detalle.Requisitos[0],
                Requisito(ReqPropioId, TipoPropioId, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador) with
                {
                    SePideA = sePideA, TiposContratacion = mascara, Equivalencias = equivalencias,
                },
            ],
        };

    private static CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand EdicionEnviada(
        IRenderedComponent<RequisitosPlantilla> cut, MediadorDePrueba mediador)
    {
        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand>().Should().ContainSingle());
        return mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommand>().Single();
    }

    [Fact]
    public void Editar_un_requisito_guardado_para_Extranjeros_devuelve_su_SePideA_sin_cambiarlo()
    {
        // En el Trabajador decide la modalidad de contratación. La edición conserva SePideA sin ofrecer el selector.
        var mediador = Preparar();
        ConEpi(mediador, DestinatarioRequisito.Extranjeros, TiposContratacion.Extranjero, ["NIE"]);
        var cut = AbrirEdicionDeEpi();
        cut.Markup.Should().Contain("Equivalencias para extranjeros");
        cut.FindAll("#e-ori").Should().BeEmpty();
        cut.FindAll("button[role='radio']").Should().BeEmpty();

        Guardar(cut);

        var atributos = EdicionEnviada(cut, mediador).Atributos;
        atributos.SePideA.Should().Be(DestinatarioRequisito.Extranjeros);
        atributos.TiposContratacion.Should().Be(TiposContratacion.Extranjero);
        atributos.Equivalencias.Should().Equal("NIE");
    }

    [Fact]
    public async Task Un_requisito_Nacionales_al_que_se_anade_el_Extranjero_con_equivalencias_se_envia_en_Todos()
    {
        // El dominio rechaza Nacionales con equivalencias: si la máscara ya incluye al Extranjero y lleva equivalencias,
        // el drawer envía Todos para que el Command no falle.
        var mediador = Preparar();
        ConEpi(mediador, DestinatarioRequisito.Nacionales, TiposContratacion.CuentaAjena | TiposContratacion.Autonomo, []);
        var cut = AbrirEdicionDeEpi();
        cut.Markup.Should().NotContain("Equivalencias para extranjeros", "sin el Extranjero en la máscara no se ofrecen");

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Extranjero").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Equivalencias para extranjeros"));
        await EscribirEquivalenciasAsync(cut, "Permiso de residencia");
        Guardar(cut);

        var atributos = EdicionEnviada(cut, mediador).Atributos;
        atributos.SePideA.Should().Be(DestinatarioRequisito.Todos);
        atributos.TiposContratacion.Should().Be(TiposContratacion.CuentaAjena | TiposContratacion.Autonomo | TiposContratacion.Extranjero);
        atributos.Equivalencias.Should().Equal("Permiso de residencia");
    }

    [Fact]
    public void Un_requisito_Nacionales_sin_equivalencias_sigue_en_Nacionales()
    {
        var mediador = Preparar();
        ConEpi(mediador, DestinatarioRequisito.Nacionales, TiposContratacion.CuentaAjena | TiposContratacion.Autonomo, []);
        var cut = AbrirEdicionDeEpi();

        Guardar(cut);

        var atributos = EdicionEnviada(cut, mediador).Atributos;
        atributos.SePideA.Should().Be(DestinatarioRequisito.Nacionales);
        atributos.Equivalencias.Should().BeEmpty();
    }

    // ------------------------------------------------------------ «Se pide a» de la Empresa contratista (decisión 2026-11-14, vigente)

    private static readonly Guid TipoEmpresaId = Guid.Parse("cccccccc-0000-0000-0000-000000000007");
    private static readonly Guid ReqEmpresaId = Guid.Parse("dddddddd-0000-0000-0000-000000000003");
    private const string NombreTipoEmpresa = "Seguro de responsabilidad civil";

    /// <summary>Añade al catálogo un tipo de ámbito Empresa, para que la plantilla pueda llevar un requisito de la Empresa contratista.</summary>
    private static void ConTipoDeEmpresa(MediadorDePrueba mediador) =>
        mediador.Tipos = [.. mediador.Tipos, Tipo(TipoEmpresaId, NombreTipoEmpresa, AmbitoAplicacion.Empresa)];

    /// <summary>Añade a la plantilla un requisito de la Empresa contratista con el «Se pide a» dado.</summary>
    private static void ConRequisitoDeEmpresa(MediadorDePrueba mediador, DestinatarioRequisito sePideA)
    {
        ConTipoDeEmpresa(mediador);
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos =
            [
                .. mediador.Detalle.Requisitos,
                Requisito(ReqEmpresaId, TipoEmpresaId, OrigenRequisito.PropioTenant, EntidadRequisito.Empresa) with { SePideA = sePideA },
            ],
        };
    }

    [Fact]
    public void Un_requisito_nuevo_de_la_Empresa_contratista_con_Se_pide_a_Extranjeros_envia_SePideA_Extranjeros()
    {
        // Solo el Trabajador dejó de leer «Se pide a»: en la Empresa contratista decide el país de la propia Empresa.
        var mediador = Preparar();
        ConTipoDeEmpresa(mediador);
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='option']").Should().NotBeEmpty());
        cut.FindAll("button[role='option']").First(b => b.TextContent.Contains(NombreTipoEmpresa)).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Se añadirá"));
        cut.WaitForAssertion(() => cut.FindAll("button[role='radio']").Should().HaveCount(3));

        cut.FindAll("button[role='radio']").Single(b => b.TextContent.Trim() == "Extranjeros").Click();
        cut.WaitForAssertion(() => cut.FindAll("button[role='radio']").Single(b => b.TextContent.Trim() == "Extranjeros")
            .GetAttribute("aria-checked").Should().Be("true"));
        Guardar(cut);

        cut.WaitForAssertion(() => mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Should().ContainSingle());
        var comando = mediador.Enviadas
            .OfType<CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommand>().Single();
        comando.TipoDocumentoId.Should().Be(TipoEmpresaId);
        comando.Atributos.SePideA.Should().Be(DestinatarioRequisito.Extranjeros);
    }

    [Fact]
    public async Task Cambiar_a_nacionales_no_borra_el_texto_para_extranjeros_sin_confirmacion()
    {
        var mediador = Preparar();
        ConRequisitoDeEmpresa(mediador, DestinatarioRequisito.Extranjeros);
        var cut = AbrirEdicion(NombreTipoEmpresa);
        await EscribirEquivalenciasAsync(cut, "Texto de la Empresa");
        await cut.FindAll("button[role='radio']").Single(b => b.TextContent.Trim() == "Nacionales").ClickAsync(new());
        cut.Find("button[role='radio'][aria-checked='true']").TextContent.Trim().Should().Be("Nacionales");
        Guardar(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("elimina el texto para extranjeros"));
        mediador.Enviadas.OfType<EditarRequisitoPlantillaCommand>().Should().BeEmpty();
        await cut.FindAll("button[role='radio']").Single(b => b.TextContent.Trim() == "Extranjeros").ClickAsync(new());
        Guardar(cut);
        EdicionEnviada(cut, mediador).Atributos.Equivalencias.Should().Equal("Texto de la Empresa");
    }

    [Fact]
    public void Editar_un_requisito_de_la_Empresa_contratista_guardado_para_Extranjeros_lo_enseña_y_lo_devuelve_sin_cambiarlo()
    {
        var mediador = Preparar();
        ConRequisitoDeEmpresa(mediador, DestinatarioRequisito.Extranjeros);
        var cut = AbrirEdicion(NombreTipoEmpresa);

        cut.WaitForAssertion(() => cut.FindAll("button[role='radio']").Should().HaveCount(3));
        cut.FindAll("button[role='radio']").Single(b => b.GetAttribute("aria-checked") == "true").TextContent.Trim()
            .Should().Be("Extranjeros", "el drawer parte del «Se pide a» guardado de la Empresa contratista");
        Guardar(cut);

        EdicionEnviada(cut, mediador).Atributos.SePideA.Should().Be(DestinatarioRequisito.Extranjeros);
    }

    [Fact]
    public void El_boton_del_alta_dice_su_objeto_y_en_movil_conserva_el_nombre_completo()
    {
        Preparar();

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));

        var boton = cut.Find(".cabecera-listado-primaria button");
        boton.GetAttribute("aria-label").Should().Be("Añadir requisito");
        boton.QuerySelector(".rq-boton-largo")!.TextContent.Should().Be("Añadir requisito");
        boton.QuerySelector(".rq-boton-corto")!.TextContent.Should().Be("Añadir");
    }

    [Theory]
    [InlineData("es-ES", 1, "1 día", "Tolerancia: 1 día")]
    [InlineData("es-ES", 2, "2 días", "Tolerancia: 2 días")]
    [InlineData("ca-ES", 1, "1 dia", "Tolerància: 1 dia")]
    [InlineData("ca-ES", 2, "2 dies", "Tolerància: 2 dies")]
    public void Un_solo_dia_de_tolerancia_se_dice_en_singular(string cultura, int dias, string suelta, string rotulada)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var textos = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Features.Inbound.Plantillas.Recursos.TextosPlantillasRequisitos>>();
            var requisito = Requisito(ReqPropioId, TipoPropioId, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador) with { ToleranciaDias = dias };

            PlantillaRequisitosUi.Tolerancia(requisito, textos).Should().Be(suelta);
            PlantillaRequisitosUi.ToleranciaBajoVigencia(requisito, textos).Should().Be(rotulada);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(1, "Sin tolerancia|1 día|7 días|15 días|30 días", "1 día")]
    [InlineData(10, "Sin tolerancia|7 días|10 días|15 días|30 días", "10 días")]
    [InlineData(15, "Sin tolerancia|7 días|15 días|30 días", "15 días")]
    public void El_editor_enseña_elegida_la_tolerancia_guardada_aunque_no_sea_de_las_ofrecidas(int dias, string opciones, string elegida)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos = mediador.Detalle!.Requisitos.Select(r => r.Id == ReqPropioId ? r with { ToleranciaDias = dias } : r).ToList(),
        };

        var cut = AbrirEdicionDeEpi(cambiarTolerancia: false);

        var botones = cut.FindAll("[aria-labelledby='e-tol'] button");
        botones.Select(b => b.TextContent.Trim()).Should().Equal(opciones.Split('|'));
        botones.Where(b => b.GetAttribute("aria-pressed") == "true").Should().ContainSingle().Which.TextContent.Trim().Should().Be(elegida);
    }

    [Fact]
    public void En_el_listado_la_tolerancia_bajo_la_vigencia_lleva_su_rotulo()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos =
            [
                Requisito(ReqPropioId, TipoPropioId, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador) with { ToleranciaDias = 15 },
            ],
        };

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));

        cut.WaitForAssertion(() => cut.FindAll($"tr[data-requisito='{ReqPropioId}'] .pl-sec")
            .Select(e => e.TextContent.Trim()).Should().Contain("Tolerancia: 15 días"));
    }

    [Fact]
    public void En_el_listado_la_insignia_de_Se_pide_a_sale_solo_en_los_requisitos_de_la_Empresa_contratista()
    {
        var mediador = Preparar();
        ConRequisitoDeEmpresa(mediador, DestinatarioRequisito.Extranjeros);
        // Un Trabajador con el «Se pide a» antiguo sin borrar: ya no decide nada y no se enseña.
        mediador.Detalle = mediador.Detalle! with
        {
            Requisitos =
            [
                mediador.Detalle!.Requisitos[0],
                Requisito(ReqPropioId, TipoPropioId, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador) with
                {
                    SePideA = DestinatarioRequisito.Extranjeros,
                },
                mediador.Detalle.Requisitos[2],
            ],
        };
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(NombreTipoEmpresa));

        string Insignias(Guid id) => cut.Find($"tr[data-requisito='{id}'] td.col-estado").TextContent;
        Insignias(ReqEmpresaId).Should().Contain("Extranjeros");
        Insignias(ReqPropioId).Should().NotContain("Extranjeros");
        Insignias(ReqLegalId).Should().NotContain("Extranjeros");
    }

    [Fact]
    public void Un_nombre_que_ya_es_de_un_tipo_archivado_no_ofrece_crear_uno_propio_y_lo_dice()
    {
        Preparar();
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("input[type='search']").Should().NotBeEmpty());

        cut.Find("input[type='search']").Input("Tipo archivado");

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza='nombre-no-disponible']").Should().ContainSingle());
        cut.FindAll("button[aria-label^='Crear el requisito propio']").Should().BeEmpty();
    }

    [Fact]
    public void Los_parecidos_de_ambito_Cliente_o_archivados_no_ofrecen_Anadir()
    {
        var mediador = Preparar();
        mediador.Parecidos =
        [
            new RequisitoParecidoDto(OrigenSugerencia.TipoDocumentoDelTenant, TipoClienteId, "Tipo de Cliente parecido", "su nombre", 0.9),
            new RequisitoParecidoDto(OrigenSugerencia.TipoDocumentoDelTenant, TipoLibreId, "Formación en altura parecida", "su nombre", 0.8),
            new RequisitoParecidoDto(OrigenSugerencia.TipoDocumentoDelTenant, TipoArchivadoId, "Tipo archivado parecido", "su nombre", 0.7),
        ];
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Añadir requisito").Click();
        cut.WaitForElement("#cfg-elegir").Click();
        cut.WaitForAssertion(() => cut.FindAll("input[type='search']").Should().NotBeEmpty());

        cut.Find("input[type='search']").Input("parecido");

        cut.WaitForAssertion(() => cut.FindAll("[data-parecido]").Should().ContainSingle());
        cut.Find("[data-parecido]").GetAttribute("data-parecido").Should().Be(TipoLibreId.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Una_plantilla_retirada_lo_dice_y_un_enlace_no_abre_el_panel(bool editar)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Activa = false };
        var consulta = editar ? $"editar={ReqPropioId}" : "anadir=true";
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/plantillas/{PlantillaId}/requisitos?{consulta}");

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza='plantilla-retirada']").Should().ContainSingle());
        cut.Markup.Should().NotContain("Tolerancia tras el vencimiento");
        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().BeEmpty();
    }

    [Fact]
    public void El_listado_de_una_plantilla_retirada_no_ofrece_acciones_sobre_sus_requisitos_y_lo_dice()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Activa = false };

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza='plantilla-retirada']").Should().ContainSingle());
        cut.FindAll("a[href*='anadir=true']").Should().BeEmpty();
        cut.FindAll("a[href*='editar=']").Should().BeEmpty();
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Retirar").Should().BeEmpty();
    }

    // Mutación: usar solo el rol y Activa para ofrecer enlaces y retirada en el listado.
    [Theory]
    [InlineData(TipoPlantillaRequisitos.PorActividad, false)]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo, false)]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo, true)]
    [InlineData(TipoPlantillaRequisitos.DeCentro, true)]
    public void La_plantilla_sigue_consultable_y_solo_se_ofrecen_las_acciones_del_detalle(
        TipoPlantillaRequisitos tipo, bool puedeEditar)
    {
        var mediador = Preparar();
        mediador.Plantillas = [mediador.Plantillas.Single() with { Tipo = tipo }];
        mediador.Detalle = mediador.Detalle! with { Tipo = tipo, PuedeEditar = puedeEditar };

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("a[href*='anadir=true']").Any().Should().Be(puedeEditar);
        cut.FindAll("a[href*='editar=']").Any().Should().Be(puedeEditar);
        cut.FindAll(".pl-cab-acciones button").Any(b => b.TextContent.Trim() == "Retirar").Should().Be(puedeEditar);
    }

    // Mutación: ocultar los botones pero abrir el panel por ?anadir o ?editar sin comprobar la capacidad.
    [Theory]
    [InlineData(TipoPlantillaRequisitos.PorActividad, false, false)]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo, false, true)]
    [InlineData(TipoPlantillaRequisitos.PorActividad, true, false)]
    [InlineData(TipoPlantillaRequisitos.DeCentro, true, true)]
    public void El_enlace_directo_y_los_botones_respetan_la_edicion_efectiva(
        TipoPlantillaRequisitos tipo, bool puedeEditar, bool editar)
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Tipo = tipo, PuedeEditar = puedeEditar };
        var consulta = editar ? $"editar={ReqPropioId}" : "anadir=true";
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/plantillas/{PlantillaId}/requisitos?{consulta}");

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        if (editar) cut.Instance.Editar.Should().Be(ReqPropioId);
        else cut.Instance.Anadir.Should().BeTrue();
        cut.FindAll("[role=dialog]").Any().Should().Be(puedeEditar);
        cut.FindAll("button[aria-label='Editar requisito Registro de entrega de EPI']").Any().Should().Be(puedeEditar);
        if (!puedeEditar)
            cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Añadir") || b.TextContent.Trim() == "Retirar");
    }

    // Mutación: conservar el panel anterior o dejar «Añadir» en el estado vacío de una plantilla de solo lectura.
    [Fact]
    public void Pasar_de_un_Centro_editable_a_una_plantilla_sin_requisitos_de_solo_lectura_cierra_la_edicion()
    {
        var mediador = Preparar();
        mediador.Detalle = mediador.Detalle! with { Tipo = TipoPlantillaRequisitos.DeCentro };
        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.Find("button[aria-label='Editar requisito Registro de entrega de EPI']").Click();
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().ContainSingle());

        var otra = Guid.NewGuid();
        mediador.Detalle = new(otra, TipoPlantillaRequisitos.PorActividad, ActividadId, true, Guid.NewGuid(), [], PuedeEditar: false);
        cut.Render(p => p.Add(c => c.Id, otra));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Esta plantilla todavía no tiene requisitos."));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Añadir"), "ni la cabecera ni el estado vacío lo ofrecen");
    }

    [Fact]
    public void La_plantilla_existente_conserva_el_nombre_del_Centro_excluido_del_alta()
    {
        var mediador = Preparar(conDatos: false);
        var existente = Guid.NewGuid();
        var elegible = Guid.NewGuid();
        mediador.Plantillas = [new(PlantillaId, TipoPlantillaRequisitos.DeCentro, existente, true, 0, VersionPlantilla)];
        mediador.Centros =
        [
            new(existente, "Almacén Sur", string.Empty, string.Empty),
            new(elegible, "Planta Norte", "Delta", "Delta")
        ];
        mediador.Altas = new(false, new HashSet<Guid> { elegible }, null);
        var cut = Cargada(Render<PlantillasRequisitos>());

        cut.Find(".pl-fila-t").TextContent.Should().Contain("Almacén Sur");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Añadir").Click();
        cut.WaitForElement("[role=dialog] select").TextContent.Should().Contain("Planta Norte").And.NotContain("Almacén Sur");
    }

    // Mutación: ofrecer todos los niveles y todos los Centros visibles, o seleccionar Actividad por defecto.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_sin_plantillas_distingue_la_cartera_acotada_de_la_cobertura_del_Tenant(bool completa)
    {
        var mediador = Preparar(conDatos: false);
        var centro = Guid.NewGuid();
        mediador.Centros = [new(centro, "Planta Norte", "Delta", "Delta"), new(Guid.NewGuid(), "Almacén Sur", "Delta", "Delta")];
        mediador.Altas = new(completa, completa ? null : new HashSet<Guid> { centro }, null);
        var cut = Cargada(Render<PlantillasRequisitos>());
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Añadir").ClickAsync(new());

        var niveles = cut.FindAll("input[name=alta-nivel]");
        var nombres = niveles.Select(n => n.ParentElement!.TextContent.Trim()).ToList();
        nombres.Contains("Actividad").Should().Be(completa);
        nombres.Contains("Riesgo").Should().Be(completa);
        var opcionCentro = niveles.Single(n => n.ParentElement!.TextContent.Trim() == "Centro");
        if (completa)
            await opcionCentro.ChangeAsync(new ChangeEventArgs { Value = true });
        else
            opcionCentro.HasAttribute("checked").Should().BeTrue();
        var selector = cut.Find("[role=dialog] select");
        selector.TextContent.Should().Contain("Planta Norte");
        selector.TextContent.Contains("Almacén Sur").Should().Be(completa);
    }

    // Mutación: descartar la lectura tardía comparando solo el Id. En A → B → A, la primera lectura de A coincide con el Id
    // vigente: si falla después de empezar la última, su error no puede tapar la plantilla que sí se leyó.
    [Fact]
    public void Una_lectura_tardia_que_falla_al_volver_a_la_misma_plantilla_no_pisa_la_ultima()
    {
        var mediador = Preparar();
        var detalleA = mediador.Detalle!;
        var otra = Guid.NewGuid();
        var primera = new TaskCompletionSource<PlantillaRequisitosDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tercera = new TaskCompletionSource<PlantillaRequisitosDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lecturas = 0;
        mediador.LecturaDetalle = consulta => Interlocked.Increment(ref lecturas) switch
        {
            1 => primera.Task,
            2 => Task.FromResult<PlantillaRequisitosDto?>(detalleA with { Id = otra, Requisitos = [] }),
            _ => tercera.Task,
        };

        var cut = Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId));
        // Las lecturas retenidas no provocan un render: se espera al contador, no a una aserción sobre el marcado.
        SpinWait.SpinUntil(() => Volatile.Read(ref lecturas) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        cut.Render(p => p.Add(c => c.Id, otra));
        cut.Render(p => p.Add(c => c.Id, PlantillaId));
        var renders = cut.RenderCount;
        primera.SetException(new InvalidOperationException("lectura tardía"));

        // Al terminar la primera carga y la de B, el componente se vuelve a pintar; la carga vigente (la tercera) sigue en curso.
        SpinWait.SpinUntil(() => Volatile.Read(ref lecturas) == 3, TimeSpan.FromSeconds(5)).Should().BeTrue();
        cut.WaitForState(() => cut.RenderCount >= renders + 2, TimeSpan.FromSeconds(5));
        cut.Markup.Should().Contain("esqueleto-lista", "la finalización de una carga descartada no da por terminada la vigente");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Reintentar");

        tercera.SetResult(detalleA);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"), TimeSpan.FromSeconds(5));
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Reintentar");
        cut.Markup.Should().NotContain("esqueleto-lista");
    }

    private sealed class SoloConsulta : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
    {
        public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Consulta)], "prueba"))));
    }

    // Mutación: abrir el panel por ?anadir o ?editar sin comprobar el rol, o sacar de SoloConEscritura las acciones.
    // Las demás pruebas usan siempre un rol con escritura; aquí el detalle dice PuedeEditar y el rol no escribe.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Un_rol_sin_escritura_no_abre_el_panel_por_enlace_ni_ve_las_acciones(bool editar)
    {
        var mediador = Preparar();
        Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, SoloConsulta>();
        var consulta = editar ? $"editar={ReqPropioId}" : "anadir=true";
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/plantillas/{PlantillaId}/requisitos?{consulta}");

        var cut = Cargada(Render<RequisitosPlantilla>(p => p.Add(c => c.Id, PlantillaId)));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEquivalenciasDocumentalesQuery>().Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Añadir") || new[] { "Editar", "Retirar" }.Contains(b.TextContent.Trim()));
    }

    // Mutación: ofrecer en el listado el alta o las acciones del detalle a un rol sin escritura.
    [Fact]
    public void En_el_listado_un_rol_sin_escritura_no_ve_el_alta_ni_las_acciones()
    {
        Preparar();
        Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, SoloConsulta>();

        var cut = ConVistaAbierta(Cargada(Render<PlantillasRequisitos>()));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Registro de entrega de EPI"));
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Añadir" || b.TextContent.Trim() == "Retirar");
        cut.FindAll("a[href*='anadir=true']").Should().BeEmpty();
        cut.FindAll("a[href*='editar=']").Should().BeEmpty();
    }

    // Mutación: ofrecer en el alta de exigencias todos los Clientes empresariales de los Centros visibles, sin acotarlos a
    // los que la Query del alta deja escribir, o dejar el nivel con un conjunto vacío.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_alta_de_exigencias_solo_ofrece_los_Clientes_empresariales_que_permite_la_Query(bool alguno)
    {
        var mediador = Preparar(conDatos: false);
        var permitido = Guid.NewGuid();
        mediador.Centros =
        [
            new(Guid.NewGuid(), "Planta Norte", "Cliente Gamma", "Delta", permitido),
            new(Guid.NewGuid(), "Almacén Sur", "Cliente Omega", "Delta", Guid.NewGuid()),
        ];
        mediador.Altas = new(false, new HashSet<Guid>(), alguno ? new HashSet<Guid> { permitido } : new HashSet<Guid>());

        var cut = Cargada(Render<PlantillasRequisitos>());
        if (!alguno)
        {
            // Sin ninguna referencia que se pueda escribir no hay alta que ofrecer.
            cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Añadir");
            return;
        }

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Añadir").ClickAsync(new());
        cut.FindAll("input[name=alta-nivel]").Select(n => n.ParentElement!.TextContent.Trim()).Should().Equal("Exigencia del Cliente");
        var opciones = cut.Find("[role=dialog] select").TextContent;
        opciones.Should().Contain("Cliente Gamma");
        opciones.Should().NotContain("Cliente Omega");
    }

    // Mutación: mantener la acción de cabecera o de estado vacío sin capacidad de gestión.
    [Fact]
    public void Sin_capacidad_de_gestion_no_se_ofrece_el_alta_en_la_lista_vacia()
    {
        Preparar(conDatos: false).Altas = null;
        var cut = Cargada(Render<PlantillasRequisitos>());
        cut.Markup.Should().Contain("Todavía no hay plantillas de requisitos");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Añadir");
    }

    // ------------------------------------------------------------ Menú y autorización

    private static ContextoMenuLateral ContextoMenu(string rol) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
        null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: true);

    [Fact]
    public void Configuracion_lleva_a_Plantillas_de_requisitos_solo_a_los_roles_de_sus_paginas()
    {
        foreach (var pagina in new[] { typeof(PlantillasRequisitos), typeof(RequisitosPlantilla), typeof(FormularioCamposRequisito) })
        {
            var roles = pagina.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Roles!.Split(',');
            foreach (var rol in new[] { Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta })
            {
                var grupos = CatalogoMenuLateral.Visibles(ContextoMenu(rol));
                var enlace = grupos.SelectMany(g => g.Enlaces).SingleOrDefault(e => e.RutaPara(ContextoMenu(rol)) == "inbound/plantillas");
                (enlace is not null).Should().Be(roles.Contains(rol), $"el menú y el [Authorize] de {pagina.Name} deben coincidir para {rol}");
                if (enlace is not null)
                    grupos.Single(g => g.Enlaces.Contains(enlace)).Grupo.Id.Should().Be("inbound");
            }
        }
    }

    // ------------------------------------------------------------ Campos del formulario

    [Fact]
    public void Si_falla_el_contexto_del_formulario_se_anuncia_la_indisponibilidad_y_se_puede_volver_a_la_plantilla()
    {
        var mediador = Preparar();
        var carga = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.CargaDetalle = carga;
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var cut = Render<FormularioCamposRequisito>(p => p
                .Add(c => c.Id, PlantillaId)
                .Add(c => c.RequisitoId, ReqPropioId));

            cut.Find(".esqueleto-lista[aria-busy=true]");
            cut.FindAll("[data-pieza=insignia-proximamente]").Should().BeEmpty();
            carga.SetException(new InvalidOperationException("Fallo de lectura"));

            Cargada(cut);
            mediador.Enviadas.OfType<ObtenerPlantillaRequisitosPorIdQuery>().Should().ContainSingle();
            cut.FindAll("[data-pieza=contexto-formulario]").Should().BeEmpty();
            cut.Markup.Should().Contain("El formulari del Centre encara no està disponible");
            cut.FindAll("[data-pieza=insignia-proximamente]").Should().BeEmpty();
            cut.Find($".estado-vacio-accion a[href='/inbound/plantillas/{PlantillaId}/requisitos']")
                .TextContent.Should().Contain("Torna als requisits de la plantilla");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Campos_del_formulario_dice_que_el_formulario_del_Centro_no_esta_disponible()
    {
        Preparar();

        var cut = Cargada(Render<FormularioCamposRequisito>(p => p
            .Add(c => c.Id, PlantillaId)
            .Add(c => c.RequisitoId, ReqPropioId)));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Campos del formulario"));
        cut.Markup.Should().Contain("El formulario del Centro todavía no está disponible");
        cut.Markup.Should().Contain("Registro de entrega de EPI");
        cut.FindAll("[data-pieza='insignia-proximamente']").Should().BeEmpty();
    }
}
