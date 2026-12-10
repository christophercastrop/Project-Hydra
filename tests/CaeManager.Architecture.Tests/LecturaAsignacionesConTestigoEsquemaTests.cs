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
    public void El_Up_es_una_sola_sentencia_y_el_Down_quita_el_GRANT_y_la_v2()
    {
        var migracion = new AnadeLecturaAsignacionesConTestigo();
        migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(Sql);
        migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(
            "REVOKE EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) FROM cae_app_runtime;\n" +
            "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid);");
        Sql.Should().NotContain("\r", "el texto no depende del fin de línea de la compilación")
            .And.NotContain("DROP FUNCTION", "la v1 sigue para la ranura anterior; se retira en la PR 5");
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
        Sql.Should().Contain("WHERE r.\"Id\" = p_testigo\n       FOR UPDATE;")
            .And.Contain("IF v_reserva.\"XidReserva\" IS NULL")
            .And.Contain("OR v_reserva.\"ConsumidaEnUtc\" IS NOT NULL")
            .And.Contain("OR v_reserva.\"Tipo\" IS DISTINCT FROM 'Asignaciones'")
            .And.Contain("OR v_reserva.\"DocumentoId\" IS NOT NULL")
            .And.Contain("OR v_reserva.\"ContratoAccesoId\" IS DISTINCT FROM p_contrato")
            .And.Contain("OR v_reserva.\"TenantLectorId\" IS DISTINCT FROM v_tce")
            .And.Contain("OR v_reserva.\"UsuarioId\" IS DISTINCT FROM v_usuario")
            .And.Contain("OR v_reserva.\"TenantOrigenLectorId\" IS DISTINCT FROM NULLIF(public.app_ctx_tenant_origen_id(), v_tce)")
            .And.Contain("OR NOT (v_reserva.\"MomentoUtc\" > v_ahora - interval '30 seconds' AND v_reserva.\"MomentoUtc\" <= v_ahora) THEN")
            .And.Contain("IF v_lec.tenant_contratista IS DISTINCT FROM v_reserva.\"TenantId\"")
            .And.Contain("OR v_lec.consentimiento_id IS DISTINCT FROM v_reserva.\"ConsentimientoId\" THEN");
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
        Sql.Should().Contain("SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy);")
            .And.Contain("WITH lec AS MATERIALIZED (")
            .And.Contain("FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy) l")
            .And.Contain("AND l.centro_id = v_lec.centro_id),")
            .And.Contain("""
                    consumo AS (
                        UPDATE public."AccesosLecturaInbound" r
                           SET "ConsumidaEnUtc" = pg_catalog.clock_timestamp()
                         WHERE r."Id" = p_testigo AND r."ConsumidaEnUtc" IS NULL
                           AND EXISTS (SELECT 1 FROM lec)
                        RETURNING r."Id")
            """.ReplaceLineEndings("\n"))
            .And.Contain("AND EXISTS (SELECT 1 FROM consumo)")
            .And.Contain("CASE WHEN a.\"Estado\" = 'Confirmada' THEN t.\"Dni\"::text END");
        Regex.Matches(Sql, "UPDATE ").Should().HaveCount(1, "el consumo es la única escritura");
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
