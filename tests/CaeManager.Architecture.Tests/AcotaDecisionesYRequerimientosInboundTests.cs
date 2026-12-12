using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El texto de la migración <see cref="AcotaDecisionesYRequerimientosInbound"/> (A-6 y C-1, 2026-12-12) sin base de datos.
/// Lo que hacen las funciones bajo <c>cae_app_runtime</c> lo miden <c>DecisionAsignacionesTceBajoRuntimeTests</c> y
/// <c>RequerimientosTecPorCapasBajoRuntimeTests</c>, solo en CI.
/// </summary>
public class AcotaDecisionesYRequerimientosInboundTests
{
    private readonly AcotaDecisionesYRequerimientosInbound _migracion = new();

    private string Funcion(string nombre) => Regex.Replace(
        _migracion.UpOperations.Cast<SqlOperation>().Single(o => o.Sql.StartsWith(
            $"CREATE OR REPLACE FUNCTION public.{nombre}(", StringComparison.Ordinal)).Sql, @"\s+", " ");

    private static void ExigirEnOrden(string sql, params string[] fragmentos)
    {
        var inicio = 0;
        foreach (var fragmento in fragmentos)
        {
            var posicion = sql.IndexOf(fragmento, inicio, StringComparison.Ordinal);
            posicion.Should().BeGreaterThanOrEqualTo(inicio, $"se esperaba «{fragmento}» desde la posición {inicio}");
            inicio = posicion + fragmento.Length;
        }
    }

    [Fact]
    public void Solo_confirmar_una_asignacion_nueva_exige_contrato_sin_cierre_Participacion_Activa_y_par_no_rechazado()
    {
        var sql = Funcion("app_inbound_tce_decidir_asignacion");
        ExigirEnOrden(sql, "FOR NO KEY UPDATE;", "FOR UPDATE;", "FOR SHARE;", "RETURN 'SinCambios';",
            "IF p_confirmar THEN PERFORM 1 FROM", "FOR SHARE OF pa;", "IF NOT FOUND OR EXISTS (",
            "RETURN 'NoEncontrada'; END IF; END IF; IF p_confirmar AND v_cupo IS NOT NULL THEN",
            "UPDATE public.\"AsignacionesTrabajadorContratoAcceso\"");
        sql.Should().Contain("pa.\"TenantId\" = c.\"TenantId\" AND pa.\"ContratoAccesoId\" = c.\"Id\"")
            .And.Contain("c.\"TenantId\" = v_tce AND c.\"Id\" = p_contrato")
            .And.Contain("c.\"Estado\" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') AND c.\"FechaCierreReal\" IS NULL")
            .And.NotContain("NOT IN ('Cancelado'")
            .And.Contain("pa.\"TenantContratistaId\" = v_tec AND NOT pa.\"EstaEliminado\" AND pa.\"Estado\" = 'Activa'")
            .And.Contain("cf.\"TenantId\" = v_tec AND cf.\"TenantTceId\" = v_tce AND cf.\"Estado\" = 'Rechazado' AND cf.\"SustituidaEnUtc\" IS NULL");
    }

    [Fact]
    public void El_No_aplica_solo_incluye_al_Trabajador_vivo_asignado_a_ese_contrato_y_Centro()
    {
        var sql = Funcion("app_inbound_tec_requerimientos");
        ExigirEnOrden(sql, "array_agg(DISTINCT e.\"SujetoId\"", "NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL",
            "AND EXISTS (SELECT 1 FROM public.\"AsignacionesTrabajadorContratoAcceso\" a",
            "a.\"TenantId\" = v_tec AND a.\"TenantTceId\" = c.\"TenantId\"",
            "a.\"ContratoAccesoId\" = c.\"Id\" AND a.\"CentroId\" = c.\"CentroId\"",
            "a.\"TrabajadorId\" = e.\"SujetoId\" AND a.\"RetiradaEnUtc\" IS NULL",
            "a.\"Estado\" IN ('PendienteDeConfirmar', 'Confirmada'))", "e.\"VigenteDesde\" <= v_hoy");
    }

    [Fact]
    public void Se_conservan_propietarios_y_privilegios_y_Down_repone_los_dos_cuerpos_exactos()
    {
        _migracion.UpOperations.Should().HaveCount(2);
        _migracion.DownOperations.Should().HaveCount(2);
        foreach (var operacion in _migracion.UpOperations.Concat(_migracion.DownOperations).Cast<SqlOperation>())
        {
            operacion.Sql.Should().StartWith("CREATE OR REPLACE FUNCTION public.").And.EndWith("$$;")
                .And.Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
                .And.NotContain("DROP FUNCTION").And.NotContain("ALTER FUNCTION").And.NotContain("GRANT ").And.NotContain("REVOKE ");
        }

        var anterior = AnadeLecturaPerfilesDelContratoInbound.RequerimientosTecSinTrabajadoresRetirados;
        var inicio = anterior.IndexOf("CREATE FUNCTION public.", StringComparison.Ordinal);
        var fin = anterior.IndexOf("$$;", inicio, StringComparison.Ordinal) + 3;
        _migracion.DownOperations.Cast<SqlOperation>().Select(o => o.Sql).Should().Equal(
            "CREATE OR REPLACE " + anterior[(inicio + "CREATE ".Length)..fin],
            EndureceFuncionesDefinerInbound.DecisionEndurecida);
    }
}
