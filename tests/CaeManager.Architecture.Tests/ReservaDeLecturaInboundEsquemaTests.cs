using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Traza confirmada antes de entregar datos, PR 1: las dos columnas de <c>AccesosLecturaInbound</c> y la reserva
/// <c>app_inbound_reservar_lectura</c>, en el texto que la migración crea. Lo que hace de verdad bajo el runtime lo prueba
/// ReservaDeLecturaInboundBajoRuntimeTests (CI).
/// </summary>
public class ReservaDeLecturaInboundEsquemaTests
{
    private static string Sql => AnadeReservaDeLecturaInbound.CreaReserva;

    [Fact]
    public void El_Up_anade_las_dos_columnas_nulables_y_despues_crea_la_reserva()
    {
        var operaciones = new AnadeReservaDeLecturaInbound().UpOperations;
        operaciones.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        var sqls = operaciones.OfType<SqlOperation>().Select(o => o.Sql).ToList();

        sqls[0].Should().Be(
            "ALTER TABLE public.\"AccesosLecturaInbound\"\n" +
            "    ADD COLUMN \"XidReserva\" xid8,\n" +
            "    ADD COLUMN \"ConsumidaEnUtc\" timestamp with time zone;",
            "sin NOT NULL ni DEFAULT: las trazas anteriores y las de las lecturas v1 quedan a NULL");
        sqls[1].Should().Be(Sql);
        sqls.Should().OnlyContain(s => !s.Contains('\r'), "el texto no depende del fin de línea de la compilación");
    }

    [Fact]
    public void La_reserva_toma_el_lector_del_contexto_y_lleva_las_guardas_de_las_lecturas_vecinas()
    {
        Sql.Should().StartWith("CREATE FUNCTION public.app_inbound_reservar_lectura(p_tipo text, p_contrato uuid, p_documento uuid)\n    RETURNS uuid\n")
            .And.Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN")
            .And.Contain("USING ERRCODE = '42501'")
            .And.Contain("IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN")
            .And.Contain("USING ERRCODE = '25000'")
            .And.Contain("v_lector := public.app_ctx_tenant_id();")
            .And.Contain("v_usuario := public.app_ctx_usuario_id();")
            // El día del gate sale del reloj, no del inicio de la transacción (now()), que podría ser el día anterior.
            .And.Contain("v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.NotContain("now()")
            .And.NotContain("SET ROLE").And.NotContain("POLICY").And.NotContain("ALTER ").And.NotContain("UPDATE ")
            .And.NotContain("DELETE ");

        var inicio = Sql.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        var cuerpo = Sql[inicio..].TrimStart();
        cuerpo.Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
            "la guardia de FalloCerradoLecturaInbound va antes que cualquier lectura");
        cuerpo.IndexOf("ERRCODE = '42501'", StringComparison.Ordinal).Should().BeLessThan(
            cuerpo.IndexOf("app_inbound_lectura_del_contrato", StringComparison.Ordinal), "sin contexto firmado no se lee nada");
    }

    [Fact]
    public void El_tipo_es_uno_de_los_cuatro_y_solo_la_Apertura_lleva_Documento()
    {
        Sql.Should().Contain("IF p_tipo IS NULL OR p_tipo NOT IN ('Listado', 'Apertura', 'Perfiles', 'Asignaciones') THEN")
            .And.Contain("IF (p_tipo = 'Apertura') <> (p_documento IS NOT NULL) THEN");
        Regex.Matches(Sql, "ERRCODE = '22023'").Should().HaveCount(2);
    }

    [Fact]
    public void El_gate_es_el_de_X1_y_en_la_Apertura_ademas_el_alcance_del_Documento()
    {
        Sql.Should().Contain("SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);")
            // La sentencia que traza vuelve a pasar el gate con el mismo Tenant TEC, consentimiento y Centro.
            .And.Contain("WITH lec AS MATERIALIZED (")
            .And.Contain("FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l")
            .And.Contain("WHERE l.tenant_contratista = v_lec.tenant_contratista")
            .And.Contain("AND l.consentimiento_id = v_lec.consentimiento_id")
            .And.Contain("AND l.centro_id = v_lec.centro_id)")
            .And.Contain("""
                  FROM lec
                 WHERE p_tipo <> 'Apertura'
                    OR p_documento IN (SELECT public.app_inbound_documentos_del_contrato(
                                           v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id));
            """.ReplaceLineEndings("\n"));
        Regex.Matches(Sql, @"IF NOT FOUND THEN\s+RETURN NULL;").Should().HaveCount(2,
            "sin el gate, o sin fila insertada, no hay testigo");
    }

    [Fact]
    public void La_traza_reservada_lleva_la_transaccion_que_la_inserta_y_nace_sin_consumir()
    {
        Sql.Should().Contain("v_testigo := public.app_inbound_nuevo_id();")
            .And.Contain("""INSERT INTO public."AccesosLecturaInbound" """)
            .And.Contain("\"XidReserva\", \"ConsumidaEnUtc\")")
            .And.Contain("SELECT v_testigo, v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,")
            .And.Contain("v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, p_documento, p_tipo, pg_catalog.clock_timestamp(),")
            .And.Contain("pg_catalog.pg_current_xact_id(), NULL::timestamp with time zone")
            .And.Contain("RETURN v_testigo;");
        Regex.Matches(Sql, "INSERT ").Should().HaveCount(1, "la traza es la única escritura");
    }

    [Fact]
    public void Con_synchronous_commit_off_la_reserva_lo_sube_a_local_hasta_el_commit_solo_tras_insertar()
    {
        const string sube = "IF pg_catalog.current_setting('synchronous_commit') = 'off' THEN\n        PERFORM pg_catalog.set_config('synchronous_commit', 'local', true);\n    END IF;";
        Sql.Should().Contain(sube, "is_local = true dura hasta el final de la transacción; una cláusula SET de la función no llegaría al commit")
            .And.NotContain("SET synchronous_commit");
        // Solo si hubo fila: una reserva denegada no toca el ajuste de la transacción del llamante.
        Sql.IndexOf("'synchronous_commit', 'local', true", StringComparison.Ordinal).Should().BeGreaterThan(
            Sql.LastIndexOf("IF NOT FOUND THEN", StringComparison.Ordinal));
        Sql.LastIndexOf("IF NOT FOUND THEN", StringComparison.Ordinal).Should().BeGreaterThan(Sql.IndexOf("INSERT ", StringComparison.Ordinal));
    }

    [Fact]
    public void Ningun_rol_de_aplicacion_ejecuta_la_reserva_hasta_su_primer_consumidor()
    {
        Sql.Should().EndWith(
            "REVOKE ALL ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;",
            "el GRANT a cae_app_runtime llega en la PR 2 con su primer lector");
        Sql.Should().NotContain("GRANT ");
    }

    [Fact]
    public void El_Down_se_niega_con_reservas_viendo_todas_las_filas_y_despues_quita_la_funcion_y_las_columnas()
    {
        var operaciones = new AnadeReservaDeLecturaInbound().DownOperations;
        operaciones.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        var sqls = operaciones.OfType<SqlOperation>().Select(o => o.Sql).ToList();

        // Lo primero, READ COMMITTED: con una instantánea fijada antes del candado el EXISTS no vería una reserva confirmada.
        sqls[0].Should().StartWith("DO $aislamiento$\nBEGIN\n    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN\n")
            .And.Contain("USING ERRCODE = '25000';\n    END IF;\nEND\n$aislamiento$;\nLOCK TABLE public.\"AccesosLecturaInbound\" IN SHARE ROW EXCLUSIVE MODE;\nDO $migracion$\nBEGIN\n    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles")
            .And.Contain("""IF EXISTS (SELECT 1 FROM public."AccesosLecturaInbound" WHERE "XidReserva" IS NOT NULL OR "ConsumidaEnUtc" IS NOT NULL) THEN""");
        sqls[1].Should().Be(
            "DROP FUNCTION IF EXISTS public.app_inbound_reservar_lectura(text, uuid, uuid);\n" +
            "ALTER TABLE public.\"AccesosLecturaInbound\"\n" +
            "    DROP COLUMN \"ConsumidaEnUtc\",\n" +
            "    DROP COLUMN \"XidReserva\";");
    }
}
