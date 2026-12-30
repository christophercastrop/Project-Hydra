using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Defecto 2 de la fuga de alcance BPO (hallazgo Codex 2026-09-11): la media
/// de SLA documental de <c>ObtenerKpisGlobalesQuery</c> contaba al 100% —
/// "está al día"— cada Cliente Delegante donde el usuario no tiene ninguna
/// Asignación de Cartera, cuando ese 100% en realidad significa "no hay nada
/// que este usuario pueda evaluar ahí". Ver también
/// <c>ObtenerDashboardEjecutivoQueryHandlerTests</c>, mismo patrón de
/// <c>Fusionar</c> puro para su query hermana.
/// </summary>
public class ObtenerKpisGlobalesQueryHandlerTests
{
    private static ClienteAutorizadoDto Cliente(string nombre) => new(Guid.NewGuid(), nombre, EsOrigen: false);

    private static KpisDashboardDto Kpis(
        int vigentes = 0, int proximos = 0, int urgentes = 0, int vencidos = 0, int sinConfirmar = 0, int sinCaducidad = 0,
        int tasa = 100, bool sinCarteraAsignada = false, int trabajadoresActivos = 0, int centros = 0) =>
        new(
            TrabajadoresActivos: trabajadoresActivos,
            Centros: centros,
            DocumentosVencidos: vencidos,
            DocumentosUrgentes: urgentes,
            DocumentosProximos: proximos,
            DocumentosVigentes: vigentes,
            VisitasProgramadas: 0,
            TasaCumplimientoDocumental: tasa,
            SinCarteraAsignada: sinCarteraAsignada,
            DocumentosSinConfirmar: sinConfirmar,
            DocumentosSinCaducidad: sinCaducidad,
            CumplimientoExigido: new(vigentes + proximos + urgentes + sinCaducidad,
                vigentes + proximos + urgentes + vencidos + sinConfirmar + sinCaducidad));

    [Fact]
    public void La_cartera_redondea_una_vez_despues_de_sumar_los_pares_exigidos()
    {
        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(
        [
            (Cliente("Uno"), Kpis(tasa: 33) with { CumplimientoExigido = new(1, 3) }),
            (Cliente("Dos"), Kpis(tasa: 100) with { CumplimientoExigido = new(1, 1) })
        ]);

        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(50, "2 de 4, sin truncar el 49,75 de ponderar tasas redondeadas");
    }

    [Fact]
    public void Suma_los_conteos_de_todos_los_clientes()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("Ibertec"), Kpis(vigentes: 80, urgentes: 20, trabajadoresActivos: 100, centros: 10)),
            (Cliente("EcoPlant"), Kpis(vigentes: 40, urgentes: 10, trabajadoresActivos: 50, centros: 4)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.TotalClientes.Should().Be(2);
        resultado.TrabajadoresActivos.Should().Be(150);
        resultado.Centros.Should().Be(14);
        resultado.DocumentosUrgentes.Should().Be(30);
    }

    /// <summary>
    /// Reproduce el DEFECTO 2 tal cual estaba: un Cliente Delegante sin
    /// cartera asignada llega con 0 documentos y tasa 100 (ver
    /// ObtenerKpisDashboardQueryHandler) — antes de este fix, ese 100 entraba
    /// en un promedio simple con el mismo peso que un Cliente con cartera
    /// completa y sí al día, inflando el SLA agregado con alcance que no
    /// existe.
    /// </summary>
    [Fact]
    public void La_media_de_SLA_excluye_a_los_clientes_sin_cartera_asignada()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            // Con cartera: 1 de 100 vigente — 1% de cumplimiento real.
            (Cliente("ConCartera"), Kpis(vigentes: 1, vencidos: 99, tasa: 1)),
            // Sin cartera: 0 documentos, tasa 100 por convención de "nada que evaluar".
            (Cliente("SinCartera"), Kpis(sinCarteraAsignada: true, tasa: 100)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(1,
            "el 100% de un Cliente sin cartera no es SLA al día: no debe contar en la media");
        resultado.TasaCumplimientoDocumentalPromedio.Should().NotBe(50,
            "un promedio simple (1+100)/2 sería exactamente el defecto reproducido");
    }

    /// <summary>
    /// El peso de cada Cliente en la media es el denominador de la definición única de cumplimiento
    /// (<c>KpisDashboardDto.Fraccion</c>): todos los estados, «Sin confirmar» y «Sin caducidad» incluidos. Antes los
    /// dejaba fuera y un Cliente con muchos documentos sin confirmar pesaba menos de lo que medía su tasa.
    /// </summary>
    [Fact]
    public void El_peso_de_cada_cliente_es_todo_lo_que_se_mide_incluidos_sin_confirmar_y_sin_caducidad()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            // 100 % sobre 10 documentos (diez vigentes).
            (Cliente("Uno"), Kpis(vigentes: 10, tasa: 100)),
            // 30 al día de 100 documentos: 10 vigentes + 5 próximos + 5 urgentes + 10 sin caducidad; 20 vencidos; 50 sin confirmar.
            (Cliente("Dos"), Kpis(vigentes: 10, proximos: 5, urgentes: 5, vencidos: 20, sinConfirmar: 50, sinCaducidad: 10, tasa: 30)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        // Cliente Dos: 30 al día de 100 → peso 100 (tasa 30). (100 × 10 + 30 × 100) / 110 = 36,4 → 36.
        // Si «Sin confirmar» y «Sin caducidad» no pesaran (peso 40): (100 × 10 + 30 × 40) / 50 = 44.
        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(36);
    }

    /// <summary>
    /// El indicador viaja también al DTO por fila — la Visión de cartera Gen2
    /// (bloqueada hasta este fix) lo necesita para pintar "sin cartera" en vez
    /// de un SLA que no existe.
    /// </summary>
    [Fact]
    public void SinCarteraAsignada_viaja_al_ClienteRiesgoDto_por_fila()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("SinCartera"), Kpis(sinCarteraAsignada: true, tasa: 100)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.ClientesConMasRiesgo.Should().ContainSingle().Which.SinCarteraAsignada.Should().BeTrue();
    }

    /// <summary>
    /// Un Cliente CON cartera pero sin ningún documento con vigencia (volumen
    /// cero) también debe quedar fuera de la media ponderada — mismo criterio
    /// que <c>ObtenerDashboardEjecutivoQueryHandler.PromedioPonderado</c>, sin
    /// necesitar una regla aparte de "sin cartera": pesa cero en la suma.
    /// </summary>
    [Fact]
    public void Un_cliente_con_cartera_pero_sin_documentos_con_vigencia_tampoco_distorsiona_la_media()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("ConDocumentos"), Kpis(vigentes: 1, vencidos: 9, tasa: 10)),
            (Cliente("SinDocumentos"), Kpis(tasa: 100)), // cartera real, cero documentos con vigencia.
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(10);
    }

    [Fact]
    public void Sin_ningun_cliente_autorizado_la_media_es_100_no_0()
    {
        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar([]);

        resultado.TotalClientes.Should().Be(0);
        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(100);
        resultado.ClientesConMasRiesgo.Should().BeEmpty();
    }

    [Fact]
    public void Cuando_todos_los_clientes_estan_sin_cartera_no_hay_media_que_presentar()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("SinCarteraUno"), Kpis(sinCarteraAsignada: true, tasa: 100)),
            (Cliente("SinCarteraDos"), Kpis(sinCarteraAsignada: true, tasa: 100)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(100, "valor neutro del int, que no se pinta");
        resultado.HayCumplimientoDocumentalQueMedir.Should().BeFalse();
    }

    // ---------------------------------------------------------------- P2.4 / D-7

    /// <summary>
    /// Decisión del 2026-10-09: una organización sin ningún documento y con pares exigidos se pinta al 0 %, y una tasa que
    /// se pinta pesa en la media por su propio denominador (los pares exigidos). Antes pesaba cero y la media la ignoraba.
    /// </summary>
    [Fact]
    public void Una_organizacion_sin_documentos_y_con_pares_exigidos_pesa_en_la_media_con_su_cero()
    {
        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(
        [
            (Cliente("ConDocumentos"), Kpis(vigentes: 81, tasa: 100)),
            (Cliente("TodoPorHacer"), Kpis(tasa: 0, centros: 3) with { CumplimientoExigido = new(0, 19) })
        ]);

        resultado.HayCumplimientoDocumentalQueMedir.Should().BeTrue();
        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(81, "81 al día de 81 + 19: el 0 % de la segunda cuenta");
        var fila = resultado.ClientesConMasRiesgo.Single(c => c.Nombre == "TodoPorHacer");
        (fila.TasaCumplimientoDocumental, fila.SinDatos).Should().Be((0, false));
    }

    private static KpisDashboardDto ConBloqueosYDatos(KpisDashboardDto kpis, int bloqueados = 0, bool sinDatos = false) =>
        kpis with { CentrosBloqueados = bloqueados, SinDatos = sinDatos };

    [Fact]
    public void Suma_los_Centros_de_Trabajo_bloqueados_y_los_lleva_a_cada_organizacion()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("Bloqueada"), ConBloqueosYDatos(Kpis(vigentes: 24, vencidos: 1, tasa: 96, centros: 2), bloqueados: 1)),
            (Cliente("AlDia"), Kpis(vigentes: 10, tasa: 100, centros: 1)),
            (Cliente("DosBloqueos"), ConBloqueosYDatos(Kpis(vigentes: 5, tasa: 100, centros: 3), bloqueados: 2)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.CentrosBloqueados.Should().Be(3);
        var porNombre = resultado.ClientesConMasRiesgo.ToDictionary(c => c.Nombre);
        porNombre["Bloqueada"].CentrosBloqueados.Should().Be(1);
        porNombre["DosBloqueos"].CentrosBloqueados.Should().Be(2);
        porNombre["AlDia"].CentrosBloqueados.Should().Be(0);
    }

    [Fact]
    public void Una_organizacion_con_un_Centro_de_Trabajo_bloqueado_no_admite_veredicto_verde_aunque_su_tasa_sea_96()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("Bloqueada"), ConBloqueosYDatos(Kpis(vigentes: 24, vencidos: 1, tasa: 96, centros: 2), bloqueados: 1)),
            (Cliente("AlDia"), Kpis(vigentes: 10, tasa: 100, centros: 1)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        var bloqueada = resultado.ClientesConMasRiesgo.Single(c => c.Nombre == "Bloqueada");
        bloqueada.TasaCumplimientoDocumental.Should().Be(96, "el porcentaje documental no cambia");
        bloqueada.AdmiteVeredictoVerde.Should().BeFalse("D-7: nunca «apto» con una Rechazada aplicable");
        resultado.ClientesConMasRiesgo.Single(c => c.Nombre == "AlDia").AdmiteVeredictoVerde.Should().BeTrue();
    }

    [Fact]
    public void Una_organizacion_sin_datos_no_admite_veredicto_verde_ni_pesa_en_la_media()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("SinDatos"), ConBloqueosYDatos(Kpis(tasa: 100), sinDatos: true)),
            (Cliente("ConDatos"), Kpis(vigentes: 50, vencidos: 50, tasa: 50, centros: 1)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        var sinDatos = resultado.ClientesConMasRiesgo.Single(c => c.Nombre == "SinDatos");
        sinDatos.SinDatos.Should().BeTrue();
        sinDatos.AdmiteVeredictoVerde.Should().BeFalse("su 100% es «nada que medir»");
        resultado.TasaCumplimientoDocumentalPromedio.Should().Be(50);
        resultado.HayCumplimientoDocumentalQueMedir.Should().BeTrue();
    }

    [Fact]
    public void Si_solo_hay_organizaciones_sin_datos_no_hay_media_que_presentar()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("SinDatosUno"), ConBloqueosYDatos(Kpis(tasa: 100), sinDatos: true)),
            (Cliente("SinDatosDos"), ConBloqueosYDatos(Kpis(tasa: 100), sinDatos: true)),
        };

        ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente).HayCumplimientoDocumentalQueMedir.Should().BeFalse();
    }

    [Fact]
    public void El_ranking_de_riesgo_sigue_ordenando_por_vencidos_y_luego_urgentes()
    {
        var porCliente = new List<(ClienteAutorizadoDto, KpisDashboardDto)>
        {
            (Cliente("PocoRiesgo"), Kpis(vencidos: 1, urgentes: 5)),
            (Cliente("MuchoRiesgo"), Kpis(vencidos: 10, urgentes: 1)),
        };

        var resultado = ObtenerKpisGlobalesQueryHandler.Fusionar(porCliente);

        resultado.ClientesConMasRiesgo.Should().HaveCount(2);
        resultado.ClientesConMasRiesgo[0].Nombre.Should().Be("MuchoRiesgo");
    }
}
