using CaeManager.Web.Tests.Email;
using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Catalogo;
using CaeManager.Application.Dashboard.Commands;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Common;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Visitas;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DashboardEjecutivoPagina = CaeManager.Web.Features.DashboardEjecutivo.Pages.DashboardEjecutivo;

namespace CaeManager.Web.Tests;

/// <summary>
/// Dashboard Ejecutivo contra su mockup Gen 2 («Dashboard Ejecutivo TALVEG.dc.html»).
///
/// <para>
/// <b>El doble del mediador ejecuta el fan-out REAL.</b>
/// <see cref="ObtenerDashboardEjecutivoQuery"/> la resuelve
/// <see cref="ObtenerDashboardEjecutivoQueryHandler"/> de verdad: pide
/// <see cref="ObtenerClientesAutorizadosQuery"/> y, por cada organización, un
/// <see cref="ObtenerCatalogoKpisQuery"/> dentro de su
/// <see cref="AmbitoTenantExplicito"/>. El doble contesta ese último LEYENDO el
/// ámbito, y una petición sin ámbito explícito revienta: en producción se
/// contaría con el tenant activo. Así las cifras que se afirman aquí son las
/// del merge real —ponderadas por volumen—, no un DTO fabricado a mano que
/// pudiera coincidir con la pantalla por casualidad.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> la resolución real del rol y de la cartera por
/// tenant (eso lo prueba <c>FanOutMultiTenantFugaDeAlcanceTests</c> contra
/// PostgreSQL), la autorización de la ruta (<c>AutorizacionDePaginasTests</c>),
/// la persistencia de la preferencia (<c>GuardarPreferenciaDashboardCommand</c>)
/// ni el aspecto: bUnit no evalúa CSS, así que un tono aquí es una clase, no un
/// color pintado.
/// </para>
/// </summary>
public class DashboardEjecutivoGen2Tests : BunitContext
{
    public DashboardEjecutivoGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos del Dashboard Ejecutivo salen de IStringLocalizer<TextosDashboardEjecutivo>.
        Services.AddLocalization();
    }

    private static readonly Guid TenantA = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002");

    private const string NombreA = "Refrielectric S.A.";
    private const string NombreB = "Montajes Ebro S.L.";

    private static readonly Guid ClienteBeroa = Guid.Parse("dd000000-0000-0000-0000-000000000001");
    private static readonly Guid ClienteTuria = Guid.Parse("dd000000-0000-0000-0000-000000000002");

    // ---------------------------------------------------------------- escenario

    private sealed record Organizacion(Guid TenantId, string Nombre, bool EsOrigen, CatalogoKpisValoresDto Valores);

    /// <summary>
    /// Dos organizaciones con volúmenes deliberadamente dispares: cualquier
    /// media sin ponderar daría otro número, así que las cifras que se afirman
    /// distinguen el merge correcto del promedio simple.
    /// </summary>
    private static CatalogoKpisValoresDto ValoresA() => new(
        Documental: new KpisDashboardDto(
            TrabajadoresActivos: 300, Centros: 30,
            DocumentosVencidos: 2, DocumentosUrgentes: 3, DocumentosProximos: 5, DocumentosVigentes: 90,
            VisitasProgramadas: 10, TasaCumplimientoDocumental: 90, VisitasUrgentes: 3),
        TotalDocumentosConVigencia: 100,
        PorcentajeCumplimientoDocumental: 80.0,
        TotalRequeridosCumplimiento: 400,
        CentrosConMenorCumplimiento: [new CentroCumplimientoDto(Guid.NewGuid(), "Centro Norte", 41)],
        IncidenciasAbiertas: 3,
        IncidenciasPorGravedad:
        [
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 5),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.MuyGrave, 1)
        ],
        TiempoMedioResolucionIncidenciasDias: 2.0,
        TotalIncidenciasResueltas: 10,
        ConfianzaMediaIa: 96.0,
        CosteIaMesActual: 100.50m,
        MayorCosteIaEnUnMesNatural: 60.50m,
        TiempoMedioProcesamientoIaMs: 2140.0,
        TotalLecturasIaConConfianza: 50, TotalLecturasIaTerminadas: 50,
        FacturacionEstimadaMesActual: 1000.00m,
        Bpo: new KpisBpoDto(
            SugerenciasConfirmadasSinEdicion: 30,
            TotalSugerenciasResueltas: 40,
            HorasPorCliente: [new HorasClienteDto(ClienteBeroa, "Instalaciones Beroa", 149400)],
            DistribucionAntelacion:
            [
                new TramoAntelacionConteoDto(TramoAntelacion.Estandar, 12),
                new TramoAntelacionConteoDto(TramoAntelacion.Urgente, 5)
            ],
            VisitasConFalsoAviso: 5,
            TotalVisitasConAntelacionMedida: 20,
            HorasBloqueadasPorClienteTotal: 600m)
        {
            AtribucionUrgencia =
            [
                new AtribucionUrgenciaConteoDto(AtribucionUrgencia.SinUrgencia, 15),
                new AtribucionUrgenciaConteoDto(AtribucionUrgencia.SolicitudTardiaCliente, 4)
            ]
        },
        PresupuestoMensualIaUsd: 50m);

    private static CatalogoKpisValoresDto ValoresB() => new(
        Documental: new KpisDashboardDto(
            TrabajadoresActivos: 118, Centros: 7,
            DocumentosVencidos: 0, DocumentosUrgentes: 1, DocumentosProximos: 1, DocumentosVigentes: 8,
            VisitasProgramadas: 2, TasaCumplimientoDocumental: 80, VisitasUrgentes: 0),
        TotalDocumentosConVigencia: 10,
        PorcentajeCumplimientoDocumental: 40.0,
        TotalRequeridosCumplimiento: 100,
        CentrosConMenorCumplimiento: [new CentroCumplimientoDto(Guid.NewGuid(), "Nave Berriz", 78)],
        IncidenciasAbiertas: 1,
        IncidenciasPorGravedad:
        [
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 2),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Grave, 3)
        ],
        TiempoMedioResolucionIncidenciasDias: 12.0,
        TotalIncidenciasResueltas: 2,
        ConfianzaMediaIa: 60.0,
        CosteIaMesActual: 20.10m,
        MayorCosteIaEnUnMesNatural: 20.10m,
        TiempoMedioProcesamientoIaMs: 3000.0,
        TotalLecturasIaConConfianza: 10, TotalLecturasIaTerminadas: 10,
        FacturacionEstimadaMesActual: 480.00m,
        Bpo: new KpisBpoDto(
            SugerenciasConfirmadasSinEdicion: 7,
            TotalSugerenciasResueltas: 10,
            HorasPorCliente: [new HorasClienteDto(ClienteTuria, "Calderería Turia", 119520)],
            DistribucionAntelacion: [new TramoAntelacionConteoDto(TramoAntelacion.Expres, 3)],
            VisitasConFalsoAviso: 2,
            TotalVisitasConAntelacionMedida: 10,
            HorasBloqueadasPorClienteTotal: 492m)
        {
            AtribucionUrgencia = [new AtribucionUrgenciaConteoDto(AtribucionUrgencia.RetrasoGestor, 1)]
        },
        PresupuestoMensualIaUsd: null);

    private sealed class Escenario
    {
        public List<Organizacion> Organizaciones { get; } =
        [
            new(TenantA, NombreA, true, ValoresA()),
            new(TenantB, NombreB, false, ValoresB()),
        ];

        public Organizacion this[Guid tenantId] => Organizaciones.Single(o => o.TenantId == tenantId);

        /// <summary>Lo que devuelve la preferencia guardada. Por defecto, el catálogo entero: así una cifra mal puesta no se esconde detrás de un KPI no seleccionado.</summary>
        public IReadOnlyList<string> Seleccion { get; set; } = CatalogoKpis.Todos.Select(k => k.Codigo).ToList();

        /// <summary>El rol efectivo de quien mira el panel: decide si el servidor devuelve la facturación estimada.</summary>
        public string Rol { get; set; } = "DireccionCae";

        public EstadisticasAprobacionDocumentoDto Aprobaciones { get; set; } = new(312, 147);

        public Result ResultadoGuardar { get; set; } = Result.Exito();

        /// <summary>Si devuelve una tarea, esa petición se resuelve cuando el test lo diga.</summary>
        public Func<object, Task<object?>?> Retener { get; set; } = _ => null;
    }

    private sealed class MediadorConFanOut(Escenario escenario) : IMediator
    {
        public DashboardEjecutivoDto? Panel { get; private set; }

        public ListaSegura<(object Peticion, Guid? Ambito, CancellationToken Token)> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var ambito = AmbitoTenantExplicito.TenantIdActual;
            Enviadas.Add((request, ambito, cancellationToken));

            if (escenario.Retener(request) is { } retenida)
                return (TResponse)(await retenida)!;

            object respuesta = request switch
            {
                ObtenerDashboardEjecutivoQuery q => await new ObtenerDashboardEjecutivoQueryHandler(this, new UsuarioConRol(escenario.Rol)).Handle(q, cancellationToken),
                ObtenerClientesAutorizadosQuery => escenario.Organizaciones
                    .Select(o => new ClienteAutorizadoDto(o.TenantId, o.Nombre, o.EsOrigen)).ToList(),
                ObtenerCatalogoKpisQuery => escenario[ambito
                    ?? throw new InvalidOperationException("KPIs de una organización pedidos sin ámbito explícito: se contarían con el tenant activo.")]
                    .Valores,
                ObtenerPreferenciaDashboardQuery => escenario.Seleccion,
                ObtenerEstadisticasAprobacionDocumentoQuery => escenario.Aprobaciones,
                GuardarPreferenciaDashboardCommand => escenario.ResultadoGuardar,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            };
            if (respuesta is DashboardEjecutivoDto panel)
                Panel = panel;
            return (TResponse)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioConRol(string rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    // ---------------------------------------------------------------- arnés

    private sealed record Montaje(IRenderedComponent<DashboardEjecutivoPagina> Cut, MediadorConFanOut Mediador, RegistroQueCapturaTodo<DashboardEjecutivoPagina> Logger, ToastService Toasts);

    private Montaje Renderizar(Escenario escenario)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");

        var mediador = new MediadorConFanOut(escenario);
        var logger = new RegistroQueCapturaTodo<DashboardEjecutivoPagina>();
        var toasts = new ToastService();
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped(_ => toasts);
        Services.AddSingleton<ILogger<DashboardEjecutivoPagina>>(logger);

        return new Montaje(Render<DashboardEjecutivoPagina>(), mediador, logger, toasts);
    }

    /// <summary>Los KPI que ofrece «Indicadores de IA y BPO»: las categorías IA, Operativa (BPO) y Fricción (BPO).</summary>
    private static int KpisDeLaPantalla =>
        CatalogoKpis.Todos.Count(k => k.Categoria is CategoriaKpi.Ia or CategoriaKpi.Operativa or CategoriaKpi.Friccion);

    private static string Texto(IElement elemento) => elemento.TextContent.Trim();

    private static string TextoNormalizado(IElement elemento) =>
        string.Join(' ', elemento.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Lo que la <c>VentanaContexto</c> enseña siempre, sin el panel del
    /// desglose: <c>TextContent</c> incluiría los dos, y una aserción sobre el
    /// disparador se cumpliría con el texto del detalle.
    /// </summary>
    private static string Disparador(IElement ventana)
    {
        var panel = ventana.QuerySelector(".ventana-contexto-panel");
        return string.Concat(ventana.ChildNodes.Where(n => !ReferenceEquals(n, panel)).Select(n => n.TextContent)).Trim();
    }

    private static string TextoPagina(IRenderedComponent<DashboardEjecutivoPagina> cut) =>
        string.Join(' ', cut.Find(".contenedor-pagina").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static (string Etiqueta, string Valor, string Pista, string Clase) Tile(IElement tarjeta) => (
        Texto(tarjeta.QuerySelector(".tarjeta-metrica-etiqueta")!),
        Texto(tarjeta.QuerySelector(".tarjeta-metrica-valor")!),
        tarjeta.QuerySelector(".tarjeta-metrica-pista") is { } pista ? Texto(pista) : string.Empty,
        tarjeta.ClassList.Single(c => c.StartsWith("tarjeta-metrica-", StringComparison.Ordinal)));

    private static (string Etiqueta, string Valor, string Pista, string Clase) TilePorEtiqueta(
        IRenderedComponent<DashboardEjecutivoPagina> cut, string etiqueta) =>
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(Tile).Single(t => t.Etiqueta == etiqueta);

    /// <summary>La tarjeta de un KPI de gráfico o tabla, buscada por su título.</summary>
    private static IElement TarjetaKpi(IRenderedComponent<DashboardEjecutivoPagina> cut, string titulo) =>
        cut.FindAll(".tarjeta-kpi").Single(t => Texto(t.QuerySelector(".tarjeta-titulo")!) == titulo);

    private static IReadOnlyList<(string Etiqueta, string Valor, string Clase)> Leyenda(IElement tarjeta) =>
        tarjeta.QuerySelectorAll(".leyenda-donut-item")
            .Select(i => (
                Texto(i.QuerySelector(".leyenda-donut-etiqueta")!),
                Disparador(i.QuerySelector(".leyenda-donut-valor")!),
                i.QuerySelector(".leyenda-donut-punto")!.ClassList.Single(c => c.StartsWith("segmento-", StringComparison.Ordinal))))
            .ToList();

    private static IReadOnlyList<(string Etiqueta, string Valor, string Ancho)> Barras(IElement tarjeta) =>
        tarjeta.QuerySelectorAll(".barra-kpi")
            .Select(b => (
                Texto(b.QuerySelector(".barra-kpi-etiqueta")!),
                Texto(b.QuerySelector(".barra-kpi-valor") ?? b.QuerySelector(".barra-kpi-sin-dato")!),
                b.QuerySelector(".barra-kpi-relleno")?.GetAttribute("style") ?? string.Empty))
            .ToList();

    /// <summary>Celdas de cada fila; la de un recuento con desglose se lee por su disparador, no por el panel.</summary>
    private static IReadOnlyList<IReadOnlyList<string>> Filas(IElement tarjeta) =>
        tarjeta.QuerySelectorAll("tbody tr")
            .Select(f => (IReadOnlyList<string>)f.QuerySelectorAll("td")
                .Select(c => c.QuerySelector(".ventana-contexto") is { } ventana ? Disparador(ventana) : Texto(c))
                .ToList())
            .ToList();

    private static Task Pulsar(IRenderedComponent<DashboardEjecutivoPagina> cut, string texto) =>
        cut.FindAll("button").Single(b => Texto(b) == texto).ClickAsync(new MouseEventArgs());

    /// <summary>
    /// Con algo guardado el panel arranca colapsado (solo se abre de entrada
    /// cuando no hay nada elegido), así que hay que abrirlo antes de tocar sus
    /// casillas: si no, no existen en el DOM.
    /// </summary>
    private static async Task AbrirPersonalizar(IRenderedComponent<DashboardEjecutivoPagina> cut)
    {
        if (cut.FindAll(".seccion-colapsable-contenido").Count == 0)
            await cut.Find(".seccion-colapsable-cabecera").ClickAsync(new MouseEventArgs());
    }

    private static Task Marcar(IRenderedComponent<DashboardEjecutivoPagina> cut, string titulo, bool valor)
    {
        var etiqueta = cut.FindAll(".checkbox-kpi").Single(l => Texto(l) == titulo);
        return etiqueta.QuerySelector("input")!.ChangeAsync(new ChangeEventArgs { Value = valor });
    }

    // ---------------------------------------------------------------- fan-out y alcance

    [Fact]
    public void La_pantalla_no_fija_ningun_ambito_y_cada_organizacion_se_cuenta_en_el_suyo()
    {
        var montaje = Renderizar(new Escenario());

        var enviadas = montaje.Mediador.Enviadas;
        enviadas.Where(e => e.Peticion is ObtenerDashboardEjecutivoQuery).Should().ContainSingle()
            .Which.Ambito.Should().BeNull("el reparto por organización lo hace la consulta, no la pantalla");
        enviadas.Where(e => e.Peticion is ObtenerCatalogoKpisQuery).Select(e => e.Ambito).Should().Equal(
            [TenantA, TenantB], "una vuelta por organización autorizada, cada una con su ámbito");
        enviadas.Should().OnlyContain(e => e.Token.CanBeCanceled,
            "todas las llamadas de la carga llevan el token del ciclo de la página");
        enviadas.Select(e => e.Peticion.GetType().Name).Should().NotContain(
            ["ObtenerKpisBpoQuery"], "las incidencias no se pintan en esta pantalla, así que no se piden");
    }

    [Fact]
    public void La_pantalla_se_llama_Indicadores_de_IA_y_BPO_y_solo_ofrece_sus_tres_categorias()
    {
        var cut = Renderizar(new Escenario()).Cut;

        Texto(cut.Find("h1")).Should().Be("Indicadores de IA y BPO");
        var etiquetas = cut.FindAll(".tarjeta-metrica").Select(t => Tile(t).Etiqueta)
            .Concat(cut.FindAll(".tarjeta-kpi .tarjeta-titulo").Select(Texto))
            .ToList();
        etiquetas.Should().NotContain(e => e.Contains("Trabajadores activos") || e.Contains("Incidencias") || e.Contains("Semáforo documental")
            || e.Contains("Facturación estimada del mes") || e.Contains("Centros con menor cumplimiento"));
        TextoPagina(cut).Should().NotContainEquivalentOf("Ocupación de Gestores CAE")
            .And.NotContainEquivalentOf("Ocupación por gestor", "la ocupación por persona se retiró: nunca se mide al Gestor CAE");
    }

    [Fact]
    public async Task Las_categorias_del_panel_se_leen_en_castellano()
    {
        var cut = Renderizar(new Escenario()).Cut;
        await AbrirPersonalizar(cut);

        cut.FindAll(".categoria-kpi-titulo").Select(Texto).Should().Equal(
            ["IA", "Operativa", "Fricción"],
            "«Ia» es el nombre de un miembro del enum, no un rótulo; lo documental, las incidencias y la facturación no son de esta pantalla");
    }

    /// <summary>
    /// Las cifras del panel son las del merge ponderado por volumen. El promedio
    /// simple entre las dos organizaciones daría otro número en los tres casos,
    /// así que la aserción distingue un merge del otro.
    /// </summary>
    [Fact]
    public void Las_medias_del_panel_estan_ponderadas_por_volumen_y_no_promediadas_entre_organizaciones()
    {
        var cut = Renderizar(new Escenario()).Cut;

        // (96×50 + 60×10) / 60 = 90; la media simple sería 78.
        TilePorEtiqueta(cut, "Confianza media de extracción IA").Should().Be(
            ("Confianza media de extracción IA", "90%", "Ponderada por las extracciones de cada organización", "tarjeta-metrica-exito"));
    }

    /// <summary>
    /// La consulta de estadísticas de aprobación se pide sin <see cref="AmbitoTenantExplicito"/>, así que
    /// responde con el tenant activo y solo alimenta la frase del pulso: esa frase dice que es de la
    /// organización activa. Ninguna tarjeta de KPI lleva ya rótulo de organización única.
    /// </summary>
    [Fact]
    public void Lo_que_solo_mide_la_organizacion_activa_lo_dice_el_pulso_cuando_hay_varias()
    {
        var cut = Renderizar(new Escenario()).Cut;

        Disparador(cut.Find(".pulso-negocio-frase")).Should().Be("459 verificaciones de IA resueltas en total en la organización activa.");
        cut.FindAll(".aviso-alcance-kpi").Should().BeEmpty("las tarjetas que quedan salen del fan-out por organización y son todas del periodo");
    }

    [Fact]
    public void Con_una_sola_organizacion_las_tarjetas_no_llevan_rotulo_de_alcance_porque_todas_son_del_periodo()
    {
        var escenario = new Escenario();
        escenario.Organizaciones.RemoveAll(o => o.TenantId == TenantB);

        var cut = Renderizar(escenario).Cut;

        cut.FindAll(".aviso-alcance-kpi").Should().BeEmpty("los KPI de la pantalla son todos del periodo elegido");
        Disparador(cut.Find(".periodo-texto")).Should().EndWith("· 1 organización");
    }

    /// <summary>
    /// SP-0c: ninguna IA aprueba un Documento sola, así que el reparto «automáticas vs manuales» se retiró.
    /// Fija lo que la pantalla conserva: las seis tarjetas numéricas, las tres tarjetas de gráfico y el pulso.
    /// </summary>
    [Fact]
    public void La_metrica_Automaticas_ya_no_aparece_y_el_resto_de_tarjetas_sigue_igual()
    {
        var cut = Renderizar(new Escenario()).Cut;

        cut.FindAll(".tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            "Confianza media de extracción IA", "Coste IA del mes", "Tiempo medio de procesamiento IA",
            "Índice de palanca IA", "Falsos avisos con tiempo", "Tiempo bloqueado por el Cliente");
        cut.FindAll(".tarjeta-kpi .tarjeta-titulo").Select(Texto).Should().Equal(
            "Horas de gestión por Cliente", "Distribución por tramo de antelación", "Urgencias por atribución");
        cut.FindAll(".barra-comparativa").Should().BeEmpty();
        cut.FindAll(".pulso-negocio").Should().ContainSingle();
        TextoPagina(cut).Should().NotContainEquivalentOf("automáticas").And.NotContainEquivalentOf("Automáticas vs manuales");
        CatalogoKpis.Todos.Select(k => k.Codigo).Should().NotContain("ia.automatico-vs-manual");
        CatalogoKpis.Todos.Where(k => k.Categoria is CategoriaKpi.Ia or CategoriaKpi.Operativa or CategoriaKpi.Friccion)
            .Should().OnlyContain(k => k.AlcanceTemporal == AlcanceTemporalKpi.Periodo, "por eso ninguna tarjeta de la pantalla lleva rótulo de alcance");
    }

    [Fact]
    public void El_periodo_dice_el_rango_consultado_y_cuantas_organizaciones_suma()
    {
        // La página elige el mes con el instante UTC al cargar. Al leer el rótulo ya puede ser otro mes.
        var antes = DateTime.UtcNow;
        var (cut, mediador, _, _) = Renderizar(new Escenario());
        var despues = DateTime.UtcNow;
        var consultado = mediador.Enviadas.Select(e => e.Peticion).OfType<ObtenerDashboardEjecutivoQuery>()
            .Should().ContainSingle().Which.Periodo;
        var inicio = DiaDeNegocio.De(consultado.InicioUtc);
        var mes = new DateOnly(inicio.Year, inicio.Month, 1);
        consultado.InicioUtc.Should().Be(DiaDeNegocio.InicioEnUtc(mes)).And.BeOnOrBefore(despues);
        consultado.FinUtc.Should().Be(DiaDeNegocio.InicioEnUtc(mes.AddMonths(1))).And.BeAfter(antes);
        var ultimoDia = mes.AddMonths(1).AddDays(-1);
        var esperado = $"Del {mes:d 'de' MMMM 'de' yyyy} al {ultimoDia:d 'de' MMMM 'de' yyyy} · 2 organizaciones";

        var periodo = cut.Find(".periodo-texto");
        Disparador(periodo).Should().Be(esperado, "el mes en curso se consulta entero: PeriodoKpi es semiabierto y su fin es exclusivo");
        periodo.GetAttribute("aria-label").Should().Be(
            "2 organizaciones en este panel: la tuya más las que os han delegado su gestión CAE. Los KPI de esta sección suman las 2.");
    }

    // ---------------------------------------------------------------- gráficos

    // ---------------------------------------------------------------- tablas

    /// <summary>
    /// La consulta devuelve solo los cinco Clientes empresariales con más tiempo
    /// (<c>ObtenerKpisBpoQueryHandler.TopClientesPorHoras</c>), no el total de la
    /// cartera: el reparto es sobre lo mostrado y la columna y el desglose lo
    /// dicen. Presentarlo como cuota del total sería un porcentaje calculado
    /// sobre lo que cabe en pantalla.
    /// </summary>
    [Fact]
    public void El_reparto_de_horas_dice_que_es_sobre_los_mostrados_y_no_sobre_la_cartera()
    {
        var cut = Renderizar(new Escenario()).Cut;
        var tarjeta = TarjetaKpi(cut, "Horas de gestión por Cliente");

        tarjeta.QuerySelectorAll("thead th").Select(Texto).Should().Equal(
            "Cliente", "Horas de gestión", "Reparto entre los mostrados");
        Filas(tarjeta).Should().BeEquivalentTo(
            new[]
            {
                new[] { "Instalaciones Beroa", "41,5 h", "56%" },
                new[] { "Calderería Turia", "33,2 h", "44%" }
            },
            o => o.WithStrictOrdering());
        tarjeta.QuerySelectorAll(".reparto-horas")[0].GetAttribute("aria-label").Should().Be(
            "Instalaciones Beroa: 41,5 h de las 74,7 h medidas en los 2 Clientes con más tiempo; no incluye el resto de la cartera.");
    }

    // ---------------------------------------------------------------- presupuesto de IA

    /// <summary>
    /// Vacío no distingue «todas dentro de su presupuesto» de «ninguna tiene
    /// presupuesto configurado»: sin excedidos la tile no afirma nada, ni en la
    /// pista ni en el tono.
    /// </summary>
    [Fact]
    public void Con_una_organizacion_por_encima_de_su_presupuesto_la_tile_avisa_y_la_nombra()
    {
        var cut = Renderizar(new Escenario()).Cut;

        TilePorEtiqueta(cut, "Coste IA del mes").Should().Be(
            ("Coste IA del mes", "120,60 USD", "1 organización superó su presupuesto mensual de IA", "tarjeta-metrica-peligro"));
        TextoNormalizado(cut.Find(".alerta-formulario")).Should().StartWith(
            $"Presupuesto mensual de IA superado en algún mes del periodo, contado entero, en: {NombreA}.");
    }

    /// <summary>
    /// Vacío no distingue «todas dentro de su presupuesto» de «ninguna tiene
    /// presupuesto configurado»: sin excedidos la tile no afirma nada, ni en la
    /// pista ni en el tono.
    /// </summary>
    [Fact]
    public void Sin_ninguna_organizacion_por_encima_el_presupuesto_de_IA_no_afirma_nada()
    {
        var escenario = new Escenario();
        escenario.Organizaciones[0] = escenario.Organizaciones[0] with
        {
            // El periodo gasta más que el presupuesto, pero ninguno de sus meses por separado.
            Valores = ValoresA() with { PresupuestoMensualIaUsd = 80m }
        };

        var cut = Renderizar(escenario).Cut;

        TilePorEtiqueta(cut, "Coste IA del mes").Should().Be(
            ("Coste IA del mes", "120,60 USD", string.Empty, "tarjeta-metrica-neutro"));
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
    }

    [Fact]
    public void El_tono_de_los_falsos_avisos_esta_invertido_y_la_pista_lo_dice()
    {
        var cut = Renderizar(new Escenario()).Cut;

        // 7 de 30 visitas medidas = 23%: un 23% alto se pinta en ámbar, no en verde.
        TilePorEtiqueta(cut, "Falsos avisos con tiempo").Should().Be(
            ("Falsos avisos con tiempo", "23%", "Tono invertido: un porcentaje alto es el problema", "tarjeta-metrica-advertencia"));
    }

    // ---------------------------------------------------------------- personalizar

    [Fact]
    public void El_resumen_cuenta_los_KPI_que_se_pintan_y_no_los_codigos_guardados()
    {
        var escenario = new Escenario
        {
            // Un código que ya no existe en el catálogo: la consulta lo filtra,
            // y aquí tampoco puede contar como mostrado.
            Seleccion = [CatalogoKpis.ConfianzaMediaIa, CatalogoKpis.CosteMesActualIa, "doc.kpi-que-ya-no-existe"]
        };

        var cut = Renderizar(escenario).Cut;

        Texto(cut.Find(".resumen-seleccion")).Should().Be($"2 de {KpisDeLaPantalla} KPI mostrados");
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Should().HaveCount(2);
    }

    /// <summary>
    /// <c>"ope.ocupacion-gestores"</c> (ocupación por Gestor CAE) se retiró del catálogo
    /// con preferencias guardadas que aún lo contienen. La página las pinta sin él, sin
    /// tarjeta huérfana, y sin dejar de pintar el resto de lo elegido.
    /// </summary>
    [Fact]
    public void Una_preferencia_con_el_KPI_de_ocupacion_retirado_se_pinta_sin_el()
    {
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.PalancaIa, "ope.ocupacion-gestores", CatalogoKpis.HorasPorCliente]
        };

        var cut = Renderizar(escenario).Cut;

        Texto(cut.Find(".resumen-seleccion")).Should().Be($"2 de {KpisDeLaPantalla} KPI mostrados");
        cut.FindAll(".tarjeta-kpi .tarjeta-titulo").Select(Texto).Should().Equal("Horas de gestión por Cliente");
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta)
            .Should().Equal("Índice de palanca IA");
    }

    [Fact]
    public async Task Marcar_no_aplica_nada_hasta_guardar_y_mientras_lo_dice()
    {
        var escenario = new Escenario { Seleccion = [CatalogoKpis.ConfianzaMediaIa] };
        var (cut, mediador, _, _) = Renderizar(escenario);
        await AbrirPersonalizar(cut);

        cut.FindAll(".aviso-sin-guardar").Should().BeEmpty("nada marcado de más: no hay cambios pendientes");

        await Marcar(cut, "Coste IA del mes", true);

        Texto(cut.Find(".aviso-sin-guardar")).Should().Be("Cambios sin guardar");
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Should().HaveCount(1, "marcar no pinta el KPI: lo pinta guardar");

        await Pulsar(cut, "Guardar selección");

        cut.FindAll(".aviso-sin-guardar").Should().BeEmpty();
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            "Confianza media de extracción IA", "Coste IA del mes");
        mediador.Enviadas.Where(e => e.Peticion is GuardarPreferenciaDashboardCommand)
            .Select(e => ((GuardarPreferenciaDashboardCommand)e.Peticion).CodigosKpi)
            .Should().ContainSingle().Which.Should().Equal(CatalogoKpis.ConfianzaMediaIa, CatalogoKpis.CosteMesActualIa);
    }

    /// <summary>
    /// Desenlace honesto: un comando fallido no puede dejar la pantalla diciendo
    /// que se guardó. Lo guardado sigue siendo lo de antes y el aviso de cambios
    /// pendientes sigue puesto.
    /// </summary>
    [Fact]
    public async Task Si_el_guardado_falla_no_se_declara_guardado_nada()
    {
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.ConfianzaMediaIa],
            ResultadoGuardar = Result.Fallo(Error.Crear("PreferenciaDashboard.Invalida", "Selecciona al menos un KPI."))
        };
        var (cut, _, _, toasts) = Renderizar(escenario);
        await AbrirPersonalizar(cut);

        await Marcar(cut, "Coste IA del mes", true);
        await Pulsar(cut, "Guardar selección");

        toasts.Mensajes.Select(m => (m.Mensaje, m.Tono)).Should().Equal(
            ("Selecciona al menos un KPI.", TonoToast.Error));
        Texto(cut.Find(".aviso-sin-guardar")).Should().Be("Cambios sin guardar");
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            "Confianza media de extracción IA");
    }

    /// <summary>
    /// Se guarda lo que estaba marcado AL PULSAR. Si el usuario marca otro KPI
    /// mientras el comando viaja, ese no se envió: declararlo guardado dejaría la
    /// pantalla afirmando una preferencia que el servidor no tiene.
    /// </summary>
    [Fact]
    public async Task Lo_que_se_declara_guardado_es_lo_que_se_envio_y_no_lo_marcado_despues()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.ConfianzaMediaIa],
            Retener = p => p is GuardarPreferenciaDashboardCommand ? respuesta.Task : null
        };
        var (cut, mediador, _, _) = Renderizar(escenario);
        await AbrirPersonalizar(cut);

        await Marcar(cut, "Coste IA del mes", true);
        // Sin await: el clic no vuelve hasta que el comando responda, y el
        // sentido del test es marcar OTRO KPI mientras sigue en vuelo.
        var guardado = Pulsar(cut, "Guardar selección");
        await Marcar(cut, "Tiempo medio de procesamiento IA", true);

        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito()));
        await guardado;

        cut.WaitForAssertion(() => cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Should().HaveCount(2));
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            "Confianza media de extracción IA", "Coste IA del mes");
        Texto(cut.Find(".aviso-sin-guardar")).Should().Be(
            "Cambios sin guardar", "«Tiempo medio de procesamiento IA» quedó marcado y nunca se envió");
        mediador.Enviadas.Where(e => e.Peticion is GuardarPreferenciaDashboardCommand)
            .Select(e => ((GuardarPreferenciaDashboardCommand)e.Peticion).CodigosKpi.Count)
            .Should().Equal(2);
    }

    /// <summary>
    /// Guarda de reentrada al ENTRAR: el botón deshabilitado no basta, porque el
    /// clic ya viajaba cuando se deshabilitó. Dos clics seguidos sobre el mismo
    /// guardado en vuelo envían un solo comando.
    /// </summary>
    [Fact]
    public async Task Dos_clics_sobre_Guardar_envian_un_solo_comando()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.ConfianzaMediaIa],
            Retener = p => p is GuardarPreferenciaDashboardCommand ? respuesta.Task : null
        };
        var (cut, mediador, _, _) = Renderizar(escenario);
        await AbrirPersonalizar(cut);

        // Ninguno de los dos se espera: el primero no vuelve hasta que el
        // comando responda, y el segundo llega con el primero en vuelo — que es
        // exactamente el clic que ya viajaba cuando el botón se deshabilitó.
        var primero = Pulsar(cut, "Guardar selección");
        var segundo = Pulsar(cut, "Guardar selección");

        mediador.Enviadas.Count(e => e.Peticion is GuardarPreferenciaDashboardCommand).Should().Be(1);

        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito()));
        await primero;
        await segundo;
    }

    /// <summary>
    /// <b>Cambiar de periodo no reabre el guardado.</b>
    /// <c>GuardarPreferenciaDashboardCommandHandler</c> no lleva versión ni control
    /// de concurrencia: dos comandos a la vez acaban en un último-en-escribir-gana
    /// sobre <c>PreferenciaDashboardUsuario</c>, y la pantalla confirmaría uno
    /// mientras la base guarda el otro. La única barrera desde aquí es que la
    /// bandera de guardado NO la apague una carga nueva.
    /// </summary>
    [Fact]
    public async Task Cambiar_de_periodo_con_un_guardado_en_vuelo_no_habilita_un_segundo()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.ConfianzaMediaIa],
            Retener = p => p is GuardarPreferenciaDashboardCommand ? respuesta.Task : null
        };
        var (cut, mediador, _, _) = Renderizar(escenario);
        await AbrirPersonalizar(cut);
        await Marcar(cut, "Coste IA del mes", true);

        // Sin await: el comando queda en vuelo, que es la premisa del caso.
        var primero = Pulsar(cut, "Guardar selección");
        mediador.Enviadas.Count(e => e.Peticion is GuardarPreferenciaDashboardCommand).Should().Be(1);

        await cut.Find(".dashboard-periodo select").ChangeAsync(new ChangeEventArgs { Value = "MesAnterior" });
        cut.WaitForAssertion(() => cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Should().NotBeEmpty());

        await AbrirPersonalizar(cut);
        await Marcar(cut, "Tiempo medio de procesamiento IA", true);
        var segundo = Pulsar(cut, "Guardar selección");

        mediador.Enviadas.Count(e => e.Peticion is GuardarPreferenciaDashboardCommand).Should().Be(1,
            "con un guardado en vuelo no sale un segundo, ni aunque cambie el periodo: los dos llegarían al manejador y el último en terminar pisaría al otro");

        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito()));
        await primero;
        await segundo;
    }

    /// <summary>
    /// El desenlace se dice aunque el panel ya sea de otro periodo —el comando se
    /// ejecutó—, pero lo guardado solo se refleja en la pantalla que lo pidió: la
    /// carga nueva ya releyó la preferencia del servidor.
    /// </summary>
    [Fact]
    public async Task Un_guardado_que_vuelve_tras_cambiar_de_periodo_avisa_pero_no_pinta_la_seleccion_de_antes()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario
        {
            Seleccion = [CatalogoKpis.ConfianzaMediaIa],
            Retener = p => p is GuardarPreferenciaDashboardCommand ? respuesta.Task : null
        };
        var (cut, _, _, toasts) = Renderizar(escenario);
        await AbrirPersonalizar(cut);
        await Marcar(cut, "Coste IA del mes", true);
        var guardado = Pulsar(cut, "Guardar selección");

        await cut.Find(".dashboard-periodo select").ChangeAsync(new ChangeEventArgs { Value = "MesAnterior" });
        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito()));
        await guardado;

        toasts.Mensajes.Select(m => (m.Mensaje, m.Tono)).Should().Equal(("Selección guardada.", TonoToast.Exito));
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            ["Confianza media de extracción IA"],
            "la carga nueva releyó la preferencia: pintar la selección de antes sería pisarla");
    }

    // ---------------------------------------------------------------- alcance temporal

    /// <summary>
    /// Medido en <c>ObtenerCatalogoKpisQueryHandler.Handle</c>: <c>request.Periodo</c>
    /// solo llega a IA, facturación y BPO. Lo demás es foto de hoy o total desde el
    /// principio, y bajo el rótulo del rango afirmaría ser del rango.
    /// </summary>
    [Fact]
    public void Solo_las_cifras_del_periodo_van_bajo_el_rotulo_del_rango()
    {
        var cut = Renderizar(new Escenario()).Cut;

        var delPeriodo = cut.Find("section[aria-labelledby='titulo-negocio-periodo']");
        Texto(delPeriodo.QuerySelector("h2")!).Should().Be("IA documental y operación del servicio");
        delPeriodo.QuerySelectorAll(".tarjeta-metrica").Select(t => Tile(t).Etiqueta).Should().Equal(
            "Confianza media de extracción IA", "Coste IA del mes", "Tiempo medio de procesamiento IA",
            "Índice de palanca IA", "Falsos avisos con tiempo", "Tiempo bloqueado por el Cliente");

        // Lo que es foto de hoy o total acumulado vive en otras pantallas: aquí no hay sección «al margen del periodo».
        cut.FindAll("section[aria-labelledby='titulo-estado-actual']").Should().BeEmpty();
    }

    [Fact]
    public void Las_tarjetas_del_periodo_no_llevan_rotulo_de_alcance()
    {
        var cut = Renderizar(new Escenario()).Cut;

        string? Aviso(string titulo) =>
            TarjetaKpi(cut, titulo).QuerySelector(".aviso-alcance-kpi") is { } a ? Texto(a) : null;


        // Las del periodo no llevan rótulo temporal: el silencio ya dice «del periodo».
        Aviso("Distribución por tramo de antelación").Should().BeNull();
        Aviso("Horas de gestión por Cliente").Should().BeNull();
        Aviso("Urgencias por atribución").Should().BeNull();
    }

    /// <summary>
    /// <c>ObtenerEstadisticasAprobacionDocumentoQuery</c> no recibe periodo ni filtra
    /// fechas: cuenta desde el principio. Bajo un selector de periodo, decirlo «este
    /// periodo» sería falso con cualquier rango histórico.
    /// </summary>
    [Fact]
    public void El_pulso_no_presenta_como_del_periodo_lo_que_cuenta_desde_el_principio()
    {
        var cut = Renderizar(new Escenario()).Cut;

        var frase = cut.Find(".pulso-negocio-frase");
        Disparador(frase).Should().Be("459 verificaciones de IA resueltas en total en la organización activa.");
        frase.GetAttribute("aria-label").Should().Be(
            "459 decisiones de verificación resueltas en la organización activa desde el principio. El filtro de fechas no afecta a este dato.");

        var cifras = cut.FindAll(".pulso-negocio-valor");
        cifras.Should().ContainSingle();
        cifras[0].GetAttribute("aria-label").Should().Contain("en el periodo consultado").And.Contain(" USD ");
        Disparador(cifras[0]).Should().EndWith(" USD", "el coste de IA se mide en dólares, como su presupuesto");
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public void El_pulso_muestra_solo_el_coste_de_IA_aunque_la_consulta_devuelva_facturacion_estimada(string rol)
    {
        var montaje = Renderizar(new Escenario { Rol = rol });

        montaje.Mediador.Panel!.FacturacionEstimadaMesActual.Should().Be(1480m);
        ComprobarPulsoSinFacturacion(montaje.Cut);
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("CoordinadorCae")]
    public void Sin_autoridad_sobre_tarifas_el_pulso_no_enseña_ningun_importe_de_facturacion(string rol)
    {
        var montaje = Renderizar(new Escenario { Rol = rol });

        montaje.Mediador.Panel!.FacturacionEstimadaMesActual.Should().BeNull();
        ComprobarPulsoSinFacturacion(montaje.Cut);
    }

    private static void ComprobarPulsoSinFacturacion(IRenderedComponent<DashboardEjecutivoPagina> cut)
    {
        cut.FindAll(".pulso-negocio-cifra").Should().ContainSingle();
        Disparador(cut.Find(".pulso-negocio-valor")).Should().EndWith(" USD");
        TextoNormalizado(cut.Find(".pulso-negocio")).Should().NotContain("Facturación estimada").And.NotContain("Ver facturación");
        cut.FindAll(".enlace-facturacion, a[href='/facturacion']").Should().BeEmpty();
        // Se busca el importe tal y como se pinta (con decimales y coma): la cifra «1480» a secas coincidía a veces con un
        // tramo hexadecimal de los identificadores GUID de los campos (p. ej. «…c1480f9e…») y rompía la cola de fusión.
        cut.Markup.Should().NotContain("1480,00").And.NotContain("1000,00").And.NotContain("480,00");
    }

    /// <summary>
    /// El rótulo del rango tiene que ser el que viajó en la petición, no una
    /// reconstrucción al pintar. Con un rango personalizado inválido no hay recarga,
    /// y recalcular caería en el mes en curso: el rótulo diría un rango que nadie
    /// consultó sobre las cifras del anterior. Es el mismo defecto que cruzar la
    /// medianoche del último día del mes, por un camino que sí se puede observar.
    /// </summary>
    [Fact]
    public async Task El_rotulo_del_rango_es_el_consultado_y_no_se_recalcula_al_pintar()
    {
        var cut = Renderizar(new Escenario()).Cut;

        await cut.Find(".dashboard-periodo select").ChangeAsync(new ChangeEventArgs { Value = "Personalizado" });
        await cut.FindAll(".dashboard-periodo input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "2026-03-02" });
        await cut.FindAll(".dashboard-periodo input[data-campo-fecha]")[1].InputAsync(new ChangeEventArgs { Value = "2026-03-05" });
        await cut.FindAll(".dashboard-periodo input[data-campo-fecha]")[1].BlurAsync(new FocusEventArgs());

        cut.WaitForAssertion(() => Disparador(cut.Find(".periodo-texto")).Should().Be(
            "Del 2 de marzo de 2026 al 5 de marzo de 2026 · 2 organizaciones"));

        // Hasta anterior a Desde: AplicarRangoPersonalizadoAsync no recarga.
        await cut.FindAll(".dashboard-periodo input[data-campo-fecha]")[1].InputAsync(new ChangeEventArgs { Value = "2026-01-01" });
        await cut.FindAll(".dashboard-periodo input[data-campo-fecha]")[1].BlurAsync(new FocusEventArgs());

        Disparador(cut.Find(".periodo-texto")).Should().Be(
            "Del 2 de marzo de 2026 al 5 de marzo de 2026 · 2 organizaciones",
            "sin recarga, el rótulo sigue siendo el del rango que de verdad se consultó");
    }

    // ---------------------------------------------------------------- estados

    [Fact]
    public void Sin_ningun_KPI_elegido_la_pantalla_solo_ofrece_el_panel_de_Personalizar()
    {
        var cut = Renderizar(new Escenario { Seleccion = [] }).Cut;

        Texto(cut.Find(".estado-vacio h3")).Should().Be("Todavía no has elegido ningún KPI");
        cut.FindAll(".tarjeta-metrica").Should().BeEmpty();
        cut.FindAll(".tarjeta-kpi").Should().BeEmpty();
        cut.FindAll(".pulso-negocio").Should().BeEmpty("un pulso con cifras que nadie eligió contradice «los KPI que elijas»");
        cut.Find(".seccion-colapsable-contenido").Should().NotBeNull("sin selección, el panel arranca abierto");
    }

    [Fact]
    public void Cada_serie_vacia_dice_su_propia_condicion()
    {
        var escenario = new Escenario();
        for (var i = 0; i < escenario.Organizaciones.Count; i++)
        {
            var organizacion = escenario.Organizaciones[i];
            escenario.Organizaciones[i] = organizacion with
            {
                Valores = organizacion.Valores with
                {
                    CentrosConMenorCumplimiento = [],
                    IncidenciasPorGravedad = [],
                    Bpo = KpisBpoDto.Vacio
                }
            };
        }
        escenario.Aprobaciones = new EstadisticasAprobacionDocumentoDto(0, 0);

        var cut = Renderizar(escenario).Cut;

        string Vacio(string titulo) => Texto(TarjetaKpi(cut, titulo).QuerySelector("p.texto-vacio-seccion")!);

        Vacio("Distribución por tramo de antelación").Should().Be("Todavía no hay visitas con la antelación medida.");
        Vacio("Urgencias por atribución").Should().Be("Todavía no hay visitas con la antelación medida.");
        Vacio("Horas de gestión por Cliente").Should().Be(
            "No hay tiempo de gestión registrado este mes. La medición de tiempo se activa en Configuración.");

        // Sin resoluciones no hay porcentaje que enseñar: un 0% mentiría. Ya no son tarjetas con «—»: un solo bloque
        // dice qué indicadores aparecerán (ver Sin_lecturas_de_ia_...).
        var etiquetasTiles = cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).ToList();
        etiquetasTiles.Should().NotContain(["Índice de palanca IA", "Falsos avisos con tiempo"]);
        var bloque = cut.FindAll("[data-bloque='sin-medir']").Should().ContainSingle().Subject;
        Texto(bloque).Should().Contain("Índice de palanca IA").And.Contain("Falsos avisos con tiempo");
        Disparador(cut.Find(".pulso-negocio-frase")).Should().Be(
            "Todavía no hay verificaciones de IA resueltas en la organización activa.");
    }

    [Fact]
    public void Sin_lecturas_de_ia_un_solo_bloque_de_estado_vacio_reemplaza_las_tarjetas_con_guion()
    {
        var escenario = new Escenario();
        for (var i = 0; i < escenario.Organizaciones.Count; i++)
        {
            var organizacion = escenario.Organizaciones[i];
            escenario.Organizaciones[i] = organizacion with
            {
                Valores = organizacion.Valores with
                {
                    ConfianzaMediaIa = null,
                    TiempoMedioProcesamientoIaMs = null,
                    Bpo = KpisBpoDto.Vacio
                }
            };
        }

        var cut = Renderizar(escenario).Cut;

        var etiquetasTiles = cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Etiqueta).ToList();
        etiquetasTiles.Should().NotContain(
        [
            "Confianza media de extracción IA", "Tiempo medio de procesamiento IA",
            "Índice de palanca IA", "Falsos avisos con tiempo", "Tiempo bloqueado por el Cliente"
        ], "una tarjeta con «—» parece rota: sin dato, la tarjeta no se pinta");
        cut.FindAll(".rejilla-kpis-criticos .tarjeta-metrica").Select(t => Tile(t).Valor).Should().NotContain("—");

        var bloque = cut.FindAll("[data-bloque='sin-medir']").Should().ContainSingle("un único bloque, no uno por indicador").Subject;
        Texto(bloque).Should().Contain("Estos indicadores aparecerán con la actividad")
            .And.Contain("Confianza media de extracción IA")
            .And.Contain("Tiempo medio de procesamiento IA");

        // El coste es una suma real: 0,00 USD no es una ausencia y la tarjeta se queda donde estaba.
        etiquetasTiles.Should().Contain("Coste IA del mes");
    }

    [Fact]
    public void Con_lecturas_de_ia_pero_sin_datos_de_BPO_el_bloque_solo_nombra_los_pendientes_y_no_niega_las_lecturas()
    {
        var escenario = new Escenario();
        for (var i = 0; i < escenario.Organizaciones.Count; i++)
        {
            var organizacion = escenario.Organizaciones[i];
            escenario.Organizaciones[i] = organizacion with { Valores = organizacion.Valores with { Bpo = KpisBpoDto.Vacio } };
        }

        var cut = Renderizar(escenario).Cut;

        TilePorEtiqueta(cut, "Confianza media de extracción IA").Valor.Should().NotBe("—", "hay lecturas de IA: su tarjeta se queda");
        var bloque = Texto(cut.FindAll("[data-bloque='sin-medir']").Should().ContainSingle().Subject);
        bloque.Should().Contain("Falsos avisos con tiempo").And.Contain("Índice de palanca IA");
        bloque.Should().NotContain("Confianza media de extracción IA");
        bloque.Should().NotContain("no hay lecturas", "el texto no puede negar lo que la tarjeta de al lado muestra");
    }

    [Fact]
    public void Con_lecturas_de_ia_no_hay_bloque_de_estado_vacio_y_las_tarjetas_vuelven()
    {
        var cut = Renderizar(new Escenario()).Cut;

        cut.FindAll("[data-bloque='sin-medir']").Should().BeEmpty();
        TilePorEtiqueta(cut, "Confianza media de extracción IA").Valor.Should().NotBe("—");
        TilePorEtiqueta(cut, "Tiempo medio de procesamiento IA").Valor.Should().NotBe("—");
    }

    [Fact]
    public async Task Si_la_carga_falla_se_puede_reintentar()
    {
        var escenario = new Escenario();
        var fallos = 1;
        escenario.Retener = p => p is ObtenerDashboardEjecutivoQuery && fallos-- > 0
            ? Task.FromException<object?>(new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba))
            : null;

        var (cut, mediador, logger, _) = Renderizar(escenario);

        Texto(cut.Find(".estado-vacio h3")).Should().Be("No pudimos cargar los Indicadores de IA y BPO");
        cut.FindAll(".tarjeta-metrica").Should().BeEmpty();
        logger.Entradas.Should().ContainSingle(entrada => entrada.Nivel >= LogLevel.Error);
        logger.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException), "Error al cargar el Dashboard Ejecutivo.");

        await Pulsar(cut, "Reintentar");

        cut.FindAll(".estado-vacio").Should().BeEmpty();
        TilePorEtiqueta(cut, "Confianza media de extracción IA").Valor.Should().Be("90%");
        mediador.Enviadas.Count(e => e.Peticion is ObtenerDashboardEjecutivoQuery).Should().Be(2);
    }

    // ---------------------------------------------------------------- carreras y retirada

    /// <summary>
    /// Salir de la página cancela la consulta en curso, y su respuesta tardía ya
    /// no toca un componente retirado. Que el token quede cancelado demuestra
    /// además que el Dispose se ejecutó de verdad: DisposeComponentsAsync lo
    /// llama, cut.Dispose() de bUnit no.
    /// </summary>
    [Fact]
    public async Task Salir_de_la_pagina_cancela_la_carga_en_curso()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario { Retener = p => p is ObtenerDashboardEjecutivoQuery ? respuesta.Task : null };
        var (cut, mediador, _, _) = Renderizar(escenario);
        cut.FindAll(".esqueleto-lista").Should().ContainSingle("mientras la consulta no vuelve, se pinta la carga");

        var tokens = mediador.Enviadas.Select(e => e.Token).ToList();
        tokens.Should().OnlyContain(t => t.CanBeCanceled, "todas las llamadas llevan el token del ciclo de la página");
        tokens.Should().OnlyContain(t => !t.IsCancellationRequested);

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        tokens.Should().OnlyContain(t => t.IsCancellationRequested, "salir de la página cancela lo que siga en vuelo");
        var llegaTarde = () => cut.InvokeAsync(() => respuesta.SetResult(null));
        await llegaTarde.Should().NotThrowAsync("la respuesta tardía no toca un componente retirado");
    }

    /// <summary>
    /// Un fallo que vuelve después de salir —lo normal: la cancelación llega como
    /// excepción— no es un error de la pantalla: no se registra ni prepara un «No
    /// pudimos cargar» que nadie va a ver.
    /// </summary>
    [Fact]
    public async Task Un_fallo_que_llega_tras_salir_no_se_registra_como_error()
    {
        var respuesta = new TaskCompletionSource<object?>();
        var escenario = new Escenario { Retener = p => p is ObtenerDashboardEjecutivoQuery ? respuesta.Task : null };
        var (cut, _, logger, _) = Renderizar(escenario);

        await CierreDePagina.CerrarPaginaAsync(cut, this);
        await cut.InvokeAsync(() => respuesta.SetException(new OperationCanceledException("cancelada al salir")));

        logger.Entradas.Should().NotContain(entrada => entrada.Nivel >= LogLevel.Error, "la carga ya no es de nadie: su fallo no es un error que registrar");
    }

    /// <summary>
    /// Cambiar de periodo establece un contexto nuevo. Lo que vuelva de la carga
    /// anterior no puede pintarse, ni siquiera para declarar un error, y la
    /// bandera de guardado del contexto retirado no reabre el nuevo.
    /// </summary>
    [Fact]
    public async Task Lo_que_vuelve_de_una_carga_retirada_no_pinta_nada()
    {
        var primera = new TaskCompletionSource<object?>();
        var retener = true;
        var escenario = new Escenario();
        escenario.Retener = p => p is ObtenerDashboardEjecutivoQuery && retener ? primera.Task : null;
        var (cut, mediador, logger, _) = Renderizar(escenario);

        retener = false;
        await cut.Find(".dashboard-periodo select").ChangeAsync(new ChangeEventArgs { Value = "MesAnterior" });

        cut.WaitForAssertion(() => TilePorEtiqueta(cut, "Confianza media de extracción IA").Valor.Should().Be("90%"));
        var visibleTrasLaSegunda = TextoPagina(cut);

        await cut.InvokeAsync(() => primera.SetException(new InvalidOperationException("carga retirada")));

        logger.Entradas.Should().NotContain(entrada => entrada.Nivel >= LogLevel.Error,
            "el fallo de una carga que ya no es la vigente no es un error de la pantalla");
        cut.FindAll(".estado-vacio").Should().BeEmpty();
        TextoPagina(cut).Should().Be(visibleTrasLaSegunda);
        mediador.Enviadas.Count(e => e.Peticion is ObtenerDashboardEjecutivoQuery).Should().Be(2);
    }
}
