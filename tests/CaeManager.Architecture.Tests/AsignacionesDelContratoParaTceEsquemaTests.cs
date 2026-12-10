using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura de las asignaciones de un contrato para el Tenant TCE (<c>app_inbound_tce_asignaciones_del_contrato</c>): el texto
/// que la migración crea. Lo que hace de verdad bajo el runtime lo prueba AsignacionesDelContratoTceBajoRuntimeTests (CI).
/// </summary>
public class AsignacionesDelContratoParaTceEsquemaTests
{
    private const string Check = "CK_AccesosLecturaInbound_DocumentoSegunTipo";

    private static string Sql => new AnadeAsignacionesDelContratoParaTce().UpOperations.OfType<SqlOperation>().Single().Sql;

    [Fact]
    public void La_funcion_toma_el_Tenant_TCE_del_contexto_y_el_gate_C1_a_C3_de_la_auxiliar_de_X1()
    {
        Sql.Should().StartWith("CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato(p_contrato uuid)")
            .And.Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN")
            .And.Contain("IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN")
            .And.Contain("USING ERRCODE = '25000'")
            .And.Contain("v_tce := public.app_ctx_tenant_id();")
            // El día del gate sale del reloj, no del inicio de la transacción (now()), que podría ser el día anterior.
            .And.Contain("v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.NotContain("pg_catalog.now()")
            .And.Contain("SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy);")
            // La sentencia que lee y traza vuelve a pasar el gate con el mismo Tenant TEC, consentimiento y Centro.
            .And.Contain("FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy) l")
            .And.Contain("AND l.consentimiento_id = v_lec.consentimiento_id")
            .And.Contain("""WHERE a."TenantId" = v_lec.tenant_contratista AND a."TenantTceId" = v_tce""")
            .And.Contain("""AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_lec.centro_id""")
            .And.Contain("AND EXISTS (SELECT 1 FROM lec)")
            // D2: una Rechazada sigue saliendo aunque el Tenant TEC la retire; una retirada en otro estado, no.
            .And.Contain("""AND (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')""")
            .And.Contain("""AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL""")
            .And.NotContain("SET ROLE").And.NotContain("POLICY").And.NotContain("ALTER ").And.NotContain("UPDATE ")
            .And.NotContain("DELETE ");

        var inicio = Sql.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Sql[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
            "la guardia de FalloCerradoLecturaInbound va antes que cualquier lectura");
    }

    [Fact]
    public void Cada_lectura_que_el_gate_da_deja_una_traza_Asignaciones_en_el_Tenant_TEC()
    {
        Sql.Should().Contain("WITH lec AS MATERIALIZED (")
            .And.Contain("""INSERT INTO public."AccesosLecturaInbound" """)
            .And.Contain("SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,")
            .And.Contain("v_tce, NULLIF(public.app_ctx_tenant_origen_id(), v_tce), v_usuario, NULL::uuid, 'Asignaciones', pg_catalog.clock_timestamp()")
            .And.Contain("v_usuario := public.app_ctx_usuario_id();");
        System.Text.RegularExpressions.Regex.Matches(Sql, "INSERT ").Should().HaveCount(1, "la traza es la única escritura");
    }

    [Fact]
    public void El_DNI_solo_sale_de_una_asignacion_Confirmada_y_ningun_rol_salvo_el_runtime_la_ejecuta()
    {
        Sql.Should().Contain("""RETURNS TABLE("AsignacionId" uuid, "TrabajadorId" uuid, "Nombre" text, "Apellidos" text, "Dni" text, "Estado" text,""")
            .And.Contain("""CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END""")
            .And.NotContain("AsignadaPorUsuarioId").And.NotContain("RetiradaPorUsuarioId")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) TO cae_app_runtime;")
            .And.NotContain("GRANT EXECUTE ON FUNCTION public.app_inbound_lectura_del_contrato");
        System.Text.RegularExpressions.Regex.Matches(Sql, @"t\.""Dni""").Should().HaveCount(1, "el DNI solo aparece dentro del CASE");
    }

    [Fact]
    public void El_Up_solo_amplia_el_CHECK_de_tipo_con_Asignaciones_antes_de_crear_la_funcion()
    {
        var operaciones = new AnadeAsignacionesDelContratoParaTce().UpOperations;
        operaciones.Select(o => o.GetType()).Should().Equal(
            typeof(DropCheckConstraintOperation), typeof(AddCheckConstraintOperation), typeof(SqlOperation));
        operaciones.OfType<DropCheckConstraintOperation>().Single().Should().Match<DropCheckConstraintOperation>(
            o => o.Table == "AccesosLecturaInbound" && o.Name == Check);
        var nuevo = operaciones.OfType<AddCheckConstraintOperation>().Single();
        (nuevo.Table, nuevo.Name, nuevo.Sql).Should().Be(("AccesosLecturaInbound", Check,
            """("Tipo" IN ('Listado', 'Perfiles', 'Asignaciones') AND "DocumentoId" IS NULL) OR ("Tipo" = 'Apertura' AND "DocumentoId" IS NOT NULL)"""));
    }

    [Fact]
    public void El_Down_borra_la_funcion_y_devuelve_el_CHECK_anterior()
    {
        var operaciones = new AnadeAsignacionesDelContratoParaTce().DownOperations;
        operaciones.Select(o => o.GetType()).Should().Equal(
            typeof(SqlOperation), typeof(DropCheckConstraintOperation), typeof(AddCheckConstraintOperation));
        operaciones.OfType<SqlOperation>().Single().Sql.Should().Be(
            "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato(uuid);");
        var anterior = operaciones.OfType<AddCheckConstraintOperation>().Single();
        (anterior.Table, anterior.Name, anterior.Sql).Should().Be(("AccesosLecturaInbound", Check,
            """("Tipo" IN ('Listado', 'Perfiles') AND "DocumentoId" IS NULL) OR ("Tipo" = 'Apertura' AND "DocumentoId" IS NOT NULL)"""));
    }
}
