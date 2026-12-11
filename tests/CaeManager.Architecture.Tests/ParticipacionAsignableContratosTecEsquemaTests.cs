using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de <see cref="AnadeParticipacionAsignableContratosTec"/> sin base de datos (revisión Codex de la PR #483, hallazgo 1).
/// El comportamiento bajo <c>cae_app_runtime</c> lo prueba <c>DecisionesTenantTecCommandsBajoRuntimeTests</c> en CI, y los
/// privilegios y el fallo cerrado, <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class ParticipacionAsignableContratosTecEsquemaTests
{
    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Funcion => AnadeParticipacionAsignableContratosTec.FuncionParticipacionAsignable;

    private static string Cuerpo(string sql, string funcion)
    {
        var inicio = sql.IndexOf($"FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Fact]
    public void Falla_cerrada_sin_propietario_que_evite_la_RLS_y_sin_contexto_firmado_y_solo_la_ejecuta_el_runtime()
    {
        var cuerpo = Cuerpo(Funcion, "app_inbound_tec_participacion_asignable");
        var inicio = cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;

        cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        Regex.Matches(cuerpo, @"\bBEGIN\b").Should().ContainSingle("un solo BEGIN, el que busca FalloCerradoLecturaInbound");
        cuerpo.Should().Contain("USING ERRCODE = '42501'").And.Contain("v_tec := public.app_ctx_tenant_id();");

        var normalizado = Normalizar(Funcion);
        normalizado.Should()
            .Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_participacion_asignable(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_participacion_asignable(uuid) TO cae_app_runtime;");
        Regex.Matches(Funcion, "GRANT ").Should().ContainSingle("solo se expone la función nueva, y solo al runtime");
    }

    [Fact]
    public void Exige_Participacion_Activa_del_Tenant_TEC_y_contrato_no_terminal_sin_mirar_fechas_y_solo_devuelve_el_id()
    {
        var cuerpo = Normalizar(Cuerpo(Funcion, "app_inbound_tec_participacion_asignable"));

        cuerpo.Should()
            .Contain("RETURNS TABLE(\"ContratoAccesoId\" uuid)")
            .And.Contain("c.\"Estado\" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')")
            .And.Contain("c.\"FechaCierreReal\" IS NULL")
            .And.Contain("pa.\"TenantContratistaId\" = v_tec")
            .And.Contain("pa.\"Estado\" = 'Activa'")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND NOT c.\"EstaEliminado\"")
            .And.Contain("AND NOT pa.\"EstaEliminado\"")
            .And.Contain("pc.\"Linea\" = 'Inbound'")
            .And.NotContainAny(["\"FechaInicio\" <=", "\"FechaAlta\" <=", "v_hoy"], "no exige que el contrato ni la Participación hayan empezado")
            .And.NotContainAny(["\"Trabajadores\"", "\"Documentos\"", "\"Empresas\""]);
    }

    [Fact]
    public void Bloquea_con_FOR_SHARE_solo_el_contrato_pedido_y_sus_Participaciones_en_el_mismo_statement_que_lee()
    {
        var cuerpo = Normalizar(Cuerpo(Funcion, "app_inbound_tec_participacion_asignable"));
        var lectura = cuerpo.IndexOf("RETURN QUERY SELECT DISTINCT s.\"Id\" FROM (SELECT c.\"Id\" FROM public.\"ContratosAcceso\" c JOIN public.\"ParticipacionesContratoAcceso\" pa", StringComparison.Ordinal);
        var filtro = cuerpo.IndexOf("AND c.\"Id\" = p_contrato", StringComparison.Ordinal);
        var bloqueo = cuerpo.IndexOf("FOR SHARE OF c, pa) s;", StringComparison.Ordinal);

        cuerpo.Should().Contain("FUNCTION public.app_inbound_tec_participacion_asignable(p_contrato uuid)")
            .And.Contain("VOLATILE", "una función que bloquea filas no puede ser STABLE")
            .And.NotContain("PERFORM 1", "bloquear y leer en statements distintos deja una ventana entre los dos")
            .And.NotContain("v_tec := p_contrato", "el id solo filtra: el Tenant TEC sale del contexto");
        lectura.Should().BeGreaterThan(cuerpo.IndexOf("v_tec := public.app_ctx_tenant_id();", StringComparison.Ordinal));
        filtro.Should().BeGreaterThan(lectura, "solo el contrato pedido, no todos los del Tenant TEC");
        bloqueo.Should().BeGreaterThan(filtro, "el FOR SHARE va en la misma subconsulta que lee");
        Regex.Matches(cuerpo, "FOR SHARE").Should().ContainSingle();
    }
    [Fact]
    public void Serializa_las_asignaciones_del_mismo_contrato_con_un_candado_propio_y_solo_si_el_contrato_es_del_Tenant_TEC()
    {
        var cuerpo = Normalizar(Cuerpo(Funcion, "app_inbound_tec_participacion_asignable"));
        const string candado = "PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('inbound.asignacion:' || p_contrato::text, 0));";
        var comprobacion = cuerpo.IndexOf(
            "IF EXISTS (SELECT 1 FROM public.\"ContratosAcceso\" c WHERE c.\"Id\" = p_contrato AND c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND NOT c.\"EstaEliminado\") THEN " + candado + " END IF;",
            StringComparison.Ordinal);

        comprobacion.Should().BeGreaterThan(cuerpo.IndexOf("v_tec := public.app_ctx_tenant_id();", StringComparison.Ordinal),
            "solo tras validar que el contrato es del Tenant TEC del contexto: un id ajeno no bloquea a nadie");
        cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal).Should().BeGreaterThan(comprobacion, "el candado va antes de leer");
        Regex.Matches(cuerpo, "advisory").Should().ContainSingle("un solo candado, de transacción");
    }

    [Fact]
    public void Es_aditiva_y_el_Down_solo_borra_la_funcion()
    {
        var migracion = new AnadeParticipacionAsignableContratosTec();

        migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(Funcion);
        Funcion.Should().StartWith("CREATE FUNCTION ", "una función nueva, no un CREATE OR REPLACE de una existente");
        migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be("DROP FUNCTION public.app_inbound_tec_participacion_asignable(uuid);");
    }
}
