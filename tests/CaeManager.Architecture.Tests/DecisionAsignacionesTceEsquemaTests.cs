using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Asignaciones confirmables, PR 2 (<c>AnadeDecisionAsignacionesTce</c>), sin base de datos: el texto de la migración que una
/// revisión podría romper sin ponerla en rojo en local. Qué hacen las dos funciones bajo <c>cae_app_runtime</c> (el Tenant TCE
/// decide, otro no, el Tenant TEC no se autoconfirma, el cupo bajo concurrencia, C4) lo mide la integración, solo en CI
/// (<c>DecisionAsignacionesTceBajoRuntimeTests</c>).
/// </summary>
public class DecisionAsignacionesTceEsquemaTests
{
    private static string Up => string.Join("\n", new AnadeDecisionAsignacionesTce().UpOperations.OfType<SqlOperation>().Select(o => o.Sql));

    private static string Down => string.Join("\n", new AnadeDecisionAsignacionesTce().DownOperations.OfType<SqlOperation>().Select(o => o.Sql));

    private static string Funcion(string cabecera)
    {
        var inicio = Up.IndexOf(cabecera, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, cabecera);
        return Regex.Replace(Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)], @"\s+", " ");
    }

    private static string Decidir =>
        Funcion("CREATE FUNCTION public.app_inbound_tce_decidir_asignacion(p_contrato uuid, p_asignacion uuid, p_confirmar boolean, p_superar_cupo boolean)");

    private static string Cupo => Funcion("CREATE FUNCTION public.app_inbound_tec_cupo_contrato(p_contrato uuid)");

    [Fact]
    public void Es_aditiva_y_solo_el_runtime_ejecuta_las_dos_funciones()
    {
        Up.Should().NotContain("CREATE OR REPLACE").And.NotContain("ALTER TABLE").And.NotContain("CREATE POLICY")
            .And.NotContain("asignacion_trabajador_contrato_inmutable").And.NotContain("app_inbound_tec_contratos_vinculados");
        Up.Should()
            .Contain("REVOKE ALL ON FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean) TO cae_app_runtime;")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_cupo_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_cupo_contrato(uuid) TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().HaveCount(2, "el runtime solo ejecuta las dos funciones: ni tablas ni columnas");
        Down.Should().Contain("DROP FUNCTION public.app_inbound_tec_cupo_contrato(uuid);")
            .And.Contain("DROP FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean);");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Las_dos_son_DEFINER_con_search_path_fijo_y_fallan_cerradas(bool decidir)
    {
        var funcion = decidir ? Decidir : Cupo;

        funcion.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)")
            // El mensaje común que fija LecturaInboundBajoRuntimeTests.Sin_propietario_que_evita_rls_la_lectura_falla_cerrada (CI).
            .And.Contain("no evita la RLS").And.Contain("Tenant propietario")
            .And.Contain("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN")
            .And.Contain("USING ERRCODE = '42501'");
    }

    [Fact]
    public void Decidir_toma_el_Tenant_TCE_del_contexto_bloquea_el_contrato_y_exige_que_la_asignacion_sea_suya()
    {
        Decidir.Should()
            .Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("WHERE pc.\"TenantId\" = v_tce AND pc.\"Linea\" = 'Inbound'")
            .And.Contain("current_setting('transaction_isolation') <> 'read committed'")
            .And.Contain("WHERE c.\"Id\" = p_contrato AND c.\"TenantId\" = v_tce AND NOT c.\"EstaEliminado\" FOR NO KEY UPDATE;")
            .And.Contain("IF NOT FOUND OR v_tec IS NULL OR v_tec = v_tce THEN RETURN 'NoEncontrada';")
            .And.Contain("WHERE a.\"Id\" = p_asignacion AND a.\"TenantId\" = v_tec AND a.\"TenantTceId\" = v_tce AND a.\"ContratoAccesoId\" = p_contrato AND a.\"CentroId\" = v_centro FOR UPDATE;");
        Decidir.IndexOf("FOR NO KEY UPDATE;", StringComparison.Ordinal).Should().BeGreaterThan(-1)
            .And.BeLessThan(Decidir.IndexOf("pg_catalog.count(*)", StringComparison.Ordinal), "el contrato se bloquea antes de contar el cupo");
        Regex.Matches(Decidir, "FOR NO KEY UPDATE").Should().ContainSingle(
            "solo el contrato: NO KEY no choca con el FOR KEY SHARE de las claves foráneas que lo nombran");
    }

    [Fact]
    public void Decidir_no_decide_una_retirada_es_idempotente_no_reabre_una_rechazada_y_solo_supera_el_cupo_con_confirmacion()
    {
        Decidir.Should()
            .Contain("IF v_retirada IS NOT NULL THEN RETURN 'Retirada';")
            .And.Contain("IF v_estado = (CASE WHEN p_confirmar THEN 'Confirmada' ELSE 'Rechazada' END) THEN RETURN 'SinCambios';")
            .And.Contain("IF p_confirmar AND v_estado = 'Rechazada' THEN RETURN 'YaRechazada';")
            .And.Contain("v_supera := v_confirmadas >= v_cupo;")
            .And.Contain("IF v_supera AND NOT COALESCE(p_superar_cupo, false) THEN RETURN 'SuperaCupo';")
            .And.Contain("\"DecididaEnUtc\" = pg_catalog.clock_timestamp()");
        Decidir.IndexOf("'SinCambios'", StringComparison.Ordinal).Should()
            .BeLessThan(Decidir.IndexOf("UPDATE public.\"AsignacionesTrabajadorContratoAcceso\"", StringComparison.Ordinal),
                "una decisión repetida no escribe ni se vuelve a fechar");
    }

    [Fact]
    public void El_cupo_cuenta_lo_mismo_en_las_dos_funciones_que_el_recuento_C4()
    {
        const string criterio = "a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada' AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL";

        Decidir.Should().Contain(criterio);
        Cupo.Should().Contain(criterio)
            .And.Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("AND c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND NOT c.\"EstaEliminado\"")
            .And.Contain("WHERE a.\"TenantId\" = v_tec AND a.\"TenantTceId\" = c.\"TenantId\" AND a.\"ContratoAccesoId\" = c.\"Id\" AND a.\"CentroId\" = c.\"CentroId\"");
    }
}
