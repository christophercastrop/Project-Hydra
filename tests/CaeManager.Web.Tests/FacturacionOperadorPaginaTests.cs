using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Facturacion.LiquidacionesOperadorCae;
using CaeManager.Domain.Common;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Dashboard;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using FacturacionPagina = CaeManager.Web.Features.Facturacion.Pages.Facturacion;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Facturación» (cuota del Operador CAE a cada Empresa gestionada) contra su maqueta. Lo que SÍ observa: qué consultas y
/// comandos llegan al mediador y con qué parámetros (el doble responde según ellos) y qué se pinta con lo que vuelve.
/// Lo que NO observa: el cálculo de importes (<c>ValoracionOperadorCae</c>, ya hecho en las líneas que devuelve el doble),
/// la autorización de la ruta y de los comandos (la tienen sus propios tests) y el aspecto (CSS).
/// </summary>
public class FacturacionOperadorPaginaTests : BunitContext
{
    private static readonly Guid Ebro = Guid.Parse("e0000000-0000-0000-0000-000000000001");
    private static readonly Guid Rubén = Guid.Parse("e0000000-0000-0000-0000-000000000002");
    private static readonly DateTime Ahora = new(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Desde = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public FacturacionOperadorPaginaTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private sealed class RelojFijo(DateTime ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(ahora, TimeSpan.Zero);
    }

    private sealed class MediadorControlado(Func<object, object?> responder) : IMediator
    {
        public List<object> Enviados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return Task.FromResult((TResponse)responder(request)!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Enviados.Add(request!);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private static CifraMensual C(int valor) => new(valor, EstadoCifraMensual.Parcial);

    private static CifrasCuadroDireccionDto Cifras(int centros, int obras, int gestiones) => new(
        C(0), C(0), C(0), C(0), C(centros), C(0), C(0), new SolicitudesDelMesDto(C(0), []),
        new CumplimientoActualDto(0, 0, 0, 0, 0, 0, new(0, 0), 0, true, Ahora), Gestiones: C(gestiones), ObrasNuevas: C(obras));

    private static LineaFacturacionCuadroDto Linea(ConceptoTarifaOperadorCae c, int unidades, decimal importe) =>
        new(c, ValoracionOperadorCae.NombreDe(c), "EUR", unidades, importe);

    private static TarifaOperadorCaeDto Tarifa(ConceptoTarifaOperadorCae c, decimal precio, bool activa = true) =>
        new(Ebro, c, precio, "EUR", activa, Desde);

    private sealed class Escenario
    {
        public IReadOnlyList<TarifaOperadorCaeDto>? Tarifas { get; set; } =
        [
            Tarifa(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m),
            Tarifa(ConceptoTarifaOperadorCae.CentroNuevo, 25m),
            Tarifa(ConceptoTarifaOperadorCae.ObraNueva, 120m, activa: false),
        ];

        /// <summary>Las marcas de cobro del mes; por defecto ninguna y quien mira puede marcar (Administrador).</summary>
        public CobrosLiquidacionOperadorCaeDto Cobros { get; set; } = new(true, []);
        public Func<MarcarCobroLiquidacionOperadorCaeCommand, Result> AlMarcar { get; set; } = _ => Result.Exito();

        public Exception? ErrorEnSerie { get; set; }
        public Func<FijarTarifasOperadorCaeCommand, Result> AlFijar { get; set; } = _ => Result.Exito();

        /// <summary>Las líneas con las que la serie valoró a Ebro: 14 × 40 = 560, 2 × 25 = 50 y una Obra sin cobrar.</summary>
        public IReadOnlyList<LineaFacturacionCuadroDto> LineasDeEbro { get; set; } =
        [
            Linea(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 14, 560m),
            Linea(ConceptoTarifaOperadorCae.CentroNuevo, 2, 50m),
            Linea(ConceptoTarifaOperadorCae.ObraNueva, 1, 0m),
        ];

        /// <summary>El estado del mes en el total de la serie; sin él lo da el calendario.</summary>
        public EstadoCifraMensual? EstadoDelTotal { get; set; }

        /// <summary>Las filas del Excel «Exportar extranjeros del mes» de Ebro.</summary>
        public int AsignacionesEbro { get; set; } = 14;

        /// <summary>Las Empresas que el Operador CAE opera en el mes (Asignación de Operación externa en vigor).</summary>
        public IReadOnlyList<Guid> Operadas { get; set; } = [Ebro, Rubén];

        public object? Responder(object peticion)
        {
            switch (peticion)
            {
                case ObtenerEmpresasGestionadasDelMesQuery:
                    return new EmpresasGestionadasDelMesDto(true, Operadas.ToDictionary(id => id, id => (IReadOnlyList<TramoDeVigencia>)[new TramoDeVigencia(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))]));
                case ObtenerSerieCuadroDireccionQuery q:
                    if (ErrorEnSerie is not null)
                        throw ErrorEnSerie;
                    // Ebro tiene tarifa; Rubén no. Sin tarifas (Coordinador CAE) la serie no lleva facturación.
                    var conTarifas = Tarifas is not null;
                    return new SerieCuadroDireccionDto(EstadoDelTotal is { } estado ? [new PuntoSerieCuadroDto(q.Anyo, q.Mes, estado, Cifras(3, 1, 230), null)] : [],
                    [
                        new SerieTenantCuadroDto(Ebro, "Obras y Estructuras del Ebro S.L.",
                            [new PuntoSerieCuadroDto(q.Anyo, q.Mes, EstadoCifraMensual.Parcial, Cifras(2, 1, 212), conTarifas ? LineasDeEbro : null)]),
                        new SerieTenantCuadroDto(Rubén, "Rubén Salas Quintana",
                            [new PuntoSerieCuadroDto(q.Anyo, q.Mes, EstadoCifraMensual.Parcial, Cifras(1, 0, 18), conTarifas ? [] : null)]),
                    ], 1);
                case ContarExtranjerosCobrablesDelMesQuery q:
                    return new ConteoExtranjerosCobrablesDelMesDto(q.Anyo, q.Mes, [new ConteoExtranjerosCobrablesTenantDto(Ebro, "Ebro", AsignacionesEbro, 12)], 0);
                case ObtenerTarifasOperadorCaeQuery:
                    return Tarifas;
                case ObtenerCobrosLiquidacionOperadorCaeQuery:
                    return Cobros;
                case MarcarCobroLiquidacionOperadorCaeCommand c:
                    var marca = AlMarcar(c);
                    if (!marca.EsFallido)
                        Cobros = Cobros with
                        {
                            Cobros = [.. Cobros.Cobros.Where(x => x.TenantBeneficiarioId != c.TenantBeneficiarioId),
                                new CobroLiquidacionOperadorCaeDto(c.TenantBeneficiarioId, c.Estado, c.ReferenciaFacturaEmisor, Ahora, Guid.NewGuid())],
                        };
                    return marca;
                case FijarTarifasOperadorCaeCommand c:
                    var resultado = AlFijar(c);
                    // Lo que se guarda queda guardado: la siguiente lectura de las tarifas ya lo trae.
                    if (!resultado.EsFallido)
                        Tarifas = [.. Tarifas ?? [], .. c.Conceptos.Select(x => new TarifaOperadorCaeDto(c.PropietarioTenantId, x.Concepto, x.PrecioUnitario, c.MonedaIso, x.Activa, Ahora))];
                    return resultado;
                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.");
            }
        }
    }

    private (IRenderedComponent<FacturacionPagina> Cut, MediadorControlado Mediador) Renderizar(Escenario escenario)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");

        var mediador = new MediadorControlado(escenario.Responder);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddSingleton<TimeProvider>(new RelojFijo(Ahora));
        Services.AddLocalization();
        Services.AddScoped<ToastService>();

        return (Render<FacturacionPagina>(), mediador);
    }

    private static string Texto(IElement e) => e.TextContent.Trim();

    private static IReadOnlyList<string> Filas(IRenderedComponent<FacturacionPagina> cut) =>
        cut.FindAll("[role=option]").Select(Texto).ToList();

    [Fact]
    public void Pide_la_serie_con_facturacion_los_extranjeros_y_las_tarifas_del_mes_en_curso()
    {
        var (_, mediador) = Renderizar(new Escenario());

        mediador.Enviados.OfType<ObtenerSerieCuadroDireccionQuery>().Should().ContainSingle()
            .Which.Should().Be(new ObtenerSerieCuadroDireccionQuery(2026, 10, 1, ConFacturacion: true));
        mediador.Enviados.OfType<ContarExtranjerosCobrablesDelMesQuery>().Should().ContainSingle()
            .Which.Should().Match<ContarExtranjerosCobrablesDelMesQuery>(q => q.Anyo == 2026 && q.Mes == 10
                && q.TramosPorTenant != null && q.TramosPorTenant.Count == 2 && q.TramosPorTenant.ContainsKey(Ebro) && q.TramosPorTenant.ContainsKey(Rubén));
        mediador.Enviados.OfType<ObtenerTarifasOperadorCaeQuery>().Should().ContainSingle();
        mediador.Enviados.OfType<ObtenerEmpresasGestionadasDelMesQuery>().Should().ContainSingle()
            .Which.Should().Be(new ObtenerEmpresasGestionadasDelMesQuery(2026, 10));
    }

    [Fact]
    public void Solo_salen_las_Empresas_que_el_Operador_opera_en_el_mes_aunque_el_Cuadro_alcance_mas()
    {
        var (cut, _) = Renderizar(new Escenario { Operadas = [Ebro] });

        var filas = Filas(cut);
        filas.Should().ContainSingle().Which.Should().Contain("Obras y Estructuras del Ebro S.L.");
        cut.Markup.Should().NotContain("Rubén Salas Quintana");
    }

    [Fact]
    public void El_total_dice_que_es_parcial_cuando_faltan_Empresas_que_no_se_alcanzan_por_completo()
    {
        var (cut, _) = Renderizar(new Escenario { Operadas = [Ebro, Rubén, Guid.NewGuid()] });

        cut.Find(".fct-total-parcial").TextContent.Should().Contain("Total parcial").And.Contain("1 empresa que no alcanzas por completo");
    }

    [Fact]
    public void Con_la_cuota_a_cero_porque_ningun_concepto_se_cobra_la_pagina_enseña_cero_euros()
    {
        var escenario = new Escenario
        {
            Tarifas =
            [
                Tarifa(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, activa: false),
                Tarifa(ConceptoTarifaOperadorCae.CentroNuevo, 25m, activa: false),
                Tarifa(ConceptoTarifaOperadorCae.ObraNueva, 120m, activa: false),
            ],
            LineasDeEbro =
            [
                Linea(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 14, 0m),
                Linea(ConceptoTarifaOperadorCae.CentroNuevo, 2, 0m),
                Linea(ConceptoTarifaOperadorCae.ObraNueva, 1, 0m),
            ],
        };

        var (cut, _) = Renderizar(escenario);

        Filas(cut)[0].Should().Contain("0 €");
        cut.Find(".fct-pie-cuota.fct-cuota-total").TextContent.Should().Contain("0 €");
    }

    [Fact]
    public void Con_linea_las_unidades_son_las_de_la_linea_y_el_Excel_de_extranjeros_se_enseña_aparte()
    {
        var escenario = new Escenario { AsignacionesEbro = 16 };

        var (cut, _) = Renderizar(escenario);

        var detalle = Texto(cut.Find(".fct-conceptos"));
        detalle.Should().Contain("Extranjeros gestionados").And.Contain("14").And.Contain("40,00 € / extranjero").And.Contain("560 €");
        Texto(cut.Find(".fct-complemento")).Should().Contain("Excel: 16 filas");
    }

    [Fact]
    public void Pinta_cada_Empresa_gestionada_con_sus_unidades_y_su_cuota_y_el_total_del_mes()
    {
        var (cut, _) = Renderizar(new Escenario());

        var filas = Filas(cut);
        filas.Should().HaveCount(2);
        filas[0].Should().Contain("Obras y Estructuras del Ebro S.L.").And.Contain("14 extranjeros · 2 Centros nuevos · 1 Obra nueva").And.Contain("610 €");
        filas[1].Should().Contain("Rubén Salas Quintana").And.Contain("Sin tarifa");
        cut.Find(".fct-total").TextContent.Should().Contain("610 €");
    }

    [Fact]
    public void El_detalle_enseña_el_concepto_desactivado_con_sus_unidades_y_el_Cliente_nuevo_no_aparece()
    {
        var (cut, _) = Renderizar(new Escenario());

        var detalle = Texto(cut.Find(".fct-conceptos"));
        detalle.Should().Contain("Extranjeros gestionados").And.Contain("40,00 € / extranjero").And.Contain("560 €");
        detalle.Should().Contain("Centros nuevos").And.Contain("25,00 € / Centro");
        detalle.Should().Contain("Obras nuevas").And.Contain("No se cobra");
        detalle.Should().NotContain("Cliente nuevo").And.NotContain("Clientes nuevos");
        Texto(cut.Find(".fct-metricas")).Should().Contain("198 normales + 14 de extranjero");
    }

    [Fact]
    public void El_detalle_enseña_la_cuenta_de_Costo_por_gestion_y_de_Costo_por_extranjero_como_la_maqueta()
    {
        var (cut, _) = Renderizar(new Escenario());

        // (610 − 560) ÷ 198 gestiones normales y 560 ÷ 14 de extranjero: las mismas cifras que el modelo ya divide, sin recalcular.
        Texto(cut.Find("[data-metrica=costo-gestion]")).Should().Be("0,25 € (50 € ÷ 198 gestiones normales)");
        Texto(cut.Find("[data-metrica=costo-extranjero]")).Should().Be("40,00 € (560 € ÷ 14 de extranjero)");
    }

    [Fact]
    public void Sin_importes_a_la_vista_los_costos_no_enseñan_ninguna_cuenta()
    {
        var (cut, _) = Renderizar(new Escenario { Tarifas = null });

        Texto(cut.Find("[data-metrica=costo-gestion]")).Should().Be("Sin dato");
        Texto(cut.Find("[data-metrica=costo-extranjero]")).Should().Be("Sin dato");
    }

    [Fact]
    public async Task Una_Empresa_sin_tarifa_enseña_Sin_dato_en_los_costos_y_sin_cuenta()
    {
        var (cut, _) = Renderizar(new Escenario());

        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());

        Texto(cut.Find("[data-metrica=costo-gestion]")).Should().Be("Sin dato");
        Texto(cut.Find("[data-metrica=costo-extranjero]")).Should().Be("Sin dato");
    }

    [Fact]
    public async Task Elegir_una_Empresa_sin_tarifa_dice_que_no_hay_importe_y_ofrece_fijarla()
    {
        var (cut, _) = Renderizar(new Escenario());

        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());

        cut.Find(".fct-aviso").TextContent.Should().Contain("Sin tarifa: las unidades se cuentan, pero no hay importe.");
        cut.FindAll(".fct-aviso button").Should().ContainSingle(b => Texto(b) == "Fijar tarifa");
    }

    [Fact]
    public async Task Elegir_otro_mes_vuelve_a_pedir_las_cifras_de_ese_mes_y_el_futuro_no_se_puede_elegir()
    {
        var (cut, mediador) = Renderizar(new Escenario());

        var chips = cut.FindAll(".fct-mes");
        chips.Should().HaveCount(5);
        chips[4].HasAttribute("disabled").Should().BeTrue("noviembre todavía no tiene datos");

        await chips[2].ClickAsync(new MouseEventArgs());

        mediador.Enviados.OfType<ObtenerSerieCuadroDireccionQuery>().Last().Should().Be(new ObtenerSerieCuadroDireccionQuery(2026, 9, 1, ConFacturacion: true));
        mediador.Enviados.OfType<ContarExtranjerosCobrablesDelMesQuery>().Last().Should().Match<ContarExtranjerosCobrablesDelMesQuery>(q => q.Anyo == 2026 && q.Mes == 9);
    }

    [Fact]
    public void En_el_mes_en_curso_el_cobro_sale_pendiente_sin_formulario_y_la_liquidacion_no_se_exporta()
    {
        var (cut, mediador) = Renderizar(new Escenario());

        mediador.Enviados.OfType<ObtenerCobrosLiquidacionOperadorCaeQuery>().Should().ContainSingle()
            .Which.Should().Be(new ObtenerCobrosLiquidacionOperadorCaeQuery(2026, 10));
        Texto(cut.Find(".fct-cobro-estado")).Should().Be("Pendiente");
        cut.FindAll(".fct-cobro-formulario").Should().BeEmpty("el cobro se marca cuando termina el mes");
        Texto(cut.Find(".fct-cobro")).Should().Contain("El cobro se marca cuando termine el mes.").And.Contain("sin valor fiscal");
        var exportar = cut.FindAll("a, button").Single(e => Texto(e) == "Exportar liquidación (CSV)");
        (exportar.HasAttribute("disabled") || exportar.GetAttribute("aria-disabled") == "true").Should().BeTrue();
    }

    [Fact]
    public async Task En_un_mes_terminado_el_Administrador_marca_el_cobro_con_la_referencia_de_su_factura()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await cut.FindAll(".fct-mes")[2].ClickAsync(new MouseEventArgs());

        var exportar = cut.FindAll("a").Single(e => Texto(e) == "Exportar liquidación (CSV)");
        exportar.GetAttribute("href").Should().Be("/facturacion/liquidacion-operador.csv?anyo=2026&mes=9");
        Texto(cut.Find("[data-leyenda='liquidacion']")).Should().Be("Liquidación interna sin valor fiscal", "D-F3: la leyenda se ve en la pantalla de descarga");

        await cut.Find(".fct-cobro-formulario select").ChangeAsync(new ChangeEventArgs { Value = nameof(EstadoCobroLiquidacion.Cobrada) });
        await cut.Find(".fct-cobro-formulario input").ChangeAsync(new ChangeEventArgs { Value = " F-2026/118 " });
        await cut.FindAll(".fct-cobro-formulario button").Single(b => Texto(b) == "Guardar cobro").ClickAsync(new MouseEventArgs());

        mediador.Enviados.OfType<MarcarCobroLiquidacionOperadorCaeCommand>().Should().ContainSingle()
            .Which.Should().Be(new MarcarCobroLiquidacionOperadorCaeCommand(Ebro, 2026, 9, EstadoCobroLiquidacion.Cobrada, "F-2026/118", null),
                "sin marca previa no hay versión que devolver");
        cut.WaitForAssertion(() => Texto(cut.Find(".fct-cobro-estado")).Should().Be("Cobrada"));
        Texto(cut.Find(".fct-cobro-referencia")).Should().Be("Factura F-2026/118");
    }

    [Fact]
    public async Task Al_cambiar_una_marca_el_comando_lleva_la_version_que_se_cargo_con_el_mes()
    {
        var version = Guid.NewGuid();
        var (cut, mediador) = Renderizar(new Escenario
        {
            Cobros = new(true, [new CobroLiquidacionOperadorCaeDto(Ebro, EstadoCobroLiquidacion.Impagada, "F-1", Ahora, version)]),
        });
        await cut.FindAll(".fct-mes")[2].ClickAsync(new MouseEventArgs());

        await cut.Find(".fct-cobro-formulario select").ChangeAsync(new ChangeEventArgs { Value = nameof(EstadoCobroLiquidacion.Cobrada) });
        await cut.FindAll(".fct-cobro-formulario button").Single(b => Texto(b) == "Guardar cobro").ClickAsync(new MouseEventArgs());

        mediador.Enviados.OfType<MarcarCobroLiquidacionOperadorCaeCommand>().Should().ContainSingle()
            .Which.VersionLeida.Should().Be(version, "si otra persona la cambió entretanto, el handler rechaza la edición en vez de pisarla");
    }

    [Fact]
    public async Task El_Coordinador_CAE_ve_el_estado_del_cobro_pero_no_lo_marca_ni_exporta_la_liquidacion()
    {
        var escenario = new Escenario
        {
            Tarifas = null,
            Cobros = new(false, [new CobroLiquidacionOperadorCaeDto(Ebro, EstadoCobroLiquidacion.Impagada, null, Ahora, Guid.NewGuid())]),
        };
        var (cut, mediador) = Renderizar(escenario);
        await cut.FindAll(".fct-mes")[2].ClickAsync(new MouseEventArgs());

        Texto(cut.Find(".fct-cobro-estado")).Should().Be("Impagada");
        cut.FindAll(".fct-cobro-formulario").Should().BeEmpty();
        Texto(cut.Find(".fct-cobro")).Should().Contain("Solo el Administrador o la Dirección CAE marcan el cobro.");
        cut.FindAll("a, button").Should().NotContain(e => Texto(e) == "Exportar liquidación (CSV)");
        mediador.Enviados.OfType<MarcarCobroLiquidacionOperadorCaeCommand>().Should().BeEmpty();
    }

    [Fact]
    public void La_pestana_por_Cliente_empresarial_sale_desactivada_como_proximamente()
    {
        var (cut, _) = Renderizar(new Escenario());

        var pestana = cut.FindAll("[role=tab]").Single(t => Texto(t).Contains("Por Cliente"));
        pestana.HasAttribute("disabled").Should().BeTrue();
        pestana.QuerySelector(".insignia-proximamente")!.TextContent.Should().Be("Próximamente", "la insignia común, no una píldora propia de la pantalla");
        pestana.QuerySelector(".fct-insignia").Should().BeNull();
        System.Text.RegularExpressions.Regex.Replace(Texto(pestana), @"\s+", " ").Should().Be("Por Cliente Próximamente", "el nombre accesible lleva un espacio entre la etiqueta y la insignia");
        cut.FindAll("[role=tab]").Count(t => t.QuerySelector(".insignia-proximamente") is not null).Should().Be(1);
        pestana.GetAttribute("title").Should().NotBeNullOrWhiteSpace("el texto de ayuda dice qué hará la función");
    }

    [Fact]
    public void Sin_acceso_a_las_tarifas_no_hay_importes_ni_boton_de_tarifas()
    {
        var (cut, _) = Renderizar(new Escenario { Tarifas = null });

        Filas(cut)[0].Should().Contain("14 extranjeros").And.NotContain("€");
        cut.FindAll(".fct-total").Should().BeEmpty();
        cut.FindAll(".fct-detalle-cabecera button").Should().BeEmpty();
        cut.Find(".fct-aviso").TextContent.Should().Contain("Los importes y las tarifas los ven Administrador de la organización y Dirección CAE.");
        cut.Markup.Should().NotContain("Coordinación CAE").And.NotContain("Administración y");
    }

    [Fact]
    public void Sin_acceso_a_las_tarifas_el_Coordinador_CAE_ve_las_unidades_y_el_conteo_del_Excel_y_el_Excel_de_la_cuota_no_enseña_importes()
    {
        var (cut, _) = Renderizar(new Escenario { Tarifas = null, AsignacionesEbro = 16 });

        // Sin línea de facturación las unidades de extranjeros son las del conteo del Excel de extranjeros.
        Filas(cut)[0].Should().Contain("16 extranjeros · 2 Centros nuevos · 1 Obra nueva");
        cut.FindAll(".fct-complemento").Should().BeEmpty();
    }

    [Fact]
    public void Un_rol_que_el_Cuadro_no_admite_ve_un_aviso_honesto_y_no_un_error()
    {
        var (cut, _) = Renderizar(new Escenario { ErrorEnSerie = new UnauthorizedAccessException() });

        cut.Markup.Should().Contain("Facturación no está disponible para tu rol");
        cut.Markup.Should().Contain("La ven Dirección CAE, Coordinación CAE y Administración del Operador CAE.");
        cut.FindAll("[role=option]").Should().BeEmpty();
    }

    [Fact]
    public async Task Fijar_la_tarifa_de_una_Empresa_sin_ella_guarda_los_tres_conceptos_con_la_misma_moneda()
    {
        var escenario = new Escenario();
        var (cut, mediador) = Renderizar(escenario);
        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());

        await cut.Find(".fct-aviso button").ClickAsync(new MouseEventArgs());
        cut.FindAll(".fct-precio input").Should().HaveCount(3);
        // Cada cambio repinta el drawer y los manejadores en línea cambian de identidad: se busca de nuevo antes de cada gesto.
        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "36" });
        await cut.FindAll("input[role=switch]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".fct-precio input")[1].ChangeAsync(new ChangeEventArgs { Value = "25" });
        await cut.FindAll("button").Single(b => Texto(b) == "Guardar tarifas").ClickAsync(new MouseEventArgs());

        EnvioUnico(mediador, Rubén, "EUR").Should().Equal(
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 36m, true),
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.CentroNuevo, 25m, true),
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.ObraNueva, 0m, false));
    }

    /// <summary>Los conceptos del único comando enviado: las tarifas de una Empresa se guardan todas o ninguna.</summary>
    private static IReadOnlyList<ConceptoDeTarifaOperadorCae> EnvioUnico(MediadorControlado mediador, Guid empresa, string moneda)
    {
        var comando = mediador.Enviados.OfType<FijarTarifasOperadorCaeCommand>().Should().ContainSingle().Subject;
        comando.PropietarioTenantId.Should().Be(empresa);
        comando.MonedaIso.Should().Be(moneda);
        return comando.Conceptos;
    }

    [Fact]
    public async Task Un_fallo_del_comando_se_muestra_en_el_drawer_y_no_lo_cierra()
    {
        var escenario = new Escenario
        {
            AlFijar = _ => Result.Fallo(Error.Crear("TarifaOperadorCae.EmpresaNoGestionada", "Tu organización no gestiona hoy a esta empresa, así que no puedes fijarle una tarifa.")),
        };
        var (cut, _) = Renderizar(escenario);
        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());
        await cut.Find(".fct-aviso button").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "36" });

        await cut.FindAll("button").Single(b => Texto(b) == "Guardar tarifas").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("no gestiona hoy a esta empresa");
        cut.FindAll("button").Should().Contain(b => Texto(b) == "Guardar tarifas");
    }

    // ------------------------------------------------------------------ drawer: editar, moneda, validación y fallo al guardar

    private static async Task AbrirTarifasDeEbroAsync(IRenderedComponent<FacturacionPagina> cut) =>
        await cut.Find(".fct-detalle-cabecera button").ClickAsync(new MouseEventArgs());

    private static async Task GuardarAsync(IRenderedComponent<FacturacionPagina> cut) =>
        await cut.FindAll("button").Single(b => Texto(b) == "Guardar tarifas").ClickAsync(new MouseEventArgs());

    /// <summary>
    /// En esta página la cuota de un mes cerrado sale de lo que se guardó al cierre, extranjeros incluidos, salvo si la
    /// gestión de la Empresa empezó o terminó dentro del mes; el Excel de extranjeros los cuenta siempre en vivo. El estado del mes y la nota del drawer dicen las dos cosas.
    /// </summary>
    [Fact]
    public async Task Un_mes_cerrado_dice_que_se_congelo_y_que_se_cuenta_en_vivo()
    {
        var (cut, _) = Renderizar(new Escenario { EstadoDelTotal = EstadoCifraMensual.Existe });

        cut.Find(".fct-estado-detalle").TextContent.Should().Be(
            "Tarifas congeladas al cierre, y también los Centros, Obras y extranjeros de la cuota, salvo en las Empresas cuya gestión "
            + "empezó o terminó dentro del mes, que se recuentan en vivo; el Excel de extranjeros los cuenta en vivo.");

        await AbrirTarifasDeEbroAsync(cut);
        cut.Markup.Should().Contain("Los meses con cifras guardadas conservan su tarifa, sus Centros, sus Obras y los extranjeros de la cuota")
            .And.Contain("Si la gestión de una Empresa empezó o terminó dentro del mes, se conserva la tarifa y se recuentan en vivo las Obras y los extranjeros.")
            .And.Contain("Desde enero de 2027, los cierres con desglose conservan también las altas de Centros de ese tramo. Sin desglose, se recuentan en vivo.")
            .And.Contain("los meses sin cifras guardadas, el actual incluido, se calculan con la tarifa en vigor");
    }

    [Fact]
    public async Task Editar_una_tarifa_existente_solo_envia_el_concepto_que_cambio_y_el_toast_dice_cual()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await AbrirTarifasDeEbroAsync(cut);

        cut.FindAll(".fct-precio input")[0].GetAttribute("value").Should().Be("40");
        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "42.5" });
        await GuardarAsync(cut);

        EnvioUnico(mediador, Ebro, "EUR").Should().Equal(
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 42.5m, true));
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject.Mensaje;
        aviso.Should().Contain("trabajador extranjero gestionado").And.Contain("meses sin cerrar").And.Contain("cerrados conservan");
        aviso.Should().NotContain("desde octubre", "la versión vale desde ahora y recalcula los meses sin cerrar, no solo el actual");
    }

    [Fact]
    public async Task Cambiar_la_moneda_avisa_de_que_los_importes_no_se_convierten_y_guarda_los_tres_conceptos_en_la_nueva()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await AbrirTarifasDeEbroAsync(cut);
        cut.FindAll(".fct-aviso-moneda").Should().BeEmpty("mientras no cambie la moneda no hay nada que avisar");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = "USD" });

        cut.Find(".fct-aviso-moneda").TextContent.Should().Contain("EUR").And.Contain("USD").And.Contain("no se convierten");
        await GuardarAsync(cut);

        EnvioUnico(mediador, Ebro, "USD").Should().Equal(
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, true),
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.CentroNuevo, 25m, true),
            new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.ObraNueva, 120m, false));
    }

    [Theory]
    [InlineData("", "Indica el precio.")]
    [InlineData("   ", "Indica el precio.")]
    [InlineData("abc", "Precio no válido")]
    [InlineData("36.255", "Precio no válido")]
    [InlineData("-1", "Precio no válido")]
    [InlineData("1000000", "Precio no válido")]
    public async Task Un_precio_en_blanco_o_no_valido_no_envia_nada_y_nunca_se_guarda_como_cero(string escrito, string mensaje)
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());
        await cut.Find(".fct-aviso button").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "36" });
        await cut.FindAll("input[role=switch]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".fct-precio input")[1].ChangeAsync(new ChangeEventArgs { Value = escrito });

        await GuardarAsync(cut);

        mediador.Enviados.OfType<FijarTarifasOperadorCaeCommand>().Should().BeEmpty("se valida todo antes de enviar nada");
        cut.Find(".fct-error-precio").TextContent.Should().Contain(mensaje);
        cut.Markup.Should().Contain("no se ha guardado ninguna tarifa");
        cut.FindAll("button").Should().Contain(b => Texto(b) == "Guardar tarifas", "el drawer sigue abierto");
    }

    [Fact]
    public async Task Un_precio_con_coma_decimal_vale_como_decimal_y_no_como_miles()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await AbrirTarifasDeEbroAsync(cut);

        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "36,5" });
        await GuardarAsync(cut);

        EnvioUnico(mediador, Ebro, "EUR").Should().ContainSingle().Which.PrecioUnitario.Should().Be(36.5m);
    }

    /// <summary>La casilla de un concepto que no se cobra está deshabilitada: su precio ni bloquea el guardado ni se envía.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("1.234")]
    public async Task El_precio_no_valido_de_un_concepto_que_no_se_cobra_no_bloquea_y_se_conserva_el_vigente(string escrito)
    {
        var (cut, mediador) = Renderizar(new Escenario());
        await AbrirTarifasDeEbroAsync(cut);
        await cut.FindAll(".fct-precio input")[1].ChangeAsync(new ChangeEventArgs { Value = escrito });
        await cut.FindAll("input[role=switch]")[1].ChangeAsync(new ChangeEventArgs { Value = false });

        await GuardarAsync(cut);

        EnvioUnico(mediador, Ebro, "EUR").Should().Equal(new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.CentroNuevo, 25m, false));
        cut.FindAll(".fct-error-precio").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_guardado_falla_no_se_guarda_ninguna_tarifa_el_drawer_lo_dice_y_reintentar_las_envia_todas()
    {
        var llamadas = 0;
        var escenario = new Escenario
        {
            AlFijar = _ => ++llamadas == 1 ? throw new InvalidOperationException("detalle interno") : Result.Exito(),
        };
        var (cut, mediador) = Renderizar(escenario);
        await cut.FindAll("[role=option]")[1].ClickAsync(new MouseEventArgs());
        await cut.Find(".fct-aviso button").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".fct-precio input")[0].ChangeAsync(new ChangeEventArgs { Value = "36" });
        await cut.FindAll("input[role=switch]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".fct-precio input")[1].ChangeAsync(new ChangeEventArgs { Value = "25" });

        await GuardarAsync(cut);

        EnvioUnico(mediador, Rubén, "EUR").Should().HaveCount(3);
        cut.FindAll("button").Should().Contain(b => Texto(b) == "Guardar tarifas", "el drawer sigue abierto");
        cut.Markup.Should().Contain("No pudimos guardar las tarifas").And.NotContain("detalle interno");
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty("no hay toast de éxito si no se guardó");

        await GuardarAsync(cut);

        var envios = mediador.Enviados.OfType<FijarTarifasOperadorCaeCommand>().ToList();
        envios.Should().HaveCount(2);
        envios[1].Conceptos.Should().Equal(envios[0].Conceptos);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle();
    }
}
