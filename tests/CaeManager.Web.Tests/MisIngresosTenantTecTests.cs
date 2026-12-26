using System.Security.Claims;
using Bunit;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Inbound.TenantTec;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Services.Autorizacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using CaeManager.Web.Components.DesignSystem;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tarjeta 44 (AF-15b), «Mis ingresos» del Tenant TEC: el rango de fechas llega a la consulta, cada fila pinta el Trabajador, el
/// Centro, la empresa del Centro (el Tenant TCE), la entrada, la salida y el medio, y nunca quién registró el ingreso. Un rango de
/// más de 92 días se avisa sin consultar, la consulta recibe un token que se cancela al cerrar la página, al navegar solo pasa el
/// Administrador, y a un Administrador sin ParticipanteTec la consulta real le da el listado vacío sin leer. Qué ingresos existen
/// y cuáles se ocultan lo deciden la consulta (Application) y la función de la base (integración, solo en CI).
/// </summary>
public sealed class MisIngresosTenantTecTests : BunitContext
{
    /// <summary>Las 10:00 UTC del 23/11/2026: las 11:00 en la Península, el mismo día.</summary>
    private static readonly DateTimeOffset Ahora = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    public MisIngresosTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<TimeProvider>(new RelojFijo(Ahora));
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class IngresosDoble(IReadOnlyList<IngresoTecDto> ingresos, Exception? fallo = null) : IIngresosTenantTec
    {
        public List<(DateOnly Desde, DateOnly Hasta)> Consultas { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public TaskCompletionSource<IReadOnlyList<IngresoTecDto>>? PrimeraConsulta { get; set; }

        public Task<IReadOnlyList<IngresoTecDto>> ListarAsync(DateOnly desde, DateOnly hasta, CancellationToken ct = default)
        {
            Consultas.Add((desde, hasta));
            Tokens.Add(ct);
            if (PrimeraConsulta is { } consulta)
            {
                PrimeraConsulta = null;
                ct.Register(() => consulta.TrySetCanceled(ct));
                return consulta.Task;
            }
            return fallo is null ? Task.FromResult(ingresos) : throw fallo;
        }
    }

    private static IngresoTecDto Ingreso(
        string trabajador = "Luis Gómez Ara", string centro = "Planta Zaragoza Norte", string empresaCentro = "Logística Delta Sur",
        DateTime? entrada = null, MedioRegistroAcceso medioEntrada = MedioRegistroAcceso.PorteriaWeb,
        DateTime? salida = null, MedioRegistroAcceso? medioSalida = null) =>
        new(Guid.NewGuid(), empresaCentro, Guid.NewGuid(), centro, Guid.NewGuid(), trabajador,
            entrada ?? new DateTime(2026, 11, 23, 8, 30, 0, DateTimeKind.Utc), medioEntrada, salida, medioSalida);

    private IngresosDoble Registrar(params IngresoTecDto[] ingresos)
    {
        var doble = new IngresosDoble(ingresos);
        Services.AddScoped<IIngresosTenantTec>(_ => doble);
        return doble;
    }

    private static AngleSharp.Dom.IElement Mostrar(IRenderedComponent<MisIngresos> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains("Mostrar ingresos"));

    private static void EsperarCarga(IRenderedComponent<MisIngresos> cut, IngresosDoble doble) =>
        cut.WaitForAssertion(() =>
        {
            doble.Consultas.Should().ContainSingle();
            Mostrar(cut).HasAttribute("disabled").Should().BeFalse("el botón se habilita al terminar la primera carga");
        });

    [Fact]
    public async Task Al_cambiar_de_fechas_se_suelta_el_Centro_que_el_rango_nuevo_no_trae()
    {
        IngresoTecDto[] ingresos = [Ingreso(), Ingreso(trabajador: "Marta Ruiz", centro: "Plataforma Teruel")];
        var doble = Registrar(ingresos);
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);
        var pastilla = cut.FindComponent<PastillaFiltro>().Instance;
        var teruel = pastilla.Opciones.Single(o => o.Texto == "Plataforma Teruel").Valor;
        await cut.InvokeAsync(() => pastilla.ValorChanged.InvokeAsync(teruel));
        cut.FindAll("tr[data-ingreso]").Should().ContainSingle();

        ingresos[1] = Ingreso(trabajador: "Marta Ruiz", centro: "Nave Huesca");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.FindAll("tr[data-ingreso]").Should().HaveCount(2));
        cut.FindAll(".chip-filtro").Should().BeEmpty();
    }

    [Fact]
    public async Task Buscar_y_elegir_Centro_filtran_lo_traido_sin_volver_a_consultar()
    {
        var doble = Registrar(Ingreso(), Ingreso(trabajador: "Marta Ruiz", centro: "Plataforma Teruel"));
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        await cut.Find("input[type=search]").InputAsync("marta");
        cut.WaitForAssertion(() => cut.FindAll("tr[data-ingreso]").Should().ContainSingle(), TimeSpan.FromSeconds(3));
        await cut.Find(".limpiar-filtros-barra").ClickAsync();
        cut.WaitForAssertion(() => cut.FindAll("tr[data-ingreso]").Should().HaveCount(2), TimeSpan.FromSeconds(3));
        var pastilla = cut.FindComponent<PastillaFiltro>().Instance;
        var teruel = pastilla.Opciones.Single(o => o.Texto == "Plataforma Teruel").Valor;

        await cut.InvokeAsync(() => pastilla.ValorChanged.InvokeAsync(teruel));

        cut.FindAll("tr[data-ingreso]").Should().ContainSingle().Which.TextContent.Should().Contain("Marta Ruiz");
        cut.Find(".chip-filtro").TextContent.Trim().Should().Be("Centro: Plataforma Teruel");

        await cut.Find(".chip-filtro-quitar").ClickAsync();

        cut.WaitForAssertion(() => cut.FindAll("tr[data-ingreso]").Should().HaveCount(2), TimeSpan.FromSeconds(3));
        doble.Consultas.Should().ContainSingle();
    }

    [Fact]
    public void Al_abrir_pide_los_ultimos_treinta_dias_en_dias_peninsulares_hasta_hoy()
    {
        var doble = Registrar();

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => doble.Consultas.Should().ContainSingle());
        doble.Consultas[0].Should().Be((new DateOnly(2026, 10, 25), new DateOnly(2026, 11, 23)));
        Fechas(cut).Select(i => i.GetAttribute("value")).Should().Equal("25/10/2026", "23/11/2026");
    }

    // El rango se elige con el campo de fecha del kit (dd/mm/aaaa con calendario), no con el del navegador, cuyo aspecto y cuyo
    // idioma dependen de cada navegador. Cada campo trae su rótulo y su botón de calendario; el resto de la barra no cambia.
    [Fact]
    public void El_rango_se_elige_con_el_campo_de_fecha_del_kit_y_no_con_el_del_navegador()
    {
        var doble = Registrar();
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        cut.FindAll("input[type=date]").Should().BeEmpty("el control nativo del navegador ya no se usa");
        Fechas(cut).Should().HaveCount(2);
        cut.FindAll(".mi-filtros .campo-fecha label").Select(l => l.TextContent.Trim()).Should().Equal("Desde", "Hasta");
        cut.FindAll(".mi-filtros .campo-fecha-boton").Should().HaveCount(2, "cada campo trae su calendario");
        cut.FindAll(".mi-filtros button").Select(b => b.TextContent.Trim()).Should().Contain("Mostrar ingresos");
    }

    // Un texto a medias no es una fecha: el campo lo dice como «sin fecha» y la pantalla avisa y no consulta, igual que con el
    // campo vacío; al completarlo, vuelve a consultar.
    [Fact]
    public async Task Una_fecha_a_medias_avisa_y_no_consulta_hasta_completarla()
    {
        var doble = Registrar(Ingreso());
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        await Fechas(cut)[0].InputAsync("15/03");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("Indica las dos fechas"));
        cut.FindAll("table").Should().BeEmpty();
        doble.Consultas.Should().ContainSingle("con una fecha a medias no se consulta");

        await Fechas(cut)[0].InputAsync("15/11/2026");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => doble.Consultas.Should().HaveCount(2));
        doble.Consultas[1].Should().Be((new DateOnly(2026, 11, 15), new DateOnly(2026, 11, 23)));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
    }

    private static IReadOnlyList<AngleSharp.Dom.IElement> Fechas(IRenderedComponent<MisIngresos> cut) =>
        cut.FindAll("input[data-campo-fecha]").ToList();

    [Fact]
    public void El_dia_de_hoy_es_el_peninsular_y_no_el_UTC()
    {
        var tarde = new DateTimeOffset(2026, 11, 23, 23, 30, 0, TimeSpan.Zero);
        Services.AddSingleton<TimeProvider>(new RelojFijo(tarde));
        var doble = Registrar();

        Render<MisIngresos>().WaitForAssertion(() => doble.Consultas.Should().ContainSingle());

        doble.Consultas[0].Hasta.Should().Be(new DateOnly(2026, 11, 24), "las 23:30 UTC ya son el día siguiente en la Península");
    }

    [Fact]
    public async Task Cambiar_el_rango_y_mostrar_envia_el_rango_elegido_a_la_consulta()
    {
        var doble = Registrar();
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        await Fechas(cut)[0].InputAsync("01/11/2026");
        await Fechas(cut)[1].InputAsync("15/11/2026");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => doble.Consultas.Should().HaveCount(2));
        doble.Consultas[1].Should().Be((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15)));
    }

    [Fact]
    public async Task Un_rango_al_reves_o_incompleto_avisa_y_no_consulta()
    {
        var doble = Registrar(Ingreso());
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        await Fechas(cut)[0].InputAsync("01/12/2026");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("«Desde» no puede ser posterior a «Hasta»"));
        cut.FindAll("table").Should().BeEmpty();
        doble.Consultas.Should().ContainSingle("con el rango al revés no se consulta");

        await Fechas(cut)[0].InputAsync("");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("Indica las dos fechas"));
        doble.Consultas.Should().ContainSingle("con una fecha vacía tampoco");
    }

    [Fact]
    public void La_fila_pinta_Trabajador_Centro_empresa_del_Centro_entrada_salida_y_medio_en_hora_peninsular()
    {
        Registrar(Ingreso(
            salida: new DateTime(2026, 11, 23, 16, 5, 0, DateTimeKind.Utc), medioSalida: MedioRegistroAcceso.LectorTercero));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.FindAll("thead th").Select(c => c.TextContent.Trim()).Should()
            .Equal("Trabajador", "Centro", "Empresa del centro", "Entrada", "Salida");
        var celdas = cut.Find("tbody tr").QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToList();
        celdas[0].Should().Be("Luis Gómez Ara");
        celdas[1].Should().Be("Planta Zaragoza Norte");
        celdas[2].Should().Be("Logística Delta Sur");
        celdas[3].Should().Contain("23/11/2026 · 09:30", "las 08:30 UTC son las 09:30 en la Península en noviembre").And.Contain("Portería");
        celdas[4].Should().Contain("23/11/2026 · 17:05").And.Contain("Lector de acceso");
        cut.Markup.Should().NotContain("PorteriaWeb").And.NotContain("LectorTercero", "el medio sale en texto legible, nunca el valor interno");
    }

    [Fact]
    public void Una_entrada_sin_salida_dice_Sin_salida_y_no_inventa_un_medio()
    {
        Registrar(Ingreso(medioEntrada: MedioRegistroAcceso.SinConexion));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        var celdas = cut.Find("tbody tr").QuerySelectorAll("td");
        celdas[3].TextContent.Should().Contain("Portería sin conexión");
        celdas[4].TextContent.Trim().Should().Be("Sin salida");
    }

    // El contrato que la pantalla recibe, campo a campo: si la consulta empezara a traer quién registró el ingreso, el veredicto o
    // cualquier otro dato, este test falla y obliga a decidir si la pantalla lo pinta (P-4 dice que no).
    [Fact]
    public void El_contrato_que_llega_a_la_pantalla_son_exactamente_estos_campos()
    {
        typeof(IngresoTecDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            "TenantTceId", "TenantTceNombre", "CentroId", "CentroNombre", "TrabajadorId", "TrabajadorNombre",
            "EntradaUtc", "MedioEntrada", "SalidaUtc", "MedioSalida");
    }

    // De lo que llega, la fila pinta los nombres, las horas y los medios: nunca los identificadores, y nada más que eso.
    [Fact]
    public void La_fila_solo_pinta_lo_previsto_sin_identificadores_ni_jerga_interna()
    {
        var ingreso = Ingreso(salida: new DateTime(2026, 11, 23, 16, 5, 0, DateTimeKind.Utc), medioSalida: MedioRegistroAcceso.Manual);
        Registrar(ingreso);

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        // Cada celda, como «texto propio | subtítulo» (el medio va en un .req-sub dentro de la celda).
        static string Celda(AngleSharp.Dom.IElement c)
        {
            var sub = c.QuerySelector(".req-sub")?.TextContent.Trim();
            var propio = sub is null ? c.TextContent : c.TextContent.Replace(c.QuerySelector(".req-sub")!.TextContent, " ");
            var texto = string.Join(" ", propio.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return sub is null ? texto : $"{texto} | {sub}";
        }

        var celdas = cut.Find("tbody tr").QuerySelectorAll("td").Select(Celda).ToList();
        celdas.Should().Equal(
            "Luis Gómez Ara", "Planta Zaragoza Norte", "Logística Delta Sur", "23/11/2026 · 09:30 | Portería",
            "23/11/2026 · 17:05 | Registro manual");
        cut.Markup.Should().NotContainAny(
            ingreso.TenantTceId.ToString(), ingreso.CentroId.ToString(), ingreso.TrabajadorId.ToString());
        var texto = cut.Find(".contenedor-pagina").TextContent;
        texto.Should().NotContainAny("Registrado por", "Registró", "Tenant", "TCE", "TEC", "Inbound", "Outbound");
    }

    [Fact]
    public void Sin_ingresos_lo_dice_sin_tabla()
    {
        Registrar();

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No hay ingresos en estas fechas"));
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_carga_falla_lo_dice_sin_tabla_ni_detalle_del_error()
    {
        Services.AddScoped<IIngresosTenantTec>(_ => new IngresosDoble([], new InvalidOperationException("detalle-interno-del-fallo")));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se han podido cargar los datos"));
        cut.FindAll("table").Should().BeEmpty();
        cut.Markup.Should().NotContain("detalle-interno-del-fallo");
        Mostrar(cut).HasAttribute("disabled").Should().BeFalse("tras el fallo se puede volver a intentar");
    }

    [Fact]
    public void En_catalan_los_rotulos_salen_en_catalan_sin_jerga_interna()
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            Registrar(Ingreso(medioEntrada: MedioRegistroAcceso.SinConexion));

            var cut = Render<MisIngresos>();

            cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
            var texto = cut.Find(".contenedor-pagina").TextContent;
            texto.Should().Contain("Els meus ingressos").And.Contain("Empresa del centre").And.Contain("Sense sortida")
                .And.Contain("Porteria sense connexió").And.Contain("Mostrar ingressos");
            texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Fact]
    public void La_pagina_es_solo_del_Administrador_y_esta_en_su_ruta()
    {
        typeof(MisIngresos).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Roles
            .Should().Be(CaeManager.Infrastructure.Identity.Roles.Administrador);
        typeof(MisIngresos).GetCustomAttributes(typeof(Microsoft.AspNetCore.Components.RouteAttribute), true)
            .Cast<Microsoft.AspNetCore.Components.RouteAttribute>().Select(r => r.Template).Should().Equal("/inbound/mis-ingresos");
    }

    [Fact]
    public async Task El_servicio_envia_el_rango_y_el_token_a_la_consulta_y_devuelve_lo_que_responde()
    {
        var respuesta = new[] { Ingreso(), Ingreso(trabajador: "Ana Pérez Sanz") };
        var mediador = new MediadorQueGuarda(respuesta);
        using var cts = new CancellationTokenSource();

        var filas = await new IngresosTenantTecConBackend(mediador)
            .ListarAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15), cts.Token);

        filas.Should().Equal(respuesta);
        mediador.Peticion.Should().Be(new ObtenerIngresosTecQuery(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15)));
        mediador.Token.Should().Be(cts.Token);
    }

    // ------------------------------------------------------------ Amplitud del rango y cancelación

    [Fact]
    public async Task Un_rango_de_93_dias_avisa_y_no_consulta_y_uno_de_92_si()
    {
        var doble = Registrar(Ingreso());
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        // Del 23/8 al 23/11 de 2026 son 93 días contando los dos.
        await Fechas(cut)[0].InputAsync("23/08/2026");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("como mucho 92 días"));
        cut.FindAll("table").Should().BeEmpty();
        doble.Consultas.Should().ContainSingle("con 93 días no se consulta");

        await Fechas(cut)[0].InputAsync("24/08/2026");
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => doble.Consultas.Should().HaveCount(2));
        doble.Consultas[1].Should().Be((new DateOnly(2026, 8, 24), new DateOnly(2026, 11, 23)), "92 días sí se consultan");
        cut.WaitForAssertion(() => cut.FindAll("[role=alert]").Should().BeEmpty());
        cut.FindAll("tbody tr").Should().ContainSingle();
    }

    [Fact]
    public async Task El_aviso_de_amplitud_sale_en_catalan()
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var doble = Registrar();
            var cut = Render<MisIngresos>();
            AngleSharp.Dom.IElement Boton() => cut.FindAll("button").Single(b => b.TextContent.Contains("Mostrar ingressos"));
            cut.WaitForAssertion(() =>
            {
                doble.Consultas.Should().ContainSingle();
                Boton().HasAttribute("disabled").Should().BeFalse();
            });

            await Fechas(cut)[0].InputAsync("01/01/2026");
            await Boton().ClickAsync();

            cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("com a màxim 92 dies"));
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_se_puede_repetir_la_consulta_con_las_mismas_fechas_sin_cerrar_la_pagina()
    {
        var doble = Registrar(Ingreso());
        var consulta = new TaskCompletionSource<IReadOnlyList<IngresoTecDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        doble.PrimeraConsulta = consulta;
        var cut = Render<MisIngresos>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        consulta.SetException(new TaskCanceledException("Tiempo agotado", new TimeoutException()));
        cut.WaitForState(() => cut.FindAll(".esqueleto-lista").Count == 0, TimeSpan.FromSeconds(5));

        doble.Tokens.Should().ContainSingle().Which.IsCancellationRequested.Should().BeFalse();
        cut.Markup.Should().Contain("No se han podido cargar los datos");
        cut.Markup.Should().NotContain("No hay ingresos en estas fechas");
        Mostrar(cut).HasAttribute("disabled").Should().BeFalse();
        await Mostrar(cut).ClickAsync();

        cut.WaitForAssertion(() => cut.Find("tbody tr").TextContent.Should().Contain("Luis Gómez Ara"));
        doble.Consultas.Should().HaveCount(2);
        doble.Consultas[1].Should().Be(doble.Consultas[0]);
        cut.Markup.Should().NotContain("No se han podido cargar los datos");
    }

    [Fact]
    public async Task La_consulta_recibe_un_token_que_se_cancela_al_cerrar_la_pagina()
    {
        var doble = Registrar();
        var consulta = new TaskCompletionSource<IReadOnlyList<IngresoTecDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        doble.PrimeraConsulta = consulta;
        var cut = Render<MisIngresos>();
        cut.Find(".esqueleto-lista[aria-busy=true]");
        consulta.Task.IsCompleted.Should().BeFalse();

        var token = doble.Tokens.Should().ContainSingle().Which;
        token.CanBeCanceled.Should().BeTrue("la página pasa su propio token, no CancellationToken.None");
        token.IsCancellationRequested.Should().BeFalse();

        await DisposeComponentsAsync();

        token.IsCancellationRequested.Should().BeTrue("al cerrar la página se cancela la consulta en vuelo");
        consulta.Task.IsCanceled.Should().BeTrue();
    }

    // ------------------------------------------------------------ Hora peninsular en el límite del día

    [Theory]
    [InlineData(2026, 11, 23, 22, 59, "23/11/2026 · 23:59")] // invierno, UTC+1
    [InlineData(2026, 11, 23, 23, 0, "24/11/2026 · 00:00")]
    [InlineData(2026, 7, 1, 21, 59, "01/07/2026 · 23:59")] // verano, UTC+2
    [InlineData(2026, 7, 1, 22, 0, "02/07/2026 · 00:00")]
    public void La_hora_sale_en_hora_peninsular_y_cambia_de_dia_a_la_medianoche_peninsular(
        int anio, int mes, int dia, int hora, int minuto, string esperado)
    {
        Registrar(Ingreso(entrada: new DateTime(anio, mes, dia, hora, minuto, 0, DateTimeKind.Utc)));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.Find("tbody tr").QuerySelectorAll("td")[3].TextContent.Should().Contain(esperado);
    }

    [Fact]
    public void La_hora_de_una_columna_Utc_leida_sin_tipo_se_lee_como_UTC()
    {
        // EF devuelve las columnas ...Utc como Unspecified: la conversión las trata como UTC, no como hora local del servidor.
        PresentacionTenantTec.FechaHoraPeninsular(new DateTime(2026, 11, 23, 23, 0, 0, DateTimeKind.Unspecified))
            .Should().Be("24/11/2026 · 00:00");
    }

    // ------------------------------------------------------------ Autorización en ejecución

    // La evaluación que hace AuthorizeRouteView al navegar a la página: la política combinada de sus [Authorize], con la ruta como
    // recurso y los dos handlers de papel de Program.cs. Solo el Administrador la pasa; con cualquier otro rol, Routes.razor lleva
    // a «Acceso denegado» sin pintar la página ni consultar nada. Con papel Inbound no se cierra (es del espacio de Inbound).
    public static TheoryData<string, PapelActivo, bool> RolesAlNavegar()
    {
        var datos = new TheoryData<string, PapelActivo, bool>();
        foreach (var rol in Roles.Todos)
            datos.Add(rol, PapelActivo.TenantDeOrigen, rol == Roles.Administrador);
        datos.Add(Roles.Administrador, PapelActivo.Inbound, true);
        datos.Add(Roles.GestorCae, PapelActivo.Inbound, false);
        return datos;
    }

    [Theory]
    [MemberData(nameof(RolesAlNavegar))]
    public async Task Al_navegar_la_autorizacion_admite_solo_al_Administrador_y_niega_los_demas(string rol, PapelActivo papel, bool admitido)
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddAuthorizationCore();
        servicios.AddSingleton<ICurrentUserService>(new UsuarioConPapel(rol, papel));
        servicios.AddSingleton<ITenantActual>(new SeleccionEmpresaGestionadaDePrueba());
        servicios.AddSingleton<ITenantSoloInbound>(new NoSoloInbound());
        servicios.AddScoped<ICriterioDeOutbound, CriterioDeOutbound>();
        servicios.AddScoped<IAuthorizationHandler, PaginaDeOutboundPorPapelAuthorizationHandler>();
        servicios.AddScoped<IAuthorizationHandler, NucleoCerradoConPapelInboundAuthorizationHandler>();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var politica = await AuthorizationPolicy.CombineAsync(
            ambito.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>(),
            typeof(MisIngresos).GetCustomAttributes(true).OfType<IAuthorizeData>());
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));

        var resultado = await ambito.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(usuario, new RouteData(typeof(MisIngresos), new Dictionary<string, object?>()), politica!);

        politica.Should().NotBeNull("la página declara [Authorize]");
        resultado.Succeeded.Should().Be(admitido, $"{rol} con papel {papel}");
    }

    // Un Administrador de un Tenant que no es TEC (sin ParticipanteTec) pasa el [Authorize] de la página, como en Requerimientos,
    // Quién lee y Credenciales, pero la consulta real le devuelve la lista vacía sin leer: ve «No hay ingresos en estas fechas», no
    // un 403. El control es el mismo montaje con ParticipanteTec, que sí llega al lector.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Un_Administrador_sin_ParticipanteTec_ve_el_listado_vacio_y_la_consulta_no_lee(bool participanteTec)
    {
        var lector = new LectorQueCuenta();
        var handler = new ObtenerIngresosTecQueryHandler(
            lector, null!, new UsuarioConPapel(Roles.Administrador, PapelActivo.TenantDeOrigen), new PuertaInbound(participanteTec));
        Services.AddScoped<IIngresosTenantTec>(_ => new IngresosTenantTecConBackend(new MediadorConHandler(handler)));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No hay ingresos en estas fechas"));
        cut.FindAll("table").Should().BeEmpty();
        cut.Markup.Should().NotContain("No se han podido cargar los datos", "no es un error: es una lista vacía");
        lector.Llamadas.Should().Be(participanteTec ? 1 : 0, participanteTec
            ? "control: con ParticipanteTec la consulta sí lee (y el lector de la prueba no trae filas)"
            : "sin ParticipanteTec la consulta no llega a leer");
    }

    private sealed class LectorQueCuenta : ILectorIngresosTec
    {
        public int Llamadas { get; private set; }

        public Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult<IReadOnlyList<IngresoTecFilaDto>>([]);
        }
    }

    private sealed class PuertaInbound(bool participanteTec) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(participanteTec && capacidad == CapacidadInbound.ParticipanteTec);
    }

    private sealed class MediadorConHandler(ObtenerIngresosTecQueryHandler handler) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is ObtenerIngresosTecQuery consulta
                ? handler.Handle(consulta, cancellationToken).ContinueWith(t => (TResponse)(object)t.Result, cancellationToken,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                : throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class UsuarioConPapel(string rol, PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class NoSoloInbound : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [Fact]
    public void El_servicio_esta_registrado_con_los_del_Tenant_TEC()
    {
        new ServiceCollection().AddInboundTenantTec().Should().Contain(s =>
            s.ServiceType == typeof(IIngresosTenantTec) && s.ImplementationType == typeof(IngresosTenantTecConBackend));
    }

    private sealed class MediadorQueGuarda(IReadOnlyList<IngresoTecDto> respuesta) : IMediator
    {
        public object? Peticion { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticion = request;
            Token = cancellationToken;
            return request is ObtenerIngresosTecQuery
                ? Task.FromResult((TResponse)(object)respuesta)
                : throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
