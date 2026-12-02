using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración B-09a2 (CA-22, D-5) sin base de datos: lo que una revisión podría romper sin ponerla en rojo en
/// local. El comportamiento bajo <c>cae_app_runtime</c> (C1 a C4, revocaciones, contrato Pendiente o Rechazado, Trabajador sin
/// asignar, funciones del Tenant TEC) lo prueba <c>AsignacionYCorteLecturaInboundBajoRuntimeTests</c> en CI, y los
/// privilegios y el fallo cerrado de cada función, <c>LecturaInboundBajoRuntimeTests</c>.
/// </summary>
public class AsignacionYCorteLecturaEsquemaTests
{
    private static readonly string[] Publicas =
    [
        "app_inbound_autorizacion_del_contrato",
        "app_inbound_documentos_autorizados",
        "app_inbound_archivo_autorizado",
        "app_inbound_tec_contratos_vinculados",
        "app_inbound_tec_decidir_contrato",
    ];

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Cuerpo(string sql, string funcion)
    {
        var inicio = sql.IndexOf($"FUNCTION public.{funcion}(", StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"la migración define {funcion}");
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    private static string TodoElUp => string.Join("\n", AnadeAsignacionYCorteLecturaInbound.TablaAsignaciones,
        AnadeAsignacionYCorteLecturaInbound.CorteLectura, AnadeAsignacionYCorteLecturaInbound.FuncionesTec);

    [Fact]
    public void La_tabla_de_asignaciones_es_del_Tenant_TEC_con_RLS_forzada_y_el_runtime_solo_escribe_la_retirada()
    {
        const string t = "public.\"AsignacionesTrabajadorContratoAcceso\"";
        var normalizado = Normalizar(AnadeAsignacionYCorteLecturaInbound.TablaAsignaciones);

        normalizado.Should().Contain($"ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {t} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {t} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {t} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT, INSERT ON TABLE {t} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"RetiradaPorUsuarioId\", \"RetiradaEnUtc\") ON TABLE {t} TO cae_app_runtime;")
            .And.Contain($"GRANT SELECT ON TABLE {t} TO cae_app_soporte;")
            .And.Contain($"CREATE TRIGGER \"TR_AsignacionesTrabajadorContrato_Inmutable\" BEFORE INSERT OR UPDATE ON {t}");
        Regex.Matches(normalizado, @"CREATE POLICY \w+ ON").Should().ContainSingle("ninguna política deja ver la fila al Tenant TCE");
        Regex.Matches(Normalizar(TodoElUp), @"GRANT [^;]*DELETE").Should().BeEmpty("una asignación se retira, no se borra");
        Regex.Matches(Normalizar(TodoElUp), @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
    }

    [Fact]
    public void Las_dos_auxiliares_no_son_SECURITY_DEFINER_y_nadie_salvo_el_propietario_las_ejecuta()
    {
        foreach (var auxiliar in new[] { "app_inbound_lectura_del_contrato", "app_inbound_documentos_del_contrato" })
        {
            Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, auxiliar).Should().NotContain("SECURITY DEFINER")
                .And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
            Normalizar(AnadeAsignacionYCorteLecturaInbound.CorteLectura).Should()
                .MatchRegex($@"REVOKE ALL ON FUNCTION public\.{auxiliar}\([^)]*\) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
            Normalizar(TodoElUp).Should().NotMatchRegex($@"GRANT EXECUTE ON FUNCTION public\.{auxiliar}\(");
        }
    }

    [Fact]
    public void La_lectura_del_contrato_exige_gate_D10_consentimiento_confirmacion_y_ninguna_revocacion_del_par()
    {
        var cuerpo = Normalizar(Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, "app_inbound_lectura_del_contrato"));

        cuerpo.Should().Contain("WHERE c.\"TenantId\" = p_lector AND c.\"Id\" = p_contrato")
            .And.Contain("c.\"TenantContratistaId\" = public.app_inbound_tenant_contratista_del_contrato(p_lector, p_contrato, p_hoy)")
            .And.Contain("co.\"TenantId\" = c.\"TenantContratistaId\" AND co.\"RevocadoEnUtc\" IS NULL")
            .And.Contain("AND EXISTS (SELECT 1 FROM public.\"ConfirmacionesTenantTce\" cf " +
                         "WHERE cf.\"TenantId\" = c.\"TenantContratistaId\" AND cf.\"TenantTceId\" = p_lector " +
                         "AND cf.\"Estado\" = 'Confirmado' AND cf.\"SustituidaEnUtc\" IS NULL)")
            .And.Contain("AND NOT EXISTS (SELECT 1 FROM public.\"RevocacionesLecturaTenantTce\" r " +
                         "WHERE r.\"TenantId\" = c.\"TenantContratistaId\" AND r.\"TenantTceId\" = p_lector " +
                         "AND r.\"RestablecidaEnUtc\" IS NULL)");
    }

    [Fact]
    public void Un_Documento_de_Trabajador_solo_entra_con_su_asignacion_vigente_al_lector_al_contrato_y_al_Centro()
    {
        var cuerpo = Normalizar(Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, "app_inbound_documentos_del_contrato"));

        cuerpo.Should().Contain("FROM public.\"AsignacionesTrabajadorContratoAcceso\" a")
            .And.Contain("WHERE a.\"TenantId\" = p_tenant AND a.\"TenantTceId\" = p_lector " +
                         "AND a.\"ContratoAccesoId\" = p_contrato AND a.\"CentroId\" = p_centro AND a.\"RetiradaEnUtc\" IS NULL " +
                         "AND a.\"TrabajadorId\" = d.\"TrabajadorId\" AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL")
            .And.Contain("AND NOT d.\"EstaEliminado\" AND d.\"AnonimizadoEnUtc\" IS NULL AND d.\"SustituidoEnUtc\" IS NULL")
            .And.Contain("(td.\"Sensibilidad\" <> 'CategoriaEspecialSalud' OR td.\"SoloConclusionAptitud\")");
    }

    [Theory]
    [InlineData("app_inbound_autorizacion_del_contrato")]
    [InlineData("app_inbound_documentos_autorizados")]
    [InlineData("app_inbound_archivo_autorizado")]
    public void Las_tres_funciones_de_lectura_pasan_por_la_lectura_del_contrato_y_ya_no_miran_M1(string funcion)
    {
        var cuerpo = Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, funcion);

        cuerpo.Should().Contain("public.app_inbound_lectura_del_contrato(")
            .And.NotContainAny(["AutorizacionesLecturaDocumental", "AutorizacionesLecturaTrabajadores",
                "app_inbound_autorizacion_aplicable", "app_inbound_documentos_del_alcance"],
                "sin concesión interina: la autorización M1 ya no da lectura (B-09a2)");
        AnadeAsignacionYCorteLecturaInbound.CorteLectura.Should().Contain($"CREATE OR REPLACE FUNCTION public.{funcion}(",
            "misma firma y mismo retorno: la ranura anterior sigue llamándola");
    }

    [Theory]
    [InlineData("app_inbound_documentos_autorizados", "'Listado'")]
    [InlineData("app_inbound_archivo_autorizado", "'Apertura'")]
    public void La_traza_la_ampara_el_consentimiento_y_las_filas_vuelven_a_comprobar_C1_y_C2(string funcion, string tipo)
    {
        var cuerpo = Normalizar(Cuerpo(AnadeAsignacionYCorteLecturaInbound.CorteLectura, funcion));

        cuerpo.Should().Contain("VALUES (public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL, v_lec.consentimiento_id, p_contrato,")
            .And.Contain(tipo)
            .And.Contain("public.app_inbound_documentos_del_contrato( v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id)")
            .And.Contain("co.\"Id\" = v_lec.consentimiento_id AND co.\"RevocadoEnUtc\" IS NULL")
            .And.Contain("AND NOT EXISTS (SELECT 1 FROM public.\"RevocacionesLecturaTenantTce\" r " +
                         "WHERE r.\"TenantId\" = v_lec.tenant_contratista AND r.\"TenantTceId\" = v_lector AND r.\"RestablecidaEnUtc\" IS NULL)");
    }

    [Fact]
    public void Las_cinco_funciones_publicas_fallan_cerradas_sin_propietario_que_evite_la_RLS_y_sin_contexto_firmado_y_solo_las_ejecuta_el_runtime()
    {
        foreach (var funcion in Publicas)
        {
            var cuerpo = Cuerpo(TodoElUp, funcion);
            var inicio = cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;

            cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
            cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles", funcion);
            Regex.Matches(cuerpo, @"\bBEGIN\b").Should().ContainSingle($"{funcion}: un solo BEGIN, el que busca FalloCerradoLecturaInbound");
            var guardia = cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
            var contexto = cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
            guardia.Should().BeGreaterThan(-1, funcion);
            contexto.Should().BeGreaterThan(guardia, funcion);
            cuerpo.Should().Contain("USING ERRCODE = '42501'");
        }

        var normalizado = Normalizar(AnadeAsignacionYCorteLecturaInbound.FuncionesTec);
        foreach (var firma in new[] { "app_inbound_tec_contratos_vinculados()", "app_inbound_tec_decidir_contrato(uuid, boolean)" })
            normalizado.Should().Contain($"REVOKE ALL ON FUNCTION public.{firma} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
                .And.Contain($"GRANT EXECUTE ON FUNCTION public.{firma} TO cae_app_runtime;");
        Regex.Matches(TodoElUp, "GRANT EXECUTE").Should().HaveCount(2, "solo se exponen las dos funciones nuevas del Tenant TEC");
    }

    [Fact]
    public void El_Tenant_TEC_sale_del_contexto_y_solo_decide_un_contrato_vinculado_a_el_Pendiente_y_no_eliminado()
    {
        var vinculados = Normalizar(Cuerpo(AnadeAsignacionYCorteLecturaInbound.FuncionesTec, "app_inbound_tec_contratos_vinculados"));
        var decidir = Normalizar(Cuerpo(AnadeAsignacionYCorteLecturaInbound.FuncionesTec, "app_inbound_tec_decidir_contrato"));

        vinculados.Should().Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND NOT c.\"EstaEliminado\"")
            .And.NotContainAny(["\"Trabajadores\"", "\"Documentos\""]);
        decidir.Should().Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("SET \"Estado\" = CASE WHEN p_aceptar THEN 'Activo' ELSE 'Rechazado' END")
            .And.Contain("WHERE c.\"Id\" = p_contrato AND c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec " +
                         "AND NOT c.\"EstaEliminado\" AND c.\"Estado\" = 'PendienteDeConfirmar'");
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_trazas_de_consentimiento_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        var down = new AnadeAsignacionYCorteLecturaInbound().DownOperations;
        down.First().Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(AnadeAsignacionYCorteLecturaInbound.NegarDownConTrazasDeConsentimiento);
        AnadeAsignacionYCorteLecturaInbound.NegarDownConTrazasDeConsentimiento.Should()
            .Contain("LOCK TABLE public.\"AccesosLecturaInbound\" IN SHARE ROW EXCLUSIVE MODE;")
            .And.Contain("WHERE \"ConsentimientoId\" IS NOT NULL");

        var todo = TodoElUp + AnadeAsignacionYCorteLecturaInbound.RestauraLecturaM1;
        todo.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
    }

    [Fact]
    public void La_traza_tiene_exactamente_un_amparo_y_la_asignacion_vigente_es_unica_por_contrato_y_Trabajador()
    {
        var up = new AnadeAsignacionYCorteLecturaInbound().UpOperations;

        up.OfType<AddCheckConstraintOperation>().Should().ContainSingle(c => c.Name == "CK_AccesosLecturaInbound_UnAmparo")
            .Which.Sql.Should().Be("num_nonnulls(\"AutorizacionId\", \"ConsentimientoId\") = 1");
        up.OfType<CreateIndexOperation>().Single(i => i.Name == "IX_AsignacionesTrabajadorContrato_UnaVigente")
            .Should().Match<CreateIndexOperation>(i => i.IsUnique && i.Filter == "\"RetiradaEnUtc\" IS NULL"
                && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "TrabajadorId" }));
        up.OfType<CreateTableOperation>().Single(t => t.Name == "AsignacionesTrabajadorContratoAcceso").CheckConstraints
            .Should().Contain(c => c.Name == "CK_AsignacionesTrabajadorContrato_TceAjeno" && c.Sql == "\"TenantTceId\" <> \"TenantId\"");
    }
}
