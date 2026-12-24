using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El texto de la migración <see cref="AnadeContratoGeneralYLimites"/> sin base de datos. El comportamiento bajo
/// <c>cae_app_runtime</c> lo miden <c>DecisionAsignacionesTceBajoRuntimeTests</c> y
/// <c>DecisionesTenantTecCommandsBajoRuntimeTests</c> en CI.
/// </summary>
public class AnadeContratoGeneralYLimitesTests
{
    private readonly AnadeContratoGeneralYLimites _migracion = new();

    private static string Plano(string sql) => Regex.Replace(sql, @"\s+", " ");

    [Fact]
    public void La_decision_cuenta_por_subcontratista_del_contrato_y_ya_no_deja_superar_el_limite()
    {
        var sql = Plano(AnadeContratoGeneralYLimites.DecisionConLimites);

        sql.Should().Contain("IF v_supera THEN").And.NotContain("NOT COALESCE(p_superar_cupo, false)")
            .And.Contain("IF v_subcontratista IS NOT NULL THEN v_cupo := v_cupo_subcontratista; END IF;")
            .And.Contain("d.\"EmpresaContratistaId\" IS NOT DISTINCT FROM v_subcontratista")
            .And.Contain("pa.\"ParticipacionPadreId\" IS NOT NULL", "la subcontratista es la que el Tenant TCE tiene en el contrato")
            .And.Contain("p_superar_cupo boolean", "la firma no cambia: la ranura anterior la sigue llamando");
        sql.IndexOf("FOR NO KEY UPDATE;", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(sql.IndexOf("INTO v_subcontratista", StringComparison.Ordinal), "se cuenta con el contrato bloqueado");
    }

    [Fact]
    public void La_funcion_nueva_solo_la_ejecuta_el_runtime_con_contexto_firmado()
    {
        const string firma = "app_inbound_tec_limites_superados(uuid, uuid[])";
        var nombre = firma[..firma.IndexOf('(')];
        var sql = _migracion.UpOperations.OfType<SqlOperation>()
            .Single(o => o.Sql.StartsWith($"CREATE FUNCTION public.{nombre}(", StringComparison.Ordinal)).Sql;

        sql.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("rolbypassrls").And.Contain("app_ctx_valido()").And.Contain("ERRCODE = '42501'")
            .And.Contain($"REVOKE ALL ON FUNCTION public.{firma} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT EXECUTE ON FUNCTION public.{firma} TO cae_app_runtime;");
        _migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Contain($"DROP FUNCTION public.{firma};");
    }

    [Fact]
    public void Down_se_para_antes_de_perder_datos_y_repone_la_decision_anterior()
    {
        var sql = _migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).ToArray();

        _migracion.DownOperations[0].Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(AnadeContratoGeneralYLimites.SinDatosNuevos);
        sql.Should().Contain(AcotaDecisionesYRequerimientosInbound.DecisionAcotada);
    }
}