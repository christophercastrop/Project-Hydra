using System.Text.RegularExpressions;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de <see cref="AnadeInformacionCentroConAcuse"/> sin base de datos (B-29, PR 1): lo que una revisión podría romper sin
/// ponerse en rojo en local. El comportamiento bajo <c>cae_app_runtime</c> lo prueba <c>InformacionCentroBajoRuntimeTests</c>
/// en CI, y los privilegios y el fallo cerrado, <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class InformacionCentroEsquemaTests
{
    private static readonly string[] Funciones =
    [
        "app_inbound_tec_informacion_centro",
        "app_inbound_tec_archivo_informacion_centro",
        "app_inbound_tec_acusar_informacion_centro",
    ];

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Cuerpo(string funcion)
    {
        var sql = AnadeInformacionCentroConAcuse.FuncionesTec;
        var inicio = sql.IndexOf($"FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    [Theory]
    [MemberData(nameof(NombresDeFunciones))]
    public void Falla_cerrada_sin_propietario_que_evite_la_RLS_y_sin_contexto_firmado(string funcion)
    {
        var cuerpo = Cuerpo(funcion);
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
        cuerpo.Should().Contain("USING ERRCODE = '42501'").And.Contain("v_tec := public.app_ctx_tenant_id();");
    }

    [Theory]
    [MemberData(nameof(NombresDeFunciones))]
    public void El_alcance_llama_a_la_auxiliar_de_la_lectura_efectiva_y_excluye_al_propio_Tenant(string funcion)
    {
        var cuerpo = Normalizar(Cuerpo(funcion));

        cuerpo.Should()
            .Contain(Normalizar(AnadeInformacionCentroConAcuse.AlcanceDelTenantTec))
            .And.Contain("d.\"TenantId\" <> v_tec")
            .And.Contain("v.\"Estado\" = 'Publicada'", "solo la versión vigente se lee y se acusa")
            .And.Contain("NOT d.\"EstaEliminado\"")
            .And.NotContain("ParticipacionesContratoAcceso", "la Participación se mira por la auxiliar, no con una copia que pueda divergir");
        Normalizar(AnadeInformacionCentroConAcuse.AlcanceDelTenantTec).Should().Contain(
            "public.app_inbound_tenant_contratista_del_contrato(c.\"TenantId\", c.\"Id\", v_hoy) = v_tec")
            .And.Contain("cb.\"Id\" = d.\"CentroId\" AND NOT cb.\"EstaEliminado\"",
                "un Centro dado de baja cierra las tres vías del Tenant TEC (decisión restrictiva de la coordinadora)");
    }

    [Fact]
    public void Una_version_sustituida_no_vuelve_a_publicarse()
    {
        var sql = Normalizar(AnadeInformacionCentroConAcuse.SustitucionIrreversible);

        sql.Should()
            .Contain("BEFORE UPDATE ON public.\"VersionesInformacionCentro\" FOR EACH ROW")
            .And.Contain("WHEN (OLD.\"Estado\" = 'Sustituida' AND (NEW.\"Estado\" IS DISTINCT FROM OLD.\"Estado\" "
                         + "OR NEW.\"SustituidaEnUtc\" IS DISTINCT FROM OLD.\"SustituidaEnUtc\"))")
            .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
    }

    /// <summary>
    /// Nacen sin <c>EXECUTE</c> (decisión del 2026-12-08: sin consumidor, sin EXECUTE) y lo reciben solo para
    /// <c>cae_app_runtime</c> en <see cref="ConcedeInformacionCentroTec"/>, con su consumidor (PR 2). El Down lo retira.
    /// </summary>
    [Fact]
    public void El_EXECUTE_llega_solo_al_runtime_con_su_consumidor()
    {
        var concede = new ConcedeInformacionCentroTec();
        var subida = Normalizar(concede.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Single().Sql);
        var bajada = Normalizar(concede.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Single().Sql);
        const string Firmas = "public.app_inbound_tec_informacion_centro(), public.app_inbound_tec_archivo_informacion_centro(uuid), "
            + "public.app_inbound_tec_acusar_informacion_centro(uuid, text, text)";

        subida.Trim().Should().Be($"GRANT EXECUTE ON FUNCTION {Firmas} TO cae_app_runtime;");
        bajada.Trim().Should().Be($"REVOKE EXECUTE ON FUNCTION {Firmas} FROM cae_app_runtime;");
    }

    [Fact]
    public void Nacen_sin_EXECUTE_para_ningun_rol_de_aplicacion()
    {
        var sql = Normalizar(AnadeInformacionCentroConAcuse.FuncionesTec);

        sql.Should().NotContain("GRANT ", "sin consumidor, sin EXECUTE (decisión del 2026-12-08); el GRANT llega con ConcedeInformacionCentroTec");
        sql.Should()
            .Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_informacion_centro() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_archivo_informacion_centro(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_acusar_informacion_centro(uuid, text, text) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
    }

    [Fact]
    public void La_lista_no_devuelve_la_referencia_del_archivo_y_el_acuse_toma_Tenant_y_usuario_del_contexto()
    {
        Normalizar(Cuerpo("app_inbound_tec_informacion_centro")).Should().NotContain("ArchivoUrl");

        var acusar = Normalizar(Cuerpo("app_inbound_tec_acusar_informacion_centro"));
        acusar.Should()
            .Contain("VALUES (public.app_inbound_nuevo_id(), v_tce, p_version, v_tec, public.app_ctx_usuario_id(), "
                     + "NULLIF(public.app_ctx_tenant_origen_id(), v_tec), v_modalidad,",
                "el Tenant TEC, el usuario y el Tenant de origen de un Operador CAE externo salen del contexto firmado")
            .And.Contain("FOR SHARE OF v", "no se acusa una versión que se está sustituyendo")
            .And.Contain("ON CONFLICT (\"TenantId\", \"VersionId\", \"TenantContratistaId\") DO NOTHING")
            .And.NotContain("gen_random_uuid").And.NotContain("current_setting(");
    }

    [Fact]
    public void El_runtime_solo_lee_los_acuses()
    {
        var sql = Normalizar(AnadeInformacionCentroConAcuse.PrivilegiosYRls);

        sql.Should().Contain("GRANT SELECT ON TABLE public.\"AcusesInformacionCentro\" TO cae_app_runtime;");
        Regex.Matches(sql, "GRANT [^;]*\"AcusesInformacionCentro\" TO cae_app_runtime").Should().ContainSingle(
            "el Tenant TCE no puede fabricar ni cambiar un acuse: solo lo escribe la función definer");
        foreach (var tabla in new[] { "DocumentosInformacionCentro", "VersionesInformacionCentro", "AcusesInformacionCentro" })
        {
            sql.Should().Contain($"ALTER TABLE ONLY public.\"{tabla}\" FORCE ROW LEVEL SECURITY;")
                .And.Contain($"CREATE POLICY aislamiento_tenant ON public.\"{tabla}\"");
        }
    }

    [Fact]
    public void La_longitud_del_firmante_es_la_del_dominio()
    {
        AnadeInformacionCentroConAcuse.LongitudMaximaFirmante.Should().Be(AcuseInformacionCentro.LongitudMaximaFirmante);
    }

    public static TheoryData<string> NombresDeFunciones() => new(Funciones);
}
