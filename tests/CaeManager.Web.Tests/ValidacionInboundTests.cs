using System.Globalization;
using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las dos pantallas de validación del Tenant TCE (tarjetas 10 y 8 de la maqueta de Inbound): rótulos, acciones, estados y
/// estados vacíos. Los datos ficticios viven solo aquí: la pantalla real, sin backend fusionado, no pinta ninguno.
/// </summary>
public partial class ValidacionInboundTests : BunitContext
{
    private static readonly Guid IdA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid IdB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid IdC = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly DateTimeOffset AhoraCola = new(2026, 12, 13, 11, 0, 0, TimeSpan.Zero);

    private readonly ServicioFalso _servicio = new();
    private readonly RelojConPlazos _reloj = new();

    public ValidacionInboundTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IServicioValidacionInbound>(_ => _servicio);
        Services.AddSingleton<AperturasValidacionInbound>();
        Services.AddScoped<ColaEnCursoValidacion>();
        Services.AddScoped<FilasPorValidarEnPantalla>();
        Services.AddScoped<IPersonaEnCentroPorValidar, PersonaEnCentroFalsa>();
        Services.AddSingleton<CaeManager.Application.Common.ITenantActual>(new TenantEfectivoDePrueba(Guid.NewGuid()));
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddSingleton<TimeProvider>(_reloj);
    }

    private static DocumentoPorValidar Fila(Guid id, string requerimiento, string titular, string empresa, ResultadoLectura lectura, int afectados = 0,
        string? exclusion = null, string[]? centros = null) =>
        new(id, requerimiento, EntidadValidable.Trabajador, titular, "12345678Z", empresa, "Contratista", centros ?? ["Planta Norte"],
            AhoraCola.UtcDateTime.AddHours(-30), new DateOnly(2026, 1, 10), new DateOnly(2027, 1, 10), lectura, afectados, exclusion);

    private static ColaValidacion Cola(params DocumentoPorValidar[] documentos) => new(documentos, HechosHoy: 4, TopeLote: 25, MuestraUnoDeCada: 5);

    private static DocumentoAValidar Documento(Guid id, ResultadoLectura lectura = ResultadoLectura.Correcto, bool propio = false, int? vigenciaMeses = 12) =>
        new(id, "Aptitud médica", EntidadValidable.Trabajador, "Ana Pérez", "12345678Z", "Montajes Ebro", "Contratista", "B12345674",
            ["Planta Norte"], AhoraCola.UtcDateTime.AddHours(-5), "Subido por la Empresa contratista", "Aptitud médica en vigor", "aptitud.pdf", "/descarga/aptitud.pdf",
            [new PaginaDocumento("/img/p1.png", "Página 1", [new CajaDato("Titular", 0, 0.1, 0.1, 0.4, 0.05, ResultadoLectura.Correcto, null)])],
            [new DatoAVerificar("titular", "Titular", "Ana Pérez", lectura == ResultadoLectura.Correcto ? "Ana Pérez" : "Ana Perea", lectura, lectura == ResultadoLectura.Correcto ? null : "No coincide con la ficha", 1)],
            lectura == ResultadoLectura.Correcto ? [] : [new ChequeoLectura("firma", "Firma y sello", lectura, "No se ve el sello", 1)],
            new CriterioAceptacion("Aptitud emitida por un servicio de prevención.", ["Titular", "Emisión"]),
            new DateOnly(2026, 1, 10), DiaDeNegocio.Hoy().AddYears(1), vigenciaMeses, EstadoVigenciaValidacion.Vigente,
            [], [new DestinoValidacion(Guid.NewGuid(), "Planta Sur", "Falta")], null, "Sin propuesta de la IA: el documento contiene datos de salud.",
            "Datos erróneos", "Falta una página", "Revisa el documento.", propio);

    private static void ElegirConclusion(IRenderedComponent<ValidacionDocumento> cut, string conclusion) =>
        cut.Find($"#vd-conclusion input[value={conclusion}]").Change(conclusion);

    private static Task Pulsar(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        cut.FindAll("button").First(b => (b.GetAttribute("aria-label") ?? b.TextContent.Trim()) == texto).ClickAsync(new());

    [Fact]
    public void Un_historial_leido_y_vacio_dice_que_no_hay_versiones_anteriores()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));

        var historial = Render<ValidacionDocumento>(p => p.Add(d => d.Id, IdA)).Find(".vd-historial");

        historial.QuerySelector("summary")!.TextContent.Trim().Should().Be("Historial (0)");
        historial.QuerySelector("p")!.TextContent.Trim().Should().Be("Este documento no tiene versiones anteriores.");
        historial.HasAttribute("open").Should().BeFalse();
        historial.Invoking(h => h.TriggerEvent("ontoggle", EventArgs.Empty)).Should().Throw<MissingEventHandlerException>(
            "si la pantalla respondiera a toggle cambiando «open», el desplegable se abriría y cerraría sin parar");
    }

    [Theory]
    [InlineData("es-ES", "No se pudo registrar el veredicto. Vuelve a intentarlo.", "No se pudo deshacer el lote. Vuelve a intentarlo.")]
    [InlineData("ca-ES", "No s'ha pogut registrar el veredicte. Torna-ho a provar.", "No s'ha pogut desfer el lot. Torna-ho a provar.")]
    public async Task Los_errores_sin_mensaje_del_servidor_dicen_que_hacer(string cultura, string veredicto, string lote)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
            _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
            _servicio.Veredicto = new RespuestaValidacion<VeredictoRegistrado>(true, null);
            var cut = Render<ValidacionDocumento>(p => p.Add(d => d.Id, IdA));

            await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.OnAtajo.InvokeAsync("v"));

            Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be(veredicto);
            Services.GetRequiredService<IStringLocalizer<TextosValidacionInbound>>()["ErrorDeshacerLote"].Value.Should().Be(lote);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Cada_marca_sobre_el_documento_lleva_el_nombre_del_campo_y_dice_si_tiene_error()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.ConError, 1)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA, ResultadoLectura.ConError) with
        {
            Paginas =
            [
                new PaginaDocumento("/img/p1.png", "Página 1",
                [
                    new CajaDato("titular", 0, 0.1, 0.3, 0.4, 0.05, ResultadoLectura.Correcto, null),
                    new CajaDato("firma", 0, 0.7, 0.01, 0.2, 0.05, ResultadoLectura.ConError, "No se ve el sello")
                ])
            ]
        });

        var marcas = Render<ValidacionDocumento>(p => p.Add(d => d.Id, IdA)).FindAll(".vd-caja");

        marcas.Select(m => (m.TextContent.Trim(), m.GetAttribute("aria-label"), m.GetAttribute("title"), m.GetAttribute("role")))
            .Should().Equal(("Titular", "Titular: Correcto", "Titular", "img"),
                ("Firma y sello", "Firma y sello: Con error", "Firma y sello: No se ve el sello", "img"));
        marcas[1].ClassList.Should().Contain("vd-caja-error");
        marcas[0].QuerySelector(".vd-caja-nombre")!.ClassList.Should().BeEquivalentTo(["vd-caja-nombre"], "lejos de los bordes va encima y a la izquierda");
        marcas[1].QuerySelector(".vd-caja-nombre")!.ClassList.Should().Contain(["vd-caja-nombre-debajo", "vd-caja-nombre-derecha"],
            "junto al borde superior derecho la página recortaría el nombre");
    }

    [Fact]
    public async Task Al_abrir_Pendientes_el_foco_pasa_al_buscador_del_panel()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        var cut = Render<ValidacionDocumento>(p => p.Add(d => d.Id, IdA));
        JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Should().BeEmpty("cerrado el panel no se mueve el foco");

        cut.Find(".vd-pendientes-boton").HasAttribute("data-lleva-al-texto").Should().BeTrue("lo que se teclee hasta que llegue el foco es la búsqueda");
        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.Find(".vd-pendientes-boton").HasAttribute("data-lleva-al-texto").Should().BeFalse("cerrar el panel no lleva a ningún campo");

        var foco = JSInterop.VerifyFocusAsyncInvoke();
        foco.Arguments[0].ShouldBeElementReferenceTo(cut.Find("input[type=search]"));

        await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.OnAtajo.InvokeAsync("Escape"));

        cut.FindAll("input[type=search]").Should().BeEmpty();
        var vuelta = JSInterop.VerifyFocusAsyncInvoke(calledTimes: 2)[1];
        ((Microsoft.AspNetCore.Components.ElementReference)vuelta.Arguments[0]!).Id.Should().Be(Referencia("_botonPendientes"));

        string Referencia(string campo) => ((Microsoft.AspNetCore.Components.ElementReference)typeof(ValidacionDocumento)
            .GetField(campo, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(cut.Instance)!).Id;
    }

    // ---------------------------------------------------------------- Documentos por validar (tarjeta 10)

    [Fact]
    public void La_cola_sin_backend_dice_que_no_esta_disponible_y_no_pinta_datos()
    {
        var cut = Render<DocumentosPorValidar>();

        cut.Markup.Should().Contain("Documentos por validar");
        cut.Markup.Should().Contain("La cola de validación no está disponible");
        cut.FindAll("table").Should().BeEmpty("sin backend no se inventa ninguna fila");
        cut.FindAll("button").Single(b => b.TextContent.Contains("Empezar a validar")).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void La_cola_pinta_rotulos_filtros_agrupacion_y_filas()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Aptitud médica", "Luis Gil", "Montajes Ebro", ResultadoLectura.ConError, 2),
            Fila(IdC, "Formación PRL", "Marta Soler", "Obras Duero", ResultadoLectura.SinDetectar, 1, centros: ["Planta Norte", "Planta Sur"])));

        var cut = Render<DocumentosPorValidar>();

        foreach (var rotulo in new[] { "Documentos por validar", "Requisito", "Entidad", "Empresa contratista", "Centro", "Lectura con IA", "Agrupar: Requisito", "Titular", "Subido" })
            cut.Markup.Should().Contain(rotulo);
        cut.Markup.Should().Contain("Por requisito, después por Empresa contratista y por orden de subida");
        cut.FindAll("td.col-estado").Select(c => c.TextContent.Trim()).Should().BeEquivalentTo("Todo correcto", "2 datos con error", "1 sin detectar");
        cut.Markup.Should().Contain("Los 2 Centros");
        cut.Markup.Should().Contain("2 documentos").And.Contain("1 documento");
        cut.FindAll("button").Count(b => b.TextContent.Trim() == "Empezar a validar").Should().Be(1, "solo el primario de la cabecera");
        cut.FindAll(".dpv-grupo-cabecera button").Select(b => (b.TextContent.Trim(), b.GetAttribute("aria-label")))
            .Should().Equal(("Empezar con este grupo", "Empezar con este grupo: Aptitud médica"), ("Empezar con este grupo", "Empezar con este grupo: Formación PRL"));
    }

    [Fact]
    public void La_cola_despliega_los_filtros_secundarios_sin_perder_la_seleccion()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis Gil", "Obras Duero", ResultadoLectura.ConError, 1)));
        var cut = Render<DocumentosPorValidar>();

        cut.FindAll(".pfb-etiqueta").Select(e => e.TextContent).Should().Equal("Requisito", "Empresa contratista", "Centro");
        cut.Find(".dpv-mas[aria-expanded=false]").TextContent.Trim().Should().Be("Mostrar más filtros");
        cut.Find(".dpv-tramos .franja-estado").Should().NotBeNull();
        cut.Find(".dpv-tramos .dpv-herramientas [data-keytip-nombre='Agrupar']").Should().NotBeNull();
        cut.Find(".dpv-herramientas").TextContent.Should().Contain("Actualizar la lista");
        cut.Find(".dpv-pie .paginador-pie-listado").Should().NotBeNull();

        cut.Find(".dpv-mas").Click();
        cut.FindAll(".pfb-etiqueta").Select(e => e.TextContent).Should()
            .Equal("Requisito", "Empresa contratista", "Centro", "Entidad", "Lectura con IA");
        cut.Find(".dpv-mas ~ .menu-acciones").TextContent.Should().Contain("Filtros guardados");
        PulsarFiltro(cut, "Lectura con IA", "Con errores");
        cut.Find(".dpv-mas[aria-expanded=true]").Click();
        cut.FindAll(".pfb-etiqueta").Should().HaveCount(3);
        cut.FindAll("tr[data-documento]").Should().ContainSingle().Which.TextContent.Should().Contain("Luis Gil");
        PulsarFiltro(cut, "Empresa contratista", "Obras Duero");
        cut.Find(".dpv-mas").GetAttribute("aria-expanded").Should().Be("true");
        cut.FindAll(".pfb-activa .pfb-valor").Select(e => e.TextContent).Should().Equal("Obras Duero", "Con errores");
    }

    [Fact]
    public async Task Agrupar_es_una_pastilla_que_reparte_la_cola_y_admite_sin_agrupar()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Formación PRL", "Luis Gil", "Obras Duero", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        await ElegirAgrupacion(cut, "Por Empresa contratista");
        cut.FindAll(".dpv-grupo-cabecera strong").Select(g => g.TextContent).Should().Equal("Montajes Ebro", "Obras Duero");

        await ElegirAgrupacion(cut, "Sin agrupar");
        cut.FindAll(".dpv-grupo").Should().BeEmpty();
        cut.Find("[data-keytip-nombre='Agrupar']").TextContent.Trim().Should().Be("Agrupar: no");
        cut.FindAll("tr[data-documento]").Should().HaveCount(2);
    }

    [Fact]
    public async Task Actualizar_la_lista_la_vuelve_a_leer_sin_reabrir_la_pantalla_y_conserva_la_busqueda()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();
        await cut.InvokeAsync(() => cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("ana"));
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Aptitud médica", "Ana Gil", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdC, "Aptitud médica", "Luis Gil", "Montajes Ebro", ResultadoLectura.Correcto)));

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Actualizar la lista").ClickAsync(new());

        cut.FindAll("tr[data-documento]").Select(f => f.GetAttribute("data-documento")).Should().BeEquivalentTo(IdA.ToString(), IdB.ToString());
    }

    private static async Task ElegirAgrupacion(IRenderedComponent<DocumentosPorValidar> cut, string opcion)
    {
        await cut.Find("[data-keytip-nombre='Agrupar']").ClickAsync(new());
        await cut.FindAll("[role=menuitemradio]").Single(b => b.TextContent.Trim() == opcion).ClickAsync(new());
    }

    [Fact]
    public void La_cola_ordena_por_subida_y_muestra_la_hora_peninsular()
    {
        var a = Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto) with
        {
            SubidoUtc = AhoraCola.UtcDateTime.AddHours(-1)
        };
        var b = a with { Id = IdB, Titular = "Luis", SubidoUtc = a.SubidoUtc.AddHours(-12) };
        var antiguo = a with { Id = IdC, Titular = "Marta", SubidoUtc = AhoraCola.UtcDateTime.AddDays(-3).AddMinutes(-1) };
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(a, b, antiguo));

        var cut = Render<DocumentosPorValidar>();

        cut.FindAll("tbody td:nth-child(6)").Select(c => c.TextContent.Trim())
            .Should().Equal("10/12/2026 11:59 · más de 3 días", "12/12/2026 23:00", "13/12/2026 11:00");
    }

    [Fact]
    public void Los_filtros_los_grupos_y_los_tramos_cuentan_tambien_las_paginas_no_cargadas()
    {
        var ahora = AhoraCola;
        var fila = Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto);
        var documentos = Enumerable.Range(0, 51).Select(i => fila with
        {
            Id = Guid.NewGuid(),
            EmpresaContratista = i == 50 ? "Otra" : "Montajes",
            SubidoUtc = ahora.UtcDateTime.AddHours(i < 30 ? -96 : -1)
        }).ToArray();
        var filtros = new FiltrosCola(Empresa: "Montajes", Tramo: TramoAntiguedad.MasDeTresDias);
        var pagina = LogicaValidacionInbound.Paginar(Cola(documentos), new(2, 20, filtros, AgrupacionCola.Requerimiento), ahora);

        pagina.Documentos.Should().HaveCount(10);
        pagina.Ids.Should().HaveCount(30);
        pagina.Grupos["Formación"].Should().Equal(pagina.Ids);
        pagina.Empresas.Should().BeEquivalentTo(["Otra", "Montajes"]);
        pagina.RecuentosTramo.Values.Sum().Should().Be(50);
        pagina.RecuentosTramo[nameof(TramoAntiguedad.MenosDe24h)].Should().Be(20);
        pagina.RecuentosTramo[nameof(TramoAntiguedad.MasDeTresDias)].Should().Be(30);
    }

    [Fact]
    public void El_tramo_intermedio_incluye_las_24_y_las_72_horas_exactas_desde_la_subida()
    {
        var ahora = AhoraCola;
        var fila = Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto);
        TramoAntiguedad Tramo(DateTime subida) => LogicaValidacionInbound.Tramo(fila with { SubidoUtc = subida }, ahora);

        Tramo(ahora.UtcDateTime.AddHours(-24).AddSeconds(1)).Should().Be(TramoAntiguedad.MenosDe24h);
        Tramo(ahora.UtcDateTime.AddHours(-24)).Should().Be(TramoAntiguedad.UnoATresDias);
        Tramo(ahora.UtcDateTime.AddHours(-72)).Should().Be(TramoAntiguedad.UnoATresDias);
        Tramo(ahora.UtcDateTime.AddHours(-72).AddSeconds(-1)).Should().Be(TramoAntiguedad.MasDeTresDias);
    }

    [Fact]
    public void La_cola_cuenta_por_tramo_y_solo_resalta_en_rojo_la_subida_de_hace_mas_de_tres_dias()
    {
        var ahora = AhoraCola.UtcDateTime;
        var reciente = Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto) with { SubidoUtc = ahora.AddHours(-1) };
        var intermedio = reciente with { Id = IdB, Titular = "Luis", SubidoUtc = ahora.AddHours(-36) };
        var antiguo = reciente with { Id = IdC, Titular = "Marta", SubidoUtc = ahora.AddHours(-80) };
        var otraReciente = reciente with { Id = Guid.NewGuid(), Titular = "Pilar", SubidoUtc = ahora.AddHours(-13) };
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(reciente, otraReciente, intermedio, antiguo));

        var cut = Render<DocumentosPorValidar>();

        cut.Find(".franja-estado").GetAttribute("aria-label").Should().Be("Tiempo desde la subida");
        cut.Find("[data-estado='MenosDe24h'] .franja-estado-recuento").TextContent.Should().Be("2");
        cut.Find("[data-estado='UnoATresDias'] .franja-estado-recuento").TextContent.Should().Be("1");
        cut.Find("[data-estado='MasDeTresDias'] .franja-estado-recuento").TextContent.Should().Be("1");
        cut.FindAll("td.dpv-antiguo").Should().ContainSingle().Which.TextContent.Should()
            .Be(LogicaValidacionInbound.TextoSubido(antiguo.SubidoUtc) + " · más de 3 días");
        cut.FindAll("td.dpv-subido:not(.dpv-antiguo)").Should().HaveCount(3)
            .And.OnlyContain(c => !c.TextContent.Contains("más de 3 días"));
    }

    [Fact]
    public void La_cola_en_catalan_traduce_la_lectura_y_el_grupo_sin_cambiar_su_clave()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var una = Fila(IdA, "Aptitud", "Ana", "Montajes", ResultadoLectura.SinDetectar, 1) with { SubidoUtc = AhoraCola.UtcDateTime.AddDays(-4) };
            var dos = Fila(IdB, "Aptitud", "Luis", "Montajes", ResultadoLectura.ConError, 2);
            _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(una, dos));

            var cut = Render<DocumentosPorValidar>();
            var casilla = CasillaDe(cut, "Ana");
            casilla.HasAttribute("disabled").Should().BeTrue();
            casilla.GetAttribute("title").Should().Be("Només es validen per lots els documents amb el resultat «Tot correcte» en la lectura amb IA.");
            cut.Find(".franja-estado").GetAttribute("aria-label").Should().Be("Temps des de la pujada");
            cut.Find("[data-estado='MenosDe24h']").TextContent.Should().Contain("Menys de 24 h");
            cut.Find("[data-estado='UnoATresDias']").TextContent.Should().Contain("D'1 a 3 dies");
            cut.Find("[data-estado='MasDeTresDias']").TextContent.Should().Contain("Més de 3 dies");
            cut.Find(".dpv-subtitulo").TextContent.Should().Be("Per requisit, després per Empresa contractista i per ordre de pujada");

            cut.Find("td.dpv-antiguo").TextContent.Should().Be(LogicaValidacionInbound.TextoSubido(una.SubidoUtc) + " · més de 3 dies");
            var grupo = cut.Find(".dpv-grupo-cabecera button");
            grupo.TextContent.Trim().Should().Be("Començar amb aquest grup");
            grupo.GetAttribute("aria-label").Should().Be("Començar amb aquest grup: Aptitud");
            cut.Find(".dpv-mas[aria-label='Mostra més filtres']").Click();
            PulsarFiltro(cut, "Entitat", "Totes");
            PulsarFiltro(cut, "Empresa contractista", "Totes");
            PulsarFiltro(cut, "Centre", "Tots");
            PulsarFiltro(cut, "Requisit", "Tots");

            cut.Find("[data-keytip-nombre='Agrupa']").Click();
            cut.FindAll("[role=menuitemradio]").Single(b => b.TextContent.Trim() == "Per Entitat").Click();

            cut.Find(".dpv-subtitulo").TextContent.Should().Be("Per Entitat, després per requisit, Empresa contractista i ordre de pujada");
            cut.Find(".dpv-grupo-cabecera strong").TextContent.Should().Be("Treballadors");
            cut.Markup.Should().Contain("1 sense detectar").And.Contain("2 dades amb error");
            LogicaValidacionInbound.Agrupar([una, dos], AgrupacionCola.Entidad).Single().Titulo.Should().Be("Trabajadores");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_aviso_de_deshacer_sigue_en_catalan_en_el_segundo_tic()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var cut = Render<AvisoDeshacer>(p => p.Add(a => a.Mensaje, "OK")
                .Add(a => a.Segundos, 2).Add(a => a.Intervalo, TimeSpan.FromMilliseconds(30)));

            await cut.WaitForAssertionAsync(() => cut.Find("button").TextContent.Trim().Should().Be("Desfer (0 s)"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", "Deshacer (10 s)")]
    [InlineData("ca-ES", "Desfer (10 s)")]
    public void El_aviso_de_deshacer_mantiene_el_tiempo_en_ambos_idiomas(string cultura, string esperado)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var cut = Render<AvisoDeshacer>(p => p.Add(a => a.Mensaje, "OK").Add(a => a.Intervalo, TimeSpan.FromMinutes(1)));
            cut.Find("button").TextContent.Trim().Should().Be(esperado);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Un_filtro_sin_resultados_no_se_lee_como_cola_vacia()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        // El buscador de la barra tiene retardo propio: el filtro se aplica aquí con la pastilla «Lectura con IA».
        cut.Find(".dpv-mas").Click();
        cut.FindAll("button.pfb-disparador").Single(b => b.TextContent.Contains("Lectura con IA")).Click();
        cut.FindAll("button.pfb-opcion").Single(b => b.TextContent.Trim() == "Con errores").Click();

        cut.Markup.Should().Contain("Ningún documento coincide con los filtros.");
        cut.Markup.Should().NotContain("No te queda nada por validar");
    }

    [Fact]
    public void La_cola_vacia_dice_que_no_queda_nada_por_validar()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola());

        var cut = Render<DocumentosPorValidar>();

        cut.Markup.Should().Contain("No te queda nada por validar");
    }

    [Fact]
    public void Una_fila_que_no_entra_en_lote_lo_dice_y_no_se_puede_marcar()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto, exclusion: "aptitud médica")));

        var cut = Render<DocumentosPorValidar>();

        var casilla = cut.Find("tbody input[type=checkbox]");
        casilla.HasAttribute("disabled").Should().BeTrue();
        casilla.GetAttribute("title").Should().Contain("No se valida en lote por su tipo de documento");
    }

    [Fact]
    public void Marcar_una_fila_muestra_la_barra_de_lote_con_la_muestra_para_revision()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        cut.Find("tbody input[type=checkbox]").Change(true);

        cut.Markup.Should().Contain("1 seleccionado");
        cut.Markup.Should().Contain("Se abrirá 1 de cada 5 para revisión");
    }

    // ---------------------------------------------------------------- Validación (tarjeta 8)

    private IRenderedComponent<ValidacionDocumento> RenderDetalle(Guid id) => Render<ValidacionDocumento>(p => p.Add(x => x.Id, id));

    [Theory]
    [InlineData("Montajes Ebro", false)]
    [InlineData("Otra empresa", true)]
    public void La_barra_solo_omite_la_Empresa_contratista_si_ya_figura_como_titular(string nombre, bool mostrarEmpresa)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(
            Documento(IdA) with { Entidad = EntidadValidable.Empresa, Titular = nombre });
        var cut = RenderDetalle(IdA);

        cut.Find(".vd-titular").TextContent.Should().Be(nombre);
        cut.Find(".vd-entidad").TextContent.Should().Be("Empresa");
        cut.FindAll(".vd-empresa").Count.Should().Be(mostrarEmpresa ? 1 : 0);
    }

    [Fact]
    public void La_barra_identifica_el_documento_y_abre_el_selector_sobre_las_tres_columnas()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        var cut = RenderDetalle(IdA);

        cut.Find("h1").TextContent.Should().Be("Validar documento");
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("1");
        var barra = cut.Find(".vd-barra .vd-pendientes-boton");
        barra.TextContent.TrimStart().Should().StartWith("Pendientes");
        barra.QuerySelector("strong.vd-requerimiento")!.TextContent.Should().Be("Aptitud médica");
        barra.QuerySelector(".vd-titular")!.TextContent.Should().Be("Ana Pérez");
        barra.QuerySelector(".vd-entidad")!.TextContent.Should().Be("Trabajador");
        barra.QuerySelector(".vd-empresa")!.TextContent.Should().Be("Montajes Ebro");
        barra.QuerySelector(".vd-centros")!.TextContent.Should().Be("Planta Norte");
        barra.QuerySelector(".vd-posicion")!.TextContent.Should().Be("1 de 1");
        cut.FindAll(".vd-barra button.vd-flecha").Select(b => b.GetAttribute("aria-label")).Should().Equal("Anterior (K)", "Siguiente (J)");
        barra.GetAttribute("aria-expanded").Should().Be("false");
        barra.Click();
        cut.Find(".vd-pendientes-boton").GetAttribute("aria-expanded").Should().Be("true");
        cut.Find(".vd-pendientes-panel input[type=search]");
        cut.FindAll(".vd-columnas > *").Select(e => e.ClassName).Should().Equal("vd-visor", "vd-datos", "vd-lateral");
        cut.Find(".vd-lateral > .vd-decision-scroll #vd-fechas");
        cut.FindAll(".vd-lateral > .vd-pie-decision .vd-botones button").Should().HaveCount(3);
    }

    [Theory]
    [InlineData(ResultadoLectura.Correcto, "Todo correcto")]
    [InlineData(ResultadoLectura.ConError, "1 dato con error")]
    public void La_ficha_resume_la_lectura_en_un_estado_con_su_motivo(ResultadoLectura lectura, string rotulo)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA, lectura) with { Chequeos = [] });

        var cut = RenderDetalle(IdA);
        var resumen = cut.Find(".vd-pendientes-boton");

        resumen.QuerySelector(".estado-fila")!.TextContent.Should().Contain(rotulo).And.Contain("Resultados correctos");
        cut.Find(".cabecera-listado-contador").GetAttribute("title").Should().Be("1 por validar");
    }

    [Fact]
    public void La_ficha_sin_ningun_dato_leido_dice_sin_lectura_y_no_cuenta_datos_sin_detectar()
    {
        var documento = Documento(IdA, ResultadoLectura.SinDetectar);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(documento with
        {
            Chequeos = [],
            DatosAVerificar = [documento.DatosAVerificar[0] with { ValorDocumento = null }]
        });

        var cut = RenderDetalle(IdA);
        var estado = cut.Find(".vd-pendientes-boton .estado-fila");

        estado.TextContent.Trim().Should().Be("Sin lectura con IA");
        cut.FindAll(".vd-aviso-lectura").Should().ContainSingle().Which.TextContent.Should().Be("Sin lectura con IA: compáralo tú con el documento.");
        cut.FindAll(".vd-dato-aviso, .vd-dato-error, .vd-estado").Should().BeEmpty();
        cut.Find(".vd-dato-ficha").TextContent.Should().Contain("Ana Pérez").And.Contain("En la ficha").And.NotContain("No detectado");
    }

    [Theory]
    [InlineData(ResultadoLectura.SinDetectar, "vd-dato-aviso")]
    [InlineData(ResultadoLectura.ConError, "vd-dato-error")]
    public void La_lectura_real_conserva_el_aviso_o_el_error(ResultadoLectura lectura, string clase)
    {
        var documento = Documento(IdA, lectura);
        var dato = documento.DatosAVerificar[0];
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(documento with
        {
            DatosAVerificar = [dato with { ValorDocumento = lectura == ResultadoLectura.SinDetectar ? null : dato.ValorDocumento }]
        });
        var cut = RenderDetalle(IdA);

        cut.FindAll(".vd-aviso-lectura").Should().BeEmpty();
        var tarjeta = cut.Find(".vd-tarjetas ." + clase);
        tarjeta.TextContent.Should().Contain("Ana Pérez");
        tarjeta.QuerySelector(".vd-comparacion")!.TextContent.Should().Contain(lectura == ResultadoLectura.SinDetectar ? "No detectado" : "Ana Perea");
    }

    [Fact]
    public void La_empresa_con_su_cif_precede_a_las_fechas_del_original_y_la_descarga_conserva_la_ruta()
    {
        var cut = Detalle();
        var bloques = cut.FindAll(".vd-decision-scroll > .vd-bloque");

        bloques[0].TextContent.Should().Contain("Montajes Ebro").And.Contain("B12345674").And.NotContain("Contratista");
        bloques[1].GetAttribute("aria-labelledby").Should().Be("vd-fechas");
        bloques[1].QuerySelectorAll("input").Should().BeEmpty();
        bloques[2].QuerySelectorAll("dt").Should().HaveCount(3);
        bloques[2].TextContent.Should().NotContain("Aptitud médica");
        cut.Find(".vd-archivo").TextContent.Should().Be("Documento");
        cut.Find("a.vd-descargar.boton-secundario.boton-pequeno[download]").GetAttribute("href").Should().Be("/descarga/aptitud.pdf");
        cut.Find(".vd-acciones").TextContent.Should().Contain("el documento contiene datos de salud.");
        cut.FindAll(".vd-propuesta").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Rechazar documento", "Cancelar rechazo", true)]
    [InlineData("Marcar documento incompleto", "Cancelar marca de incompleto", false)]
    public async Task Cada_formulario_deja_solo_su_accion_y_su_cancelacion(string accion, string cancelar, bool rechazo)
    {
        var cut = Detalle();
        cut.Find(".vd-decision-scroll .vd-destino input").Change(true);
        await Pulsar(cut, accion);

        cut.FindAll(".vd-botones button").Select(b => b.TextContent.Trim()).Should().Equal(accion, cancelar);
        cut.FindAll(".vd-decision-scroll .vd-destino").Should().BeEmpty();
        cut.FindAll(".vd-formulario .vd-motivo").Should().HaveCount(rechazo ? 7 : 0);
        cut.Find(".vd-formulario .vd-ayuda b").TextContent.Should().Be(accion);
        await Pulsar(cut, cancelar);
        cut.FindAll(".vd-botones button").Should().HaveCount(3);
        cut.Find(".vd-decision-scroll .vd-destino input").HasAttribute("checked").Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Cada_referencia_de_ayuda_de_la_decision_tiene_un_destino(bool certificado, bool invertidas)
    {
        var doc = Documento(IdA);
        var cut = Detalle(doc with
        {
            SoloConclusionAptitud = certificado,
            Vencimiento = invertidas ? doc.Emision?.AddDays(-1) : doc.Vencimiento
        });

        var descritos = cut.FindAll(".vd-lateral [aria-describedby]");
        descritos.Should().HaveCountGreaterThanOrEqualTo(3);
        foreach (var elemento in descritos)
        {
            foreach (var id in elemento.GetAttribute("aria-describedby")!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                cut.FindAll("#" + id).Should().ContainSingle();
        }
    }

    [Fact]
    public void El_documento_sin_backend_dice_que_no_esta_disponible()
    {
        var cut = RenderDetalle(IdA);

        cut.Markup.Should().Contain("El documento no está disponible");
        cut.Markup.Should().NotContain("Datos a verificar");
    }

    [Fact]
    public void La_validacion_pinta_las_tres_acciones_y_dice_la_frontera_entre_incompleto_y_rechazado()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));

        var cut = RenderDetalle(IdA);

        foreach (var texto in new[] { "Validar documento", "Rechazar documento", "Marcar documento incompleto" })
            cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == texto);
        cut.Markup.Should().Contain("Datos a verificar").And.Contain("Fechas").And.Contain("Ver atajos de teclado");
        cut.FindAll(".vd-lateral .vd-frontera").Should().BeEmpty();
        cut.Find(".vd-pie button").Click();
        cut.Find("[role=dialog] .vd-frontera").TextContent.Should().Contain("Rechazado o incompleto")
            .And.Contain("La Empresa contratista tiene que subir otro.");
        cut.Markup.Should().Contain("El requisito queda Incompleto: la Empresa contratista ve qué falta y lo completa subiendo de nuevo.");
        cut.Markup.Should().Contain("Todo correcto: pulsa Espacio para validar.");
        cut.Markup.Should().Contain("Sin propuesta de la IA: el documento contiene datos de salud.");
    }

    [Fact]
    public void La_validacion_con_criterio_lo_muestra_recortado_con_Ver_todo()
    {
        var documento = Documento(IdA);
        var texto = string.Join(" ", Enumerable.Repeat(documento.Criterio.Texto, 8));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(
            documento with { Criterio = documento.Criterio with { Texto = texto } });

        var cut = RenderDetalle(IdA);

        cut.Markup.Should().Contain("Aptitud emitida por un servicio de prevención.");
        cut.FindAll("[data-criterio-ausente]").Should().BeEmpty();
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Ver todo");
        cut.Find("vd-criterio .vd-recortado").TextContent.Should().Be(texto);
        cut.Find("vd-criterio button[aria-expanded=false]").Click();
        cut.FindAll("vd-criterio .vd-recortado").Should().BeEmpty();
        cut.Find("vd-criterio button[aria-expanded=true]").Click();
        cut.Find("vd-criterio .vd-recortado").TextContent.Should().Be(texto);
    }

    [Theory]
    [InlineData(false, "El criterio de aceptación de este requisito no está disponible")]
    [InlineData(true, "Este requisito no tiene un criterio de aceptación escrito")]
    public void La_validacion_sin_criterio_lo_dice_y_no_ofrece_Ver_todo(bool sinEscribir, string aviso)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(
            Documento(IdA) with { Criterio = new CriterioAceptacion(string.Empty, [], sinEscribir) });

        var cut = RenderDetalle(IdA);

        cut.Find("[data-criterio-ausente]").TextContent.Should().Contain(aviso);
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Ver todo");
        cut.FindAll(".vd-chips-leidos").Should().BeEmpty("sin campos leídos no queda un contenedor vacío con su margen");
    }

    [Fact]
    public async Task Validar_con_todo_correcto_registra_el_veredicto_y_ofrece_deshacer_diez_segundos()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);

        // «Al terminar, pasar al siguiente» viene marcada: se desmarca para quedarse en el documento y ver el aviso.
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        await Pulsar(cut, "Validar documento");

        _servicio.Llamadas.Should().ContainSingle(l => l.StartsWith("validar"));
        cut.Markup.Should().Contain("Deshacer (10 s)");
        cut.Markup.Should().NotContain("aviso a la Empresa contratista",
            "el aviso diferido es de B-31 y hasta entonces la pantalla no lo promete (DECISION_LOG 2026-12-12)");
    }

    [Fact]
    public async Task Al_comprobar_una_decision_no_se_cancela_la_carga_del_documento_al_que_se_ha_pasado()
    {
        // Mutante: releer la cola sin mirar si hay una carga en curso, que quedaba cancelada y la ficha, sin abrir.
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        await Pulsar(cut, "Validar documento");
        var lectura = new TaskCompletionSource<RespuestaValidacion<DocumentoAValidar>>();
        _servicio.LecturaPendiente = lectura.Task;
        cut.Render(p => p.Add(x => x.Id, IdB));

        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(11)));
        await cut.WaitForAssertionAsync(() => Services.GetRequiredService<ToastService>().Mensajes
            .Should().ContainSingle(m => m.Mensaje.EndsWith("La decisión ya está aplicada.")));
        await cut.InvokeAsync(() => lectura.SetResult(RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdB) with { Requerimiento = "Ficha B" })));

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Ficha B"));
    }

    [Fact]
    public async Task Sin_avance_al_vencer_Deshacer_se_explica_la_decision_hasta_pasar_al_siguiente_documento()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([IdA, IdB]);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var inicio = navegacion.Uri;
        var cut = RenderDetalle(IdA);
        cut.Markup.Should().NotContain("Hoy llevas");
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        await Pulsar(cut, "Validar documento");
        cut.Markup.Should().Contain("Deshacer (10 s)").And.NotContain("Decisión registrada");
        cut.Find(".avd-mensaje").TextContent.Should().Be("Validación registrada");
        cut.Find(".avd-detalle").TextContent.Should().Be("Todavía sin aplicar: puedes deshacerlo hasta que acabe la cuenta atrás.");

        var aviso = cut.FindComponent<AvisoDeshacer>().Instance;
        await cut.InvokeAsync(() => aviso.OnVencido.InvokeAsync());

        navegacion.Uri.Should().Be(inicio);
        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
        cut.Find(".vd-acciones [role=status]").TextContent.Trim().Should().Be("Decisión registrada", "todavía no se sabe en qué queda");
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(11)));
        await cut.WaitForAssertionAsync(() => cut.Find(".vd-acciones [role=status]").TextContent.Should()
            .Contain("Decisión registrada").And.Contain("La decisión ya está aplicada."));
        cut.Find(".vd-acciones a[href='/inbound/validacion']").TextContent.Trim().Should().Be("Volver a Documentos por validar");
        cut.FindAll(".vd-botones button").Should().HaveCount(3).And.OnlyContain(b => b.HasAttribute("disabled"));
        cut.Markup.Should().NotContain("Hoy llevas");

        await Pulsar(cut, "Siguiente (J)");
        navegacion.Uri.Should().EndWith(IdB.ToString());
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdB));
        cut.Render(p => p.Add(x => x.Id, IdB));
        cut.Markup.Should().NotContain("Decisión registrada");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Deshacer_sin_avance_rehabilita_la_decision_sin_dejar_el_aviso_de_registro()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        await Pulsar(cut, "Validar documento");
        await cut.FindComponent<AvisoDeshacer>().Find("button").ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(l => l == "deshacer");
        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
        cut.Markup.Should().NotContain("Decisión registrada");
        cut.FindAll(".vd-botones button").Should().HaveCount(3).And.OnlyContain(b => !b.HasAttribute("disabled"));
    }

    [Fact]
    public async Task El_certificado_exige_confirmar_la_conclusion_incluso_con_lectura_correcta()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(
            Documento(IdA, ResultadoLectura.Correcto) with { SoloConclusionAptitud = true });
        var cut = RenderDetalle(IdA);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));

        await Pulsar(cut, "Validar documento");

        _servicio.Llamadas.Should().BeEmpty("la transcripción exige confirmación");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Validar con la conclusión «No apto»");
    }

    [Fact]
    public async Task Validar_con_errores_pide_confirmarlo_antes_de_registrar()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA, ResultadoLectura.ConError));
        var cut = RenderDetalle(IdA);

        await Pulsar(cut, "Validar documento");

        cut.Markup.Should().Contain("Se han detectado errores en el documento");
        _servicio.Llamadas.Should().BeEmpty("el veredicto no sale hasta confirmar");
    }

    [Fact]
    public async Task Validar_un_documento_vencido_avisa_y_no_se_registra_hasta_confirmar()
    {
        var vencimiento = DiaDeNegocio.Hoy().AddDays(-1);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { Vencimiento = vencimiento });
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);

        cut.Find("#vd-fechas-original").TextContent.Should().Contain("Vencido");
        cut.Find(".vd-acciones .vd-ayuda").TextContent.Should().Be("El documento está vencido: al validarlo se pide confirmación.");
        cut.Find(".vd-acciones .vd-ayuda").ClassList.Should().Contain("vd-ayuda-aviso").And.NotContain("vd-ayuda-ok");
        await Pulsar(cut, "Validar documento");

        _servicio.Llamadas.Should().NotContain(llamada => llamada.StartsWith("validar"));
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("El documento está vencido")
            .And.Contain($"Este documento venció el {LogicaValidacionInbound.TextoFecha(vencimiento)}.")
            .And.Contain("Pulsa «Validar documento» para confirmar o Esc para cancelar.");
        dialogo.QuerySelectorAll("[data-foco-inicial]").Should().ContainSingle("Intro no confirma por sí solo")
            .Which.TextContent.Trim().Should().Be("Cancelar");

        await cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(llamada => llamada == "validar True");
    }

    [Fact]
    public async Task Si_el_documento_vence_con_la_confirmacion_abierta_avisa_y_vuelve_a_pedirla()
    {
        using var antes = RelojDePrueba.FijarEn(DateTimeOffset.UtcNow);
        var vencimiento = DiaDeNegocio.Hoy();
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(
            Documento(IdA, ResultadoLectura.SinDetectar) with { Vencimiento = vencimiento });
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);
        await Pulsar(cut, "Validar documento");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("vencido", "control: todavía está en vigor");
        DialogoConfirmacion Confirmacion() => cut.FindComponents<DialogoConfirmacion>().Select(d => d.Instance).Single(d => d.Visible);
        var enVigor = Confirmacion();
        enVigor.FocoInicial.Should().Be(FocoInicialDialogo.Confirmar, "control: Intro confirma mientras está en vigor");

        using var despues = RelojDePrueba.FijarEn(new DateTimeOffset(DiaDeNegocio.InicioEnUtc(vencimiento.AddDays(1)), TimeSpan.Zero));
        await cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());

        _servicio.Llamadas.Should().NotContain(llamada => llamada.StartsWith("validar"));
        cut.Find("[role=dialog]").TextContent.Should().Contain("El documento está vencido")
            .And.Contain($"Este documento venció el {LogicaValidacionInbound.TextoFecha(vencimiento)}.");
        Confirmacion().Should().NotBeSameAs(enVigor, "solo un diálogo recién abierto vuelve a colocar el foco");
        cut.Find("[role=dialog]").QuerySelectorAll("[data-foco-inicial]").Should().ContainSingle()
            .Which.TextContent.Trim().Should().Be("Cancelar");

        await cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(llamada => llamada == "validar True");
    }

    [Fact]
    public async Task El_dia_del_vencimiento_el_documento_se_valida_sin_aviso()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { Vencimiento = DiaDeNegocio.Hoy() });
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);

        cut.Find("#vd-fechas-original").TextContent.Should().NotContain("Vencido");
        await Pulsar(cut, "Validar documento");

        _servicio.Llamadas.Should().ContainSingle(llamada => llamada == "validar False");
    }

    [Fact]
    public async Task Rechazar_pide_doble_pulsacion_con_motivo_y_explicacion()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Rechazado));
        var cut = RenderDetalle(IdA);

        await Pulsar(cut, "Rechazar documento");
        cut.Markup.Should().Contain("Motivo de rechazo").And.Contain("Qué tiene que corregir (lo verá la Empresa contratista)");
        _servicio.Llamadas.Should().BeEmpty("la primera pulsación solo abre el formulario");

        await Pulsar(cut, "Rechazar documento");
        _servicio.Llamadas.Should().ContainSingle(l => l.StartsWith("rechazar"));
    }

    [Fact]
    public async Task Marcar_incompleto_pide_que_se_diga_que_falta()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        var cut = RenderDetalle(IdA);

        await Pulsar(cut, "Marcar documento incompleto");

        cut.Markup.Should().Contain("Qué falta").And.Contain("Falta la firma o el sello");
        cut.Markup.Should().Contain("Elige qué falta y pulsa Marcar documento incompleto otra vez (I) para confirmar.");
    }

    [Fact]
    public async Task Un_documento_subido_por_el_propio_gestor_no_se_puede_validar()
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA, propio: true));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Rechazado));

        var cut = RenderDetalle(IdA);

        // D-12 solo habla de Validar: Rechazar y Marcar documento incompleto siguen disponibles (la maqueta deshabilitaba los tres).
        cut.Find(".vd-aviso-propio").TextContent.Should().Contain("Lo subiste tú: lo valida otra persona.")
            .And.Contain("Puede validarlo otro Gestor CAE con este contrato en su cartera o el Administrador de esta organización.");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").HasAttribute("disabled").Should().BeFalse();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Marcar documento incompleto").HasAttribute("disabled").Should().BeFalse();

        // El atajo de teclado tampoco valida: la guarda vive en el handler, no en el marcado.
        var atajos = cut.FindComponent<CaeManager.Web.Features.Inbound.Validacion.Components.AtajosValidacion>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("Espacio"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("v"));
        _servicio.Llamadas.Should().NotContain(l => l.StartsWith("validar"));

        await Pulsar(cut, "Rechazar documento");
        await Pulsar(cut, "Rechazar documento");
        _servicio.Llamadas.Should().ContainSingle(l => l.StartsWith("rechazar"), "quien lo subió sí puede rechazarlo");
    }

    [Fact]
    public void La_cola_senala_el_documento_que_subio_quien_valida_y_lo_deja_en_la_cola()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto) with { Propio = true },
            Fila(IdB, "Aptitud médica", "Luis Gil", "Montajes Ebro", ResultadoLectura.Correcto)));

        var cut = Render<DocumentosPorValidar>();

        var senales = cut.FindAll(".dpv-propio");
        senales.Should().ContainSingle().Which.TextContent.Should().Be("Lo subiste tú: lo valida otra persona.");
        cut.Markup.Should().Contain("Ana Pérez").And.Contain("Luis Gil");
    }

    // ---------------------------------------------------------------- Reglas puras

    [Fact]
    public void La_vigencia_y_el_resultado_de_la_lectura_con_IA_se_traducen_al_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var textos = Services.GetRequiredService<IStringLocalizer<TextosValidacionInbound>>();

            LogicaValidacionInbound.TextoVigencia(1, textos).Should().Be("1 mes");
            // «1 mes» coincide en los dos idiomas. La clave distingue el recurso de un literal.
            LogicaValidacionInbound.TextoVigencia(1, new TextosEco()).Should().Be("VigenciaUnMes");
            LogicaValidacionInbound.TextoVigencia(6, textos).Should().Be("6 mesos");
            LogicaValidacionInbound.TextoVigencia(12, textos).Should().Be("1 any");
            LogicaValidacionInbound.TextoVigencia(24, textos).Should().Be("2 anys");
            LogicaValidacionInbound.TextoIa(ResultadoLectura.Correcto, textos).Should().Be("Correcte");
            LogicaValidacionInbound.TextoIa(ResultadoLectura.ConError, textos).Should().Be("Amb error");
            LogicaValidacionInbound.TextoIa(ResultadoLectura.SinDetectar, textos).Should().Be("Sense detectar");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private sealed class TextosEco : IStringLocalizer<TextosValidacionInbound>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    [Fact]
    public void La_cola_se_ordena_por_requerimiento_empresa_y_subida()
    {
        var viejo = Fila(IdA, "Formación PRL", "A", "Obras Duero", ResultadoLectura.Correcto) with { SubidoUtc = AhoraCola.UtcDateTime.AddDays(-5) };
        var nuevo = Fila(IdB, "Formación PRL", "B", "Obras Duero", ResultadoLectura.Correcto) with { SubidoUtc = AhoraCola.UtcDateTime.AddDays(-1) };
        var otra = Fila(IdC, "Aptitud médica", "C", "Zeta", ResultadoLectura.Correcto);

        LogicaValidacionInbound.Ordenar([nuevo, viejo, otra]).Select(d => d.Id).Should().Equal(IdC, IdA, IdB);
    }

    [Fact]
    public void Solo_entra_en_lote_lo_que_sale_todo_correcto_y_no_es_de_un_tipo_excluido()
    {
        var textos = Services.GetRequiredService<IStringLocalizer<TextosValidacionInbound>>();
        LogicaValidacionInbound.MotivoNoLote(Fila(IdA, "x", "t", "e", ResultadoLectura.Correcto), textos).Should().BeNull();
        LogicaValidacionInbound.MotivoNoLote(Fila(IdA, "x", "t", "e", ResultadoLectura.SinDetectar, 1), textos).Should().NotBeNull();
        LogicaValidacionInbound.MotivoNoLote(Fila(IdA, "x", "t", "e", ResultadoLectura.Correcto, exclusion: "maquinaria"), textos).Should().Contain("maquinaria");
        LogicaValidacionInbound.MuestraParaRevision(11, 5).Should().Be(3);
    }

    [Fact]
    public void Sin_ninguna_lectura_el_peor_resultado_es_sin_detectar_y_no_correcto()
    {
        // Una lectura vacía (la IA no corrió o falló) no es «todo correcto»: antes de la corrección devolvía Correcto.
        LogicaValidacionInbound.Peor([]).Should().Be(ResultadoLectura.SinDetectar);
        LogicaValidacionInbound.Peor([ResultadoLectura.Correcto, ResultadoLectura.Correcto]).Should().Be(ResultadoLectura.Correcto);
        LogicaValidacionInbound.Peor([ResultadoLectura.Correcto, ResultadoLectura.SinDetectar]).Should().Be(ResultadoLectura.SinDetectar);
        LogicaValidacionInbound.Peor([ResultadoLectura.SinDetectar, ResultadoLectura.ConError]).Should().Be(ResultadoLectura.ConError);
    }

    [Fact]
    public async Task Un_documento_sin_ninguna_lectura_pide_confirmar_antes_de_validar()
    {
        var sinLectura = Documento(IdA) with { DatosAVerificar = [], Chequeos = [] };
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(sinLectura);
        var cut = RenderDetalle(IdA);

        cut.Markup.Should().Contain("Revisa los datos antes de validar.");
        cut.Markup.Should().NotContain("Todo correcto: pulsa Espacio para validar.");

        await Pulsar(cut, "Validar documento");

        cut.Markup.Should().Contain("Confirma la revisión del documento");
        _servicio.Llamadas.Should().BeEmpty("sin lectura no hay nada «correcto»: el veredicto no sale hasta confirmar");
    }

    // ---------------------------------------------------------------- Lote: solo filas visibles y elegibles

    private static void PulsarFiltro(IRenderedComponent<DocumentosPorValidar> cut, string pastilla, string opcion)
    {
        cut.FindAll("button.pfb-disparador").Single(b => b.TextContent.Contains(pastilla)).Click();
        cut.FindAll("button.pfb-opcion").Single(b => b.TextContent.Trim() == opcion).Click();
    }

    // La barra de lote abre el diálogo de confirmación; el botón «Validar» del diálogo es el que no cuelga de la barra.
    private static void ConfirmarLote(IRenderedComponent<DocumentosPorValidar> cut)
    {
        cut.FindAll(".blv button").Single(b => b.TextContent.Trim() == "Validar").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar" && b.Closest(".blv") is null).Click();
    }

    private static AngleSharp.Dom.IElement CasillaDe(IRenderedComponent<DocumentosPorValidar> cut, string titular) =>
        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains(titular)).QuerySelector("input[type=checkbox]")!;

    [Fact]
    public void Una_marca_que_un_filtro_esconde_se_quita_y_no_entra_en_el_lote()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Aptitud médica", "Luis Gil", "Obras Duero", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        // Tras cada marca la tabla se repinta: la casilla se busca de nuevo en cada vuelta.
        CasillaDe(cut, "Ana Pérez").Change(true);
        CasillaDe(cut, "Luis Gil").Change(true);
        cut.Markup.Should().Contain("2 seleccionados");

        PulsarFiltro(cut, "Empresa contratista", "Montajes Ebro");

        cut.Markup.Should().Contain("1 seleccionado").And.NotContain("2 seleccionados");
        ConfirmarLote(cut);

        _servicio.IdsDeLote.Should().ContainSingle().Which.Should().Equal(IdA);
    }

    [Fact]
    public void El_lote_no_lleva_una_fila_no_elegible_aunque_el_navegador_reactive_su_casilla()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdB, "Aptitud médica", "Luis Gil", "Montajes Ebro", ResultadoLectura.ConError, 1),
            Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.Correcto, exclusion: "aptitud médica")));
        var cut = Render<DocumentosPorValidar>();

        // El servidor del circuito no se fía del atributo disabled: se reactivan a mano las casillas de lo no elegible.
        foreach (var titular in new[] { "Luis Gil", "Marta Soler" })
        {
            var casilla = CasillaDe(cut, titular);
            casilla.HasAttribute("disabled").Should().BeTrue();
            casilla.RemoveAttribute("disabled");
            casilla.Change(true);
        }

        cut.FindAll(".blv").Should().BeEmpty("ninguna fila no elegible queda marcada");

        CasillaDe(cut, "Ana Pérez").Change(true);
        cut.Markup.Should().Contain("1 seleccionado");
        ConfirmarLote(cut);

        _servicio.IdsDeLote.Should().ContainSingle().Which.Should().Equal(IdA);
    }

    [Fact]
    public void Una_cola_rechazada_por_el_servidor_se_dice_como_error_y_no_como_cola_vacia()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Rechazada("No tienes ninguna cartera asignada.");

        var cut = Render<DocumentosPorValidar>();

        cut.Markup.Should().Contain("No se pudo cargar la cola");
        cut.Markup.Should().NotContain("No te queda nada por validar");
    }

    [Fact]
    public void La_recarga_quita_la_marca_de_una_fila_que_deja_de_ser_elegible()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        CasillaDe(cut, "Ana Pérez").Change(true);
        _servicio.Lote = RespuestaValidacion<LoteRegistrado>.Correcta(new LoteRegistrado(Guid.NewGuid(), 1, 1));
        ConfirmarLote(cut);
        cut.Markup.Should().Contain("1 documento validado en lote");

        CasillaDe(cut, "Marta Soler").Change(true);
        cut.Markup.Should().Contain("1 seleccionado");

        // Deshacer recarga la cola: entre medias la lectura de la fila marcada pasó a «sin detectar» y ya no entra en lote.
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.SinDetectar, 1)));
        cut.FindAll("button").First(b => b.TextContent.Trim().StartsWith("Deshacer")).Click();

        // La cuenta atrás no se detiene al pulsar y la recarga llega de forma asíncrona.
        cut.WaitForAssertion(() => cut.FindAll(".blv").Should().BeEmpty("la marca de una fila que ya no es elegible no sobrevive a la recarga"));
        _servicio.Llamadas.Should().Contain("deshacer lote");
    }

    [Fact]
    public void El_desplegable_Agrupar_declara_su_nombre_estable_y_su_letra()
    {
        // Sin cola leída no hay barra de filtros.
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();

        // Las E2E lo localizan por este atributo dentro de la barra de filtros: su rótulo cambia con la agrupación vigente.
        var agrupar = cut.Find(".barra-filtros-pastillas [data-keytip-nombre='Agrupar']");
        agrupar.GetAttribute("data-keytip").Should().Be("A");
        agrupar.TextContent.Trim().Should().StartWith("Agrupar: ");
    }

    [Fact]
    public async Task Al_vencer_el_plazo_del_lote_se_retira_el_aviso_y_la_lista_se_relee()
    {
        var ana = Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto);
        var marta = Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.Correcto);
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(ana, marta));
        var cut = Render<DocumentosPorValidar>();

        CasillaDe(cut, "Ana Pérez").Change(true);
        _servicio.Lote = RespuestaValidacion<LoteRegistrado>.Correcta(new LoteRegistrado(Guid.NewGuid(), 1, 1));
        ConfirmarLote(cut);

        // Lo que la cola devuelve una vez aplicado el lote. Nada la vuelve a pedir hasta que vence el plazo.
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(marta));
        cut.FindAll($"tr[data-documento='{IdA}']").Should().ContainSingle("control: antes de vencer se ve la lista leída");
        var aviso = cut.FindComponent<AvisoDeshacer>().Instance;
        await cut.InvokeAsync(() => aviso.OnVencido.InvokeAsync());

        cut.WaitForAssertion(() => cut.FindAll($"tr[data-documento='{IdA}']").Should().BeEmpty());
        cut.FindAll($"tr[data-documento='{IdC}']").Should().ContainSingle();
        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_deshacer_el_lote_falla_el_boton_Deshacer_sigue_disponible()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.Correcto)));
        var cut = Render<DocumentosPorValidar>();
        CasillaDe(cut, "Ana Pérez").Change(true);
        _servicio.Lote = RespuestaValidacion<LoteRegistrado>.Correcta(new LoteRegistrado(Guid.NewGuid(), 1, 1));
        ConfirmarLote(cut);

        // El doble responde a Deshacer como no disponible: la operación falla.
        await cut.FindComponent<AvisoDeshacer>().Find("button").ClickAsync(new());

        _servicio.Llamadas.Should().ContainSingle(l => l == "deshacer lote");
        await cut.WaitForAssertionAsync(() => cut.FindComponent<AvisoDeshacer>().Find("button").HasAttribute("disabled").Should().BeFalse());

        await cut.FindComponent<AvisoDeshacer>().Find("button").ClickAsync(new());
        _servicio.Llamadas.Where(l => l == "deshacer lote").Should().HaveCount(2);
    }

    [Fact]
    public async Task Tras_un_Deshacer_fallido_la_cuenta_atras_sigue_y_al_llegar_a_cero_cierra_el_aviso_una_vez()
    {
        var vencidos = 0;
        IRenderedComponent<AvisoDeshacer>? cut = null;
        cut = Render<AvisoDeshacer>(p => p.Add(a => a.Mensaje, "OK").Add(a => a.Segundos, 4).Add(a => a.Intervalo, TimeSpan.FromMilliseconds(500))
            .Add(a => a.OnDeshacer, () => cut!.Instance.ReactivarAsync())
            .Add(a => a.OnVencido, () => { vencidos++; }));

        await cut.Find("button").ClickAsync(new());

        vencidos.Should().Be(0, "la operación falló con tiempo por delante");
        cut.Instance.Vencido.Should().BeFalse();
        await cut.WaitForAssertionAsync(() => cut.Find("button").TextContent.Trim().Should().Be("Deshacer (0 s)"), TimeSpan.FromSeconds(10));
        await cut.WaitForAssertionAsync(() => vencidos.Should().Be(1), TimeSpan.FromSeconds(10));
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_plazo_vence_con_el_Deshacer_en_vuelo_el_aviso_espera_a_la_respuesta_para_cerrarse()
    {
        var vencidos = 0;
        var respuesta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IRenderedComponent<AvisoDeshacer>? cut = null;
        cut = Render<AvisoDeshacer>(p => p.Add(a => a.Mensaje, "OK").Add(a => a.Segundos, 1).Add(a => a.Intervalo, TimeSpan.FromSeconds(2))
            .Add(a => a.OnDeshacer, async () => { await respuesta.Task; await cut!.Instance.ReactivarAsync(); })
            .Add(a => a.OnVencido, () => { vencidos++; }));

        var pulsacion = cut.Find("button").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Find("button").TextContent.Trim().Should().Be("Deshacer (0 s)"), TimeSpan.FromSeconds(10));
        vencidos.Should().Be(0, "la llamada sigue en vuelo: todavía puede salir bien");

        respuesta.SetResult();
        await pulsacion;

        vencidos.Should().Be(1);
    }

    [Theory]
    [InlineData(false, "No se pudo deshacer el lote. Vuelve a intentarlo.")]
    [InlineData(true, "No se pudo deshacer: ya ha pasado el plazo.")]
    public async Task Si_deshacer_el_lote_falla_el_texto_solo_pide_reintentar_mientras_queda_plazo(bool venceEnVuelo, string esperado)
    {
        ComponentFactories.Add<AvisoDeshacer>(() => new AvisoConReloj(venceEnVuelo));
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Aptitud médica", "Ana Pérez", "Montajes Ebro", ResultadoLectura.Correcto),
            Fila(IdC, "Aptitud médica", "Marta Soler", "Montajes Ebro", ResultadoLectura.Correcto)));
        _servicio.LotePendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = Render<DocumentosPorValidar>();
        CasillaDe(cut, "Ana Pérez").Change(true);
        _servicio.Lote = RespuestaValidacion<LoteRegistrado>.Correcta(new LoteRegistrado(Guid.NewGuid(), 1, 1));
        ConfirmarLote(cut);

        var pulsacion = cut.Find(".avd button").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => _servicio.Llamadas.Should().Contain("deshacer lote"));
        if (venceEnVuelo)
            await cut.WaitForAssertionAsync(() => cut.Find(".avd button").TextContent.Trim().Should().Be("Deshacer (0 s)"), TimeSpan.FromSeconds(10));
        _servicio.LotePendiente.SetResult(RespuestaValidacion<LoteRegistrado>.NoDisponible);
        await pulsacion;

        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(esperado)
            .And.NotContain(venceEnVuelo ? "No se pudo deshacer el lote. Vuelve a intentarlo." : "No se pudo deshacer: ya ha pasado el plazo.");
        cut.FindAll(".avd").Should().HaveCount(venceEnVuelo ? 0 : 1);
    }

    /// <summary>El aviso con el reloj de la prueba: vence en dos segundos o no vence, sin esperar los diez segundos reales.</summary>
    private sealed class AvisoConReloj(bool vence) : AvisoDeshacer
    {
        protected override void OnInitialized()
        {
            Segundos = vence ? 1 : 10;
            Intervalo = vence ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(1);
            base.OnInitialized();
        }
    }

    [Fact]
    public async Task Con_un_veredicto_en_vuelo_no_se_navega_a_otro_documento()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdC, "Formación", "Eva", "Montajes", ResultadoLectura.Correcto),
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([IdC, IdA, IdB]);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Pendiente = new TaskCompletionSource<RespuestaValidacion<VeredictoRegistrado>>();
        var cut = RenderDetalle(IdA);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var uriInicial = navegacion.Uri;

        var envio = Pulsar(cut, "Validar documento");
        await cut.WaitForAssertionAsync(() => _servicio.Llamadas.Should().Contain("validar False"));
        await Pulsar(cut, "Siguiente (J)");

        navegacion.Uri.Should().Be(uriInicial, "el veredicto de A está en vuelo: navegar a B haría que su resultado cayera en B");
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        navegacion.Uri.Should().Be(uriInicial, "J no debe avanzar a B mientras se envía el veredicto de A");
        await cut.InvokeAsync(() => atajos.RecibirAtajo("k"));
        navegacion.Uri.Should().Be(uriInicial, "K no debe retroceder a C mientras se envía el veredicto de A");

        cut.FindAll("button").Where(b => b.GetAttribute("aria-label") is "Anterior (K)" or "Siguiente (J)")
            .Should().HaveCount(2).And.OnlyContain(b => b.HasAttribute("disabled"));

        _servicio.Pendiente.SetResult(RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Validado)));
        await envio;
        navegacion.Uri.Should().Contain(IdB.ToString(), "con «pasar al siguiente» se avanza una vez registrado");
    }

    [Theory]
    [InlineData("Rechazar documento", "#vd-explicacion-rechazo")]
    [InlineData("Marcar documento incompleto", "#vd-explicacion-incompleto")]
    public async Task Mientras_se_envia_la_devolucion_lo_escrito_no_se_puede_cambiar(string boton, string explicacion)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        var cut = RenderDetalle(IdA);
        await Pulsar(cut, boton);
        var incompleto = boton == "Marcar documento incompleto";
        if (incompleto) cut.Find(".vd-formulario select").Change("Falta un anexo");
        cut.Find(explicacion).Input("Adjunta el anexo");
        _servicio.Pendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var envio = Pulsar(cut, boton);
        try
        {
            await cut.WaitForAssertionAsync(() => cut.Find(explicacion).HasAttribute("readonly").Should().BeTrue());
            if (incompleto) cut.Find(".vd-formulario select").HasAttribute("disabled").Should().BeTrue();
        }
        finally
        {
            _servicio.Pendiente.SetResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible);
            await envio;
        }

        // Sin respuesta, lo escrito se conserva y vuelve a poder cambiarse.
        cut.Find(explicacion).GetAttribute("value").Should().Be("Adjunta el anexo");
        cut.Find(explicacion).HasAttribute("readonly").Should().BeFalse();
    }

    [Fact]
    public async Task Cambiar_la_busqueda_mientras_se_reintentan_los_Pendientes_no_muestra_los_del_filtro_anterior()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        var cut = RenderDetalle(IdA);
        var selector = cut.Find(".vd-pendientes-boton");
        selector.TextContent.TrimStart().Should().StartWith("Pendientes");
        await selector.ClickAsync(new());
        _servicio.ColaPendiente = Task.FromException<RespuestaValidacion<ColaValidacion>>(new InvalidOperationException());
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        await cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(1));
        var lectura = new TaskCompletionSource<RespuestaValidacion<ColaValidacion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _servicio.ColaPendiente = lectura.Task;

        var reintento = Pulsar(cut, "Reintentar");
        try
        {
            await cut.Find(".vd-pendientes-panel input[type=search]").InputAsync(new() { Value = "Luis" });
        }
        finally
        {
            _servicio.ColaPendiente = null;
            lectura.SetResult(RespuestaValidacion<ColaValidacion>.Correcta(
                LogicaValidacionInbound.Paginar(_servicio.Cola.Valor!, new(DocumentoAbierto: IdA), DateTimeOffset.UtcNow)));
            await reintento;
        }

        cut.FindAll(".vd-tabla-pendientes tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Luis");
    }

    private IRenderedComponent<ValidacionDocumento> PrepararRecarga(Task<RespuestaValidacion<ColaValidacion>> recarga)
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto),
            Fila(IdC, "Formación", "Eva", "Montajes", ResultadoLectura.Correcto)));
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([IdA, IdB, IdC]);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(new(Guid.NewGuid(), VeredictoValidacion.Validado));
        var cut = RenderDetalle(IdA);
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        _servicio.ColaPendiente = recarga;
        return cut;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registrada_la_decision_se_puede_avanzar_durante_la_recarga_incluso_si_falla(bool falla)
    {
        var recarga = new TaskCompletionSource<RespuestaValidacion<ColaValidacion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = PrepararRecarga(recarga.Task);
        var envio = Pulsar(cut, "Validar documento");
        try
        {
            await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().ContainSingle());
            envio.IsCompleted.Should().BeFalse();
            _servicio.ColaPendiente = null;
            await Pulsar(cut, "Siguiente (J)");
            Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(IdB.ToString());
            cut.FindAll(".vd-botones button").Should().HaveCount(3).And.OnlyContain(b => b.HasAttribute("disabled"));
            await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo("v"));
            _servicio.Llamadas.Should().ContainSingle();
        }
        finally
        {
            if (falla) recarga.SetException(new InvalidOperationException());
            else recarga.SetResult(RespuestaValidacion<ColaValidacion>.Correcta(
                LogicaValidacionInbound.Paginar(_servicio.Cola.Valor!, new(DocumentoAbierto: IdA), AhoraCola)));
            await envio;
        }

        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.FindAll(".vd-pendientes-panel [role=alert]").Any().Should().Be(falla);
        cut.FindAll("button").Single(b => b.GetAttribute("aria-label") == "Siguiente (J)").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task La_recarga_de_A_no_cierra_la_confirmacion_de_B()
    {
        var recarga = new TaskCompletionSource<RespuestaValidacion<ColaValidacion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = PrepararRecarga(recarga.Task);
        var envio = Pulsar(cut, "Validar documento");
        await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().ContainSingle());
        _servicio.ColaPendiente = null;
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdB, ResultadoLectura.ConError));
        cut.Render(p => p.Add(x => x.Id, IdB));
        await Pulsar(cut, "Validar documento");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Se han detectado errores en el documento");
        recarga.SetResult(RespuestaValidacion<ColaValidacion>.Correcta(Cola()));
        await envio;
        cut.Find("[role=dialog]").TextContent.Should().Contain("Se han detectado errores en el documento");
    }

    [Fact]
    public async Task La_recarga_de_A_no_libera_el_envio_de_B_ni_sustituye_su_cola()
    {
        var recarga = new TaskCompletionSource<RespuestaValidacion<ColaValidacion>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = PrepararRecarga(recarga.Task);
        var primero = Pulsar(cut, "Validar documento");
        await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().ContainSingle());
        _servicio.ColaPendiente = null;
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdB) with { Requerimiento = "Ficha B" });
        cut.Render(p => p.Add(x => x.Id, IdB));
        cut.Find(".vd-pie-decision .vd-destino input").Change(true);
        _servicio.Pendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var segundo = Pulsar(cut, "Validar documento");
        try
        {
            await cut.WaitForAssertionAsync(() => _servicio.Llamadas.Should().HaveCount(2));
            recarga.SetResult(RespuestaValidacion<ColaValidacion>.Correcta(Cola()));
            await primero;
            cut.Markup.Should().Contain("Ficha B");
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
            cut.FindAll("button").Single(b => b.GetAttribute("aria-label") == "Siguiente (J)").HasAttribute("disabled").Should().BeTrue();
        }
        finally
        {
            recarga.TrySetResult(RespuestaValidacion<ColaValidacion>.NoDisponible);
            _servicio.Pendiente.SetResult(_servicio.Veredicto);
            await Task.WhenAll(primero, segundo);
        }
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(IdC.ToString());
    }

    [Fact]
    public async Task Un_veredicto_que_vuelve_estando_ya_en_otro_documento_no_toca_el_estado_de_ese_otro()
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([IdA, IdB]);
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Pendiente = new TaskCompletionSource<RespuestaValidacion<VeredictoRegistrado>>();
        var cut = RenderDetalle(IdA);
        var envio = Pulsar(cut, "Validar documento");
        await cut.WaitForAssertionAsync(() => _servicio.Llamadas.Should().Contain("validar False"));

        // Se entra en B por un camino que no pasa por J ni K (menú, «atrás» del navegador) con el veredicto de A en vuelo.
        cut.Render(p => p.Add(x => x.Id, IdB));
        _servicio.Pendiente.SetResult(RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Validado)));
        await envio;

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Deshacer (10 s)"));
        var aviso = cut.FindComponent<AvisoDeshacer>().Instance;
        await cut.InvokeAsync(() => aviso.OnVencido.InvokeAsync());
        cut.Markup.Should().NotContain("Decisión registrada");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse("B sigue pendiente: el veredicto era de A");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Navegar_durante_la_recarga_por_conflicto_no_arrastra_el_borrador_ni_libera_otro_envio(
        bool volverAlOriginal, bool nuevoEnvio)
    {
        _servicio.Cola = RespuestaValidacion<ColaValidacion>.Correcta(Cola(
            Fila(IdA, "Formación", "Ana", "Montajes", ResultadoLectura.Correcto),
            Fila(IdB, "Formación", "Luis", "Montajes", ResultadoLectura.Correcto)));
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA));
        _servicio.Veredicto = new(true, null, "Conflicto") { EsConflicto = true };
        var cut = RenderDetalle(IdA);
        await Pulsar(cut, "Rechazar documento");
        cut.Find("textarea").Input("Corrección de A");

        var recarga = new TaskCompletionSource<RespuestaValidacion<DocumentoAValidar>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _servicio.LecturaPendiente = recarga.Task;
        var rechazo = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.FindComponents<EstadoCargando>().Should().ContainSingle());
        _servicio.LecturaPendiente = null;
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdB) with { Requerimiento = "Ficha B" });
        cut.Render(p => p.Add(x => x.Id, IdB));
        if (volverAlOriginal)
        {
            _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA) with { Requerimiento = "Ficha A nueva" });
            cut.Render(p => p.Add(x => x.Id, IdA));
        }

        var envio = Task.CompletedTask;
        try
        {
            if (nuevoEnvio)
            {
                _servicio.Pendiente = new(TaskCreationOptions.RunContinuationsAsynchronously);
                envio = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").ClickAsync(new());
                await cut.WaitForAssertionAsync(() => _servicio.Llamadas.Should().Contain("validar False"));
            }

            // La primera lectura devuelve A pese a la cancelación, incluso si ya hemos vuelto a A.
            recarga.SetResult(RespuestaValidacion<DocumentoAValidar>.Correcta(Documento(IdA)));
            await rechazo;
            cut.Markup.Should().Contain(volverAlOriginal ? "Ficha A nueva" : "Ficha B");
            cut.FindAll("textarea").Should().BeEmpty();
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().Be(nuevoEnvio);
        }
        finally
        {
            recarga.TrySetResult(RespuestaValidacion<DocumentoAValidar>.NoDisponible);
            _servicio.Pendiente?.TrySetResult(RespuestaValidacion<VeredictoRegistrado>.NoDisponible);
            await envio;
        }
    }

    private sealed class ServicioFalso : IServicioValidacionInbound
    {
        public RespuestaValidacion<ColaValidacion> Cola { get; set; } = RespuestaValidacion<ColaValidacion>.NoDisponible;
        public RespuestaValidacion<DocumentoAValidar> Documento { get; set; } = RespuestaValidacion<DocumentoAValidar>.NoDisponible;
        public RespuestaValidacion<VeredictoRegistrado> Veredicto { get; set; } = RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        public List<string> Llamadas { get; } = [];
        public TaskCompletionSource<RespuestaValidacion<VeredictoRegistrado>>? Pendiente { get; set; }
        public RespuestaValidacion<LoteRegistrado> Lote { get; set; } = RespuestaValidacion<LoteRegistrado>.NoDisponible;

        public Task<RespuestaValidacion<ColaValidacion>>? ColaPendiente { get; set; }

        /// <summary>Lo que cambia al leer la cola: antes de listar se aplican los veredictos vencidos.</summary>
        public Action? AlLeerCola { get; set; }

        public List<SolicitudRechazar> Rechazos { get; } = [];

        public Task<RespuestaValidacion<ColaValidacion>> ObtenerColaAsync(ConsultaCola? consulta = null, CancellationToken cancellationToken = default)
        {
            AlLeerCola?.Invoke();
            return ColaPendiente ?? Task.FromResult(Cola.Valor is { } cola
                ? RespuestaValidacion<ColaValidacion>.Correcta(LogicaValidacionInbound.Paginar(cola, consulta ?? new(), AhoraCola))
                : Cola);
        }

        public Task<RespuestaValidacion<DocumentoAValidar>>? LecturaPendiente { get; set; }

        public Task<RespuestaValidacion<DocumentoAValidar>> ObtenerDocumentoAsync(Guid id, CancellationToken cancellationToken = default) =>
            LecturaPendiente ?? Task.FromResult(Documento);

        public Task<string?> ObtenerHuellaDescargadaAsync(Guid id) => Task.FromResult<string?>("huella");

        public Task<string?> ObtenerHuellaPedidaAsync(Guid id) => Task.FromResult<string?>("huella");

        public Task<string?> ObtenerHuellaEntregadaAsync(Guid id) => Task.FromResult<string?>("huella");

        public Task<bool> LecturaConfirmadaAsync(Guid id, string huella) => Task.FromResult(huella == "huella");

        public IDisposable AlCambiarDescarga(Action aviso) => new CancellationTokenSource();

        public Task<RespuestaValidacion<VeredictosSinAplicarInboundDto>> ObtenerSinAplicarAsync(int tramos = 1, CancellationToken cancellationToken = default) =>
            Task.FromResult(RespuestaValidacion<VeredictosSinAplicarInboundDto>.NoDisponible);

        public Task<RespuestaValidacion<CierreVeredictoInbound?>> CerrarSinAplicarAsync(Guid veredictoId) =>
            Task.FromResult(RespuestaValidacion<CierreVeredictoInbound?>.NoDisponible);

        public Task<RespuestaValidacion<VeredictoRegistrado>> ValidarAsync(SolicitudValidar solicitud, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("validar " + solicitud.ConfirmadoConErrores);
            Validaciones.Add(solicitud);
            return Pendiente is { } pendiente ? pendiente.Task : Task.FromResult(Veredicto);
        }

        public Task<RespuestaValidacion<VeredictoRegistrado>> RechazarAsync(SolicitudRechazar solicitud, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("rechazar " + solicitud.Motivo);
            Rechazos.Add(solicitud);
            return Pendiente is { } pendiente ? pendiente.Task : Task.FromResult(Veredicto);
        }

        public List<SolicitudDevolverCertificado> Devoluciones { get; } = [];

        public List<SolicitudValidar> Validaciones { get; } = [];

        public Task<RespuestaValidacion<VeredictoRegistrado>> DevolverCertificadoAsync(SolicitudDevolverCertificado solicitud, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("devolver " + solicitud.Motivo);
            Devoluciones.Add(solicitud);
            return Task.FromResult(Veredicto);
        }

        public Task<RespuestaValidacion<VeredictoRegistrado>> MarcarIncompletoAsync(SolicitudMarcarIncompleto solicitud, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("incompleto " + solicitud.Falta);
            return Pendiente is { } pendiente ? pendiente.Task : Task.FromResult(Veredicto);
        }

        public Task<RespuestaValidacion<VeredictoRegistrado>> DeshacerAsync(Guid veredictoId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("deshacer");
            return Task.FromResult(Veredicto);
        }

        public Task<AplicacionVeredicto> AplicarVencidoAsync(Guid veredictoId) => Task.FromResult(AplicacionVeredicto.Aplicado);

        public TaskCompletionSource<RespuestaValidacion<LoteRegistrado>>? LotePendiente { get; set; }

        public List<IReadOnlyList<Guid>> IdsDeLote { get; } = [];

        public Task<RespuestaValidacion<LoteRegistrado>> ValidarLoteAsync(IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken = default)
        {
            IdsDeLote.Add(documentoIds);
            return Task.FromResult(Lote);
        }

        public Task<RespuestaValidacion<LoteRegistrado>> DeshacerLoteAsync(Guid loteId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add("deshacer lote");
            return LotePendiente?.Task ?? Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible);
        }
    }
}
