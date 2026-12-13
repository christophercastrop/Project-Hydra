using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de <see cref="AnadeParticipacionVigenteContratosTec"/> sin base de datos (hallazgo 11 de la auditoría de
/// corrección): lo que una revisión podría romper sin ponerla en rojo en local. El comportamiento bajo
/// <c>cae_app_runtime</c> lo prueba <c>AsignacionYCorteLecturaInboundBajoRuntimeTests</c> en CI, y los privilegios y el fallo
/// cerrado, <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class ParticipacionVigenteContratosTecEsquemaTests
{
    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Funcion => AnadeParticipacionVigenteContratosTec.FuncionParticipacionVigente;

    private static string Cuerpo(string sql, string funcion)
    {
        var inicio = sql.IndexOf($"FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    private static string Where(string cuerpo)
    {
        var normalizado = Normalizar(cuerpo);
        var desde = normalizado.IndexOf("FROM public.\"ContratosAcceso\" c", StringComparison.Ordinal);
        desde.Should().BeGreaterThan(-1);
        var inicio = normalizado.IndexOf("WHERE ", desde, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        return normalizado[inicio..normalizado.IndexOf(" ORDER BY ", inicio, StringComparison.Ordinal)];
    }

    [Fact]
    public void Falla_cerrada_sin_propietario_que_evite_la_RLS_y_sin_contexto_firmado_y_solo_la_ejecuta_el_runtime()
    {
        var cuerpo = Cuerpo(Funcion, "app_inbound_tec_participacion_vigente");
        var inicio = cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;

        cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("VOLATILE").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        Regex.Matches(cuerpo, @"\bBEGIN\b").Should().ContainSingle("un solo BEGIN, el que busca FalloCerradoLecturaInbound");
        var guardia = cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = cuerpo.IndexOf(
            "IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN",
            StringComparison.Ordinal);
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);
        cuerpo.Should().Contain("USING ERRCODE = '42501'");

        var normalizado = Normalizar(Funcion);
        normalizado.Should()
            .Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_participacion_vigente() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_participacion_vigente() TO cae_app_runtime;");
        Regex.Matches(Funcion, "GRANT ").Should().ContainSingle("solo se expone la función nueva, y solo al runtime");
    }

    [Fact]
    public void La_vigencia_usa_la_columna_de_compatibilidad_y_la_lista_exige_Participacion_visible_con_los_demas_filtros_comunes()
    {
        var cuerpo = Cuerpo(Funcion, "app_inbound_tec_participacion_vigente");
        var migracion = new ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec();
        var vinculados = Cuerpo(migracion.UpOperations.OfType<SqlOperation>().First().Sql, "app_inbound_tec_contratos_vinculados");

        var compatibilidad = Where(cuerpo);
        compatibilidad.Should().StartWith("WHERE c.\"TenantContratistaId\" = v_tec AND ");
        Where(vinculados).Should().Be(compatibilidad.Replace(LecturaInboundPorParticipacion.FiltroPorContrato,
            Normalizar(LecturaInboundPorParticipacion.ParticipacionVisibleDelTenantTec), StringComparison.Ordinal),
            "solo cambia el vínculo del Tenant TEC, se conservan los filtros de otro Tenant, baja y línea Inbound");
        Normalizar(cuerpo).Should()
            .Contain("RETURNS TABLE(\"ContratoAccesoId\" uuid, \"ParticipacionVigente\" boolean)")
            .And.Contain("v_tec := public.app_ctx_tenant_id();")
            .And.NotContainAny(["\"Trabajadores\"", "\"Documentos\"", "\"Empresas\""]);
    }

    [Fact]
    public void Llama_a_la_auxiliar_de_la_lectura_efectiva_y_no_copia_el_predicado_de_la_Participacion()
    {
        var cuerpo = Normalizar(Cuerpo(Funcion, "app_inbound_tec_participacion_vigente"));

        cuerpo.Should()
            .Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;", "el mismo día de negocio que las lecturas vecinas")
            .And.Contain("COALESCE(public.app_inbound_tenant_contratista_del_contrato(c.\"TenantId\", c.\"Id\", v_hoy) = v_tec, false)",
                "el predicado es el de la lectura del Tenant TCE, por construcción; NULL (sin Participación o con dos Tenants TEC) es false")
            .And.NotContain("ParticipacionesContratoAcceso", "la Participación se mira por la auxiliar, no con una copia que pueda divergir");
    }

    [Fact]
    public void Es_aditiva_y_el_Down_solo_borra_la_funcion()
    {
        var migracion = new AnadeParticipacionVigenteContratosTec();

        migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(Funcion);
        Funcion.Should().StartWith("CREATE FUNCTION ", "una función nueva, no un CREATE OR REPLACE de una existente");
        migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be("DROP FUNCTION public.app_inbound_tec_participacion_vigente();");
        Funcion.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
    }
}
