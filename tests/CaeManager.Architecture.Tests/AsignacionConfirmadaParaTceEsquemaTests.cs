using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class AsignacionConfirmadaParaTceEsquemaTests
{
    [Fact]
    public void La_lectura_solo_expone_las_tres_coordenadas_del_contrato_del_Tenant_TCE_firmado()
    {
        var operaciones = new AnadeAsignacionConfirmadaParaTce().UpOperations;
        operaciones.Should().AllBeOfType<SqlOperation>().And.HaveCount(2);
        var sql = ((SqlOperation)operaciones[0]).Sql;
        sql.Should().Contain("""RETURNS TABLE("TrabajadorId" uuid, "ContratoAccesoId" uuid, "CentroId" uuid)""")
            .And.Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN")
            .And.Contain("v_tce := public.app_ctx_tenant_id();")
            .And.Contain("""WHERE c."TenantId" = v_tce""")
            .And.Contain("""AT TIME ZONE 'Europe/Madrid'""")
            .And.Contain("""app_inbound_trabajadores_del_contrato(v_tec, v_tce, c."Id", c."CentroId")""")
            // Contrato de acceso en curso, participación vigente del Tenant TEC y línea Inbound vigente del Tenant TCE: sin
            // ellas, el doble de Application no las modela y la emisión de la credencial dependería solo de la asignación.
            .And.Contain("""AND NOT c."EstaEliminado" """.TrimEnd())
            .And.Contain("""AND c."Estado" IN ('Activo', 'Finalizado')""")
            .And.Contain("""AND c."FechaInicio" <= v_hoy""")
            .And.Contain("""AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")""")
            .And.Contain("""AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")""")
            .And.Contain("AND " + LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)
            .And.Contain("""WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'""")
            .And.Contain("""AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado" """.TrimEnd())
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid) TO cae_app_runtime;")
            .And.NotContain("GRANT EXECUTE ON FUNCTION public.app_inbound_trabajadores_del_contrato");
    }

    [Fact]
    public void El_QR_filtra_por_asignacion_del_mismo_contrato_antes_de_agrupar_y_el_Down_restaura_la_funcion()
    {
        var migracion = new AnadeAsignacionConfirmadaParaTce();
        var sql = migracion.UpOperations.OfType<SqlOperation>().Last().Sql;
        var anterior = EndureceFuncionesDefinerInbound.CredencialesEndurecida;
        var filtro = sql.IndexOf(
            """app_inbound_trabajadores_del_contrato(v_tec, c."TenantId", c."Id", c."CentroId")""", StringComparison.Ordinal);
        filtro.Should().BeGreaterThan(sql.IndexOf("RETURN QUERY", StringComparison.Ordinal))
            .And.BeLessThan(sql.IndexOf("GROUP BY", StringComparison.Ordinal));
        sql[..sql.IndexOf("AS $$", StringComparison.Ordinal)].Should().Be(anterior[..anterior.IndexOf("AS $$", StringComparison.Ordinal)]);

        migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(
            anterior, "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid);");
    }
}
