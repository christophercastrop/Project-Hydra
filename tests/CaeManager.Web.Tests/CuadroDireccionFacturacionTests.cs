using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.CuadroDireccion.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using CuadroDireccionPagina = CaeManager.Web.Features.CuadroDireccion.Pages.CuadroDireccion;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pestaña Facturación del Cuadro de dirección contra su maqueta («Cuadro Facturacion TALVEG»): lo que el Operador CAE
/// externo cobra a cada Empresa gestionada, con la cifra de extranjeros del conteo que también usa el Excel y sin ningún
/// precio escrito en la pantalla.
/// </summary>
public partial class CuadroDireccionTests
{
    private static readonly Guid ClientePapelera = Guid.NewGuid();

    private static LineaFacturacionCuadroDto LineaTarifa(ConceptoTarifaOperadorCae c, int unidades, decimal precio, bool activo = true) =>
        new(c, c.ToString(), "EUR", unidades, activo ? unidades * precio : 0m, precio, activo);

    private static FacturacionOperadorCaeDto Facturacion(bool puedeFijar = true)
    {
        var hoy = DiaDeNegocio.Hoy();
        var conTarifa = CalculosFacturacionOperadorCae.Fila(
            TenantA, "Refrielectric S.A.", extranjeros: 12, centrosNuevos: 2, obrasNuevas: 1, gestiones: 100,
            [new CentrosNuevosPorClienteDto(TenantA, ClientePapelera, "Papelera del Jalón S.A.", 2)],
            puedeFijar
                ? [LineaTarifa(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 14, 40m), LineaTarifa(ConceptoTarifaOperadorCae.CentroNuevo, 2, 25m), LineaTarifa(ConceptoTarifaOperadorCae.ObraNueva, 1, 120m)]
                : null,
            puedeFijar ? [new TarifaVigenteOperadorCaeDto(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, "EUR", true)] : []);
        var sinTarifa = CalculosFacturacionOperadorCae.Fila(TenantB, "Montajes Ebro S.L.", 3, 0, 0, 30, [], puedeFijar ? [] : null, []);
        var filas = new[] { conTarifa, sinTarifa };
        return new FacturacionOperadorCaeDto(
            hoy.Year, hoy.Month, puedeFijar, filas, CalculosFacturacionOperadorCae.Total(filas),
            [new CentrosNuevosPorClienteTotalDto("Papelera del Jalón S.A.", 2)], 0);
    }

    private IRenderedComponent<CuadroDireccionPagina> PintarFacturacion(
        FacturacionOperadorCaeDto facturacion, string rol, out MediatorFalso mediador, ExtranjerosDelMesDto? extranjeros = null,
        Func<ObtenerExtranjerosDeEmpresasGestionadasDelMesQuery, Task<ExtranjerosDelMesDto>>? extranjerosGestionadosAsync = null)
    {
        var cut = Pintar(Cuadro(EstadoCifraMensual.Parcial), rol, out mediador, facturacion: facturacion, extranjeros: extranjeros,
            extranjerosGestionadosAsync: extranjerosGestionadosAsync);
        IrA(cut, "Facturación");
        cut.WaitForAssertion(() => cut.Find("[data-facturacion=operador] [data-fact-kpi=cuota]"));
        return cut;
    }

    [Fact]
    public void Si_falla_la_facturacion_del_Operador_CAE_registra_el_diagnostico()
    {
        var registro = Services.CapturarRegistroM9<FacturacionOperador>();
        var mediador = new MediatorFalso(() => Cuadro(EstadoCifraMensual.Parcial))
        {
            Facturacion = () => throw new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba),
        };
        Services.AddScoped<MediatR.IMediator>(_ => mediador);
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();

        Render<FacturacionOperador>(p => p.Add(c => c.Anyo, 2026).Add(c => c.Mes, 12).Add(c => c.NombreMes, "diciembre"));

        registro.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException), "Error al cargar la facturación del Operador CAE.");
    }

    [Fact]
    public void El_KPI_de_Extranjeros_de_la_Vision_general_sale_del_conteo_del_Excel_y_no_de_la_facturacion_estimada()
    {
        var hoy = DiaDeNegocio.Hoy();
        var conteo = new ConteoExtranjerosCobrablesDelMesDto(
            hoy.Year, hoy.Month,
            [new ConteoExtranjerosCobrablesTenantDto(TenantA, "Refrielectric S.A.", 7, 5), new ConteoExtranjerosCobrablesTenantDto(TenantB, "Montajes Ebro S.L.", 3, 3)], 0);

        var cut = Pintar(Cuadro(EstadoCifraMensual.Parcial), Roles.DireccionCae, out var mediador, conteo: conteo);

        cut.Find("[data-kpi=extranjeros] .cuadro-kpi-valor").TextContent.Trim().Should().Be("10");
        // Quien no es de un Operador CAE no tiene Empresas gestionadas que acotar: el conteo es el de todo el ámbito, como antes.
        mediador.ConteosPedidos.Should().ContainSingle().Which.TramosPorTenant.Should().BeNull();
    }

    [Fact]
    public void El_KPI_de_Extranjeros_de_quien_es_de_un_Operador_CAE_usa_los_mismos_tramos_de_vigencia_que_la_Facturacion()
    {
        var hoy = DiaDeNegocio.Hoy();
        var tramos = new Dictionary<Guid, IReadOnlyList<TramoDeVigencia>>
        {
            [TenantA] = [new TramoDeVigencia(new DateTime(hoy.Year, hoy.Month, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(hoy.Year, hoy.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1))],
        };
        var conteo = new ConteoExtranjerosCobrablesDelMesDto(
            hoy.Year, hoy.Month, [new ConteoExtranjerosCobrablesTenantDto(TenantA, "Refrielectric S.A.", 7, 5)], 0);

        var cut = Pintar(Cuadro(EstadoCifraMensual.Parcial), Roles.DireccionCae, out var mediador, conteo: conteo,
            gestionadas: new EmpresasGestionadasDelMesDto(true, tramos));

        cut.Find("[data-kpi=extranjeros] .cuadro-kpi-valor").TextContent.Trim().Should().Be("7");
        mediador.ConteosPedidos.Should().ContainSingle().Which.TramosPorTenant.Should().BeSameAs(tramos,
            "el KPI y la pestaña Facturación cuentan con los mismos tramos, así que no muestran dos cifras de extranjeros distintas");
    }

    [Fact]
    public void Un_Operador_CAE_sin_ninguna_Empresa_gestionada_en_el_mes_cuenta_cero_y_no_todo_el_ambito()
    {
        var vacios = new Dictionary<Guid, IReadOnlyList<TramoDeVigencia>>();

        var cut = Pintar(Cuadro(EstadoCifraMensual.Parcial), Roles.DireccionCae, out var mediador,
            gestionadas: new EmpresasGestionadasDelMesDto(true, vacios));

        mediador.ConteosPedidos.Should().ContainSingle().Which.TramosPorTenant.Should().NotBeNull().And.BeEmpty();
        cut.Find("[data-kpi=extranjeros] .cuadro-kpi-valor").TextContent.Trim().Should().Be("0");
    }

    [Fact]
    public void Cambiar_de_mes_con_el_detalle_cargando_descarta_la_respuesta_vieja_y_carga_la_del_mes_nuevo()
    {
        var hoy = DiaDeNegocio.Hoy();
        var anterior = hoy.AddMonths(-1);
        var viejo = new TaskCompletionSource<ExtranjerosDelMesDto>();
        ExtranjerosDelMesDto Dto(DateOnly dia, string trabajador) => new(dia.Year, dia.Month,
        [
            new FilaExtranjeroDelMesDto(TenantA, "Refrielectric S.A.", dia, null, null, null, null, "Fábrica Calatayud",
                dia, dia.AddDays(1), trabajador, "Pasaporte X1", null, Guid.NewGuid()),
        ], 0);
        var falso = new MediatorFalso(() => Cuadro(EstadoCifraMensual.Parcial))
        {
            Facturacion = () => Facturacion(),
            ExtranjerosGestionadosAsync = q => q.Mes == anterior.Month ? viejo.Task : Task.FromResult(Dto(hoy, "Trabajadora del mes nuevo")),
        };
        Services.AddScoped<MediatR.IMediator>(_ => falso);
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));

        var cut = Render<CaeManager.Web.Features.CuadroDireccion.Components.FacturacionOperador>(ps => ps
            .Add(p => p.Anyo, anterior.Year).Add(p => p.Mes, anterior.Month).Add(p => p.NombreMes, "mes anterior"));
        cut.WaitForElement($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}'] .fact-enlace").Click();
        cut.WaitForAssertion(() => falso.ExtranjerosGestionadosPedidos.Should().ContainSingle());

        // El mes cambia mientras el detalle del anterior sigue cargando; luego llega tarde la respuesta del mes viejo.
        cut.Render(ps => ps.Add(p => p.Anyo, hoy.Year).Add(p => p.Mes, hoy.Month).Add(p => p.NombreMes, "este mes"));
        viejo.SetResult(Dto(anterior, "Trabajador del mes viejo"));

        cut.WaitForAssertion(() => cut.Find("[data-tabla=extranjeros-empresa]").TextContent.Should().Contain("Trabajadora del mes nuevo"));
        cut.Find("[data-tabla=extranjeros-empresa]").TextContent.Should().NotContain("Trabajador del mes viejo");
        falso.ExtranjerosGestionadosPedidos.Select(q => q.Mes).Should().Equal(anterior.Month, hoy.Month);
    }

    [Fact]
    public void Sin_extranjeros_en_el_conteo_el_KPI_dice_cero()
    {
        var cut = Pintar(Cuadro(EstadoCifraMensual.Parcial), Roles.DireccionCae, out _);

        cut.Find("[data-kpi=extranjeros] .cuadro-kpi-valor").TextContent.Trim().Should().Be("0");
    }

    [Fact]
    public void La_pestana_Facturacion_usa_los_textos_de_la_maqueta_del_20_10_en_totales_formulas_y_columna_de_Gestor_CAE()
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out _);

        cut.Find("[data-tabla=facturacion-empresas] tfoot th[scope=row]").TextContent.Trim().Should().Be("Total");
        var formulas = cut.Find("[data-fact=como-se-calcula] dl").TextContent;
        formulas.Should().Contain("Total").And.NotContain("Total por gestión");
        cut.Find("[data-fact-kpi=extranjeros] .fact-kpi-etiqueta").GetAttribute("title")
            .Should().Contain("Trabajadores con Pasaporte (casilla «Trabajador extranjero (cobrable)»). El NIE no cuenta porque puede ser residente.");
    }

    [Fact]
    public void La_pestana_Facturacion_dice_cuantas_empresas_no_alcanza_quien_mira_con_la_explicacion_en_el_titulo()
    {
        var parcial = Facturacion() with { TenantsSinAlcanceCompleto = 2 };

        var cut = PintarFacturacion(parcial, Roles.DireccionCae, out _);

        var aviso = cut.Find("[data-facturacion=operador] [data-fact=sin-alcance]");
        aviso.TextContent.Trim().Should().Be("Faltan 2 empresas que no alcanzas por completo");
        aviso.GetAttribute("title").Should().Be("No entran en las cifras porque no tienes acceso a todos sus datos: solo tienes asignada una parte o ya no puedes consultarlas, por ejemplo porque su gestión terminó.");
    }

    [Fact]
    public void La_pestana_Facturacion_dice_en_singular_que_falta_una_empresa()
    {
        var cut = PintarFacturacion(Facturacion() with { TenantsSinAlcanceCompleto = 1 }, Roles.DireccionCae, out _);

        cut.Find("[data-facturacion=operador] [data-fact=sin-alcance]").TextContent.Trim()
            .Should().Be("Falta 1 empresa que no alcanzas por completo");
    }

    [Fact]
    public void La_pestana_Facturacion_pinta_cinco_KPI_y_la_cuota_por_Empresa_gestionada()
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out _);

        cut.FindAll("[data-facturacion=operador] .fact-kpi").Select(k => k.GetAttribute("data-fact-kpi"))
            .Should().Equal("cuota", "extranjeros", "centros", "obras", "ingreso");
        cut.Find("[data-fact-kpi=cuota] b").TextContent.Should().Contain("650");
        cut.Find("[data-fact-kpi=extranjeros] b").TextContent.Trim().Should().Be("15", "12 + 3: las asignaciones del conteo de las dos Empresas");

        var fila = cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}']");
        fila.TextContent.Should().Contain("12").And.Contain("480").And.Contain("650");
        fila.TextContent.Should().Contain("Cartera de Marta Gestora");
    }

    [Fact]
    public void Una_Empresa_sin_tarifa_cuenta_sus_unidades_pero_no_enseña_ni_cero_euros()
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out _);

        var fila = cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantB}']");
        fila.TextContent.Should().Contain("Sin tarifa").And.Contain("Fijar tarifa").And.Contain("3");
        fila.TextContent.Should().NotContain("0 €");
    }

    [Fact]
    public void Los_Centros_nuevos_se_desglosan_por_Cliente_empresarial_y_el_calculo_se_explica()
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out _);

        cut.Find("[data-fact=crecimiento]").TextContent.Should().Contain("Papelera del Jalón S.A.").And.Contain("El Cliente nuevo no se cobra");
        cut.Find("[data-fact=como-se-calcula]").TextContent.Should().Contain("nunca por persona");
    }

    [Fact]
    public void El_crecimiento_incluye_el_alta_sin_actividad_que_queda_fuera_de_la_cuota()
    {
        var datos = Facturacion();
        var fila = CalculosFacturacionOperadorCae.Fila(
            TenantA, "Refrielectric S.A.", 0, 0, 0, 0,
            [new CentrosNuevosPorClienteDto(TenantA, ClientePapelera, "Papelera del Jalón S.A.", 1)],
            [LineaTarifa(ConceptoTarifaOperadorCae.CentroNuevo, 0, 25m)], []) with
        {
            AltasParaCobro = [new AltaCentroDelMes(ClientePapelera, "Nave Norte",
                CorteDeMesDeNegocio.InicioEnUtc(datos.Anyo, datos.Mes), MotivoAltaCentro.SinActividad)],
        };
        var cut = PintarFacturacion(datos with
        {
            Filas = [fila],
            Total = CalculosFacturacionOperadorCae.Total([fila]),
            CentrosPorCliente = [new CentrosNuevosPorClienteTotalDto("Papelera del Jalón S.A.", 1)],
        }, Roles.DireccionCae, out _);

        cut.Find("[data-fact-kpi=centros]").TextContent.Should().Contain("Altas de Centros para la cuota");
        cut.Find("[data-fact-kpi=centros] .fact-kpi-etiqueta").GetAttribute("title").Should()
            .Contain("sin sumarse a los Centros nuevos");
        cut.Find("[data-fact-kpi=centros] b").TextContent.Trim().Should().Be("0");
        cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}'] .fact-enlace").Click();
        cut.WaitForAssertion(() => cut.Find("[data-fact=centros-empresa] .fact-linea b").TextContent.Trim().Should().Be("1"));
        cut.Find("[data-fact=centros-empresa]").TextContent.Should().Contain("también las que quedan fuera de la cuota");
        cut.Find("[data-concepto=Centros] b").TextContent.Trim().Should().Be("0");
        cut.Find("[data-facturacion=operador]").TextContent.Should().Contain("No se cobra el alta.");
    }

    [Fact]
    public void Quien_no_gestiona_las_tarifas_ve_las_unidades_pero_ni_importes_ni_botones_de_tarifas()
    {
        var cut = PintarFacturacion(Facturacion(puedeFijar: false), Roles.CoordinadorCae, out _);

        const string Aviso = "Los importes los ven Dirección CAE y Administrador de la organización";
        cut.Find("[data-fact-kpi=cuota] b").TextContent.Trim().Should().Be(Aviso, "es una regla de rol, no un dato que falte");
        cut.Find("[data-fact=importes-reservados]").TextContent.Trim().Should().Be(Aviso);
        cut.Find("[data-fact-kpi=centros]").TextContent.Should().NotContain("se cobran");
        cut.Find("[data-fact-kpi=obras]").TextContent.Should().NotContain("se cobran");
        var fila = cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}']");
        fila.TextContent.Should().Contain(Aviso).And.NotContain("Sin tarifa");
        cut.Find("[data-tabla=facturacion-empresas] tfoot").TextContent.Should().Contain(Aviso);
        cut.FindAll("[data-facturacion=operador] .fact-tarifas").Should().BeEmpty();
        cut.FindAll("[data-facturacion=operador] .fact-enlace-peq").Should().BeEmpty("sin permiso no hay «Fijar tarifa»");
        cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}']").TextContent.Should().Contain("12");
    }

    [Fact]
    public void El_detalle_de_una_Empresa_lista_sus_extranjeros_y_exporta_solo_los_suyos()
    {
        var hoy = DiaDeNegocio.Hoy();
        var extranjeros = new ExtranjerosDelMesDto(
            hoy.Year, hoy.Month,
            [
                new FilaExtranjeroDelMesDto(TenantA, "Refrielectric S.A.", new DateOnly(hoy.Year, hoy.Month, 2), "Lucía Ferrer", "Refrielectric S.A.", null, "Papelera del Jalón S.A.", "Fábrica Calatayud",
                    new DateOnly(hoy.Year, hoy.Month, 3), new DateOnly(hoy.Year, hoy.Month, 6), "Mihai Popescu", "Pasaporte RO4400120", "Marta Gestora", Guid.NewGuid()),
                new FilaExtranjeroDelMesDto(TenantB, "Montajes Ebro S.L.", new DateOnly(hoy.Year, hoy.Month, 2), null, "Montajes Ebro S.L.", null, "Berriz", "Taller Berriz",
                    new DateOnly(hoy.Year, hoy.Month, 3), new DateOnly(hoy.Year, hoy.Month, 6), "Otra Persona", "Pasaporte MA1", null, Guid.NewGuid()),
            ], 0);
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out _, extranjeros);

        cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}'] .fact-enlace").Click();

        cut.WaitForAssertion(() => cut.Find("[data-tabla=extranjeros-empresa]"));
        var texto = cut.Find("[data-tabla=extranjeros-empresa]").TextContent;
        texto.Should().Contain("Mihai Popescu").And.Contain("Visita con Lucía Ferrer").And.NotContain("Otra Persona");
        cut.Find("[data-facturacion=operador] a[download]").GetAttribute("href").Should().Contain($"tenantId={TenantA}");
    }

    [Fact]
    public void Tarifas_abre_el_drawer_con_la_tarifa_vigente_y_Guardar_fija_solo_lo_que_cambio()
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out var mediador);

        cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{TenantA}'] .fact-tarifas").Click();

        var precio = cut.WaitForElement("[data-concepto=Extranjero] input[type=number]");
        precio.GetAttribute("value").Should().Be("40");
        precio.Change("45");
        cut.FindAll("button").First(b => b.TextContent.Contains("Guardar tarifas")).Click();

        cut.WaitForAssertion(() => mediador.TarifasFijadas.Should().NotBeEmpty());
        var fijada = mediador.TarifasFijadas.Should().ContainSingle().Subject;
        fijada.PropietarioTenantId.Should().Be(TenantA);
        fijada.MonedaIso.Should().Be("EUR");
        fijada.Conceptos.Should().Equal(new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 45m, true));
    }

    private IRenderedComponent<CuadroDireccionPagina> AbrirTarifas(Guid empresa, out MediatorFalso mediador)
    {
        var cut = PintarFacturacion(Facturacion(), Roles.DireccionCae, out mediador);
        cut.Find($"[data-tabla=facturacion-empresas] tr[data-empresa='{empresa}'] {(empresa == TenantA ? ".fact-tarifas" : ".fact-enlace-peq")}").Click();
        cut.WaitForElement("[data-concepto=Extranjero] input[type=number]");
        return cut;
    }

    private static void GuardarTarifas(IRenderedComponent<CuadroDireccionPagina> cut) =>
        cut.FindAll("button").First(b => b.TextContent.Contains("Guardar tarifas")).Click();

    [Fact]
    public void El_drawer_dice_desde_cuando_vale_la_tarifa_y_que_conserva_un_mes_cerrado()
    {
        var pie = AbrirTarifas(TenantA, out _).FindAll("p.tarifas-nota").Last().TextContent;

        pie.Should().Contain("los meses sin cifras guardadas, el actual incluido, se calculan con la tarifa en vigor")
            .And.Contain("Los meses con cifras guardadas conservan su tarifa, sus Centros y sus Obras")
            .And.Contain("Si la gestión de una Empresa empezó o terminó dentro del mes, se conserva la tarifa y se recuentan en vivo las Obras y los extranjeros.")
            .And.Contain("Desde enero de 2027, los cierres con desglose conservan también las altas de Centros de ese tramo. Sin desglose, se recuentan en vivo.")
            .And.Contain("La pestaña Facturación cuenta los extranjeros en vivo")
            .And.NotContain("desde el mes en curso", "los meses anteriores sin cerrar también se recalculan");
    }

    [Fact]
    public void Las_tarifas_de_una_Empresa_viajan_en_un_solo_comando()
    {
        var cut = AbrirTarifas(TenantB, out var mediador);
        cut.Find("[data-concepto=Extranjero] input[type=number]").Change("40");
        cut.Find("[data-concepto=Centro] input[role=switch]").Change(true);
        cut.Find("[data-concepto=Centro] input[type=number]").Change("25");

        GuardarTarifas(cut);

        cut.WaitForAssertion(() => mediador.TarifasFijadas.Should().ContainSingle()
            .Which.Conceptos.Should().Equal(
                new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, true),
                new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.CentroNuevo, 25m, true)));
    }

    /// <summary>El precio de un concepto apagado no se edita ni se valida: si no se puede leer, no sale de la pantalla.</summary>
    [Theory]
    [InlineData("-5")]
    [InlineData("1.234")]
    [InlineData("")]
    public void El_precio_no_valido_de_un_concepto_apagado_no_se_envia_y_se_conserva_el_vigente(string escrito)
    {
        var cut = AbrirTarifas(TenantA, out var mediador);
        cut.Find("[data-concepto=Extranjero] input[type=number]").Change(escrito);
        cut.Find("[data-concepto=Extranjero] input[role=switch]").Change(false);
        // Centros no tenía tarifa: con el precio ilegible y apagado no se crea ninguna.
        cut.Find("[data-concepto=Centro] input[role=switch]").Change(true);
        cut.Find("[data-concepto=Centro] input[type=number]").Change(escrito);
        cut.Find("[data-concepto=Centro] input[role=switch]").Change(false);

        GuardarTarifas(cut);

        cut.WaitForAssertion(() => mediador.TarifasFijadas.Should().ContainSingle()
            .Which.Conceptos.Should().Equal(
                new ConceptoDeTarifaOperadorCae(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, false)));
    }

    [Fact]
    public void Si_guardar_las_tarifas_falla_el_drawer_dice_por_que_y_sigue_abierto()
    {
        var cut = AbrirTarifas(TenantA, out var mediador);
        cut.Find("[data-concepto=Extranjero] input[type=number]").Change("45");

        mediador.AlFijarTarifas = _ => Result.Fallo(AutorizacionTarifasOperadorCae.EmpresaNoGestionada);
        GuardarTarifas(cut);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tu organización no gestiona hoy a esta empresa"));

        mediador.AlFijarTarifas = _ => throw new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure("PrecioUnitario", "El precio lleva como mucho dos decimales.")]);
        GuardarTarifas(cut);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("El precio lleva como mucho dos decimales."));

        mediador.AlFijarTarifas = _ => throw new InvalidOperationException("detalle interno");
        GuardarTarifas(cut);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No pudimos guardar las tarifas. Vuelve a intentarlo."));
        cut.Markup.Should().NotContain("detalle interno");
        cut.Find("[data-concepto=Extranjero] input[type=number]").GetAttribute("value").Should().Be("45", "lo escrito no se pierde");
    }
}
