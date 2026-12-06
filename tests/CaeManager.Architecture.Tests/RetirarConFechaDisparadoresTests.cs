using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Los dos disparadores de B15b-5 (<see cref="RetirarConFechaAjustesYActividadesContrato"/>, «retirar con fecha, sin
/// borrado») sin base de datos: el día de negocio y los comparadores con que se decide qué está vivido. Un comparador que pasa de
/// <c>&lt;=</c> a <c>&lt;</c>, o un día que sale de UTC en vez de Madrid, solo cambia el resultado en la frontera de hoy o en
/// las horas en que los dos días no coinciden, y la suite de integración (<c>RetirarConFechaEsquemaBajoRuntimeTests</c>, solo en
/// CI) no lo ve en todos los casos: este test fija el texto.
/// </summary>
public class RetirarConFechaDisparadoresTests
{
    private const string DiaDeNegocio = "v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;";

    [Fact]
    public void El_dia_de_negocio_de_los_ajustes_es_el_de_Madrid_y_sale_del_inicio_de_la_transaccion()
    {
        var ajustes = RetirarConFechaAjustesYActividadesContrato.AjustesRetirarConFecha;

        Regex.Matches(ajustes, Regex.Escape(DiaDeNegocio)).Should().ContainSingle("el mismo día que la lectura X-2 del Tenant TEC");
        Regex.Matches(ajustes, @"\bv_hoy\s+date\b").Should().ContainSingle("v_hoy se declara una vez");
        Regex.Matches(ajustes, @"\bv_hoy\s*:=").Should().BeEmpty("y no se reasigna: su único valor es el de la declaración");
        ajustes.Should().NotContainAny("CURRENT_DATE", "current_date", "clock_timestamp", "localtimestamp", "LOCALTIMESTAMP",
            "statement_timestamp", "'UTC'");
    }

    [Fact]
    public void Los_comparadores_con_hoy_de_los_ajustes_son_exactamente_estos()
    {
        // En orden de aparición: anular exige que el ajuste empiece después de hoy; uno futuro sigue empezando después de hoy;
        // el fin de uno acabado (antes de hoy) no se mueve, y el fin no se lleva a antes de hoy (hoy vale).
        var comparaciones = Regex.Matches(RetirarConFechaAjustesYActividadesContrato.AjustesRetirarConFecha,
                @"(?:OLD|NEW)\.""\w+""\s*(?:<=|>=|<>|<|>|=)\s*v_hoy\b|\bv_hoy\s*(?:<=|>=|<>|<|>|=)")
            .Select(m => Regex.Replace(m.Value, @"\s+", " "))
            .ToList();

        comparaciones.Should().Equal(
            "OLD.\"VigenteDesde\" <= v_hoy",
            "OLD.\"VigenteDesde\" > v_hoy",
            "NEW.\"VigenteDesde\" <= v_hoy",
            "OLD.\"VigenteHasta\" < v_hoy",
            "NEW.\"VigenteHasta\" < v_hoy");
        // Y cada comparador con el rechazo que le toca (sin depender de los saltos de línea del fichero).
        RetirarConFechaAjustesYActividadesContrato.AjustesRetirarConFecha.Should()
            .MatchRegex(@"IF OLD\.""VigenteDesde"" <= v_hoy THEN\s+RAISE EXCEPTION 'El ajuste % ya ha empezado: solo se anula uno que empieza después de hoy")
            .And.MatchRegex(@"IF OLD\.""VigenteDesde"" > v_hoy THEN\s+--[^\n]*\s+IF NEW\.""VigenteDesde"" <= v_hoy THEN\s+RAISE EXCEPTION 'El ajuste % aún no ha empezado")
            .And.MatchRegex(@"IF OLD\.""VigenteHasta"" < v_hoy THEN\s+RAISE EXCEPTION 'El ajuste % ya acabó")
            .And.MatchRegex(@"IF NEW\.""VigenteHasta"" < v_hoy THEN\s+RAISE EXCEPTION 'El fin del ajuste % no se mueve a antes de hoy");
    }

    [Fact]
    public void La_Actividad_no_tiene_regla_de_dia_y_la_anulacion_y_el_cierre_llevan_la_hora_de_la_transaccion()
    {
        // D-2 (decisión del 2026-12-05: una Actividad se quita con fecha de hoy o futura, nunca pasada) no vive en la base sino
        // en el dominio (ActividadContrato.Cerrar y Anular) y en el Command: su disparador no compara con ningún día.
        var actividades = RetirarConFechaAjustesYActividadesContrato.ActividadesRetirarConFecha;
        actividades.Should().NotContain("v_hoy").And.NotContain("Europe/Madrid");

        // La hora de la transición, now() ± 5 minutos: now() es el inicio de la transacción y la aplicación pone la hora de su reloj.
        RetirarConFechaAjustesYActividadesContrato.AjustesRetirarConFecha.Should().Contain(
            "IF NEW.\"AnuladoEnUtc\" NOT BETWEEN pg_catalog.now() - interval '5 minutes' AND pg_catalog.now() + interval '5 minutes' THEN");
        actividades.Should().Contain(
            "IF NEW.\"CerradaEnUtc\" NOT BETWEEN pg_catalog.now() - interval '5 minutes' AND pg_catalog.now() + interval '5 minutes' THEN");
    }
}
