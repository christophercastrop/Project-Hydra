using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Reclamacion.Pages;
using CaeManager.Web.Services.Autorizacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla «Documentación pendiente» (reclamación de documentación a las Empresas contratistas, maqueta Reclamar): pinta lo que
/// devuelve <see cref="ObtenerReclamacionRequisitosInboundQuery"/> agrupado por Empresa contratista, con lo que vence de hoy a
/// 30 días, y no envía nada (no hay contacto de reclamación legible ni envío todavía). Los datos son de prueba.
/// </summary>
public partial class DocumentacionPendientePantallaTests : BunitContext
{
    private static readonly Guid MoncayoId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid GallegoId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid TgssId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid FormacionId = Guid.Parse("dddddddd-0000-0000-0000-000000000002");
    private static readonly Guid AptitudId = Guid.Parse("dddddddd-0000-0000-0000-000000000003");
    private static readonly Guid PolizaId = Guid.Parse("dddddddd-0000-0000-0000-000000000004");
    private static readonly Guid LuisId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    public DocumentacionPendientePantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    private static RequisitoPendienteDto Pendiente(
        string requisito, Guid tipo, SujetoDelRequisitoInbound sujeto = SujetoDelRequisitoInbound.EmpresaContratista, string? trabajador = null,
        Guid? trabajadorId = null, bool enTolerancia = false, CausaNoAptitudInbound? causa = CausaNoAptitudInbound.SinDocumentoValidado,
        DateOnly? vencimiento = null, Guid? contrato = null) =>
        new(contrato ?? Guid.NewGuid(), Guid.NewGuid(), tipo, requisito, sujeto, trabajadorId, trabajador, enTolerancia, causa, vencimiento);

    // La pantalla cuenta los días con el día de negocio; los tests que los leen fijan el reloj (RelojDePrueba) en este instante.
    private static readonly DateTimeOffset Ahora = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 11, 30);

    private static string Fecha(DateOnly dia) => dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    // En el modo de la pantalla (próximos 30 días) el selector no manda ola; un tipo que revela salud llega sin fecha.
    private static AvisoVencimientoDto Aviso(string requisito, Guid tipo, DateOnly? vencimiento) =>
        new(Guid.NewGuid(), Guid.NewGuid(), tipo, requisito, SujetoDelRequisitoInbound.EmpresaContratista, null, null, null, vencimiento);

    private static ReclamacionEmpresaContratistaDto Empresa(
        Guid id, string nombre, IReadOnlyList<RequisitoPendienteDto>? pendientes = null, IReadOnlyList<AvisoVencimientoDto>? avisos = null) =>
        new(id, nombre, pendientes ?? [], avisos ?? []);

    private sealed class MediadorDePrueba(ReclamacionRequisitosInboundDto datos) : IMediator
    {
        public bool Falla { get; set; }
        public bool SinLineaVigente { get; set; }

        /// <summary>Retiene la respuesta hasta que el test la suelta.</summary>
        public TaskCompletionSource? Compuerta { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Enviadas.Add(request);
            if (Compuerta is not null)
                await Compuerta.Task;
            return (TResponse)(request switch
            {
                ObtenerReclamacionRequisitosInboundQuery when Falla => throw new InvalidOperationException("sin selector"),
                ObtenerReclamacionRequisitosInboundQuery when SinLineaVigente => null!,
                ObtenerReclamacionRequisitosInboundQuery => (object)datos,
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

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private MediadorDePrueba Preparar(params ReclamacionEmpresaContratistaDto[] empresas) => Preparar(0, empresas);

    private MediadorDePrueba Preparar(int sinValorar, params ReclamacionEmpresaContratistaDto[] empresas) =>
        Preparar(new ReclamacionRequisitosInboundDto(empresas, sinValorar));

    private MediadorDePrueba Preparar(ReclamacionRequisitosInboundDto datos)
    {
        var mediador = new MediadorDePrueba(datos);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        return mediador;
    }

    // Tras el Task.Yield del mediador, WaitForState puede ver la lista mientras el Dispatcher aún termina
    // de renderizarla. Click() descarta la tarea del evento y puede dejar el clic en cola. Por eso esperamos
    // ClickAsync antes de leer el resultado.
    private IRenderedComponent<DocumentacionPendiente> Cargada()
    {
        var cut = Render<DocumentacionPendiente>();
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    // El campo del buscador espera a que se deje de escribir: el test entrega el valor ya, como lo haría al terminar la espera.
    private static Task Buscar(IRenderedComponent<DocumentacionPendiente> cut, string texto) =>
        cut.InvokeAsync(() => cut.FindComponent<CampoTexto>().Instance.ValorChanged.InvokeAsync(texto));

    private static ReclamacionEmpresaContratistaDto Moncayo() => Empresa(
        MoncayoId, "Montajes Moncayo S.L.",
        [
            Pendiente("Certificado de estar al corriente con la TGSS", TgssId, causa: CausaNoAptitudInbound.Vencido, vencimiento: new DateOnly(2026, 10, 31)),
            Pendiente("Formación en prevención de riesgos", FormacionId, SujetoDelRequisitoInbound.Trabajador, "Ana Bielsa", Guid.NewGuid()),
        ],
        [Aviso("Póliza de responsabilidad civil", PolizaId, Hoy.AddDays(7))]);

    // ------------------------------------------------------------ Lectura

    [Fact]
    public async Task Una_Empresa_sin_razon_social_se_muestra_y_se_busca_por_el_rotulo_disponible()
    {
        Preparar(Moncayo() with { EmpresaContratista = null });
        var cut = Cargada();

        cut.Find("tbody[data-empresa]").TextContent.Should().Contain("Empresa no disponible");
        await Buscar(cut, "no disponible");
        cut.FindAll("tbody[data-empresa]").Should().ContainSingle();
        await Buscar(cut, "Moncayo");
        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
    }

    [Fact]
    public void Pinta_cada_Empresa_contratista_con_lo_que_le_falta_y_los_totales()
    {
        Preparar(
            Empresa(GallegoId, "Limpiezas Gállego S.L.", [Pendiente("Hojas de seguridad", PolizaId)]),
            Moncayo());

        var cut = Cargada();

        var filas = cut.FindAll("tbody[data-empresa]");
        filas.Should().HaveCount(2);
        // La que más debe va primero, aunque la consulta la traiga después.
        filas[0].TextContent.Should().Contain("Montajes Moncayo S.L.").And.Contain("2 documentos obligatorios");
        filas[1].TextContent.Should().Contain("Limpiezas Gállego S.L.").And.Contain("1 documento obligatorio");
        cut.Find("[data-pieza=resumen]").TextContent.Should().Contain("Documentos pendientes: 3").And.Contain("Por vencer: 1");
        cut.Find("h1").TextContent.Should().Contain("Documentación pendiente");
    }

    [Fact]
    public void Pide_a_la_consulta_el_dia_de_hoy_con_los_proximos_30_dias_y_no_deja_enviar_nada()
    {
        var mediador = Preparar(Moncayo());

        var cut = Cargada();

        // El subtítulo promete los próximos 30 días: la petición pide ese rango, no las olas exactas del reclamo diario.
        mediador.Enviadas.Should().ContainSingle().Which.Should().Be(
            new ObtenerReclamacionRequisitosInboundQuery(Dia: null, Modo: ModoAvisosVencimientoInbound.Proximos30Dias));
        cut.Find("[data-pieza=subtitulo]").TextContent.Should().Contain("lo que vence en los próximos 30 días");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Reclamar"), "ningún Command envía la reclamación desde esta pantalla");
        cut.Markup.Should().NotContain("llegará más adelante");
    }

    [Fact]
    public async Task La_fila_de_la_Empresa_contratista_entera_despliega_sus_documentos()
    {
        Preparar(Moncayo());

        var cut = Cargada();

        // La fila la pulsa atajos-lista.js sobre el botón marcado; aquí se fija ese contrato de marcado.
        await cut.Find("tbody[data-empresa] tr.fila-pulsable .nombre-abre-vista-rapida").ClickAsync(new MouseEventArgs());
        cut.HasComponent<CaeManager.Web.Components.DesignSystem.AtajosListaTeclado>().Should().BeTrue();

        cut.Find("tr[data-detalle]").Should().NotBeNull();
        cut.Find("tbody[data-empresa] button").GetAttribute("aria-expanded").Should().Be("true");
    }

    [Fact]
    public void Sin_nada_que_reclamar_lo_dice_sin_afirmar_que_todo_esta_cumplido()
    {
        // El vacío también llega sin capacidad, sin lado de gestión o con la cartera vacía: no se dice que todo está al día.
        Preparar();

        var cut = Cargada();

        cut.Markup.Should().Contain("No hay documentación pendiente en tu cartera")
            .And.Contain("Aquí solo aparecen las Empresas contratistas de tu cartera")
            .And.NotContain("al día").And.NotContain("cumplid");
        cut.FindAll("[data-pieza=sin-valorar]").Should().BeEmpty();
        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        cut.FindComponents<CampoTexto>().Should().BeEmpty();
    }

    [Fact]
    public void Si_una_Participacion_queda_sin_valorar_y_no_hay_filas_no_se_afirma_que_no_falta_documentacion()
    {
        Preparar(1);

        var cut = Cargada();

        cut.Find("[data-pieza=sin-valorar]").TextContent.Should().Contain("1 Participación de Empresa contratista sin valorar");
        cut.Markup.Should().NotContain("No hay documentación pendiente").And.NotContain("Aquí solo aparecen");
        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        cut.FindComponents<CampoTexto>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_aviso_de_Participaciones_sin_valorar_se_mantiene_con_filas_y_al_filtrarlas()
    {
        Preparar(3, Moncayo());
        var cut = Cargada();

        cut.FindAll("tbody[data-empresa]").Should().ContainSingle();
        cut.Find("[data-pieza=sin-valorar]").TextContent.Should().Contain("3 Participaciones de Empresas contratistas sin valorar");

        await Buscar(cut, "zzz");

        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        cut.Find("[data-pieza=sin-valorar]").TextContent.Should().Contain("3 Participaciones de Empresas contratistas sin valorar");
    }

    [Fact]
    public void Una_Empresa_sin_pendientes_ni_avisos_no_sale_en_la_lista()
    {
        Preparar(Empresa(GallegoId, "Limpiezas Gállego S.L."), Moncayo());

        var cut = Cargada();

        cut.FindAll("tbody[data-empresa]").Should().ContainSingle().Which.TextContent.Should().Contain("Montajes Moncayo S.L.");
    }

    // ------------------------------------------------------------ Trabajadores sin ningún documento validado

    private static ComprobacionDocumentalInboundDto SinDocumentos(
        Guid empresaId, string? empresa, int trabajadores, int porComprobar, int enValidacion = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), empresaId, trabajadores, porComprobar, enValidacion, empresa);

    [Fact]
    public async Task Una_Empresa_contratista_cuyos_Trabajadores_no_han_subido_nada_sale_con_el_mismo_recuento_en_la_fila_y_en_el_detalle()
    {
        var norte = SinDocumentos(GallegoId, "Limpiezas Gállego S.L.", 1, 2);
        var sur = SinDocumentos(GallegoId, "Limpiezas Gállego S.L.", 2, 3, enValidacion: 1);
        Preparar(new ReclamacionRequisitosInboundDto([]) { Comprobaciones = [norte, sur] });

        var cut = Cargada();

        cut.Markup.Should().NotContain("No hay documentación pendiente");
        cut.Find("tbody[data-empresa] th").TextContent.Should().Contain("Limpiezas Gállego S.L.");
        cut.Find("td[data-celda=pendientes]").TextContent.Should().Contain("5 requisitos de Trabajadores sin documentos validados").And.NotContain("Ninguno");
        cut.Find("[data-pieza=resumen]").TextContent.Should().Contain("Requisitos de Trabajadores sin documentos validados en su contrato: 5");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var lineas = cut.FindAll("[data-pieza=sin-documentos] li");
        lineas.Should().HaveCount(2);
        lineas[0].TextContent.Should().Contain("Trabajadores: 1 · Requisitos pendientes: 2").And.NotContain("Por validar");
        lineas[1].TextContent.Should().Contain("Trabajadores: 2 · Requisitos pendientes: 3 · Por validar: 1");
        lineas.Select(l => l.QuerySelector("a")!.GetAttribute("href")).Should().Equal(
            $"/inbound/contratos/{norte.ContratoAccesoId}", $"/inbound/contratos/{sur.ContratoAccesoId}");
        lineas.Select(l => l.QuerySelector("a")!.GetAttribute("aria-label")).Should().Equal(
            "Ver contrato 1 de Limpiezas Gállego S.L.", "Ver contrato 2 de Limpiezas Gállego S.L.");
    }

    [Fact]
    public void Los_Trabajadores_sin_documentos_se_suman_a_la_fila_de_su_Empresa_contratista_y_cuentan_para_el_orden()
    {
        Preparar(new ReclamacionRequisitosInboundDto(
            [Moncayo(), Empresa(GallegoId, "Limpiezas Gállego S.L.", [Pendiente("Hojas de seguridad", PolizaId)])])
        {
            Comprobaciones = [SinDocumentos(GallegoId, "Limpiezas Gállego S.L.", 1, 2)],
        });

        var filas = Cargada().FindAll("tbody[data-empresa]");

        filas.Should().HaveCount(2);
        filas[0].TextContent.Should().Contain("Limpiezas Gállego S.L.").And.Contain("1 documento obligatorio")
            .And.Contain("2 requisitos de Trabajadores sin documentos validados");
        filas[1].TextContent.Should().Contain("Montajes Moncayo S.L.").And.NotContain("sin documentos validados");
    }

    [Fact]
    public void Si_todo_lo_de_un_Trabajador_espera_veredicto_su_Empresa_contratista_no_sale()
    {
        Preparar(new ReclamacionRequisitosInboundDto([]) { Comprobaciones = [SinDocumentos(GallegoId, "Limpiezas Gállego S.L.", 1, 0, enValidacion: 2)] });

        var cut = Cargada();

        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        cut.Markup.Should().Contain("No hay documentación pendiente en tu cartera");
    }

    [Fact]
    public void Sin_poder_leer_la_razon_social_los_Trabajadores_sin_documentos_salen_con_el_rotulo_disponible()
    {
        Preparar(new ReclamacionRequisitosInboundDto([]) { Comprobaciones = [SinDocumentos(GallegoId, null, 1, 1)] });

        var fila = Cargada().Find("tbody[data-empresa]").TextContent;

        fila.Should().Contain("Empresa no disponible").And.Contain("1 requisito de Trabajadores sin documentos validados");
    }

    [Fact]
    public async Task Varias_Empresas_contratistas_sin_razon_social_legible_se_distinguen_en_la_fila_y_en_sus_enlaces()
    {
        Preparar(new ReclamacionRequisitosInboundDto([])
        {
            Comprobaciones = [SinDocumentos(GallegoId, null, 1, 2), SinDocumentos(MoncayoId, null, 1, 1)],
        });
        var cut = Cargada();

        foreach (var id in new[] { GallegoId, MoncayoId })
            await cut.Find($"tbody[data-empresa='{id}'] button").ClickAsync(new MouseEventArgs());

        cut.FindAll("tbody[data-empresa] th").Select(f => f.TextContent.Trim()).Should()
            .Equal("Empresa no disponible (1)", "Empresa no disponible (2)");
        cut.FindAll("[data-pieza=sin-documentos] a").Select(a => a.GetAttribute("aria-label")).Should()
            .Equal("Ver contrato de Empresa no disponible (1)", "Ver contrato de Empresa no disponible (2)");
    }

    [Theory]
    [InlineData("es-ES", "5 requisitos de Trabajadores sin documentos validados en su contrato", "Trabajadores: 1 · Requisitos pendientes: 2",
        "Trabajadores: 4 · Requisitos pendientes: 3 · Por validar: 6", "Ver contrato 1", "Ver contrato 2 de Montajes Moncayo S.L.")]
    [InlineData("ca-ES", "5 requisits de Treballadors sense documents validats al seu contracte", "Treballadors: 1 · Requisits pendents: 2",
        "Treballadors: 4 · Requisits pendents: 3 · Per validar: 6", "Veure contracte 1", "Veure contracte 2 de Montajes Moncayo S.L.")]
    public async Task Los_recuentos_y_los_enlaces_de_cada_contrato_se_leen_en_los_dos_idiomas(
        string cultura, string fila, string primero, string segundo, string enlace, string nombreAccesible)
    {
        var anterior = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            Preparar(new ReclamacionRequisitosInboundDto([])
            {
                Comprobaciones = [SinDocumentos(MoncayoId, "Montajes Moncayo S.L.", 1, 2), SinDocumentos(MoncayoId, "Montajes Moncayo S.L.", 4, 3, 6)],
            });
            var cut = Cargada();
            cut.Find("td[data-celda=pendientes]").TextContent.Trim().Should().Be(fila);

            await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());

            cut.FindAll("[data-pieza=sin-documentos] .dpe-requisito").Select(l => l.TextContent.Trim()).Should().Equal(primero, segundo);
            var enlaces = cut.FindAll("[data-pieza=sin-documentos] a");
            enlaces[0].TextContent.Trim().Should().Be(enlace);
            enlaces[1].GetAttribute("aria-label").Should().Be(nombreAccesible);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = anterior;
        }
    }

    // ------------------------------------------------------------ Una Empresa agrupa sus pendientes

    [Fact]
    public async Task Una_Empresa_contratista_agrupa_sus_pendientes_y_cada_documento_sale_una_vez_aunque_venga_de_dos_contratos()
    {
        var repetido = Pendiente("Certificado de estar al corriente con la TGSS", TgssId, causa: CausaNoAptitudInbound.Vencido, vencimiento: new DateOnly(2026, 10, 31));
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
        [
            repetido,
            repetido with { ContratoAccesoId = Guid.NewGuid(), CentroId = Guid.NewGuid() },
            Pendiente("Formación en prevención de riesgos", FormacionId, SujetoDelRequisitoInbound.Trabajador, "Ana Bielsa", LuisId),
            Pendiente("Formación en prevención de riesgos", FormacionId, SujetoDelRequisitoInbound.Trabajador, "Luis Ferrer", Guid.NewGuid()),
        ]));

        var cut = Cargada();

        cut.Find("tbody[data-empresa] td[data-celda=pendientes]").TextContent.Should().Contain("3 documentos obligatorios");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]");
        detalle.QuerySelectorAll("li").Should().HaveCount(3);
        detalle.TextContent.Should().Contain("Vencido").And.Contain("31/10/2026").And.Contain("Trabajador: Ana Bielsa").And.Contain("Trabajador: Luis Ferrer");
        detalle.TextContent.Split("Certificado de estar al corriente con la TGSS").Should().HaveCount(2);
    }

    [Fact]
    public void Si_un_documento_repetido_esta_en_tolerancia_en_un_contrato_y_no_en_otro_manda_el_que_no_lo_esta()
    {
        var enTolerancia = Pendiente("Póliza de responsabilidad civil", PolizaId, enTolerancia: true, causa: null, vencimiento: new DateOnly(2026, 11, 20));
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", [enTolerancia, enTolerancia with { EnTolerancia = false, Causa = CausaNoAptitudInbound.Vencido }]));

        var cut = Cargada();

        var celda = cut.Find("td[data-celda=pendientes]").TextContent;
        celda.Should().Contain("1 documento obligatorio").And.NotContain("tolerancia");
    }

    [Theory]
    [InlineData(CausaNoAptitudInbound.Rechazado, "Hasta validar una nueva aportación")]
    [InlineData(CausaNoAptitudInbound.PendienteDeSubir, "Sin nueva documentación validada")]
    public async Task El_detalle_del_reingreso_no_presupone_que_falte_la_subida(CausaNoAptitudInbound causa, string estado)
    {
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
            [Pendiente("Póliza de responsabilidad civil", PolizaId, causa: causa)]));
        var cut = Cargada();

        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());

        cut.Find("tr[data-detalle]").TextContent.Should().Contain(estado).And.NotContain("Pendiente de subir");
    }

    [Fact]
    public async Task Los_pendientes_en_tolerancia_y_sin_causa_se_dicen_sin_inventar_un_motivo()
    {
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
        [
            Pendiente("Póliza de responsabilidad civil", PolizaId, enTolerancia: true, causa: null, vencimiento: new DateOnly(2026, 11, 20)),
            Pendiente("Certificado de aptitud médica", AptitudId, SujetoDelRequisitoInbound.Trabajador, "Luis Ferrer", LuisId, causa: null),
        ]));

        var cut = Cargada();

        cut.Find("td[data-celda=pendientes]").TextContent.Should().Contain("2 documentos obligatorios").And.Contain("1 en tolerancia");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]").TextContent;
        detalle.Should().Contain("En tolerancia").And.Contain("Vencido el 20/11/2026").And.Contain("Sin acreditar");
    }

    [Fact]
    public async Task Un_pendiente_en_tolerancia_sin_fecha_no_dice_que_esta_vencido_ni_cuenta_como_tolerado()
    {
        // Un tipo que revela salud llega sin causa ni vencimiento (art. 9 RGPD): la pantalla no lo da por vencido aunque venga marcado.
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
        [
            Pendiente("Certificado de aptitud médica", AptitudId, SujetoDelRequisitoInbound.Trabajador, "Luis Ferrer", LuisId, enTolerancia: true, causa: null, vencimiento: null),
        ]));

        var cut = Cargada();

        cut.Find("td[data-celda=pendientes]").TextContent.Should().Contain("1 documento obligatorio").And.NotContain("tolerancia");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]").TextContent;
        detalle.Should().Contain("Sin acreditar").And.NotContain("Vencido").And.NotContain("tolerancia");
    }

    [Fact]
    public async Task Si_un_documento_repetido_oculta_la_causa_en_un_contrato_manda_esa_fila()
    {
        var conCausa = Pendiente("Certificado de aptitud médica", AptitudId, SujetoDelRequisitoInbound.Trabajador, "Luis Ferrer", LuisId, causa: CausaNoAptitudInbound.Vencido, vencimiento: new DateOnly(2026, 10, 31));
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", [conCausa, conCausa with { ContratoAccesoId = Guid.NewGuid(), Causa = null, Vencimiento = null }]));

        var cut = Cargada();

        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]");
        detalle.QuerySelectorAll("li").Should().ContainSingle();
        detalle.TextContent.Should().Contain("Sin acreditar").And.NotContain("Vencido");
    }

    [Fact]
    public async Task Cada_causa_se_dice_con_su_texto_y_un_aviso_repetido_entre_contratos_sale_una_vez()
    {
        var aviso = Aviso("Póliza de responsabilidad civil", PolizaId, Hoy.AddDays(7));
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
        [
            Pendiente("Certificado de estar al corriente con la TGSS", TgssId, causa: CausaNoAptitudInbound.SinDocumentoValidado),
            Pendiente("Formación en prevención de riesgos", FormacionId, causa: CausaNoAptitudInbound.SinFechaDeVencimiento),
        ],
        [aviso, aviso with { ContratoAccesoId = Guid.NewGuid() }]));

        var cut = Cargada();

        cut.Find("td[data-celda=proximos]").TextContent.Should().Contain("1 en los próximos 30 días");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]");
        detalle.TextContent.Should().Contain("Sin documento validado").And.Contain("Sin fecha de vencimiento");
        detalle.QuerySelectorAll("li").Where(li => li.TextContent.Contains("Póliza")).Should().ContainSingle();
    }

    [Fact]
    public async Task Los_botones_de_cada_fila_dicen_de_que_Empresa_contratista_son_y_el_de_ver_documentos_dice_si_esta_abierto()
    {
        Preparar(Moncayo());

        var cut = Cargada();

        var ver = cut.FindAll("tbody[data-empresa] button").First();
        ver.GetAttribute("aria-label").Should().Be("Ver documentos de Montajes Moncayo S.L.");
        ver.GetAttribute("aria-expanded").Should().Be("false");
        await ver.ClickAsync(new MouseEventArgs());
        var abierto = cut.FindAll("tbody[data-empresa] button").First();
        abierto.GetAttribute("aria-expanded").Should().Be("true");
        abierto.GetAttribute("aria-label").Should().Be("Ocultar documentos de Montajes Moncayo S.L.");
    }

    [Fact]
    public async Task La_tabla_nombra_cada_fila_por_su_Empresa_contratista_y_el_boton_dice_que_controla()
    {
        Preparar(Moncayo());

        var cut = Cargada();

        cut.Find("tbody[data-empresa] th[scope=row]").TextContent.Should().Contain("Montajes Moncayo S.L.");
        cut.FindAll("tbody[data-empresa] td").Should().NotContain(td => td.TextContent.Contains("Montajes Moncayo S.L."),
            "el nombre de la Empresa contratista es la cabecera de su fila");
        var ver = cut.FindAll("tbody[data-empresa] button").First();
        var controla = ver.GetAttribute("aria-controls");
        controla.Should().NotBeNullOrWhiteSpace();
        await ver.ClickAsync(new MouseEventArgs());
        cut.Find("tr[data-detalle]").Id.Should().Be(controla, "el botón de desplegar controla la fila de detalle");

    }

    // ------------------------------------------------------------ Por vencer (de hoy a 30 días)

    [Fact]
    public async Task Los_proximos_a_vencer_cubren_todo_el_rango_de_30_dias_y_el_detalle_dice_cuando_vence_cada_uno()
    {
        using var reloj = RelojDePrueba.FijarEn(Ahora);
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", avisos:
        [
            Aviso("Póliza de responsabilidad civil", PolizaId, Hoy.AddDays(30)),
            Aviso("Certificado de estar al corriente con la TGSS", TgssId, Hoy.AddDays(20)),
            Aviso("Formación en prevención de riesgos", FormacionId, Hoy.AddDays(1)),
            Aviso("Evaluación de riesgos", AptitudId, Hoy),
        ]));

        var cut = Cargada();

        cut.Find("td[data-celda=proximos]").TextContent.Should().Contain("4 en los próximos 30 días");
        cut.Find("td[data-celda=pendientes]").TextContent.Should().Contain("Ninguno");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]").TextContent;
        detalle.Should().Contain("Vence en 30 días").And.Contain(Fecha(Hoy.AddDays(30)))
            .And.Contain("Vence en 20 días", "un vencimiento a 20 días no es una ola exacta y también sale").And.Contain(Fecha(Hoy.AddDays(20)))
            .And.Contain("Vence mañana").And.Contain(Fecha(Hoy.AddDays(1)))
            .And.Contain("Vence hoy");
    }

    [Fact]
    public async Task Un_aviso_que_ya_no_vence_en_el_futuro_por_cruzar_la_medianoche_se_dice_vence_hoy_y_no_con_dias_negativos()
    {
        // La consulta se resolvió el día anterior y la pantalla ya cuenta desde hoy: no pinta «En -1 días».
        using var reloj = RelojDePrueba.FijarEn(Ahora);
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", avisos: [Aviso("Póliza de responsabilidad civil", PolizaId, Hoy.AddDays(-1))]));

        var cut = Cargada();

        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]").TextContent;
        detalle.Should().Contain("Vence hoy").And.NotContain("-1");
    }

    [Fact]
    public async Task Si_un_aviso_repetido_oculta_la_fecha_en_un_contrato_manda_esa_fila_y_no_se_pinta_la_fecha_del_otro()
    {
        // Un contrato recibió el certificado como solo conclusión de aptitud (sin fecha); otro, del mismo Trabajador, con fecha.
        using var reloj = RelojDePrueba.FijarEn(Ahora);
        var conFecha = Aviso("Certificado de aptitud médica", AptitudId, Hoy.AddDays(10)) with
        {
            Sujeto = SujetoDelRequisitoInbound.Trabajador,
            TrabajadorOrigenId = LuisId,
            Trabajador = "Luis Ferrer",
        };
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", avisos:
            [conFecha, conFecha with { ContratoAccesoId = Guid.NewGuid(), Vencimiento = null }]));

        var cut = Cargada();

        cut.Find("td[data-celda=proximos]").TextContent.Should().Contain("1 en los próximos 30 días");
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]");
        detalle.QuerySelectorAll("li").Should().ContainSingle();
        detalle.TextContent.Should().Contain("Vence en los próximos 30 días").And.NotContain(Fecha(Hoy.AddDays(10))).And.NotContain("en 10 días");
    }

    [Fact]
    public void La_pagina_no_tiene_entrada_de_menu_hasta_que_haya_envio()
    {
        // Chris, 2026-12-02, «Sin menú hasta que envíe»: ni enlace ni subopción del buscador de la cabecera llevan a la ruta.
        CatalogoMenuLateral.Enlaces.Should().NotContain(e => e.Ruta.Contains("documentacion-pendiente"));
        CatalogoMenuLateral.Subopciones.Should().NotContain(s => s.Ruta.Contains("documentacion-pendiente"));
    }

    [Fact]
    public async Task Un_proximo_a_vencer_sin_fecha_dice_solo_que_vence_en_los_proximos_30_dias()
    {
        // Un tipo que revela salud llega sin fecha (Chris, 2026-12-02): la pantalla no la inventa ni cuenta días.
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.", avisos: [Aviso("Certificado de aptitud médica", AptitudId, null)]));

        var cut = Cargada();

        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        var detalle = cut.Find("tr[data-detalle]").TextContent;
        detalle.Should().Contain("Vence en los próximos 30 días").And.NotMatchRegex(@"\d{2}/\d{2}/\d{4}").And.NotContain("Vence hoy");
    }

    // ------------------------------------------------------------ Estados

    [Fact]
    public void Mientras_carga_enseña_el_esqueleto_y_despues_la_lista()
    {
        var mediador = Preparar(Moncayo());
        mediador.Compuerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cut = Render<DocumentacionPendiente>();

        cut.Markup.Should().Contain("esqueleto-lista");
        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        mediador.Compuerta.SetResult();
        cut.WaitForAssertion(() => cut.FindAll("tbody[data-empresa]").Should().HaveCount(1), TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_lectura_falla_o_falta_la_linea_no_muestra_cero_pendientes_y_permite_reintentar(bool sinLineaVigente)
    {
        var mediador = Preparar(Moncayo());
        mediador.Falla = !sinLineaVigente;
        mediador.SinLineaVigente = sinLineaVigente;

        var cut = Cargada();

        cut.Markup.Should().Contain("No se pudo cargar la documentación pendiente")
            .And.NotContain("No hay documentación pendiente en tu cartera");
        cut.FindAll("[data-pieza='resumen']").Should().BeEmpty();
        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        mediador.Falla = false;
        mediador.SinLineaVigente = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar la carga").ClickAsync(new MouseEventArgs());
        cut.FindAll("tbody[data-empresa]").Should().HaveCount(1);
        mediador.Enviadas.Should().HaveCount(2);
    }

    [Fact]
    public async Task El_filtro_busca_por_nombre_sin_mayusculas_ni_tildes_y_se_puede_quitar()
    {
        Preparar(Empresa(GallegoId, "Limpiezas Gállego S.L.", [Pendiente("Hojas de seguridad", PolizaId)]), Moncayo());
        var cut = Cargada();

        await Buscar(cut, "GALLEGO");

        cut.FindAll("tbody[data-empresa]").Should().ContainSingle().Which.TextContent.Should().Contain("Limpiezas Gállego S.L.");

        await Buscar(cut, "zzz");

        cut.Markup.Should().Contain("Ninguna Empresa contratista coincide con el filtro");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Quitar los filtros").ClickAsync(new MouseEventArgs());
        cut.FindAll("tbody[data-empresa]").Should().HaveCount(2);
    }

    [Fact]
    public void Si_la_consulta_devuelve_vacio_por_falta_de_capacidad_la_pantalla_no_pinta_ninguna_Empresa_ni_un_error()
    {
        // Sin ValidarInbound, sin lado de gestión o fuera de la Asignación de Cartera la consulta devuelve el vacío, no un error.
        // La autoridad es la de la consulta (la prueban sus tests de Application) y la de los roles (la teoría de más abajo); aquí solo
        // se fija lo que la pantalla hace con ese vacío.
        Preparar();

        var cut = Cargada();

        cut.FindAll("tbody[data-empresa]").Should().BeEmpty();
        cut.Markup.Should().Contain("No hay documentación pendiente en tu cartera").And.NotContain("Reintentar");
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public async Task Ni_el_texto_ni_las_etiquetas_llevan_jerga_ni_valores_en_crudo(string cultura)
    {
        var anterior = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            Preparar(new ReclamacionRequisitosInboundDto([Moncayo()], 2) { Comprobaciones = [SinDocumentos(MoncayoId, "Montajes Moncayo S.L.", 1, 2, 1)] });
            var cut = Cargada();
            cut.Find("[data-pieza=sin-valorar]").TextContent.Should().Contain(cultura == "ca-ES"
                ? "2 Participacions d'Empreses contractistes sense valorar"
                : "2 Participaciones de Empresas contratistas sin valorar");
            await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());

            var pagina = cut.Find(".contenedor-pagina");
            // Lo que se lee: el texto y lo que dicen los lectores de pantalla y las ayudas (aria-label, title y placeholder).
            var leido = new[] { pagina }.Concat(pagina.QuerySelectorAll("*"))
                .SelectMany(e => new[] { e.GetAttribute("aria-label"), e.GetAttribute("title"), e.GetAttribute("placeholder") })
                .Where(v => !string.IsNullOrEmpty(v))
                .Prepend(pagina.TextContent)
                .ToList();

            leido.Should().Contain(v => v!.Contains("Montajes Moncayo S.L."), "el escaneo lee de verdad las etiquetas");
            leido.Should().Contain(v => v!.Contains(cultura == "ca-ES" ? "Empresa contractista" : "Empresa contratista"),
                "el placeholder del buscador se pinta en la cultura pedida");
            foreach (var prohibido in new[] { "Tenant", "TCE", "TEC", "Inbound", "Outbound", "Dias7", "SinDocumentoValidado", "EmpresaContratista" })
                leido.Should().NotContain(v => v!.Contains(prohibido), prohibido);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = anterior;
        }
    }

    // ------------------------------------------------------------ Autorización

    private static readonly string[] RolesPermitidos = [Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae];

    [Fact]
    public void La_pagina_solo_admite_los_roles_de_Documentos_por_validar_y_cuelga_de_su_ruta()
    {
        var roles = typeof(DocumentacionPendiente).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()
            .SelectMany(a => (a.Roles ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

        roles.Should().BeEquivalentTo(RolesPermitidos);
        typeof(DocumentacionPendiente).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template).Should().Equal("/inbound/documentacion-pendiente");
    }

    // La evaluación que hace AuthorizeRouteView al navegar: la política combinada de sus [Authorize] con la ruta como recurso. Un rol
    // sin capacidad de validar no la pasa y Routes.razor lo lleva a «Acceso denegado» sin pintar la página ni consultar nada.
    [Theory]
    [InlineData(Roles.Administrador, true)]
    [InlineData(Roles.DireccionCae, true)]
    [InlineData(Roles.CoordinadorCae, true)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.ControlAcceso, false)]
    [InlineData(Roles.Cliente, false)]
    public async Task Al_navegar_la_autorizacion_admite_a_quien_puede_validar_y_niega_a_los_demas(string rol, bool admitido)
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddAuthorizationCore();
        servicios.AddSingleton<ICurrentUserService>(new UsuarioConPapel(rol));
        servicios.AddSingleton<ITenantActual>(new SeleccionEmpresaGestionadaDePrueba());
        servicios.AddSingleton<ITenantSoloInbound>(new NoSoloInbound());
        servicios.AddScoped<ICriterioDeOutbound, CriterioDeOutbound>();
        servicios.AddScoped<IAuthorizationHandler, PaginaDeOutboundPorPapelAuthorizationHandler>();
        servicios.AddScoped<IAuthorizationHandler, NucleoCerradoConPapelInboundAuthorizationHandler>();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var politica = await AuthorizationPolicy.CombineAsync(
            ambito.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>(),
            typeof(DocumentacionPendiente).GetCustomAttributes(true).OfType<IAuthorizeData>());
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));

        var resultado = await ambito.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(usuario, new RouteData(typeof(DocumentacionPendiente), new Dictionary<string, object?>()), politica!);

        politica.Should().NotBeNull("la página declara [Authorize]");
        resultado.Succeeded.Should().Be(admitido, rol);
    }

    private sealed class UsuarioConPapel(string rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }

    private sealed class NoSoloInbound : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
