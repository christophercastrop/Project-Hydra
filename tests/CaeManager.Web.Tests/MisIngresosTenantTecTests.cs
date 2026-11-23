using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tarjeta 44 (AF-15b), «Mis ingresos» del Tenant TEC: el rango de fechas llega a la consulta, cada fila pinta el Trabajador, el
/// Centro, la empresa del Centro (el Tenant TCE), la entrada, la salida y el medio, y nunca quién registró el ingreso. Qué
/// ingresos existen y cuáles se ocultan lo deciden la consulta (Application) y la función de la base (integración, solo en CI).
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

        public Task<IReadOnlyList<IngresoTecDto>> ListarAsync(DateOnly desde, DateOnly hasta, CancellationToken ct = default)
        {
            Consultas.Add((desde, hasta));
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
    public void Al_abrir_pide_los_ultimos_treinta_dias_en_dias_peninsulares_hasta_hoy()
    {
        var doble = Registrar();

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => doble.Consultas.Should().ContainSingle());
        doble.Consultas[0].Should().Be((new DateOnly(2026, 10, 25), new DateOnly(2026, 11, 23)));
        cut.FindAll("input[type=date]").Select(i => i.GetAttribute("value")).Should().Equal("2026-10-25", "2026-11-23");
    }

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
    public void Cambiar_el_rango_y_mostrar_envia_el_rango_elegido_a_la_consulta()
    {
        var doble = Registrar();
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        cut.FindAll("input[type=date]")[0].Change("2026-11-01");
        cut.FindAll("input[type=date]")[1].Change("2026-11-15");
        Mostrar(cut).Click();

        cut.WaitForAssertion(() => doble.Consultas.Should().HaveCount(2));
        doble.Consultas[1].Should().Be((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15)));
    }

    [Fact]
    public void Un_rango_al_reves_o_incompleto_avisa_y_no_consulta()
    {
        var doble = Registrar(Ingreso());
        var cut = Render<MisIngresos>();
        EsperarCarga(cut, doble);

        cut.FindAll("input[type=date]")[0].Change("2026-12-01");
        Mostrar(cut).Click();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("«Desde» no puede ser posterior a «Hasta»"));
        cut.FindAll("table").Should().BeEmpty();
        doble.Consultas.Should().ContainSingle("con el rango al revés no se consulta");

        cut.FindAll("input[type=date]")[0].Change("");
        Mostrar(cut).Click();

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

    [Fact]
    public void Nunca_aparece_quien_registro_el_ingreso_ni_la_jerga_interna()
    {
        typeof(IngresoTecDto).GetProperties().Select(p => p.Name).Should().NotContain(n => n.Contains("Registr") || n.Contains("Usuario"),
            "el contrato no lleva quién registró (P-4); si lo llevara, esta pantalla no debe pintarlo");
        Registrar(Ingreso(salida: new DateTime(2026, 11, 23, 16, 5, 0, DateTimeKind.Utc), medioSalida: MedioRegistroAcceso.Manual));

        var cut = Render<MisIngresos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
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
    public async Task El_servicio_envia_el_rango_tal_cual_a_la_consulta()
    {
        var mediador = new MediadorQueGuarda();

        var filas = await new IngresosTenantTecConBackend(mediador).ListarAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15));

        filas.Should().BeEmpty();
        mediador.Peticion.Should().Be(new ObtenerIngresosTecQuery(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15)));
    }

    [Fact]
    public void El_servicio_esta_registrado_con_los_del_Tenant_TEC()
    {
        new ServiceCollection().AddInboundTenantTec().Should().Contain(s =>
            s.ServiceType == typeof(IIngresosTenantTec) && s.ImplementationType == typeof(IngresosTenantTecConBackend));
    }

    private sealed class MediadorQueGuarda : IMediator
    {
        public object? Peticion { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticion = request;
            return request is ObtenerIngresosTecQuery
                ? Task.FromResult((TResponse)(object)(IReadOnlyList<IngresoTecDto>)[])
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
