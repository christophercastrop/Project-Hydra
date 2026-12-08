using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración IN-43b, PR 1 (<see cref="AnadeLecturaPerfilesDelContratoInbound"/>) sin base de datos. El
/// comportamiento en PostgreSQL (quién lee qué perfil, traza, señal y privilegios) lo prueban
/// <c>LecturaInboundBajoRuntimeTests</c> y <c>RequerimientosTecBajoRuntimeTests</c> en CI.
/// </summary>
public class LecturaPerfilesDelContratoEsquemaTests
{
    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Cuerpo(string sql, string firma)
    {
        var inicio = sql.IndexOf(firma, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, firma);
        return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
    }

    private static string Perfiles =>
        Cuerpo(AnadeLecturaPerfilesDelContratoInbound.PerfilesDelContrato, "CREATE FUNCTION public.app_inbound_perfiles_del_contrato(p_contrato uuid)");

    [Fact]
    public void La_lectura_de_perfiles_falla_cerrada_es_DEFINER_y_ningun_rol_de_aplicacion_la_ejecuta_todavia()
    {
        // Mata: quitar o reordenar las guardias, o exponer la función a soporte, aprovisionamiento, PUBLIC o, antes de que
        // exista su lector con ExigirFueraDeTransaccion (PR 2), a cae_app_runtime.
        var cuerpo = Perfiles;
        var inicio = cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
            "la guardia de FalloCerradoLecturaInbound va antes que cualquier lectura");
        cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)")
            .And.Contain("USING ERRCODE = '42501'")
            .And.Contain("v_lector := public.app_ctx_tenant_id();")
            .And.Contain("v_usuario := public.app_ctx_usuario_id();");

        // Mata: quitar la guardia de aislamiento o moverla detrás de la primera lectura (patrón del cotejo de CIF).
        const string aislamiento = "IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN";
        var guardia = cuerpo.IndexOf(aislamiento, StringComparison.Ordinal);
        guardia.Should().BeGreaterThan(cuerpo.IndexOf("USING ERRCODE = '42501'", StringComparison.Ordinal),
            "sin contexto firmado se responde 42501 antes que nada más");
        guardia.Should().BeLessThan(cuerpo.IndexOf("app_inbound_lectura_del_contrato", StringComparison.Ordinal),
            "fuera de READ COMMITTED no se comprueba ni se lee nada");
        Normalizar(cuerpo[guardia..]).Should().Contain(aislamiento + " RAISE EXCEPTION")
            .And.Contain("USING ERRCODE = '25000'; END IF;");

        var sql = Normalizar(AnadeLecturaPerfilesDelContratoInbound.PerfilesDelContrato);
        sql.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
        Regex.Matches(sql, @"\bGRANT\b").Should().BeEmpty(
            "1b: el GRANT a cae_app_runtime llega con el lector C# que rechaza toda transacción del llamante " +
            "(ConcedeLecturaPerfilesDelContratoAlRuntime, PR 2a), no antes");
    }

    [Fact]
    public void La_PR_2a_solo_concede_EXECUTE_a_cae_app_runtime_y_el_Down_solo_lo_retira()
    {
        // Mata: conceder a soporte, aprovisionamiento o PUBLIC, tocar el cuerpo de la función o dejar el permiso tras el Down.
        var migracion = new ConcedeLecturaPerfilesDelContratoAlRuntime();
        migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be("GRANT EXECUTE ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) TO cae_app_runtime;");
        migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be("REVOKE EXECUTE ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) FROM cae_app_runtime;");
    }

    [Fact]
    public void La_lectura_de_perfiles_pasa_por_X1_y_C4_en_la_sentencia_que_traza_y_nunca_devuelve_el_convenio()
    {
        // Mata: copiar la condición de X-1 en vez de llamarla, sacar la traza de la sentencia que lee, cambiar su tipo o
        // devolver el convenio (D-7) o la versión.
        var cuerpo = Normalizar(Perfiles);

        cuerpo.Should().Contain("RETURNS TABLE(\"TrabajadorId\" uuid, \"CodigoPuesto\" text, \"CodigosActividades\" text[], \"CodigosRiesgos\" text[])")
            .And.Contain("WITH lec AS MATERIALIZED ( SELECT 1 AS ok FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l " +
                         "WHERE l.tenant_contratista = v_lec.tenant_contratista AND l.consentimiento_id = v_lec.consentimiento_id " +
                         "AND l.centro_id = v_lec.centro_id)")
            .And.Contain("traza AS ( INSERT INTO public.\"AccesosLecturaInbound\"")
            .And.Contain("v_usuario, NULL::uuid, 'Perfiles', pg_catalog.now() FROM lec)")
            .And.Contain("SELECT p.\"TrabajadorId\", p.\"CodigoPuesto\"::text, p.\"CodigosActividades\", p.\"CodigosRiesgos\" FROM public.\"PerfilesTrabajador\" p")
            .And.Contain("WHERE p.\"TenantId\" = v_lec.tenant_contratista AND EXISTS (SELECT 1 FROM lec)")
            .And.Contain("public.app_inbound_trabajadores_con_perfil_del_contrato( v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id)")
            .And.NotContain("public.app_inbound_trabajadores_del_contrato(", "la lectura pasa por el mismo predicado que la señal")
            .And.NotContainAny(["CodigoConvenio", "\"Version\"", "\"ConsentimientosLecturaDocumental\"", "\"AsignacionesTrabajadorContratoAcceso\""]);
        Regex.Matches(cuerpo, "INSERT INTO").Should().ContainSingle();
        Regex.Matches(cuerpo, "RETURN QUERY").Should().ContainSingle();
        cuerpo.IndexOf("INSERT INTO", StringComparison.Ordinal).Should().BeGreaterThan(cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal));
    }

    [Fact]
    public void La_auxiliar_de_C4_repite_el_bloque_de_Trabajador_de_la_lectura_de_Documentos_y_no_se_expone()
    {
        // Paridad: el bloque de Trabajador de app_inbound_documentos_del_contrato (con el filtro Confirmada), sin el Documento.
        var auxiliar = Normalizar(AnadeLecturaPerfilesDelContratoInbound.TrabajadoresDelContrato);
        // Todo el bloque hasta el final de la sentencia: nada puede ir detrás del último filtro (un «OR ...» lo anularía).
        const string desde = "FROM public.\"AsignacionesTrabajadorContratoAcceso\" a";
        var inicio = auxiliar.IndexOf(desde, StringComparison.Ordinal);
        var bloque = auxiliar[inicio..auxiliar.IndexOf("; $$;", inicio, StringComparison.Ordinal)];
        bloque.Should().EndWith("AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL")
            .And.Contain("a.\"Estado\" = 'Confirmada'").And.Contain("AND a.\"RetiradaEnUtc\" IS NULL")
            .And.Contain("AND a.\"CentroId\" = p_centro");

        Normalizar(AnadeEstadoConfirmacionAsignaciones.FiltroC4).Replace(" AND a.\"TrabajadorId\" = d.\"TrabajadorId\"", "", StringComparison.Ordinal)
            .Should().Contain(bloque + ")))", "la lectura del perfil y la de Documentos exigen la misma C4, y nada más");

        auxiliar.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_trabajadores_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.NotContain("GRANT");
    }

    [Fact]
    public void El_predicado_comun_de_lectura_y_senal_exige_C4_y_el_perfil_del_Tenant_propietario_y_no_se_expone()
    {
        // Mata: quitar el perfil (la señal avisaría de un perfil que la lectura no da), buscarlo en otro Tenant que el
        // propietario, saltarse C4 o exponer la auxiliar.
        var auxiliar = Normalizar(AnadeLecturaPerfilesDelContratoInbound.TrabajadoresConPerfilDelContrato);
        const string desde = "SELECT p.\"TrabajadorId\" FROM public.\"PerfilesTrabajador\" p";
        var inicio = auxiliar.IndexOf(desde, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1);
        auxiliar[inicio..auxiliar.IndexOf("; $$;", inicio, StringComparison.Ordinal)].Should().Be(
            desde + " WHERE p.\"TenantId\" = p_tenant AND p.\"TrabajadorId\" IN (SELECT x FROM " +
            "public.app_inbound_trabajadores_del_contrato(p_tenant, p_lector, p_contrato, p_centro) x)",
            "todo el predicado, sin nada detrás que lo amplíe");

        auxiliar.Should().Contain("CREATE FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid) RETURNS SETOF uuid LANGUAGE sql STABLE")
            .And.NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("REVOKE ALL ON FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.NotContain("GRANT");

        // Orden del Up: la auxiliar de C4, después la del perfil (que la llama) y después quienes llaman a esta.
        new AnadeLecturaPerfilesDelContratoInbound().UpOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Contain(
            AnadeLecturaPerfilesDelContratoInbound.TrabajadoresDelContrato + AnadeLecturaPerfilesDelContratoInbound.TrabajadoresConPerfilDelContrato
            + AnadeLecturaPerfilesDelContratoInbound.PerfilesDelContrato + AnadeLecturaPerfilesDelContratoInbound.SenalarConPerfil);
    }

    [Fact]
    public void La_senal_de_perfil_usa_su_auxiliar_y_la_de_Documento_no_cambia()
    {
        // Mata: aceptar un tipo sin condición, cruzar las auxiliares o copiar la condición de X-1.
        var cuerpo = Normalizar(Cuerpo(AnadeLecturaPerfilesDelContratoInbound.SenalarConPerfil,
            "CREATE OR REPLACE FUNCTION public.app_inbound_senalar(p_tipo text, p_id uuid)"));
        var guarda = cuerpo.IndexOf("IF p_tipo IS NULL OR p_tipo NOT IN ('DocumentoSubido', 'PerfilTrabajadorCambiado') OR p_id IS NULL THEN", StringComparison.Ordinal);

        guarda.Should().BeGreaterThan(-1);
        cuerpo.IndexOf("INSERT INTO", StringComparison.Ordinal).Should().BeGreaterThan(guarda);
        cuerpo.Should().Contain("(p_tipo = 'DocumentoSubido' AND EXISTS (SELECT 1 FROM public.app_inbound_documentos_del_contrato(v_tec, c.\"TenantId\", c.\"Id\", l.centro_id) x WHERE x = p_id))")
            .And.Contain("(p_tipo = 'PerfilTrabajadorCambiado' AND EXISTS (SELECT 1 FROM public.app_inbound_trabajadores_con_perfil_del_contrato(v_tec, c.\"TenantId\", c.\"Id\", l.centro_id) x WHERE x = p_id))")
            .And.NotContain("public.app_inbound_trabajadores_del_contrato(", "la señal exige el perfil, como la lectura")
            .And.Contain("CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(c.\"TenantId\", c.\"Id\", v_hoy) l")
            .And.Contain("WHERE c.\"TenantContratistaId\" = v_tec AND c.\"TenantId\" <> v_tec AND l.tenant_contratista = v_tec")
            .And.NotContainAny(["\"Documentos\"", "\"Trabajadores\"", "\"AsignacionesTrabajadorContratoAcceso\"", "\"ConsentimientosLecturaDocumental\""]);
        Normalizar(AnadeLecturaPerfilesDelContratoInbound.SenalarConPerfil)
            .Should().Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_senalar(text, uuid) TO cae_app_runtime;");
    }

    [Fact]
    public void Solo_la_senal_de_perfil_exige_READ_COMMITTED_y_antes_de_escribir()
    {
        // Mata: quitar la guardia, extenderla a DocumentoSubido (cambiaría su comportamiento) o moverla detrás del INSERT.
        var cuerpo = Normalizar(Cuerpo(AnadeLecturaPerfilesDelContratoInbound.SenalarConPerfil,
            "CREATE OR REPLACE FUNCTION public.app_inbound_senalar(p_tipo text, p_id uuid)"));
        const string guardia = "IF p_tipo = 'PerfilTrabajadorCambiado' AND pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION";
        var posicion = cuerpo.IndexOf(guardia, StringComparison.Ordinal);

        posicion.Should().BeGreaterThan(cuerpo.IndexOf("USING ERRCODE = '22023'; END IF;", StringComparison.Ordinal), "el tipo se valida antes");
        posicion.Should().BeLessThan(cuerpo.IndexOf("INSERT INTO", StringComparison.Ordinal), "fuera de READ COMMITTED no se escribe nada");
        Normalizar(cuerpo[posicion..]).Should().Contain("USING ERRCODE = '25000'; END IF;");
        Regex.Matches(cuerpo, "transaction_isolation").Should().ContainSingle("DocumentoSubido no gana ninguna guardia de aislamiento");
    }

    [Fact]
    public void Requerimientos_Tec_solo_cambia_el_filtro_del_Trabajador_del_No_aplica_y_el_Down_vuelve_a_la_vigente()
    {
        var anterior = RetirarConFechaAjustesYActividadesContrato.RedefineFuncionRequerimientosTec;
        var nueva = AnadeLecturaPerfilesDelContratoInbound.RequerimientosTecSinTrabajadoresRetirados;
        const string join = "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = v_tec AND t.\"Id\" = e.\"SujetoId\"";

        nueva.Replace(" AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL", "", StringComparison.Ordinal)
            .Should().Be(anterior, "nada más cambia");
        nueva.Should().Contain(join + " AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL");

        var migracion = new AnadeLecturaPerfilesDelContratoInbound();
        migracion.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Contain(nueva);
        migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Contain(anterior);
    }

    [Fact]
    public void El_Down_restaura_la_senal_anterior_y_borra_las_tres_funciones()
    {
        var down = AnadeLecturaPerfilesDelContratoInbound.QuitaLecturaYRestauraSenal;
        down.Should().Contain("CREATE OR REPLACE FUNCTION public.app_inbound_senalar(")
            .And.Contain("IF p_tipo IS DISTINCT FROM 'DocumentoSubido' OR p_id IS NULL THEN");
        int Posicion(string texto)
        {
            var i = down.IndexOf(texto, StringComparison.Ordinal);
            i.Should().BeGreaterThan(-1, texto);
            return i;
        }

        new[]
        {
            Posicion("CREATE OR REPLACE FUNCTION public.app_inbound_senalar("),
            Posicion("DROP FUNCTION public.app_inbound_perfiles_del_contrato(uuid);"),
            Posicion("DROP FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid);"),
            Posicion("DROP FUNCTION public.app_inbound_trabajadores_del_contrato(uuid, uuid, uuid, uuid);"),
        }.Should().BeInAscendingOrder("la señal restaurada deja de llamar a las auxiliares, y cada una se borra después de quien la llama");
        down.Should().NotContain("DELETE", "el Down no borra trazas ni señales: los CHECK anteriores fallan si las hay");
    }
}
