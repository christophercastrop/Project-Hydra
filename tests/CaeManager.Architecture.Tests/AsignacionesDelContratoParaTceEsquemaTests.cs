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
    private static string Sql => ((SqlOperation)new AnadeAsignacionesDelContratoParaTce().UpOperations.Single()).Sql;

    [Fact]
    public void La_funcion_toma_el_Tenant_TCE_del_contexto_y_el_gate_C1_a_C3_de_la_auxiliar_de_X1()
    {
        Sql.Should().StartWith("CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato(p_contrato uuid)")
            .And.Contain("LANGUAGE plpgsql STABLE SECURITY DEFINER")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN")
            .And.Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("AT TIME ZONE 'Europe/Madrid'")
            .And.Contain("FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy) l")
            .And.Contain("""ON a."TenantId" = lec.tenant_contratista AND a."TenantTceId" = v_tce""")
            .And.Contain("""AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = lec.centro_id""")
            // D2: una Rechazada sigue saliendo aunque el Tenant TEC la retire; una retirada en otro estado, no.
            .And.Contain("""WHERE (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')""")
            .And.Contain("""AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL""")
            .And.NotContain("SET ROLE").And.NotContain("POLICY").And.NotContain("ALTER ").And.NotContain("INSERT ")
            .And.NotContain("UPDATE ");

        var inicio = Sql.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Sql[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
            "la guardia de FalloCerradoLecturaInbound va antes que cualquier lectura");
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
    public void El_Down_solo_borra_la_funcion()
    {
        new AnadeAsignacionesDelContratoParaTce().DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato(uuid);");
    }
}
