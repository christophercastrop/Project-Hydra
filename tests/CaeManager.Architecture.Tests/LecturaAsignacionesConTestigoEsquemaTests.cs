using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Traza confirmada antes de entregar datos, PR 2: <c>app_inbound_tce_asignaciones_del_contrato_v2</c> y el GRANT de la
/// reserva, en el texto que la migración crea. Lo que hacen de verdad bajo el runtime lo prueba
/// AsignacionesDelContratoTceBajoRuntimeTests (CI).
/// </summary>
public class LecturaAsignacionesConTestigoEsquemaTests
{
    private static string Sql => AnadeLecturaAsignacionesConTestigo.CreaLecturaConTestigo;

    private static string Cuerpo => Sql[(Sql.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length)..].TrimStart();

    [Fact]
    public void El_Up_restringe_la_reserva_y_crea_la_v2_y_el_Down_quita_el_GRANT_la_v2_y_restaura_la_reserva()
    {
        var migracion = new AnadeLecturaAsignacionesConTestigo();
        migracion.UpOperations.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            AnadeLecturaAsignacionesConTestigo.ReservaSoloConConsumidor, Sql);
        migracion.DownOperations.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            "REVOKE EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) FROM cae_app_runtime;\n" +
            "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid);",
            AnadeLecturaAsignacionesConTestigo.RestauraReservaDeLaPr1);
        Sql.Should().NotContain("\r", "el texto no depende del fin de línea de la compilación")
            .And.NotContain("DROP FUNCTION", "la v1 sigue para la ranura anterior; se retira en la PR 5");
    }

    [Fact]
    public void La_reserva_solo_admite_los_tipos_con_consumidor_y_el_Down_vuelve_a_la_de_la_PR_1()
    {
        var pr1 = AnadeReservaDeLecturaInbound.CreaReserva;
        var comoReemplazo = "CREATE OR REPLACE " + pr1["CREATE ".Length..];
        var reserva = AnadeLecturaAsignacionesConTestigo.ReservaSoloConConsumidor;
        const string tipos =
            "    IF p_tipo <> 'Asignaciones' THEN\n" +
            "        RAISE EXCEPTION 'La reserva de lectura Inbound de tipo % todavía no tiene una lectura que la consuma.', p_tipo USING ERRCODE = '0A000';\n" +
            "    END IF;\n";
        AnadeLecturaAsignacionesConTestigo.TiposConConsumidor.Should().Be(tipos);

        // Misma firma, DEFINER, search_path, guardas, gate, traza y REVOKE: la única diferencia es el bloque de tipos.
        reserva.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_reservar_lectura(p_tipo text, p_contrato uuid, p_documento uuid)\n");
        Regex.Matches(reserva, Regex.Escape(tipos)).Should().HaveCount(1);
        var inicio = reserva.IndexOf(tipos, StringComparison.Ordinal);
        reserva.Remove(inicio, tipos.Length).Should().Be(comoReemplazo);
        inicio.Should().BeGreaterThan(reserva.LastIndexOf("ERRCODE = '22023'", StringComparison.Ordinal), "un tipo desconocido sigue dando 22023")
            .And.BeLessThan(reserva.IndexOf("app_inbound_lectura_del_contrato", StringComparison.Ordinal), "antes del gate y de la traza");

        AnadeLecturaAsignacionesConTestigo.RestauraReservaDeLaPr1.Should().Be(comoReemplazo);
    }

    [Fact]
    public void La_v2_toma_el_lector_del_contexto_y_lleva_las_guardas_de_las_lecturas_vecinas_en_su_orden()
    {
        Sql.Should().StartWith("CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(p_contrato uuid, p_testigo uuid)\n")
            .And.Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("v_usuario := public.app_ctx_usuario_id();")
            .And.Contain("v_ahora := pg_catalog.clock_timestamp();")
            .And.Contain("v_hoy := (v_ahora AT TIME ZONE 'Europe/Madrid')::date;")
            .And.NotContain("now()").And.NotContain("INSERT ").And.NotContain("DELETE ").And.NotContain("SET ROLE")
            .And.NotContain("POLICY");

        Cuerpo.Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
            "la guardia de FalloCerradoLecturaInbound va antes que cualquier lectura");
        Posicion("ERRCODE = '42501'").Should().BeLessThan(Posicion("ERRCODE = '25000'"));
        Posicion("ERRCODE = '25000'").Should().BeLessThan(Posicion("FROM public.\"AccesosLecturaInbound\" r"),
            "sin contexto firmado ni READ COMMITTED no se toca la traza");
    }

    [Fact]
    public void El_testigo_se_bloquea_y_tiene_que_ser_una_reserva_sin_consumir_del_mismo_actor_y_contrato()
    {
        // Ronda 2 de Codex sobre 1dfdab06b: los predicados de actor y recurso van en el mismo SELECT que toma el bloqueo, para
        // que la llamada de otro actor no bloquee la fila y deje sin datos, por SKIP LOCKED, al lector legítimo.
        Sql.Should().Contain("v_origen := NULLIF(public.app_ctx_tenant_origen_id(), v_tce);")
            .And.Contain(
                "WHERE r.\"Id\" = p_testigo\n" +
                "       AND r.\"XidReserva\" IS NOT NULL\n" +
                "       AND r.\"ConsumidaEnUtc\" IS NULL\n" +
                "       AND r.\"Tipo\" = 'Asignaciones'\n" +
                "       AND r.\"DocumentoId\" IS NULL\n" +
                "       AND r.\"ContratoAccesoId\" = p_contrato\n" +
                "       AND r.\"TenantLectorId\" = v_tce\n" +
                "       AND r.\"UsuarioId\" = v_usuario\n" +
                "       AND r.\"TenantOrigenLectorId\" IS NOT DISTINCT FROM v_origen\n" +
                "       FOR UPDATE SKIP LOCKED;")
            .And.Contain("IF NOT (v_reserva.\"MomentoUtc\" > v_ahora - interval '30 seconds' AND v_reserva.\"MomentoUtc\" <= v_ahora) THEN")
            .And.Contain("IF v_lec.tenant_contratista IS DISTINCT FROM v_reserva.\"TenantId\"")
            .And.Contain("OR v_lec.consentimiento_id IS DISTINCT FROM v_reserva.\"ConsentimientoId\" THEN")
            .And.NotContain("v_reserva.\"UsuarioId\"", "ninguna coordenada del actor se comprueba ya con la fila bloqueada");
        Posicion("v_origen := NULLIF").Should().BeLessThan(Posicion("FROM public.\"AccesosLecturaInbound\" r"));
    }

    [Fact]
    public void La_hora_se_toma_despues_del_bloqueo_sin_esperar_por_el()
    {
        Regex.Matches(Sql, "FOR UPDATE").Should().HaveCount(1);
        Sql.Should().NotContain("NOWAIT");
        Posicion("FOR UPDATE SKIP LOCKED;").Should().BeLessThan(Posicion("v_ahora := pg_catalog.clock_timestamp();"),
            "una hora tomada antes de esperar el bloqueo dejaría pasar un testigo caducado o el día anterior");
        Regex.Matches(Sql, "clock_timestamp").Should().HaveCount(4,
            "la hora de las comprobaciones, y en la sentencia final el día del gate, la antigüedad y el instante del consumo");
    }

    [Fact]
    public void La_antiguedad_se_comprueba_antes_de_pg_xact_status_y_esta_antes_del_gate()
    {
        Sql.Should().Contain("IF pg_catalog.pg_xact_status(v_reserva.\"XidReserva\") IS DISTINCT FROM 'committed' THEN");
        Regex.Matches(Sql, "pg_xact_status").Should().HaveCount(1);
        Posicion("interval '30 seconds'").Should().BeLessThan(Posicion("pg_xact_status"),
            "pg_xact_status falla con una xid del futuro, la de una traza de otro clúster restaurado");
        Posicion("pg_xact_status").Should().BeLessThan(Posicion("app_inbound_lectura_del_contrato"));
    }

    [Fact]
    public void La_sentencia_que_lee_repite_el_gate_y_solo_entrega_filas_si_consumio_el_testigo()
    {
        // La sentencia final toma su propio día y su propia hora, después de los bloqueos de tabla que pudiera esperar.
        Sql.Should().Contain("SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy);")
            .And.Contain("WITH lec AS MATERIALIZED (")
            .And.Contain("FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l")
            .And.Contain("AND l.centro_id = v_lec.centro_id),")
            .And.Contain("""
                    consumo AS (
                        UPDATE public."AccesosLecturaInbound" r
                           SET "ConsumidaEnUtc" = pg_catalog.clock_timestamp()
                         WHERE r."Id" = p_testigo AND r."ConsumidaEnUtc" IS NULL
                           AND r."MomentoUtc" > pg_catalog.clock_timestamp() - interval '30 seconds'
                           AND EXISTS (SELECT 1 FROM lec)
                        RETURNING r."Id")
            """.ReplaceLineEndings("\n"))
            .And.Contain("AND EXISTS (SELECT 1 FROM consumo)")
            .And.Contain("CASE WHEN a.\"Estado\" = 'Confirmada' THEN t.\"Dni\"::text END");
        Regex.Matches(Sql, "(?<!FOR )UPDATE ").Should().HaveCount(1, "el consumo es la única escritura");
        Regex.Matches(Sql, @"IF NOT FOUND THEN\s+RETURN;").Should().HaveCount(2, "sin testigo o sin gate, ninguna fila");
    }

    [Fact]
    public void Solo_el_runtime_ejecuta_la_v2_y_la_reserva()
    {
        Sql.Should().EndWith(
            "REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;\n" +
            "GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid) TO cae_app_runtime;\n" +
            "GRANT EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) TO cae_app_runtime;");
        Regex.Matches(Sql, "GRANT ").Should().HaveCount(2);
    }

    private static int Posicion(string texto)
    {
        var i = Sql.IndexOf(texto, StringComparison.Ordinal);
        i.Should().BeGreaterThanOrEqualTo(0, $"control: «{texto}» está en el texto");
        return i;
    }
}
