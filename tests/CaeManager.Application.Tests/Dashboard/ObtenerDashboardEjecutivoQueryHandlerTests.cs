using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Incidencias;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

public class ObtenerDashboardEjecutivoQueryHandlerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Las_horas_empatadas_desempatan_por_nombre_e_Id_antes_del_limite(bool invertir)
    {
        var horas = Enumerable.Range(1, 14)
            .Select(i => new HorasClienteDto(new Guid(i, 0, 0, new byte[8]), i >= 12 ? "Antes" : "Igual", 100))
            .Reverse().ToArray();
        var entradas = new[]
        {
            (Cliente("B"), Valores(bpo: KpisBpoDto.Vacio with { HorasPorCliente = horas[..7] })),
            (Cliente("A"), Valores(bpo: KpisBpoDto.Vacio with { HorasPorCliente = horas[7..] }))
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(invertir ? entradas.Reverse().ToArray() : entradas);

        resultado.Bpo.HorasPorCliente.Select(h => h.ClienteId).Should().Equal(
            new[] { 12, 13, 14, 1, 2 }
                .Select(i => new Guid(i, 0, 0, new byte[8])));
    }

    [Fact]
    public void Las_incidencias_se_ordenan_por_gravedad_independientemente_del_orden_de_entrada()
    {
        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar([
            (Cliente("B"), Valores(incidenciasPorGravedad: [new(GravedadIncidencia.MuyGrave, 2), new(GravedadIncidencia.Grave, 1)])),
            (Cliente("A"), Valores(incidenciasPorGravedad: [new(GravedadIncidencia.Leve, 2), new(GravedadIncidencia.Grave, 1)]))]);

        resultado.IncidenciasPorGravedad.Should().Equal(
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 2),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Grave, 2),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.MuyGrave, 2));
    }

    [Fact]
    public void El_ranking_global_desempata_por_nombre_e_Id_antes_del_limite()
    {
        var centros = Enumerable.Range(1, 14)
            .Select(i => new CentroCumplimientoDto(new Guid(i, 0, 0, new byte[8]), i < 12 ? "Igual" : "Antes", 50))
            .ToArray();
        var a = Cliente("A");
        var b = Cliente("B");
        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar([
            (b, Valores(centrosConMenorCumplimiento: centros.Reverse().Where(c => c.CentroId.ToByteArray()[0] % 2 == 0).ToArray())),
            (a, Valores(centrosConMenorCumplimiento: centros.Reverse().Where(c => c.CentroId.ToByteArray()[0] % 2 != 0).ToArray()))]);

        resultado.CentrosConMenorCumplimiento.Select(c => c.CentroId).Should().Equal(
            centros.OrderBy(c => c.CentroNombre, StringComparer.Ordinal).ThenBy(c => c.CentroId)
                .Take(ObtenerDashboardEjecutivoQueryHandler.TopCentrosConMasRiesgo).Select(c => c.CentroId));
    }

    private static ClienteAutorizadoDto Cliente(string nombre) => new(Guid.NewGuid(), nombre, EsOrigen: false);

    private static CatalogoKpisValoresDto Valores(
        int trabajadoresActivos = 0, int centros = 0, int visitas = 0,
        int vigentes = 0, int proximos = 0, int urgentes = 0, int vencidos = 0, int sinConfirmar = 0, int sinCaducidad = 0,
        double? porcentajeCumplimientoDocumental = null, int totalRequeridosCumplimiento = 0,
        IReadOnlyList<CentroCumplimientoDto>? centrosConMenorCumplimiento = null,
        int incidenciasAbiertas = 0, IReadOnlyList<GravedadIncidenciaConteoDto>? incidenciasPorGravedad = null,
        double? tiempoMedioResolucionDias = null, int totalIncidenciasResueltas = 0,
        double? confianzaMediaIa = null, decimal costeIaMes = 0m, double? tiempoMedioMsIa = null, int lecturasConConfianza = 0, int lecturasTerminadas = 0,
        decimal facturacionEstimada = 0m, KpisBpoDto? bpo = null, decimal? presupuestoMensualIaUsd = null,
        int empresaVencidos = 0, int empresaUrgentes = 0, int empresaProximos = 0, int empresaVigentes = 0,
        decimal? mayorCosteIaMensual = null) =>
        new(
            Documental: new KpisDashboardDto(trabajadoresActivos, centros, vencidos, urgentes, proximos, vigentes, visitas, 0,
                DocumentosSinConfirmar: sinConfirmar, DocumentosSinCaducidad: sinCaducidad,
                DocumentosEmpresaVencidos: empresaVencidos, DocumentosEmpresaUrgentes: empresaUrgentes,
                DocumentosEmpresaProximos: empresaProximos, DocumentosEmpresaVigentes: empresaVigentes,
                CumplimientoExigido: new(vigentes + proximos + urgentes + sinCaducidad,
                    vigentes + proximos + urgentes + vencidos + sinConfirmar + sinCaducidad)),
            TotalDocumentosConVigencia: vigentes + proximos + urgentes + vencidos + sinConfirmar + sinCaducidad,
            PorcentajeCumplimientoDocumental: porcentajeCumplimientoDocumental,
            TotalRequeridosCumplimiento: totalRequeridosCumplimiento,
            CentrosConMenorCumplimiento: centrosConMenorCumplimiento ?? [],
            IncidenciasAbiertas: incidenciasAbiertas,
            IncidenciasPorGravedad: incidenciasPorGravedad ?? [],
            TiempoMedioResolucionIncidenciasDias: tiempoMedioResolucionDias,
            TotalIncidenciasResueltas: totalIncidenciasResueltas,
            ConfianzaMediaIa: confianzaMediaIa,
            CosteIaMesActual: costeIaMes,
            MayorCosteIaEnUnMesNatural: mayorCosteIaMensual ?? costeIaMes,
            TiempoMedioProcesamientoIaMs: tiempoMedioMsIa,
            TotalLecturasIaConConfianza: lecturasConConfianza,
            TotalLecturasIaTerminadas: lecturasTerminadas,
            FacturacionEstimadaMesActual: facturacionEstimada,
            Bpo: bpo ?? KpisBpoDto.Vacio,
            PresupuestoMensualIaUsd: presupuestoMensualIaUsd);

    [Fact]
    public void Suma_los_conteos_de_todos_los_tenants()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(trabajadoresActivos: 100, centros: 10, visitas: 5, vigentes: 80, urgentes: 20, incidenciasAbiertas: 3, costeIaMes: 12.5m, facturacionEstimada: 1000m)),
            (Cliente("EcoPlant"), Valores(trabajadoresActivos: 50, centros: 4, visitas: 2, vigentes: 40, urgentes: 10, incidenciasAbiertas: 1, costeIaMes: 5m, facturacionEstimada: 300m)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.TotalTenants.Should().Be(2);
        resultado.TrabajadoresActivos.Should().Be(150);
        resultado.Centros.Should().Be(14);
        resultado.VisitasProgramadas.Should().Be(7);
        resultado.DocumentosVigentes.Should().Be(120);
        resultado.DocumentosUrgentes.Should().Be(30);
        resultado.IncidenciasAbiertas.Should().Be(4);
        resultado.CosteIaMesActual.Should().Be(17.5m);
        resultado.FacturacionEstimadaMesActual.Should().Be(1300m);
    }

    [Fact]
    public void Sin_autoridad_sobre_tarifas_la_facturacion_estimada_sale_a_null_y_el_resto_no_cambia()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(centros: 10, costeIaMes: 12.5m, facturacionEstimada: 1000m)),
            (Cliente("EcoPlant"), Valores(centros: 4, costeIaMes: 5m, facturacionEstimada: 300m)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant, conImporteDeFacturacion: false);

        resultado.FacturacionEstimadaMesActual.Should().BeNull();
        resultado.Centros.Should().Be(14);
        resultado.CosteIaMesActual.Should().Be(17.5m);
    }

    [Theory]
    [InlineData(false, 1, 50)]
    [InlineData(true, 2, 100)]
    public async Task Inicio_Vision_de_cartera_y_la_tasa_de_Outbound_miden_los_mismos_requisitos_de_Empresa_y_Trabajador(
        bool cubierto, int alDia, int porcentaje)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro(empresaId: mundo.EmpresaId);
        var persona = mundo.Trabajador();
        mundo.Asignacion(persona, centro);
        mundo.DocumentoDe(persona, mundo.Tipo(RequisitoDocumental.Si));
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "De Empresa");
        if (cubierto) mundo.DocumentoDeEmpresa(tipo);

        var tenant = Cliente("A");
        var handler = KpisDashboardConPendientesTests.Handler(mundo, new AlcanceDatosServiceFalso());
        var inicio = await handler.Handle(new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true }, CancellationToken.None);
        var kpis = await handler.Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);
        var vision = ObtenerKpisGlobalesQueryHandler.Fusionar([(tenant, kpis)]);
        var ejecutivo = ObtenerDashboardEjecutivoQueryHandler.Fusionar([(tenant, Valores() with { Documental = kpis })]);

        inicio.Recibidos.Should().Be(new FraccionCumplimiento(1, 1));
        inicio.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(alDia, 2));
        inicio.ExigiblesDeInicio!.Porcentaje.Should().Be(porcentaje);
        kpis.Fraccion.Should().Be(inicio.ExigiblesDeInicio);
        kpis.TasaCumplimientoDocumental.Should().Be(porcentaje);
        vision.ClientesConMasRiesgo.Single().TasaCumplimientoDocumental.Should().Be(porcentaje);
        vision.TasaCumplimientoDocumentalPromedio.Should().Be(porcentaje);
        ejecutivo.TasaCumplimiento.Should().Be(porcentaje);
        ejecutivo.PorcentajeCumplimientoDocumental.Should().Be(porcentaje);
    }

    [Fact]
    public async Task La_cartera_universal_sin_Clientes_empresariales_incluye_los_requisitos_del_Centro_propio()
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro(empresaId: mundo.EmpresaId);
        var persona = mundo.Trabajador();
        mundo.Asignacion(persona, centro);
        mundo.DocumentoDe(persona, mundo.Tipo(RequisitoDocumental.Si));
        mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "De Empresa");
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [],
            centroIdsVisibles: [centro.Id], empresaIdsVisibles: [mundo.EmpresaId], trabajadorIdsVisibles: [persona.Id],
            alcanzaElTenantEntero: true);
        var kpis = await KpisDashboardConPendientesTests.Handler(mundo, cartera).Handle(
            new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true }, CancellationToken.None);
        var tenant = Cliente("A");
        var vision = ObtenerKpisGlobalesQueryHandler.Fusionar([(tenant, kpis)]);
        var ejecutivo = ObtenerDashboardEjecutivoQueryHandler.Fusionar([(tenant, Valores() with { Documental = kpis })]);

        kpis.SinCarteraAsignada.Should().BeFalse();
        kpis.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(1, 2));
        vision.HayCumplimientoDocumentalQueMedir.Should().BeTrue();
        vision.TasaCumplimientoDocumentalPromedio.Should().Be(50);
        ejecutivo.TasaCumplimiento.Should().Be(50);
        ejecutivo.PorcentajeCumplimientoDocumental.Should().Be(50);
    }

    [Fact]
    public void La_tasa_ejecutiva_y_la_media_de_cartera_excluyen_al_Tenant_beneficiario_sin_cartera_asignada()
    {
        var visible = Valores(vigentes: 1, vencidos: 1);
        var otro = Valores(vigentes: 9);
        var sinCartera = otro with { Documental = otro.Documental with { SinCarteraAsignada = true } };
        var a = Cliente("A");
        var b = Cliente("B");

        var vision = ObtenerKpisGlobalesQueryHandler.Fusionar([(a, visible.Documental), (b, sinCartera.Documental)]);
        var ejecutivo = ObtenerDashboardEjecutivoQueryHandler.Fusionar([(a, visible), (b, sinCartera)]);

        vision.TasaCumplimientoDocumentalPromedio.Should().Be(50);
        ejecutivo.TasaCumplimiento.Should().Be(vision.TasaCumplimientoDocumentalPromedio);
        ejecutivo.PorcentajeCumplimientoDocumental.Should().Be(50);
    }

    [Fact]
    public void El_Dashboard_cuenta_los_requisitos_que_faltan_aunque_el_unico_documento_este_vigente()
    {
        var datos = Valores(vigentes: 1);
        var conFaltantes = datos with { Documental = datos.Documental with { CumplimientoExigido = new(1, 3) } };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar([(Cliente("A"), conFaltantes)]);

        resultado.TasaCumplimiento.Should().Be(33);
        resultado.DocumentosVigentes.Should().Be(1);
    }

    [Fact]
    public void La_tasa_de_cumplimiento_se_recalcula_sobre_los_totales_fusionados_no_como_promedio_de_porcentajes()
    {
        // Tenant A: 9/10 vigentes (90%). Tenant B: 1/100 vigentes (1%).
        // Un promedio simple de porcentajes daría (90+1)/2 = 45.5%, pero eso
        // ignora que el tenant B aporta 10 veces más documentos — la tasa
        // fusionada correcta pondera por volumen: 10 vigentes de 110 = 9%.
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("TenantPequeño"), Valores(vigentes: 9, vencidos: 1)),
            (Cliente("TenantGrande"), Valores(vigentes: 1, vencidos: 99)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.TasaCumplimiento.Should().Be(9);
        resultado.TasaCumplimiento.Should().NotBe(45);
    }

    [Fact]
    public void Los_avisos_de_Empresa_suman_como_en_Alertas_sin_alterar_los_pares_exigidos()
    {
        // Mismo criterio que Inicio y Visión de cartera (KpisDashboardDto.*ComoEnAlertas): el recuento de un Tenant
        // beneficiario incluye los Documentos de Empresa que avisan, aunque aquí solo se exijan los de Trabajador.
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(vigentes: 8, vencidos: 2, empresaVencidos: 3, empresaUrgentes: 1, empresaProximos: 4)),
            (Cliente("EcoPlant"), Valores(vigentes: 10, urgentes: 1, empresaVencidos: 2)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.DocumentosVencidos.Should().Be(2 + 3 + 2);
        resultado.DocumentosUrgentes.Should().Be(1 + 1);
        resultado.DocumentosProximos.Should().Be(4);
        resultado.DocumentosVigentes.Should().Be(18);
        // En este caso hay 19 de 21 pares al día. Los documentos de Empresa son voluntarios.
        resultado.TasaCumplimiento.Should().Be((int)Math.Round(19 * 100m / 21m));
    }

    [Fact]
    public void El_semaforo_suma_vigentes_de_Trabajador_y_Empresa_de_todos_los_Tenants_propietarios_sin_alterar_la_tasa()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Talleres Aurora"), Valores(vigentes: 1, vencidos: 1, empresaVigentes: 2, empresaVencidos: 3)),
            (Cliente("Montajes Brisa"), Valores(empresaVigentes: 3, empresaUrgentes: 1, empresaProximos: 2)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.DocumentosVigentes.Should().Be(6);
        resultado.DocumentosVencidos.Should().Be(4);
        resultado.DocumentosUrgentes.Should().Be(1);
        resultado.DocumentosProximos.Should().Be(2);
        resultado.TasaCumplimiento.Should().Be(50);
    }

    // La tasa fusionada usa la definición única de CumplimientoDocumental (decisiones del propietario, 2026-10-03):
    // cada prueba fija un eje que antes divergía entre Inicio, el Dashboard Ejecutivo y Visión de cartera.

    [Fact]
    public void Proximo_y_urgente_cuentan_como_al_dia_en_la_tasa_fusionada()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("A"), Valores(vigentes: 4, proximos: 3, urgentes: 1, vencidos: 2)),
            (Cliente("B"), Valores(vigentes: 0, proximos: 1, urgentes: 1, vencidos: 0)),
        };

        // Al día: 4+3+1 y 0+1+1 = 10 de 12. Con la fórmula anterior (solo vigentes) sería 4 de 12 = 33.
        ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant).TasaCumplimiento.Should().Be(83);
    }

    [Fact]
    public void Sin_confirmar_entra_en_el_denominador_y_no_en_el_numerador_de_la_tasa_fusionada()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("A"), Valores(vigentes: 6, sinConfirmar: 2)),
            (Cliente("B"), Valores(vigentes: 2, sinConfirmar: 0)),
        };

        // 8 al día de 10. Con «Sin confirmar» fuera del denominador (como antes en el Dashboard Ejecutivo) sería 100.
        ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant).TasaCumplimiento.Should().Be(80);
    }

    [Fact]
    public void Sin_caducidad_cuenta_como_al_dia_y_como_requerido_en_la_tasa_fusionada()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("A"), Valores(vigentes: 1, vencidos: 1, sinCaducidad: 2)),
        };

        // 3 al día de 4 = 75. Fuera de los dos lados (como antes) sería 1 de 2 = 50.
        ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant).TasaCumplimiento.Should().Be(75);
    }

    [Fact]
    public void Sin_ningun_documento_la_tasa_fusionada_vale_cien_por_convencion_de_nada_que_medir()
    {
        ObtenerDashboardEjecutivoQueryHandler.Fusionar([(Cliente("A"), Valores())]).TasaCumplimiento.Should().Be(100);
    }

    [Fact]
    public void Las_medias_se_ponderan_por_el_volumen_de_cada_tenant_no_por_un_promedio_simple()
    {
        // Tenant A: 100% sobre 1 par requerido. Tenant B: 0% sobre 99.
        // Promedio simple: (100+0)/2 = 50. Promedio ponderado por volumen: casi 0.
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("TenantPequeño"), Valores(vigentes: 1, porcentajeCumplimientoDocumental: 100, totalRequeridosCumplimiento: 1)),
            (Cliente("TenantGrande"), Valores(vencidos: 99, porcentajeCumplimientoDocumental: 0, totalRequeridosCumplimiento: 99)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.PorcentajeCumplimientoDocumental.Should().NotBeNull();
        resultado.PorcentajeCumplimientoDocumental!.Value.Should().BeApproximately(1.0, 0.1);
        resultado.TasaCumplimiento.Should().Be(1);
    }

    /// <summary>Un listado de personal da tiempo pero no confianza: cada media pesa por las lecturas que entran en ella.</summary>
    [Fact]
    public void La_confianza_y_el_tiempo_de_la_IA_pesan_cada_uno_por_sus_lecturas()
    {
        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(
        [
            (Cliente("Ibertec"), Valores(confianzaMediaIa: 90, lecturasConConfianza: 1, tiempoMedioMsIa: 200, lecturasTerminadas: 2)),
            (Cliente("EcoPlant"), Valores(confianzaMediaIa: 50, lecturasConConfianza: 1, tiempoMedioMsIa: 500, lecturasTerminadas: 1)),
        ]);

        resultado.ConfianzaMediaIa.Should().Be(70);
        resultado.TiempoMedioProcesamientoIaMs.Should().Be(300);
    }

    [Fact]
    public void Una_media_sin_datos_en_ningun_tenant_da_null_no_cero()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores()),
            (Cliente("EcoPlant"), Valores()),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.PorcentajeCumplimientoDocumental.Should().BeNull();
        resultado.ConfianzaMediaIa.Should().BeNull();
        resultado.TiempoMedioResolucionIncidenciasDias.Should().BeNull();
    }

    [Fact]
    public void El_ranking_de_centros_con_menor_cumplimiento_corta_a_10_aunque_varios_tenants_aporten_mas()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>();
        for (var t = 0; t < 4; t++)
        {
            var centros = Enumerable.Range(0, 5)
                .Select(i => new CentroCumplimientoDto(Guid.NewGuid(), $"Centro {t}-{i}", i))
                .ToList();
            porTenant.Add((Cliente($"Tenant{t}"), Valores(centrosConMenorCumplimiento: centros)));
        }

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.CentrosConMenorCumplimiento.Should().HaveCount(10);
        resultado.CentrosConMenorCumplimiento.Should().BeInAscendingOrder(c => c.Porcentaje);
    }

    [Fact]
    public void Las_incidencias_por_gravedad_se_suman_por_clave_entre_tenants()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(incidenciasPorGravedad:
            [
                new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 3),
                new GravedadIncidenciaConteoDto(GravedadIncidencia.Grave, 1),
            ])),
            (Cliente("EcoPlant"), Valores(incidenciasPorGravedad:
            [
                new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 2),
                new GravedadIncidenciaConteoDto(GravedadIncidencia.MuyGrave, 1),
            ])),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.IncidenciasPorGravedad.Should().BeEquivalentTo(
        [
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Leve, 5),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.Grave, 1),
            new GravedadIncidenciaConteoDto(GravedadIncidencia.MuyGrave, 1),
        ]);
    }

    /// <summary>
    /// Los porcentajes BPO se derivan del numerador y el denominador ya sumados, nunca
    /// promediando los porcentajes de cada tenant.
    /// </summary>
    [Fact]
    public void Suma_numerador_y_denominador_de_la_palanca_IA_en_vez_de_promediar_porcentajes()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(bpo: KpisBpoDto.Vacio with
            {
                SugerenciasConfirmadasSinEdicion = 90, TotalSugerenciasResueltas = 100
            })),
            (Cliente("EcoPlant"), Valores(bpo: KpisBpoDto.Vacio with
            {
                SugerenciasConfirmadasSinEdicion = 0, TotalSugerenciasResueltas = 1
            })),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.Bpo.SugerenciasConfirmadasSinEdicion.Should().Be(90);
        resultado.Bpo.TotalSugerenciasResueltas.Should().Be(101);
    }

    [Fact]
    public void Sin_ningun_tenant_autorizado_devuelve_valores_neutros()
    {
        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar([]);

        resultado.TotalTenants.Should().Be(0);
        resultado.TrabajadoresActivos.Should().Be(0);
        resultado.TasaCumplimiento.Should().Be(100, "sin documentos con vigencia, el mismo criterio que ObtenerKpisDashboardQuery aplica: 100%, no 0%");
        resultado.CentrosConMenorCumplimiento.Should().BeEmpty();
    }

    // --- Presupuesto de IA (Horizonte 2.7): límite blando por tenant, aviso al operador ---

    [Theory]
    [InlineData(null, 100)]   // sin presupuesto configurado: nunca avisa, por mucho que se gaste.
    [InlineData(200.0, 100)]  // dentro del presupuesto.
    [InlineData(100.0, 100)]  // exactamente en el límite: no es "superarlo".
    public void No_marca_excedido_cuando_no_hay_presupuesto_o_el_gasto_no_lo_supera(double? presupuesto, decimal costeIaMes)
    {
        var valores = Valores(costeIaMes: costeIaMes, presupuestoMensualIaUsd: (decimal?)presupuesto);

        valores.PresupuestoIaExcedido.Should().BeFalse();
    }

    [Fact]
    public void Marca_excedido_cuando_el_gasto_de_un_mes_supera_el_presupuesto_configurado()
    {
        var valores = Valores(costeIaMes: 150m, presupuestoMensualIaUsd: 100m);

        valores.PresupuestoIaExcedido.Should().BeTrue();
    }

    /// <summary>El presupuesto es de un mes: manda el mes que más gastó, no la suma del periodo ni el trozo consultado.</summary>
    [Theory]
    [InlineData(60, 20, false)] // tres meses de 20 con un límite de 50: el periodo suma más, ningún mes lo supera.
    [InlineData(100, 60, true)] // un mes de 60 dentro de un periodo más largo.
    [InlineData(10, 60, true)]  // unos días de un mes que, entero, gastó 60.
    public void El_presupuesto_se_compara_con_el_mes_que_mas_gasto(decimal costePeriodo, decimal mayorMes, bool excedido)
    {
        var valores = Valores(costeIaMes: costePeriodo, mayorCosteIaMensual: mayorMes, presupuestoMensualIaUsd: 50m);

        valores.PresupuestoIaExcedido.Should().Be(excedido);
    }

    [Fact]
    public void Fusionar_solo_lista_los_tenants_que_de_verdad_superan_su_propio_presupuesto()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("SinPresupuesto"), Valores(costeIaMes: 9999m, presupuestoMensualIaUsd: null)),
            (Cliente("DentroDelLimite"), Valores(costeIaMes: 50m, presupuestoMensualIaUsd: 100m)),
            (Cliente("Excedido"), Valores(costeIaMes: 150m, presupuestoMensualIaUsd: 100m)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.TenantsConPresupuestoIaExcedido.Should().BeEquivalentTo(["Excedido"]);
    }

    [Fact]
    public void Fusionar_no_avisa_de_nada_cuando_ningun_tenant_supera_su_presupuesto()
    {
        var porTenant = new List<(ClienteAutorizadoDto, CatalogoKpisValoresDto)>
        {
            (Cliente("Ibertec"), Valores(costeIaMes: 9999m, presupuestoMensualIaUsd: null)),
            (Cliente("EcoPlant"), Valores(costeIaMes: 20m, presupuestoMensualIaUsd: 100m)),
        };

        var resultado = ObtenerDashboardEjecutivoQueryHandler.Fusionar(porTenant);

        resultado.TenantsConPresupuestoIaExcedido.Should().BeEmpty();
    }
}
